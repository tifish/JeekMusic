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
public sealed class MeshJournal(IGroupRows rows, Func<long> now)
{
    public const string MeshGroupId = "mesh";
    public const int PageSize = 200;
    public const int MaximumKeys = 100_000;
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
    void SaveMeta(JsonObject meta) => Put(MetaKind, MetaKey, meta);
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
        var old = Read(RegisterKind, mutation.Key);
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
            var count = N(meta["registerCount"]);
            Check(count < MaximumKeys, "register_limit");
            meta["registerCount"] = count + 1;
        }

        var seq = N(meta["head"]) + 1;
        Check(seq <= GroupSyncContract.MaxInteger, "stream_exhausted");
        meta["head"] = seq;
        var written = GroupSyncContract.WriteMutation(mutation with { GroupId = MeshGroupId, Generation = 1 });
        Put(RegisterKind, mutation.Key, written, seq);
        if (enqueueApply) Put(ApplyKind, mutation.Key, written, seq);
        return true;
    }

    public void Capture(IReadOnlyDictionary<string, GroupSeed> current)
    {
        var meta = Meta;
        Check(current.Count <= MaximumKeys, "register_limit");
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
            if (GroupUserData.IsObsoleteAnalysis(key)) continue;
            if (existing.TryGetValue(key, out var raw))
            {
                var projected = JsonNode.Parse(raw)!.AsObject();
                if ((projected["payload"] is null ? null : S(projected["payload"])) == seed.Payload) continue;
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
            else
            {
                clock = GroupSyncContract.NextClock(Clock(meta), now());
                SetClock(meta, clock);
            }
            var mutation = new GroupMutation(MeshGroupId, 1, key,
                new(clock, S(meta["actorId"]), S(meta["incarnation"]), sequence), seed.Payload);
            ValidateBusiness(mutation);
            meta["nextOrigin"] = sequence;
            UpsertRegister(meta, mutation, enqueueApply: true);
            Put(ProjectionKind, key, new JsonObject { ["payload"] = seed.Payload });
            var winner = RegisterValue(key);
            if (winner.Payload == seed.Payload) rows.Delete(ApplyKind, key);
        }
        meta["seeded"] = true;
        SaveMeta(meta);
    }

    public void RebindReferences(Func<string, string> referenceMap, IReadOnlyDictionary<string, GroupSeed> actual)
    {
        var meta = Meta;
        string after = "";
        while (true)
        {
            var page = rows.Scan(RegisterKind, after);
            foreach (var row in page)
            {
                var target = GroupUserData.RebindKey(row.Key, referenceMap);
                if (target == row.Key) continue;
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
                UpsertRegister(meta, copy, enqueueApply: true);
                rows.Delete(ProjectionKind, row.Key);
                Put(ProjectionKind, target, new JsonObject { ["payload"] = actual.GetValueOrDefault(target)?.Payload });
                Put(ApplyKind, target, GroupSyncContract.WriteMutation(RegisterValue(target)));
            }
            if (page.Count == 0) break;
            after = page[^1].Key;
        }
        SaveMeta(meta);
    }

    public JsonObject PullPage(long afterSeq, int limit = PageSize, bool includeArtistCovers = true)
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
        var items = new JsonArray(page.Where(r => includeArtistCovers || !GroupUserData.IsArtistCover(r.Key)).Select(r => (JsonNode)new JsonObject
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
        int applied = 0;
        foreach (var raw in mutations)
        {
            var mutation = raw with { Generation = 1 };
            ValidateBusiness(mutation);
            // Acknowledge retired caches so old peers advance without restoring them.
            if (GroupUserData.IsObsoleteAnalysis(mutation.Key)) continue;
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
        var pending = new List<GroupMutation>();
        int bytes = 0;
        foreach (var row in rows.Scan(ApplyKind))
        {
            // Cache replay markers refer to the winner in this transaction. Older queues contain the full mutation.
            var raw = row.Value.Length == 0 ? rows.Read(RegisterKind, row.Key) ?? throw new GroupSyncException("projection_changed") : row.Value;
            bytes += Encoding.UTF8.GetByteCount(raw);
            if (pending.Count > 0 && bytes > 1_048_576) break;
            pending.Add(GroupSyncContract.ReadMutation(JsonNode.Parse(raw)!.AsObject()) with { Generation = 1 });
        }
        return pending;
    }

    public void ReapplyCaches(IReadOnlyDictionary<string, GroupSeed>? currentProjection = null, Func<string, bool>? canApply = null)
    {
        string after = "";
        while (true)
        {
            var page = rows.Scan(RegisterKind, after);
            foreach (var row in page)
            {
                if (!GroupUserData.IsCache(row.Key)) continue;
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
            Put(ProjectionKind, mutation.Key, new JsonObject { ["payload"] = actual.GetValueOrDefault(mutation.Key)?.Payload });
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
