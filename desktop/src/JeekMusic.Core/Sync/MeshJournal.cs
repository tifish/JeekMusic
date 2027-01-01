using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace JeekMusic.Core.Sync;

public sealed record GroupRow(string Key, string Value, long Cursor);

/// <summary>All journal operations MUST run in the same transaction as their business projection.</summary>
public interface IGroupRows
{
    string? Read(string kind, string key);
    void Put(string kind, string key, string value, long cursor = 0);
    void Delete(string kind, string key);
    void DeleteThrough(string kind, long cursor);
    void DeletePrefixThrough(string prefix, long cursor);
    IReadOnlyList<GroupRow> Page(string kind, long after, long through, int limit = 200);
    IReadOnlyList<GroupRow> Scan(string kind, string afterKey = "", int limit = 200);
    long Count(string kind);
}

/// <summary>
/// Peer-to-peer CRDT register journal for Syncthing-style mesh synchronization.
/// No coordinator, no sync groups, no generation resets, and no append-only journal compaction:
/// each key stores only its winning version (or tombstone) indexed by a monotonic local sequence.
/// All operations MUST run inside the caller's library transaction.
/// </summary>
public sealed class MeshJournal(IGroupRows rows, Func<long> now,
    long cacheLimit = MeshJournal.CacheSoftLimitBytes, Func<bool>? cacheSpaceAvailable = null)
{
    public const string MeshGroupId = "mesh";
    public const int PageSize = 200;
    public const long CacheSoftLimitBytes = 1024L * 1024 * 1024;
    public const int MaximumPayloadBytes = 524_288;

    const string MetaKind = "meta";
    const string MetaKey = "mesh";
    const string RegisterKind = "register:" + MeshGroupId;
    const string ProjectionKind = "projection:" + MeshGroupId;
    const string ApplyKind = "apply:" + MeshGroupId;
    const string PeerCursorKind = "peer-cursor:" + MeshGroupId;

    JsonObject? Read(string kind, string key) => rows.Read(kind, key) is { } json ? JsonNode.Parse(json)!.AsObject() : null;
    void Put(string kind, string key, JsonObject value, long cursor = 0) => rows.Put(kind, key, value.ToJsonString(), cursor);
    static string S(JsonNode? n) => n?.GetValue<string>() ?? "";
    static long N(JsonNode? n) => SyncMerge.Number(n);
    static void Check(bool value, string code) { if (!value) throw new GroupSyncException(code); }
    static GroupClock Clock(JsonObject meta) => new(N(meta["clockMs"]), (int)N(meta["clockCounter"]));
    static void SetClock(JsonObject meta, GroupClock clock) { meta["clockMs"] = clock.PhysicalMs; meta["clockCounter"] = clock.LogicalCounter; }

    JsonObject Meta => Read(MetaKind, MetaKey) ?? throw new GroupSyncException("mesh_not_initialized");
    void SaveMeta(JsonObject meta)
    {
        if (N(meta["cacheBytes"]) > cacheLimit) TrimCaches(meta);
        Put(MetaKind, MetaKey, meta);
    }

    static long CacheSize(string key, string raw) =>
        RegisterKind.Length + Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(raw);

    static string? Digest(string? payload) => payload is null ? null :
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

    void Project(string key, string? payload) => Put(ProjectionKind, key, GroupUserData.IsRebuildable(key) || GroupUserData.IsFolderCover(key)
        ? new JsonObject { ["sha256"] = Digest(payload) }
        : new JsonObject { ["payload"] = payload });

    // The budget covers only replaceable register rows. Hashes and version fences are sync metadata.
    public void PrepareCacheStorage()
    {
        var meta = Meta;
        if (meta["cacheBytes"] is not null && N(meta["cacheBytes"]) <= cacheLimit) return;
        if (meta["cacheBytes"] is null)
        {
            long bytes = 0;
            foreach (var kind in new[] { RegisterKind, ProjectionKind, ApplyKind })
            {
                string after = "";
                while (true)
                {
                    var page = rows.Scan(kind, after);
                    if (page.Count == 0) break;
                    foreach (var row in page)
                    {
                        if (!GroupUserData.IsRebuildable(row.Key)) continue;
                        if (kind == RegisterKind) bytes += CacheSize(row.Key, row.Value);
                        else if (kind == ProjectionKind)
                        {
                            var old = JsonNode.Parse(row.Value)!.AsObject();
                            if (old.ContainsKey("payload")) Project(row.Key, old["payload"]?.GetValue<string>());
                        }
                        else if (row.Value.Length != 0) rows.Put(ApplyKind, row.Key, "", row.Cursor);
                    }
                    after = page[^1].Key;
                }
            }
            meta["cacheBytes"] = bytes;
        }
        SaveMeta(meta);
    }

    void TrimCaches(JsonObject meta)
    {
        long bytes = N(meta["cacheBytes"]), after = 0, removed = 0;
        // Leave headroom so the next write does not scan the journal again.
        var target = cacheLimit - cacheLimit / 10;
        while (bytes > target)
        {
            var page = rows.Page(RegisterKind, after, N(meta["head"]));
            if (page.Count == 0) break;
            foreach (var row in page)
            {
                after = row.Cursor;
                if (!GroupUserData.IsRebuildable(row.Key)) continue;
                // Retain the local hash and last version so unchanged captures and peer replays
                // cannot recreate discarded payloads or circulate them around a mesh.
                var marker = Read(ProjectionKind, row.Key) ?? new JsonObject();
                marker["evicted"] = JsonNode.Parse(row.Value)!["version"]!.DeepClone();
                Put(ProjectionKind, row.Key, marker);
                rows.Delete(ApplyKind, row.Key);
                rows.Delete(RegisterKind, row.Key);
                bytes -= CacheSize(row.Key, row.Value);
                removed++;
                if (bytes <= target) break;
            }
        }
        meta["cacheBytes"] = bytes;
        meta["registerCount"] = N(meta["registerCount"]) - removed;
        meta["cacheEvictions"] = N(meta["cacheEvictions"]) + removed;
    }

    bool CacheWritesAllowed => cacheLimit > 0 && (cacheSpaceAvailable?.Invoke() ?? true);

    static bool SkipCache(string key, string? payload, bool allowed) => GroupUserData.IsRebuildable(key) &&
        (!allowed || GroupUserData.IsObsoleteAnalysis(key) ||
            payload is not null && Encoding.UTF8.GetByteCount(payload) > MaximumPayloadBytes);

    public bool Active => rows.Read(MetaKind, MetaKey) is not null;

    public void EnsureInitialized(string actorId, string? preferredIncarnation = null)
    {
        if (Active) return;
        var legacy = Read(MetaKind, "active");
        string incarnation;
        long nextOrigin = 0, clockMs = 0, clockCounter = 0, head = 0, registerCount = 0;
        bool seeded = false;

        if (legacy is not null)
        {
            var oldGroupId = S(legacy["groupId"]);
            incarnation = S(legacy["incarnation"]);
            if (incarnation.Length == 0) incarnation = preferredIncarnation ?? Guid.NewGuid().ToString("N");
            nextOrigin = N(legacy["nextOrigin"]);
            clockMs = N(legacy["clockMs"]);
            clockCounter = N(legacy["clockCounter"]);
            seeded = legacy["seeded"]?.GetValue<bool>() == true;
            GroupSyncContract.Validate(new GroupVersion(new(0, 0), actorId, incarnation, 1));

            if (oldGroupId.Length > 0)
            {
                string after = "";
                while (true)
                {
                    var page = rows.Scan("register:" + oldGroupId, after);
                    foreach (var row in page)
                    {
                        if (GroupUserData.IsObsoleteAnalysis(row.Key)) continue;
                        var oldMutation = GroupSyncContract.ReadMutation(JsonNode.Parse(row.Value)!.AsObject());
                        var normalized = oldMutation with { GroupId = MeshGroupId, Generation = 1 };
                        head++;
                        registerCount++;
                        Put(RegisterKind, normalized.Key, GroupSyncContract.WriteMutation(normalized), head);
                    }
                    if (page.Count == 0) break;
                    after = page[^1].Key;
                }
                after = "";
                while (true)
                {
                    var page = rows.Scan("projection:" + oldGroupId, after);
                    foreach (var row in page)
                        if (!GroupUserData.IsObsoleteAnalysis(row.Key)) rows.Put(ProjectionKind, row.Key, row.Value, 0);
                    if (page.Count == 0) break;
                    after = page[^1].Key;
                }
            }
        }
        else
        {
            incarnation = preferredIncarnation ?? Guid.NewGuid().ToString("N");
            GroupSyncContract.Validate(new GroupVersion(new(0, 0), actorId, incarnation, 1));
        }

        SaveMeta(new JsonObject
        {
            ["actorId"] = actorId,
            ["incarnation"] = incarnation,
            ["nextOrigin"] = nextOrigin,
            ["head"] = head,
            ["clockMs"] = clockMs,
            ["clockCounter"] = clockCounter,
            ["registerCount"] = registerCount,
            ["cacheBytes"] = legacy is null ? 0L : null,
            ["seeded"] = seeded,
        });
    }

    public JsonObject Info()
    {
        var meta = Meta;
        return new JsonObject
        {
            ["deviceId"] = S(meta["actorId"]),
            ["actorId"] = S(meta["actorId"]),
            ["incarnation"] = S(meta["incarnation"]),
            ["head"] = N(meta["head"]),
            ["registers"] = rows.Count(RegisterKind),
            ["pendingApply"] = rows.Count(ApplyKind),
            ["clockAheadMs"] = Math.Max(0, N(meta["clockMs"]) - now()),
            ["meshSyncProtocol"] = 1,
            ["userDataFormat"] = 3,
        };
    }

    static void ValidateBusiness(GroupMutation mutation)
    {
        GroupSyncContract.Validate(mutation);
        Check(mutation.GroupId == MeshGroupId, "invalid_contract");
        if (mutation.Payload is { } payload) Check(Encoding.UTF8.GetByteCount(payload) <= MaximumPayloadBytes, "payload_limit");
        try { _ = GroupUserData.Materialize([mutation], 1); }
        catch (System.Text.Json.JsonException) { throw new GroupSyncException("invalid_user_data"); }
    }

    public static string Fingerprint(GroupMutation mutation)
    {
        GroupSyncContract.Validate(mutation);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var field in new[]
        {
            mutation.GroupId,
            mutation.Key,
            mutation.Version.Clock.PhysicalMs.ToString(CultureInfo.InvariantCulture),
            mutation.Version.Clock.LogicalCounter.ToString(CultureInfo.InvariantCulture),
            mutation.Version.OriginDeviceId,
            mutation.Version.DeviceIncarnation,
            mutation.Version.OriginSequence.ToString(CultureInfo.InvariantCulture),
            mutation.Payload,
        })
        {
            var bytes = field is null ? null : Encoding.UTF8.GetBytes(field);
            hash.AppendData(Encoding.ASCII.GetBytes((bytes?.Length ?? -1).ToString(CultureInfo.InvariantCulture) + ":"));
            if (bytes is not null) hash.AppendData(bytes);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    GroupMutation RegisterValue(string key) => GroupSyncContract.ReadMutation(Read(RegisterKind, key)!) with { Generation = 1 };

    bool UpsertRegister(JsonObject meta, GroupMutation mutation, bool enqueueApply)
    {
        var cache = GroupUserData.IsRebuildable(mutation.Key);
        var previousRaw = rows.Read(RegisterKind, mutation.Key);
        var old = previousRaw is null ? null : JsonNode.Parse(previousRaw)!.AsObject();
        if (old is not null)
        {
            var previous = GroupSyncContract.ReadMutation(old);
            if (previous.Version.OriginDeviceId == mutation.Version.OriginDeviceId
                && previous.Version.DeviceIncarnation == mutation.Version.DeviceIncarnation
                && previous.Version.OriginSequence == mutation.Version.OriginSequence)
            {
                Check(Fingerprint(previous) == Fingerprint(mutation), "origin_reused");
                return false;
            }
            if (GroupSyncContract.Compare(mutation.Version, previous.Version) <= 0) return false;
        }
        else
        {
            if (cache && Read(ProjectionKind, mutation.Key)?["evicted"] is JsonObject evicted &&
                GroupSyncContract.Compare(mutation.Version, GroupSyncContract.ReadVersion(evicted)) <= 0) return false;
            meta["registerCount"] = N(meta["registerCount"]) + 1;
        }

        var seq = N(meta["head"]) + 1;
        Check(seq <= GroupSyncContract.MaxInteger, "stream_exhausted");
        meta["head"] = seq;
        var written = GroupSyncContract.WriteMutation(mutation with { GroupId = MeshGroupId, Generation = 1 });
        var raw = written.ToJsonString();
        rows.Put(RegisterKind, mutation.Key, raw, seq);
        if (cache) meta["cacheBytes"] = N(meta["cacheBytes"]) + CacheSize(mutation.Key, raw) -
            (previousRaw is null ? 0 : CacheSize(mutation.Key, previousRaw));
        if (enqueueApply) rows.Put(ApplyKind, mutation.Key, cache ? "" : raw, seq);
        return true;
    }

    public void Capture(IReadOnlyDictionary<string, GroupSeed> current)
    {
        var meta = Meta;
        var allowCache = CacheWritesAllowed;
        var existing = new Dictionary<string, string>(StringComparer.Ordinal);
        var changed = new SortedDictionary<string, GroupSeed>(StringComparer.Ordinal);
        string after = "";
        while (true)
        {
            var page = rows.Scan(ProjectionKind, after);
            foreach (var row in page)
            {
                existing[row.Key] = row.Value;
                if (!current.ContainsKey(row.Key) && GroupUserData.DeletesWhenMissing(row.Key))
                {
                    var projected = JsonNode.Parse(row.Value)!.AsObject();
                    if (projected["payload"] is not null) changed[row.Key] = new(null);
                }
            }
            if (page.Count == 0) break;
            after = page[^1].Key;
        }
        foreach (var (key, seed) in current)
        {
            if (SkipCache(key, seed.Payload, allowCache)) continue;
            if (existing.TryGetValue(key, out var raw))
            {
                var projected = JsonNode.Parse(raw)!.AsObject();
                if (projected.ContainsKey("sha256")
                    ? projected["sha256"]?.GetValue<string>() == Digest(seed.Payload)
                    : projected["payload"]?.GetValue<string>() == seed.Payload) continue;
            }
            changed[key] = seed;
        }
        foreach (var (key, seed) in changed)
        {
            if (seed.Payload is { } payload) Check(Encoding.UTF8.GetByteCount(payload) <= MaximumPayloadBytes, "payload_limit");
            long sequence = N(meta["nextOrigin"]) + 1;
            Check(sequence <= GroupSyncContract.MaxInteger, "origin_exhausted");
            GroupClock clock;
            if (meta["seeded"]?.GetValue<bool>() != true)
            {
                Check(seed.EditedAtMs is >= 0 and <= GroupSyncContract.MaxInteger, "invalid_contract");
                clock = new(seed.EditedAtMs, 0);
                if (clock.PhysicalMs > Clock(meta).PhysicalMs) SetClock(meta, clock);
            }
            else if (GroupUserData.IsFolderPlayback(key) && seed.EditedAtMs > 0)
            {
                Check(seed.EditedAtMs <= GroupSyncContract.MaxInteger, "invalid_contract");
                var prev = Read(RegisterKind, key) is { } oldObj ? GroupSyncContract.ReadMutation(oldObj).Version.Clock : null;
                clock = prev is null || seed.EditedAtMs > prev.PhysicalMs
                    ? new(seed.EditedAtMs, 0)
                    : GroupSyncContract.NextClock(prev, seed.EditedAtMs);
                var currentClock = Clock(meta);
                if (clock.PhysicalMs > currentClock.PhysicalMs || (clock.PhysicalMs == currentClock.PhysicalMs && clock.LogicalCounter > currentClock.LogicalCounter))
                    SetClock(meta, clock);
            }
            else
            {
                clock = GroupSyncContract.NextClock(Clock(meta), now());
                SetClock(meta, clock);
            }
            var mutation = new GroupMutation(MeshGroupId, 1, key,
                new(clock, S(meta["actorId"]), S(meta["incarnation"]), sequence), seed.Payload);
            ValidateBusiness(mutation);
            meta["nextOrigin"] = sequence;
            var won = UpsertRegister(meta, mutation, enqueueApply: true);
            if (!won && rows.Read(RegisterKind, key) is null) continue;
            Project(key, seed.Payload);
            if (won || RegisterValue(key).Payload == seed.Payload) rows.Delete(ApplyKind, key);
            else if (GroupUserData.IsFolderPlayback(key) && rows.Read(RegisterKind, key) is { } winningRaw)
                rows.Put(ApplyKind, key, winningRaw, N(meta["head"]));
        }
        meta["seeded"] = true;
        SaveMeta(meta);
    }

    public void RebindReferences(Func<string, string> referenceMap, IReadOnlyDictionary<string, GroupSeed> actual)
    {
        var meta = Meta;
        var allowCache = CacheWritesAllowed;
        string after = "";
        while (true)
        {
            var page = rows.Scan(RegisterKind, after);
            foreach (var row in page)
            {
                var target = GroupUserData.RebindKey(row.Key, referenceMap);
                if (target == row.Key || !allowCache && GroupUserData.IsRebuildable(target)) continue;
                var source = GroupSyncContract.ReadMutation(JsonNode.Parse(row.Value)!.AsObject());
                long sequence = checked(N(meta["nextOrigin"]) + 1);
                Check(sequence <= GroupSyncContract.MaxInteger, "origin_exhausted");
                var copy = source with
                {
                    GroupId = MeshGroupId,
                    Generation = 1,
                    Key = target,
                    Version = new(source.Version.Clock, S(meta["actorId"]), S(meta["incarnation"]), sequence),
                };
                ValidateBusiness(copy);
                meta["nextOrigin"] = sequence;
                var won = UpsertRegister(meta, copy, enqueueApply: true);
                if (!won && rows.Read(RegisterKind, target) is null) continue;
                rows.Delete(ProjectionKind, row.Key);
                var hasActual = actual.TryGetValue(target, out var actualSeed);
                Project(target, actualSeed?.Payload);
                if (hasActual && RegisterValue(target).Payload == actualSeed!.Payload)
                    rows.Delete(ApplyKind, target);
                else
                    rows.Put(ApplyKind, target, "");
            }
            if (page.Count == 0) break;
            after = page[^1].Key;
        }
        SaveMeta(meta);
    }

    /// <summary>
    /// Drops local projection and pending-apply tracking for a collection without touching registers
    /// or emitting tombstones, so disabling local folder sync never broadcasts deletions to the Mesh.
    /// </summary>
    public int ForgetCollectionProjection(string collectionId)
    {
        if (!Active || string.IsNullOrEmpty(collectionId)) return 0;
        var removed = 0;
        foreach (var kind in new[] { ProjectionKind, ApplyKind })
        {
            var keys = new List<string>();
            string after = "";
            while (true)
            {
                var page = rows.Scan(kind, after);
                foreach (var row in page)
                    if (GroupUserData.KeyReferencesCollection(row.Key, collectionId)) keys.Add(row.Key);
                if (page.Count == 0) break;
                after = page[^1].Key;
            }
            foreach (var key in keys)
            {
                rows.Delete(kind, key);
                if (kind == ProjectionKind) removed++;
            }
        }
        return removed;
    }

    public int ReapplyCollectionFolderPlayback(string collectionId)
    {
        if (!Active || string.IsNullOrEmpty(collectionId)) return 0;
        var prefix = GroupUserData.FolderPlaybackPrefix + "collection:" + collectionId + "/";
        var enqueued = 0;
        string after = "";
        while (true)
        {
            var page = rows.Scan(RegisterKind, after);
            foreach (var row in page)
            {
                if (row.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    rows.Put(ApplyKind, row.Key, row.Value, row.Cursor);
                    enqueued++;
                }
            }
            if (page.Count == 0) break;
            after = page[^1].Key;
        }
        return enqueued;
    }

    public JsonObject PullPage(long afterSeq, int limit = PageSize, bool includeArtistCovers = true, bool includeFolderCovers = true, bool includeFolderPlayback = true)
    {
        var meta = Meta;
        Check(afterSeq is >= 0 and <= GroupSyncContract.MaxInteger, "invalid_checkpoint");
        Check(limit is >= 1 and <= PageSize, "batch_limit");
        var head = N(meta["head"]);
        var effectiveAfter = Math.Min(afterSeq, head);
        var page = rows.Page(RegisterKind, effectiveAfter, head, limit);
        var next = page.Count == 0 ? effectiveAfter : page[^1].Cursor;
        var hasMore = page.Count > 0 && rows.Page(RegisterKind, next, head, 1).Count > 0;
        if (!hasMore) next = head; // Cleanup can leave gaps at the end of the stream.
        // The cursor covers the whole page, even when an older client cannot read any row on it.
        var items = new JsonArray(page.Where(r => (includeArtistCovers || !GroupUserData.IsArtistCover(r.Key)) &&
            (includeFolderCovers || !GroupUserData.IsFolderCover(r.Key)) &&
            (includeFolderPlayback || !GroupUserData.IsFolderPlayback(r.Key))).Select(r => (JsonNode)new JsonObject
        {
            ["seq"] = r.Cursor,
            ["mutation"] = JsonNode.Parse(r.Value),
        }).ToArray());
        return new JsonObject
        {
            ["meshSyncProtocol"] = 1,
            ["deviceId"] = S(meta["actorId"]),
            ["incarnation"] = S(meta["incarnation"]),
            ["head"] = head,
            ["next"] = next,
            ["hasMore"] = hasMore,
            ["rows"] = items,
        };
    }

    public JsonObject MergeIncoming(IReadOnlyList<GroupMutation> mutations)
    {
        var meta = Meta;
        Check(mutations.Count <= PageSize, "batch_limit");
        var allowCache = CacheWritesAllowed;
        int applied = 0;
        foreach (var raw in mutations)
        {
            var mutation = raw with { Generation = 1 };
            ValidateBusiness(mutation);
            if (SkipCache(mutation.Key, mutation.Payload, allowCache)) continue;
            SetClock(meta, GroupSyncContract.NextClock(Clock(meta), now(), mutation.Version.Clock));
            if (UpsertRegister(meta, mutation, enqueueApply: true)) applied++;
        }
        SaveMeta(meta);
        return new JsonObject
        {
            ["accepted"] = mutations.Count,
            ["applied"] = applied,
            ["head"] = N(meta["head"]),
            ["deviceId"] = S(meta["actorId"]),
            ["incarnation"] = S(meta["incarnation"]),
        };
    }

    public IReadOnlyList<GroupMutation> PendingApply()
    {
        var allowCache = CacheWritesAllowed;
        var pending = new List<GroupMutation>();
        int bytes = 0;
        string after = "";
        while (pending.Count == 0)
        {
            var page = rows.Scan(ApplyKind, after);
            if (page.Count == 0) break;
            foreach (var row in page)
            {
                if (!allowCache && GroupUserData.IsRebuildable(row.Key)) continue;
                // Replay markers reference the winner. Older queues contain full mutations.
                var raw = row.Value.Length == 0 ? rows.Read(RegisterKind, row.Key) ?? throw new GroupSyncException("projection_changed") : row.Value;
                bytes += Encoding.UTF8.GetByteCount(raw);
                if (pending.Count > 0 && bytes > 1_048_576) break;
                pending.Add(GroupSyncContract.ReadMutation(JsonNode.Parse(raw)!.AsObject()) with { Generation = 1 });
            }
            after = page[^1].Key;
        }
        return pending;
    }

    public void ReapplyCaches(IReadOnlyDictionary<string, GroupSeed>? currentProjection = null, Func<string, bool>? canApply = null)
    {
        var allowCache = CacheWritesAllowed;
        string after = "";
        while (true)
        {
            var page = rows.Scan(RegisterKind, after);
            foreach (var row in page)
            {
                if (!GroupUserData.IsCache(row.Key) || !allowCache && GroupUserData.IsRebuildable(row.Key)) continue;
                if (canApply is not null && !canApply(row.Key)) continue;
                if (currentProjection is not null && currentProjection.TryGetValue(row.Key, out var local))
                {
                    var node = JsonNode.Parse(row.Value)?.AsObject();
                    var payload = node?["payload"] is null ? null : S(node["payload"]);
                    if (local.Payload == payload) continue;
                }
                // Replaying a whole library must not duplicate every analysis payload against the storage quota.
                rows.Put(ApplyKind, row.Key, "", row.Cursor);
            }
            if (page.Count == 0) break;
            after = page[^1].Key;
        }
    }

    public void Projected(IReadOnlyDictionary<string, GroupSeed> actual, IReadOnlyList<GroupMutation> applied)
    {
        foreach (var mutation in applied)
        {
            var current = RegisterValue(mutation.Key);
            Check(Fingerprint(current) == Fingerprint(mutation), "projection_changed");
            Project(mutation.Key, GroupUserData.IsFolderCover(mutation.Key) ? mutation.Payload : actual.GetValueOrDefault(mutation.Key)?.Payload);
            rows.Delete(ApplyKind, mutation.Key);
        }
    }

    public (string RemoteIncarnation, long PullSeq, long PushSeq) ReadPeerCursor(string remoteDeviceId)
    {
        var row = Read(PeerCursorKind, remoteDeviceId);
        if (row is null) return ("", 0L, 0L);
        return (S(row["remoteIncarnation"]), N(row["pullSeq"]), N(row["pushSeq"]));
    }

    public void SavePeerCursor(string remoteDeviceId, string remoteIncarnation, long pullSeq, long pushSeq)
    {
        Put(PeerCursorKind, remoteDeviceId, new JsonObject
        {
            ["remoteIncarnation"] = remoteIncarnation,
            ["pullSeq"] = pullSeq,
            ["pushSeq"] = pushSeq,
        });
    }

    public void ResetPeerCursor(string remoteDeviceId) => rows.Delete(PeerCursorKind, remoteDeviceId);
}
