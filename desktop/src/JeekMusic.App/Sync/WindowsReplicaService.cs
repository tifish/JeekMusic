using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using JeekMusic.Core.Sync;
using JeekMusic.Infrastructure;

namespace JeekMusic.Sync;

/// <summary>
/// Peer-to-peer Windows outgoing file replica worker (Syncthing-style).
/// Any PC can bind its local library folders to any sync-enabled peer's shared folders.
/// Multiple peers sharing the same collectionId can bind to the same local folder with independent baselines.
/// </summary>
public sealed partial class WindowsReplicaService
{
    static readonly TimeSpan RoundInactivityTimeout = TimeSpan.FromMinutes(3);
    readonly AppServices app;
    readonly string directory;
    readonly WindowsReplicaStore store;
    internal WindowsReplicaStore Store => store;
    readonly SemaphoreSlim work = new(1, 1);
    readonly CancellationTokenSource lifetime = new();
    readonly Lock controlGate = new();
    readonly Dictionary<string, CancellationTokenSource> running = [];
    readonly HashSet<string> rerunRequested = new(StringComparer.Ordinal);
    readonly Avalonia.Threading.DispatcherTimer timer;
    LanFileSyncStore? files;
    int turn;
    public event Action? Changed;
    public event Action? ActivityChanged;
    int _activeSyncOps;
    public bool IsSyncActive => Volatile.Read(ref _activeSyncOps) > 0;
    void BeginSyncActivity()
    {
        if (Interlocked.Increment(ref _activeSyncOps) == 1) ActivityChanged?.Invoke();
    }
    void EndSyncActivity()
    {
        if (Interlocked.Decrement(ref _activeSyncOps) == 0) ActivityChanged?.Invoke();
    }

    static string S(JsonNode? value) => value?.GetValue<string>() ?? "";
    static long N(JsonNode? value) => SyncMerge.Number(value);
    static string Id() => Guid.NewGuid().ToString("N");
    static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal WindowsReplicaService(AppServices app, string? directory = null)
    {
        this.app = app;
        this.directory = directory ?? Path.Combine(AppPaths.DataDir, "windows-replicas");
        store = new(this.directory);
        timer = new() { Interval = TimeSpan.FromSeconds(30) };
        timer.Tick += async (_, _) =>
        {
            try { await Tick(); }
            catch (Exception e) { Infrastructure.Log.Warn("sync", "Replica periodic tick failed", e); }
        };
        timer.Start();
        app.OnExit += () => { timer.Stop(); lifetime.Cancel(); lock (controlGate) foreach (var source in running.Values) source.Cancel(); };
    }

    static bool Overlaps(string first, string second)
    {
        first = Path.TrimEndingDirectorySeparator(Path.GetFullPath(first));
        second = Path.TrimEndingDirectorySeparator(Path.GetFullPath(second));
        return first.Equals(second, StringComparison.OrdinalIgnoreCase)
            || first.StartsWith(second + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || second.StartsWith(first + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public JsonObject Status(string? mappingId = null)
    {
        var mappings = mappingId is null ? store.Page("mapping").Select(r => r.Value) : [Mapping(mappingId)];
        return new()
        {
            ["mappings"] = new JsonArray(mappings.Select(row =>
            {
                var copy = row.DeepClone().AsObject();
                copy.Remove("nativeIdentity");
                copy.Remove("credentialIdentity");
                copy["pendingTransactions"] = store.Count("pending:" + S(row["mappingId"]));
                var conflictCount = store.Count("conflict:" + S(row["mappingId"]));
                copy["conflicts"] = conflictCount;
                copy["unresolvedConflicts"] = conflictCount > 0 ? CountUnresolvedConflicts(store, S(row["mappingId"])) : 0L;
                copy["peerSyncEnabled"] = app.GroupSync.IsPeerSyncEnabled(S(row["peerId"]));
                return (JsonNode)copy;
            }).ToArray()),
            ["comparison"] = "mtime_then_size_then_last_edit",
            ["scanReadsAudio"] = false,
            ["fileWorkLimit"] = 1,
        };
    }

    JsonObject Mapping(string id) => store.Read("mapping", id) ?? throw new ArgumentException("Unknown mappingId");

    public JsonObject Bind(string peerId, string rootIdOrCollectionId, long folderId)
    {
        Dispatcher.UIThread.VerifyAccess();
        var remote = app.GroupSync.RequireRemoteRoot(peerId, rootIdOrCollectionId);
        var remoteRootId = S(remote["rootId"]);
        var collectionId = S(remote["collectionId"]).Length > 0 ? S(remote["collectionId"]) : remoteRootId;
        var folder = app.Db.Folders().Single(f => f.Id == folderId);
        if (!folder.Available) throw new LanFileDeferred("local_directory_unavailable");
        var pin = LanFileMutation.PinRoot(folder.Root);
        using var handle = pin.Handle;
        var mappings = store.Page("mapping");
        if (mappings.Count >= 16) throw new LanFileDeferred("scope_budget");

        foreach (var (_, row) in mappings)
        {
            if (S(row["state"]) == "unbound") continue;
            var samePeer = S(row["peerId"]) == peerId;
            var sameCollection = S(row["collectionId"]) == collectionId;
            var exactSameFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Root))
                .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(S(row["localRoot"]))), StringComparison.OrdinalIgnoreCase);

            // Prevent duplicate mapping for the same peer+root, or overlapping unrelated folders.
            if (samePeer && (S(row["rootId"]) == remoteRootId || Overlaps(folder.Root, S(row["localRoot"]))))
                throw new GroupSyncException("overlapping_replica_binding");
            if (!samePeer && Overlaps(folder.Root, S(row["localRoot"])) && !(exactSameFolder && sameCollection))
                throw new GroupSyncException("overlapping_replica_binding");
        }

        var id = Id();
        var connection = app.GroupSync.PeerConnection(peerId);
        var mapping = new JsonObject
        {
            ["mappingId"] = id,
            ["collectionId"] = collectionId,
            ["name"] = remote["name"]?.DeepClone() ?? folder.DisplayName,
            ["rootId"] = remoteRootId,
            ["folderId"] = folder.Id,
            ["folderIdentity"] = folder.Identity,
            ["localRoot"] = folder.Root,
            ["nativeIdentity"] = pin.Identity,
            ["peerId"] = peerId,
            ["peerName"] = connection["name"]?.DeepClone() ?? peerId[..Math.Min(8, peerId.Length)],
            ["remoteDeviceId"] = connection["remoteDeviceId"]?.DeepClone() ?? peerId,
            ["pin"] = connection["pin"]?.DeepClone() ?? "",
            ["state"] = "binding",
            ["paused"] = true,
            ["cursor"] = "",
        };
        store.Put("mapping", id, mapping);
        CompleteBinding(mapping);
        Changed?.Invoke();
        return Status(id);
    }

    void CompleteBinding(JsonObject mapping)
    {
        var folder = app.Db.Folders().SingleOrDefault(f => f.Id == N(mapping["folderId"]) && f.Identity == S(mapping["folderIdentity"]));
        if (folder is not { Available: true } || !folder.Root.Equals(S(mapping["localRoot"]), StringComparison.OrdinalIgnoreCase))
            throw new LanFileDeferred("local_directory_unavailable");
        var pin = LanFileMutation.PinRoot(folder.Root, S(mapping["nativeIdentity"]));
        using var handle = pin.Handle;
        var bound = app.GroupSync.BindReplicaIdentity(N(mapping["folderId"]), S(mapping["collectionId"]));
        mapping["localRootId"] = bound["localRootId"]!.DeepClone();
        mapping["state"] = "paused";
        store.Put("mapping", S(mapping["mappingId"]), mapping);
    }

    public JsonObject Control(string mappingId, string action)
    {
        var mapping = Mapping(mappingId);
        lock (controlGate)
        {
            if (action is "pause" or "cancel")
            {
                rerunRequested.Remove(mappingId);
                mapping["paused"] = true;
                if (action == "pause") mapping["userPaused"] = true;
                mapping["state"] = action == "cancel" ? "cancelled" : "paused";
                store.Put("mapping", mappingId, mapping);
                if (running.TryGetValue(mappingId, out var source)) source.Cancel();
            }
            else if (action is "resume" or "start")
            {
                if (S(mapping["state"]) == "unbound") throw new ArgumentException("Mapping is unbound");
                mapping["paused"] = false;
                mapping["userPaused"] = false;
                mapping["state"] = "scheduled";
                mapping["retryAt"] = 0L;
                mapping["failures"] = 0;
                store.Put("mapping", mappingId, mapping);
            }
            else if (action == "unbind")
            {
                rerunRequested.Remove(mappingId);
                if (mapping["paused"]?.GetValue<bool>() != true || running.ContainsKey(mappingId) || store.Count("pending:" + mappingId) > 0)
                    throw new LanFileDeferred("pause_and_confirm_transactions_before_unbind");
                mapping["state"] = "unbound";
                store.Put("mapping", mappingId, mapping);
                store.Clear(PeerChoicePrefix + mappingId);
            }
            else throw new ArgumentException("Invalid mapping action");
        }
        Changed?.Invoke();
        return Status(mappingId);
    }

    public void CancelForPeer(string peerId)
    {
        lock (controlGate)
        {
            foreach (var (id, row) in store.Page("mapping"))
            {
                if (S(row["peerId"]) == peerId && running.TryGetValue(id, out var source))
                    source.Cancel();
            }
        }
    }

    internal void RemoveForDevice(string deviceIdOrPeerId)
    {
        if (string.IsNullOrEmpty(deviceIdOrPeerId)) return;
        bool changed = false;
        lock (controlGate)
        {
            foreach (var (id, row) in store.Page("mapping"))
            {
                if (S(row["peerId"]) != deviceIdOrPeerId && S(row["remoteDeviceId"]) != deviceIdOrPeerId) continue;
                rerunRequested.Remove(id);
                if (running.TryGetValue(id, out var source)) source.Cancel();
                if (S(row["state"]) != "unbound")
                {
                    row["paused"] = true;
                    row["state"] = "unbound";
                    store.Put("mapping", id, row);
                    changed = true;
                }
            }
        }
        if (changed) Changed?.Invoke();
    }

    internal void UpdateLocalCollectionId(string localRootId, string newCollectionId)
    {
        if (string.IsNullOrEmpty(localRootId) || string.IsNullOrEmpty(newCollectionId)) return;
        bool changed = false;
        lock (controlGate)
        {
            foreach (var (id, row) in store.Page("mapping"))
            {
                if (S(row["localRootId"]) == localRootId && S(row["collectionId"]) != newCollectionId)
                {
                    row["collectionId"] = newCollectionId;
                    store.Put("mapping", id, row);
                    changed = true;
                }
            }
        }
        if (changed) Changed?.Invoke();
    }

    internal void UnbindCollection(string collectionId)
    {
        if (string.IsNullOrEmpty(collectionId)) return;
        bool changed = false;
        lock (controlGate)
        {
            var matching = store.Page("mapping")
                .Where(r => S(r.Value["collectionId"]) == collectionId && S(r.Value["state"]) != "unbound")
                .ToArray();
            foreach (var (id, _) in matching)
            {
                rerunRequested.Remove(id);
                if (running.TryGetValue(id, out var source)) source.Cancel();
                if (store.Count("pending:" + id) > 0)
                    throw new LanFileDeferred("confirm_transactions_before_unbind");
            }
            foreach (var (id, row) in matching)
            {
                row["paused"] = true;
                row["state"] = "unbound";
                store.Put("mapping", id, row);
                store.Clear(PeerChoicePrefix + id);
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
    }

    public async Task SynchronizeCollection(string collectionId, CancellationToken cancellation = default)
    {
        var ids = store.Page("mapping")
            .Where(r => S(r.Value["collectionId"]) == collectionId
                && S(r.Value["state"]) != "unbound"
                && r.Value["paused"]?.GetValue<bool>() != true
                && app.GroupSync.IsPeerSyncEnabled(S(r.Value["peerId"])))
            .Select(r => r.Key)
            .ToArray();
        foreach (var id in ids)
        {
            cancellation.ThrowIfCancellationRequested();
            await Synchronize(id, cancellation);
        }
    }

    internal void ReconcileAutoBindings()
    {
        if (lifetime.IsCancellationRequested) return;
        var localFolders = app.GroupSync.LocalBoundFoldersSnapshot();
        var localByCollection = localFolders.ToDictionary(f => f.CollectionId, StringComparer.Ordinal);
        var catalog = app.GroupSync.FolderCatalogSnapshot();
        var peerList = app.GroupSync.Peers().OfType<JsonObject>()
            .Where(p => p["syncEnabled"]?.GetValue<bool>() != false)
            .ToArray();

        var desiredKeys = new HashSet<(string PeerId, string CollectionId)>();
        var toTrigger = new List<string>();
        bool changed = false;

        lock (controlGate)
        {
            var existingMappings = store.Page("mapping").ToList();
            var activeCount = existingMappings.Count(r => S(r.Value["state"]) != "unbound");

            foreach (var peer in peerList)
            {
                var peerId = S(peer["peerId"]);
                var remoteDeviceId = S(peer["remoteDeviceId"]);
                if (peerId.Length == 0 || remoteDeviceId.Length == 0) continue;
                var remoteFolders = catalog[remoteDeviceId]?["folders"] as JsonArray;
                if (remoteFolders is null) continue;

                foreach (var rf in remoteFolders.OfType<JsonObject>())
                {
                    var collectionId = S(rf["collectionId"]);
                    var remoteRootId = S(rf["rootId"]);
                    if (collectionId.Length == 0 || !MeshFolderCatalog.IsValidRootId(remoteRootId)) continue;
                    if (!localByCollection.TryGetValue(collectionId, out var local)) continue;
                    if (!local.Available || !Directory.Exists(local.RootPath)) continue;

                    desiredKeys.Add((peerId, collectionId));

                    var existing = existingMappings.FirstOrDefault(r =>
                        S(r.Value["state"]) != "unbound"
                        && S(r.Value["peerId"]) == peerId
                        && S(r.Value["collectionId"]) == collectionId);

                    if (existing.Value is not null)
                    {
                        var row = existing.Value;
                        var sameRoot = S(row["rootId"]) == remoteRootId;
                        var sameLocal = Path.TrimEndingDirectorySeparator(Path.GetFullPath(S(row["localRoot"])))
                            .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(local.RootPath)), StringComparison.OrdinalIgnoreCase);
                        if (sameRoot && sameLocal)
                        {
                            if (row["paused"]?.GetValue<bool>() == true && row["userPaused"]?.GetValue<bool>() != true)
                            {
                                row["paused"] = false;
                                row["state"] = "scheduled";
                                row["retryAt"] = 0L;
                                store.Put("mapping", existing.Key, row);
                                changed = true;
                                toTrigger.Add(existing.Key);
                            }
                            continue;
                        }
                        if (running.ContainsKey(existing.Key) || store.Count("pending:" + existing.Key) > 0)
                            continue;
                        row["paused"] = true;
                        row["state"] = "unbound";
                        store.Put("mapping", existing.Key, row);
                        activeCount--;
                        changed = true;
                    }

                    if (activeCount >= 16) continue;
                    bool overlapsUnrelated = existingMappings.Any(r =>
                    {
                        if (S(r.Value["state"]) == "unbound") return false;
                        var samePeer = S(r.Value["peerId"]) == peerId;
                        var sameCollection = S(r.Value["collectionId"]) == collectionId;
                        var exactSame = Path.TrimEndingDirectorySeparator(Path.GetFullPath(local.RootPath))
                            .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(S(r.Value["localRoot"]))), StringComparison.OrdinalIgnoreCase);
                        if (samePeer && (S(r.Value["rootId"]) == remoteRootId || Overlaps(local.RootPath, S(r.Value["localRoot"]))))
                            return true;
                        return !samePeer && Overlaps(local.RootPath, S(r.Value["localRoot"])) && !(exactSame && sameCollection);
                    });
                    if (overlapsUnrelated) continue;

                    try
                    {
                        var pin = LanFileMutation.PinRoot(local.RootPath);
                        using var handle = pin.Handle;
                        var localRootId = local.RootId.Length > 0 ? local.RootId : app.LanSync.EnsureRootIdentity(local.FolderId);
                        var id = Id();
                        var mapping = new JsonObject
                        {
                            ["mappingId"] = id,
                            ["collectionId"] = collectionId,
                            ["name"] = local.Name,
                            ["rootId"] = remoteRootId,
                            ["folderId"] = local.FolderId,
                            ["folderIdentity"] = local.FolderIdentity,
                            ["localRoot"] = local.RootPath,
                            ["localRootId"] = localRootId,
                            ["nativeIdentity"] = pin.Identity,
                            ["peerId"] = peerId,
                            ["peerName"] = peer["name"]?.DeepClone() ?? peerId[..Math.Min(8, peerId.Length)],
                            ["remoteDeviceId"] = remoteDeviceId,
                            ["pin"] = app.GroupSync.PeerConnection(peerId)["pin"]?.DeepClone() ?? "",
                            ["state"] = "scheduled",
                            ["paused"] = false,
                            ["autoBound"] = true,
                            ["cursor"] = "",
                        };
                        store.Put("mapping", id, mapping);
                        existingMappings.Add((id, mapping));
                        activeCount++;
                        changed = true;
                        toTrigger.Add(id);
                    }
                    catch (Exception e)
                    {
                        Log.Warn("sync", $"Auto-bind replica failed for '{local.Name}' with peer {peerId}", e);
                    }
                }
            }

            // Retire auto-bound mappings whose local binding was removed or peer no longer advertises that folder.
            foreach (var (id, row) in existingMappings)
            {
                if (S(row["state"]) == "unbound" || row["autoBound"]?.GetValue<bool>() != true) continue;
                var pair = (S(row["peerId"]), S(row["collectionId"]));
                if (desiredKeys.Contains(pair)) continue;
                if (running.ContainsKey(id) || store.Count("pending:" + id) > 0) continue;
                row["paused"] = true;
                row["state"] = "unbound";
                store.Put("mapping", id, row);
                store.Clear(PeerChoicePrefix + id);
                changed = true;
            }
        }

        if (changed) Changed?.Invoke();
        foreach (var id in toTrigger)
        {
            var mappingId = id;
            _ = Task.Run(() => Synchronize(mappingId));
        }
    }

    async Task Tick()
    {
        if (lifetime.IsCancellationRequested) return;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var mappings = store.Page("mapping")
            .Where(r => r.Value["paused"]?.GetValue<bool>() != true
                && S(r.Value["state"]) != "unbound"
                && app.GroupSync.IsPeerSyncEnabled(S(r.Value["peerId"]))
                && N(r.Value["retryAt"]) <= nowMs)
            .ToArray();
        if (mappings.Length > 0)
            await Synchronize(mappings[(uint)Interlocked.Increment(ref turn) % (uint)mappings.Length].Key);
    }

    internal static string ClassifySyncError(Exception exception, bool controlCancelled) =>
        exception is LanPeerException peer ? peer.Code
        : exception is GroupSyncException group ? group.Code
        : exception is LanFileDeferred deferred ? deferred.Reason
        : exception is LanFileConflict conflict ? conflict.Reason
        : exception is OperationCanceledException ? (controlCancelled ? "cancelled" : "sync_timeout")
        : "file_unavailable";

    internal static (long Failures, long RetryDelayMs) ComputeRetryBackoff(long previousFailures, bool madeProgress, string code)
    {
        if (code == "peer_resolving_conflict")
            return (0, 30_000L);
        if (madeProgress && code != "unconfirmed_files")
            return (0, 5_000L);
        var failures = Math.Min(10, previousFailures + 1);
        var delay = Math.Min(900_000L, 30_000L * (1L << (int)failures));
        return (failures, delay);
    }

    public async Task<JsonObject> Synchronize(string mappingId, CancellationToken cancellation = default)
    {
        if (!await work.WaitAsync(0, cancellation))
        {
            lock (controlGate)
            {
                var current = store.Read("mapping", mappingId);
                if (current is not null && current["paused"]?.GetValue<bool>() != true && S(current["state"]) != "unbound")
                    rerunRequested.Add(mappingId);
            }
            return Status(mappingId);
        }
        BeginSyncActivity();
        using var control = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(control.Token);
        watchdog.CancelAfter(RoundInactivityTimeout);
        void Touch()
        {
            try
            {
                if (!watchdog.IsCancellationRequested)
                    watchdog.CancelAfter(RoundInactivityTimeout);
            }
            catch (ObjectDisposedException) { }
        }
        long roundProgress = 0;
        void MarkProgress()
        {
            Interlocked.Increment(ref roundProgress);
            Touch();
        }
        string? nextQueued = null;
        try
        {
            lock (controlGate) rerunRequested.Remove(mappingId);
            var mapping = Mapping(mappingId);
            if (mapping["paused"]?.GetValue<bool>() == true || S(mapping["state"]) == "unbound") return Status(mappingId);
            var peerId = S(mapping["peerId"]);
            if (!app.GroupSync.IsPeerSyncEnabled(peerId)) throw new LanFileDeferred("peer_sync_disabled");
            if (S(mapping["localRootId"]).Length == 0)
            {
                await Dispatcher.UIThread.InvokeAsync(() => CompleteBinding(mapping), DispatcherPriority.Normal, watchdog.Token).GetTask().ConfigureAwait(false);
                mapping = Mapping(mappingId);
                mapping["paused"] = false;
                store.Put("mapping", mappingId, mapping);
            }
            lock (controlGate) running[mappingId] = control;
            await Task.Run(() => Round(mapping, watchdog.Token, Touch, MarkProgress), watchdog.Token).ConfigureAwait(false);
            Update(mappingId, row =>
            {
                if (row["paused"]?.GetValue<bool>() != true) row["state"] = "idle";
                row["lastError"] = "";
                row["lastSuccess"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                row["failures"] = 0;
                row["retryAt"] = 0L;
            });
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Net.Sockets.SocketException or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            var code = ClassifySyncError(exception, control.IsCancellationRequested);
            var madeProgress = Volatile.Read(ref roundProgress) > 0;
            Update(mappingId, row =>
            {
                var (failures, delayMs) = ComputeRetryBackoff(N(row["failures"]), madeProgress, code);
                row["lastError"] = code;
                row["failures"] = failures;
                row["retryAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + delayMs;
                if (row["paused"]?.GetValue<bool>() != true) row["state"] = "waiting";
            });
        }
        finally
        {
            lock (controlGate)
            {
                running.Remove(mappingId);
                if (!lifetime.IsCancellationRequested && rerunRequested.Count > 0)
                {
                    nextQueued = rerunRequested.First();
                    rerunRequested.Remove(nextQueued);
                }
            }
            work.Release();
            EndSyncActivity();
            Changed?.Invoke();
        }
        if (nextQueued is not null)
        {
            var queuedId = nextQueued;
            _ = Task.Run(() => Synchronize(queuedId));
        }
        return Status(mappingId);
    }

    void Update(string mappingId, Action<JsonObject> change)
    {
        lock (controlGate) { var row = Mapping(mappingId); change(row); store.Put("mapping", mappingId, row); }
    }

    IEnumerable<(string Key, JsonObject Value)> Rows(string kind)
    {
        string after = "";
        while (true) { var page = store.Page(kind, after); foreach (var row in page) yield return row; if (page.Count == 0) yield break; after = page[^1].Key; }
    }

    internal void StopForExit()
    {
        timer.Stop();
        lifetime.Cancel();
        lock (controlGate) foreach (var source in running.Values) source.Cancel();
        if (work.Wait(TimeSpan.FromSeconds(5)))
        {
            try { files?.Dispose(); store.Dispose(); } finally { work.Release(); }
        }
        else
        {
            Log.Warn("sync", "WindowsReplicaService exit wait timed out; skipping synchronous store dispose");
        }
    }

    internal IReadOnlyList<JsonObject> AllConflicts(string mappingId)
    {
        Mapping(mappingId);
        return store.ListAll("conflict:" + mappingId).Select(r => r.Value).ToArray();
    }

    public JsonObject ChooseAllConflicts(string mappingId, string side)
    {
        if (side is not ("local" or "remote")) throw new ArgumentException("Side must be 'local' or 'remote'");
        Mapping(mappingId);
        int chosen = 0, alreadyChosen = 0, skipped = 0, total = 0;
        lock (controlGate)
        {
            var conflictKind = "conflict:" + mappingId;
            var all = store.ListAll(conflictKind);
            total = all.Count;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var batch = new List<(string Kind, string Key, JsonObject Value)>(all.Count + 1);
            foreach (var (key, row) in all)
            {
                var targetReplicaId = side == "local" ? S(row["localReplicaId"]) : S(row["remoteReplicaId"]);
                if (targetReplicaId.Length == 0) { skipped++; continue; }
                var existingChoice = S(row["choice"]);
                if (existingChoice.Length > 0)
                {
                    if (existingChoice == targetReplicaId) alreadyChosen++;
                    else skipped++;
                    continue;
                }
                row["choice"] = targetReplicaId;
                row["choiceSource"] = "local";
                row["chosenAt"] = nowMs;
                batch.Add((conflictKind, key, row));
                chosen++;
            }
            if (chosen > 0)
            {
                var mapping = Mapping(mappingId);
                mapping["failures"] = 0;
                mapping["retryAt"] = 0L;
                if (S(mapping["lastError"]) is "cancelled" or "sync_timeout" or "unconfirmed_files" or "peer_resolving_conflict")
                    mapping["lastError"] = "";
                batch.Add(("mapping", mappingId, mapping));
                store.PutBatch(batch);
            }
        }
        if (chosen > 0)
        {
            Changed?.Invoke();
            _ = PushConflictChoicesAsync(mappingId);
        }
        return new()
        {
            ["mappingId"] = mappingId,
            ["side"] = side,
            ["chosen"] = chosen,
            ["alreadyChosen"] = alreadyChosen,
            ["skipped"] = skipped,
            ["total"] = total,
        };
    }

    public JsonObject Conflicts(string mappingId, string? conflictId = null, string? replicaId = null, string? version = null, int offset = 0)
    {
        Mapping(mappingId);
        if (offset < 0) throw new ArgumentException("Invalid offset");
        if (conflictId is not null)
        {
            lock (controlGate)
            {
                var row = Rows("conflict:" + mappingId).SingleOrDefault(r => S(r.Value["id"]) == conflictId);
                if (row.Value is null) throw new LanFileConflict("stale_conflict");
                var side = replicaId == S(row.Value["localReplicaId"]) ? "local" : replicaId == S(row.Value["remoteReplicaId"]) ? "remote" : throw new ArgumentException("Unknown replicaId");
                if (row.Value[side + "Version"]?.GetValue<string>() != version) throw new LanFileConflict("stale_version");
                if (row.Value["choice"] is not null && S(row.Value["choice"]) != replicaId) throw new LanFileConflict("conflict_already_chosen");
                row.Value["choice"] = replicaId;
                row.Value["choiceSource"] = "local";
                row.Value["chosenAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                store.Put("conflict:" + mappingId, row.Key, row.Value);
                var mapping = Mapping(mappingId);
                mapping["failures"] = 0;
                mapping["retryAt"] = 0L;
                if (S(mapping["lastError"]) is "cancelled" or "sync_timeout" or "unconfirmed_files" or "peer_resolving_conflict")
                    mapping["lastError"] = "";
                store.Put("mapping", mappingId, mapping);
            }
            Changed?.Invoke();
            _ = PushConflictChoicesAsync(mappingId);
        }
        var rows = Rows("conflict:" + mappingId).Skip(offset).Take(101).ToArray();
        return new() { ["mappingId"] = mappingId, ["rows"] = new JsonArray(rows.Take(100).Select(r => (JsonNode)r.Value).ToArray()), ["next"] = offset + Math.Min(100, rows.Length), ["hasMore"] = rows.Length > 100 };
    }

    public async Task<JsonObject> Backups(string mappingId, string action = "list", string? receipt = null, int offset = 0)
    {
        if (!await work.WaitAsync(0)) throw new LanFileDeferred("file_work_busy");
        BeginSyncActivity();
        try
        {
            var mapping = Mapping(mappingId);
            files ??= new(Path.Combine(directory, "target"));
            if (action == "list")
            {
                var page = files.Backups(offset);
                page["backups"] = new JsonArray(page["backups"]!.AsArray().OfType<JsonObject>().Where(r => S(r["rootId"]) == S(mapping["localRootId"])).Select(r => r.DeepClone()).ToArray());
                return page;
            }
            if (action is not ("restore" or "purge") || receipt is null || receipt.Length != 64 || receipt.Any(c => !char.IsAsciiHexDigitLower(c)))
                throw new ArgumentException("Invalid backup action/receipt");
            if (mapping["paused"]?.GetValue<bool>() != true) throw new LanFileDeferred("pause_before_backup_recovery");
            if (files.BackupRoot(receipt) != S(mapping["localRootId"])) throw new ArgumentException("Backup belongs to another mapping");
            if (!app.Db.Folders().Any(f => f.Id == N(mapping["folderId"]) && f.Identity == S(mapping["folderIdentity"]) && f.Available && f.Root.Equals(S(mapping["localRoot"]), StringComparison.OrdinalIgnoreCase)))
                throw new LanFileDeferred("local_directory_unavailable");
            var target = Path.Combine(S(mapping["localRoot"]), files.BackupRelativePath(receipt).Replace('/', Path.DirectorySeparatorChar));
            if (app.Player.IsPathInUse(target)) throw new LanFileDeferred("playing_file");
            var root = S(mapping["localRoot"]);
            var pin = LanFileMutation.PinRoot(root, S(mapping["nativeIdentity"]));
            using var handle = pin.Handle;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            var result = await Task.Run(() => files.MaintainBackup(receipt, root, action == "purge", deadline.Token, commit =>
            {
                lock (controlGate)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if (Mapping(mappingId)["paused"]?.GetValue<bool>() != true) throw new LanFileDeferred("mapping_resumed_during_recovery");
                    if (app.Player.IsPathInUse(target)) throw new LanFileDeferred("playing_file");
                    commit();
                }
            }), deadline.Token).ConfigureAwait(false);
            var refresh = files.PendingRefresh().Where(r => r.Root == S(mapping["localRootId"])).ToArray();
            if (refresh.Length > 0 && await app.Library.RefreshSyncedFilesAsync(N(mapping["folderId"]), refresh.Select(r => r.Path).Distinct().ToArray()))
                files.Refreshed(refresh.Select(r => r.Id).ToArray());
            return result;
        }
        finally { work.Release(); EndSyncActivity(); Changed?.Invoke(); }
    }
}
