using System.Text.Json.Nodes;
using Avalonia.Threading;
using JeekMusic.Core.Sync;
using JeekMusic.Infrastructure;
using JeekTools.Sync;

namespace JeekMusic.Sync;

/// <summary>
/// Peer-to-peer mesh sync service (Syncthing-style):
/// - No sync groups, no coordinator, no member roles: all synced machines share one unified dataset.
/// - Pairing with any node automatically grants mesh trust/authorization for all other nodes in the mesh.
/// - Each peer has an explicit local syncEnabled toggle so the user chooses which peers to sync with.
/// </summary>
public sealed partial class GroupSyncService
{
    readonly AppServices app;
    readonly MeshJournal mesh;
    readonly LanPeerStore peers;
    readonly CancellationTokenSource lifetime = new();
    readonly SemaphoreSlim network = new(1, 1);
    readonly Lock frameGate = new();
    SyncFeature? feature;
    DispatcherTimer? timer;
    volatile bool active;
    string lastError = "";
    long lastSuccess;
    int projectedLibraryVersion = -1;
    bool skipCacheWrites; // Accessed only inside frameGate.
    long cacheWriteRetries;

    public bool Active => active;
    public string LocalDeviceId => feature?.DeviceId ?? "";
    public string LocalDeviceName => feature?.DeviceName ?? Environment.MachineName;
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

    static string S(JsonNode? node) => node?.GetValue<string>() ?? "";
    static long N(JsonNode? node) => SyncMerge.Number(node);

    internal static long Integer(JsonObject value, string key, long minimum = 0)
    {
        if (value[key] is not JsonValue node) throw new GroupSyncException("invalid_contract");
        long number;
        if (node.TryGetValue<long>(out var wide)) number = wide;
        else if (node.TryGetValue<int>(out var narrow)) number = narrow;
        else throw new GroupSyncException("invalid_contract");
        if (number < minimum || number > GroupSyncContract.MaxInteger) throw new GroupSyncException("invalid_contract");
        return number;
    }

    public GroupSyncService(AppServices app, string? peerStorePath = null)
    {
        this.app = app;
        peers = peerStorePath is null ? new LanPeerStore() : new LanPeerStore(peerStorePath);
        mesh = new MeshJournal(app.Library.SyncRows, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            cacheSpaceAvailable: () => !skipCacheWrites && app.Library.SyncRows.CacheSpaceAvailable());
        Refresh();
        app.OnExit += Stop;
    }

    internal void Bind(SyncFeature value)
    {
        feature = value;
        feature.ApplyPendingGroupRules();
        EnsureMeshInitialized(pruneCaches: true);
        app.Library.SnapshotChanged += OnLibraryFoldersChanged;
        app.Library.FolderAdded += _ => OnLibraryFoldersChanged();
        ReconcileLocalFolderBindings(triggerSync: false);
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        timer.Tick += async (_, _) =>
        {
            try { await Synchronize(waitIfBusy: false); }
            catch (Exception e) { Log.Warn("sync", "Mesh periodic sync failed", e); }
        };
        timer.Start();
        if (peers.SyncEnabledPeerIds().Count > 0)
            _ = Task.Run(() => Synchronize(waitIfBusy: false));
    }

    void OnLibraryFoldersChanged()
    {
        if (lifetime.IsCancellationRequested || feature is null) return;
        _ = Task.Run(() =>
        {
            try { ReconcileLocalFolderBindings(triggerSync: true); }
            catch (Exception e) { Log.Warn("sync", "Failed to reconcile local mesh folders", e); }
        });
    }

    void Stop()
    {
        timer?.Stop();
        lifetime.Cancel();
    }

    void EnsureMeshInitialized(bool pruneCaches = false)
    {
        if (feature is null) return;
        lock (frameGate)
        {
            if (pruneCaches || !mesh.Active)
            {
                app.Db.InTransaction(() =>
                {
                    mesh.EnsureInitialized(feature.DeviceId);
                    if (pruneCaches)
                    {
                        app.Library.SyncRows.PruneRetiredCaches();
                        mesh.PrepareCacheStorage();
                    }
                });
            }
            Refresh();
        }
        UpdateSelfDirectoryEntry();
    }

    void Refresh()
    {
        lock (app.Db.Gate)
        {
            active = mesh.Active;
        }
    }

    public JsonObject Status()
    {
        var (meshId, _, _) = peers.MeshIdentity();
        var (directory, revoked, folderCatalog) = peers.MeshStateSnapshot();
        var peerList = peers.List();
        var enabledCount = peerList.OfType<JsonObject>().Count(p => p["syncEnabled"]?.GetValue<bool>() == true);
        var aggregatedFolders = MeshFolderCatalog.AggregateFolders(folderCatalog, directory, LocalDeviceId, LocalDeviceName, "windows");
        lock (app.Db.Gate)
        {
            var result = active ? mesh.Info() : new JsonObject { ["deviceId"] = feature?.DeviceId ?? "" };
            result["mode"] = "mesh";
            result["meshFolderProtocol"] = MeshFolderCatalog.ProtocolVersion;
            result["artistCoverProtocol"] = 1;
            result["folderCoverProtocol"] = 1;
            result["folderPlaybackProtocol"] = 1;
            result["storage"] = app.Library.SyncRows.StorageStatus();
            result["storage"]!["cacheWriteRetries"] = Interlocked.Read(ref cacheWriteRetries);
            result["joined"] = active;
            result["meshId"] = meshId;
            result["lastError"] = lastError;
            result["lastSuccess"] = lastSuccess;
            result["peerCount"] = peerList.Count;
            result["syncEnabledPeerCount"] = enabledCount;
            result["knownDirectoryCount"] = directory.Count;
            result["meshFolderCount"] = aggregatedFolders.Count;
            result["revokedCount"] = revoked.Count;
            result["peers"] = peerList;
            return result;
        }
    }

    void NotifyChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) Changed?.Invoke();
        else Dispatcher.UIThread.Post(() => Changed?.Invoke());
    }

    T Frame<T>(Func<T> operation, Action<Action>? authorization = null, SyncFeature.GroupContext? initialContext = null, SyncFeature.GroupContext? resultingContext = null, bool captureLocal = true, bool applyPending = true)
    {
        var bridge = feature ?? throw new GroupSyncException("sync_not_ready");
        if (captureLocal && Dispatcher.UIThread.CheckAccess()) bridge.ApplyPendingGroupRules();
        T result = default!;
        bool changed = false, coversChanged = false;
        lock (frameGate)
        {
            if (!captureLocal && !applyPending)
            {
                void CommitFast() => app.Db.InTransaction(() =>
                {
                    if (!mesh.Active) mesh.EnsureInitialized(bridge.DeviceId);
                    result = operation();
                });
                if (authorization is null) CommitFast(); else authorization(CommitFast);
                Refresh();
                return result;
            }
            var context = initialContext ?? bridge.PrepareGroupContext(Bindings());
            var libraryVersion = app.Library.Snapshot.Version;
            void Attempt() => app.Db.InTransaction(() =>
            {
                var existed = mesh.Active;
                if (!existed) mesh.EnsureInitialized(bridge.DeviceId);
                Dictionary<string, GroupSeed>? projection = null;
                if (captureLocal)
                {
                    if (existed)
                    {
                        changed = bridge.NormalizeGroupLocal(context);
                        projection = bridge.GroupProjection(context, out coversChanged);
                        mesh.Capture(projection);
                    }
                }
                result = operation();
                if (resultingContext is not null) { context = resultingContext; projection = null; }
                if (!existed && captureLocal)
                {
                    projection = bridge.GroupProjection(context, out coversChanged);
                    mesh.Capture(projection);
                }
                if (captureLocal && projectedLibraryVersion != libraryVersion)
                    mesh.ReapplyCaches(projection, key => CanReplayCache(context, key));
                while (applyPending)
                {
                    var apply = mesh.PendingApply();
                    if (apply.Count == 0) break;
                    coversChanged |= apply.Any(m => GroupUserData.IsArtistCover(m.Key) || GroupUserData.IsFolderCover(m.Key));
                    bridge.ApplyGroupRegisters(context, apply);
                    mesh.Projected(bridge.GroupProjectionForKeys(context, apply), apply);
                    changed |= apply.Any(m => !GroupUserData.IsArtistCover(m.Key) && !GroupUserData.IsFolderCover(m.Key));
                }
            });
            void Commit()
            {
                try { Attempt(); }
                catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode is 13 or 18 or 19 && resultingContext is null)
                {
                    // Exception filters run before InTransaction unwinds. Check nesting after rollback.
                    lock (app.Db.Gate) if (app.Db.CurrentTransaction is not null) throw;
                    // FULL, TOOBIG or a rejected write. Retry the rolled-back transaction once
                    // under the same authorization. Durable write failures must still propagate.
                    Interlocked.Increment(ref cacheWriteRetries);
                    changed = coversChanged = false;
                    skipCacheWrites = true;
                    try { Attempt(); }
                    finally { skipCacheWrites = false; }
                }
            }
            if (authorization is null) Commit(); else authorization(Commit);
            if (captureLocal) projectedLibraryVersion = libraryVersion;
            Refresh();
        }
        bridge.ApplyPendingGroupRules();
        if (changed) bridge.GroupProjectionChanged();
        if (coversChanged || resultingContext is not null) Dispatcher.UIThread.Post(() => { app.CoverArt.RefreshArtistCovers(); app.CoverArt.RefreshFolderCovers(); });
        NotifyChanged();
        return result;
    }

    internal IReadOnlyDictionary<string, string> Bindings()
    {
        var text = app.Db.GetValue("group_collection_bindings");
        return text is null ? new Dictionary<string, string>() : JsonNode.Parse(text)!.AsObject().ToDictionary(p => p.Key, p => S(p.Value));
    }

    internal static bool CanReplayCache(SyncFeature.GroupContext context, string key)
    {
        if (GroupUserData.TryParseCacheKey(key) is not { } parsed) return false;
        if (parsed.Kind == "features" && !parsed.Suffix.StartsWith($"{Analysis.AnalysisFeature.AnalyzerVersion}:", StringComparison.Ordinal))
            return false;
        return context.Match(parsed.Reference) is not null;
    }

    public void CaptureLocal()
    {
        if (feature is null) return;
        Frame(() => true);
    }

    internal void ForgetCollectionProjection(string collectionId)
    {
        if (string.IsNullOrEmpty(collectionId)) return;
        lock (frameGate)
        {
            if (!mesh.Active) return;
            app.Db.InTransaction(() => mesh.ForgetCollectionProjection(collectionId));
            projectedLibraryVersion = -1;
        }
    }

    internal void ReapplyCollectionFolderPlayback(string collectionId)
    {
        if (string.IsNullOrEmpty(collectionId)) return;
        lock (frameGate)
        {
            if (!mesh.Active) return;
            app.Db.InTransaction(() => mesh.ReapplyCollectionFolderPlayback(collectionId));
            projectedLibraryVersion = -1;
        }
    }

    internal JsonObject BuildSelfDirectoryEntry()
    {
        var deviceId = feature?.DeviceId ?? "";
        var (lanEndpoints, externalEndpoint) = app.LanSync?.AdvertisedEndpoints() ?? (new JsonArray(), null);
        if (lanEndpoints.Count == 0 && externalEndpoint is null && app.LanSync is { Port: > 0 } listening)
        {
            lanEndpoints.Add((JsonNode)new JsonObject { ["host"] = listening.BindAddress, ["port"] = listening.Port });
        }
        var pin = app.LanSync is { Port: > 0 } lan ? lan.Fingerprint : (app.LanSync?.TryExistingFingerprint() ?? "");
        var entry = new JsonObject
        {
            ["deviceId"] = deviceId,
            ["name"] = LocalDeviceName,
            ["platform"] = "windows",
            ["pin"] = pin,
            ["lanEndpoints"] = lanEndpoints,
            ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        if (externalEndpoint is not null) entry["externalEndpoint"] = externalEndpoint;
        return entry;
    }

    internal void UpdateSelfDirectoryEntry()
    {
        if (feature is null) return;
        var entry = BuildSelfDirectoryEntry();
        if (MeshTrust.IsValidDeviceId(S(entry["deviceId"])))
            peers.UpsertDirectoryEntry(entry);
    }

    internal bool VerifyMeshAuth(string nonce, string clientDeviceId, string serverPin, string proof)
    {
        if (peers.IsRevoked(clientDeviceId)) return false;
        var (_, _, allKeys) = peers.MeshIdentity();
        return MeshTrust.VerifyAuthProof(allKeys, nonce, clientDeviceId, serverPin, proof, service: "jeekmusic");
    }

    internal bool IsRevoked(string deviceId) => peers.IsRevoked(deviceId);

    internal void RecordRevocation(string deviceId)
    {
        peers.RecordRevocation(deviceId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        NotifyChanged();
    }

    internal void ClearRevocation(string deviceId) => peers.ClearRevocation(deviceId);

    internal JsonObject BuildMeshPairingBundle(bool includeKey)
    {
        UpdateSelfDirectoryEntry();
        ReconcileLocalFolderBindings(triggerSync: false);
        var (meshId, meshKey, _) = peers.MeshIdentity();
        var (directory, revoked, folderCatalog) = peers.MeshStateSnapshot();
        var bundle = new JsonObject
        {
            ["meshId"] = meshId,
            ["meshDirectory"] = directory,
            ["meshRevoked"] = revoked,
            ["meshFolderCatalog"] = folderCatalog,
        };
        if (includeKey) bundle["meshKey"] = meshKey;
        return bundle;
    }

    static JsonObject? ParseEndpointString(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var idx = text.LastIndexOf(':');
        if (idx <= 0 || idx >= text.Length - 1) return null;
        var host = text[..idx].Trim();
        if (!int.TryParse(text[(idx + 1)..], out var port) || port is < 1 or > 65535 || host.Length > 253) return null;
        return new JsonObject { ["host"] = host, ["port"] = port };
    }

    internal void OnPeerAuthenticatedInbound(
        string remoteDeviceId,
        string name,
        string platform,
        string? remotePin,
        string? remoteEndpoint,
        bool defaultSyncEnabled,
        string source)
    {
        if (!MeshTrust.IsValidDeviceId(remoteDeviceId)) return;
        var lan = new JsonArray();
        if (ParseEndpointString(remoteEndpoint) is { } ep) lan.Add((JsonNode)ep);
        var entry = new JsonObject
        {
            ["deviceId"] = remoteDeviceId,
            ["name"] = string.IsNullOrWhiteSpace(name) ? remoteDeviceId[..Math.Min(8, remoteDeviceId.Length)] : name,
            ["platform"] = platform is "windows" or "android" ? platform : "windows",
            ["pin"] = MeshTrust.IsValidHex64(remotePin) ? remotePin : "",
            ["lanEndpoints"] = lan,
            ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        peers.UpsertDirectoryEntry(entry);
        var localId = feature?.DeviceId ?? "";
        var localPin = app.LanSync?.TryExistingFingerprint() ?? "";
        if (MeshTrust.IsValidHex64(remotePin)
            && !string.Equals(remotePin, localPin, StringComparison.OrdinalIgnoreCase)
            && lan.Count > 0
            && localId.Length > 0)
        {
            peers.UpsertConnectablePeer(entry, localId, defaultSyncEnabled, source, "");
        }
        NotifyChanged();
    }

    internal LanPeerClient CreatePeerClient(string peerId)
    {
        var connection = peers.Connection(peerId);
        return CreatePeerClient(peerId, connection);
    }

    internal LanPeerClient CreatePeerClient(string peerId, JsonObject connection)
    {
        var (_, meshKey, _) = peers.MeshIdentity();
        var localPin = app.LanSync is { Port: > 0 } lan ? lan.Fingerprint : (app.LanSync?.TryExistingFingerprint() ?? "");
        var localEndpoint = app.LanSync?.PrimaryEndpointString();
        var auth = new MeshClientAuth(
            MeshKey: meshKey,
            LocalName: LocalDeviceName,
            LocalPin: localPin,
            LocalEndpoint: localEndpoint,
            OnMeshAuthenticated: (response, host, port) =>
            {
                var remoteId = S(response["deviceId"]);
                var remoteName = S(response["name"]);
                var token = S(response["token"]);
                peers.UpdatePeerCredentials(
                    peerId,
                    token,
                    remoteId,
                    remoteName,
                    host,
                    port,
                    response["lanEndpoints"] as JsonArray,
                    response["externalEndpoint"] as JsonObject);
                ApplyRemoteDirectory(
                    response["meshDirectory"] as JsonObject,
                    response["meshRevoked"] as JsonObject,
                    remoteName,
                    response["meshFolderCatalog"] as JsonObject);
                NotifyChanged();
            });
        return new LanPeerClient(connection, auth);
    }

    void ApplyRemoteDirectory(
        JsonObject? remoteDir,
        JsonObject? remoteRevoked,
        string introducerName,
        JsonObject? remoteFolderCatalog = null)
    {
        if (remoteDir is null && remoteRevoked is null && remoteFolderCatalog is null) return;
        var localId = feature?.DeviceId ?? "";
        var localPin = app.LanSync?.TryExistingFingerprint() ?? "";
        var newlyRevoked = peers.MergeMeshDirectory(remoteDir, remoteRevoked, localId, introducerName, localPin, remoteFolderCatalog);
        foreach (var revokedId in newlyRevoked)
        {
            app.LanSync?.RevokeLocalOnly(revokedId);
            app.WindowsReplicas?.RemoveForDevice(revokedId);
        }
        app.WindowsReplicas?.ReconcileAutoBindings();
    }

    public JsonArray Peers() => peers.List();

    public JsonObject SetPeerSyncEnabled(string peerId, bool enabled)
    {
        peers.SetSyncEnabled(peerId, enabled);
        NotifyChanged();
        if (enabled) _ = Task.Run(() => Synchronize(peerId, waitIfBusy: false));
        return peers.List().OfType<JsonObject>().Single(p => S(p["peerId"]) == peerId).DeepClone().AsObject();
    }

    public async Task<JsonObject> Pair(string invitation, CancellationToken cancellation = default)
    {
        var localId = feature?.DeviceId ?? throw new GroupSyncException("sync_not_ready");
        EnsureMeshInitialized();
        var parsed = LanPeerStore.Invitation(invitation, localId);
        var pairArgs = new JsonObject
        {
            ["invitation"] = parsed.Invitation,
            ["name"] = LocalDeviceName,
            ["platform"] = "windows",
        };
        var localPin = app.LanSync is { Port: > 0 } lan ? lan.Fingerprint : (app.LanSync?.TryExistingFingerprint() ?? "");
        if (MeshTrust.IsValidHex64(localPin)) pairArgs["pin"] = localPin;
        if (app.LanSync?.PrimaryEndpointString() is { Length: > 0 } ep) pairArgs["endpoint"] = ep;

        await using var client = new LanPeerClient(parsed.Connection);
        var response = await client.Call("pair", pairArgs, cancellation);
        var token = S(response["token"]);
        if (!MeshTrust.IsValidHex64(token)) throw new GroupSyncException("invalid_contract");

        var remoteId = S(response["deviceId"]);
        var remoteName = S(response["name"]);
        parsed.Connection["token"] = token;
        parsed.Connection["name"] = remoteName;
        parsed.Connection["platform"] = "windows";
        if (remoteId.Length > 0) parsed.Connection["remoteDeviceId"] = remoteId;
        if (response["lanEndpoints"] is JsonArray lanEndpoints && lanEndpoints.Count > 0)
            parsed.Connection["lanEndpoints"] = lanEndpoints.DeepClone();
        if (response["externalEndpoint"] is JsonObject ext && MeshTrust.IsValidEndpoint(ext))
            parsed.Connection["externalEndpoint"] = ext.DeepClone();

        var peerId = peers.SavePaired(parsed.Connection);
        if (MeshTrust.IsValidHex32(S(response["meshId"])) && MeshTrust.IsValidHex64(S(response["meshKey"])))
            peers.AdoptMeshKey(S(response["meshId"]), S(response["meshKey"]));
        UpdateSelfDirectoryEntry();
        if (remoteId.Length > 0)
        {
            var remoteEndpoints = parsed.Connection["lanEndpoints"] is JsonArray existingLan && existingLan.Count > 0
                ? existingLan.DeepClone().AsArray()
                : new JsonArray(new JsonObject { ["host"] = parsed.Connection["host"]!.DeepClone(), ["port"] = parsed.Connection["port"]!.DeepClone() });
            var remoteEntry = new JsonObject
            {
                ["deviceId"] = remoteId,
                ["name"] = remoteName,
                ["platform"] = "windows",
                ["pin"] = parsed.Connection["pin"]!.DeepClone(),
                ["lanEndpoints"] = remoteEndpoints,
                ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            if (parsed.Connection["externalEndpoint"] is JsonObject remoteExt)
                remoteEntry["externalEndpoint"] = remoteExt.DeepClone();
            peers.UpsertDirectoryEntry(remoteEntry);
        }
        ApplyRemoteDirectory(
            response["meshDirectory"] as JsonObject,
            response["meshRevoked"] as JsonObject,
            remoteName,
            response["meshFolderCatalog"] as JsonObject);
        NotifyChanged();

        // Kick off an immediate peer sync (gossip + personal data + roots discovery).
        _ = Task.Run(() => Synchronize(peerId, waitIfBusy: false));
        return new JsonObject
        {
            ["peerId"] = peerId,
            ["remoteDeviceId"] = remoteId,
            ["name"] = remoteName,
            ["syncEnabled"] = true,
            ["meshPeerCount"] = peers.List().Count,
        };
    }

    public void Forget(string peerId)
    {
        var conn = peers.TryConnection(peerId);
        peers.Forget(peerId);
        RemoveCachedPeerRoots(peerId);
        app.WindowsReplicas?.RemoveForDevice(peerId);
        if (conn is not null && S(conn["remoteDeviceId"]) is { Length: > 0 } remoteId)
            app.WindowsReplicas?.RemoveForDevice(remoteId);
        NotifyChanged();
    }

    public void RevokeDevice(string deviceId) => RevokeDevices([deviceId]);

    public void RevokeDevices(IEnumerable<string> deviceIds)
    {
        var localId = LocalDeviceId;
        var revokedAny = false;
        foreach (var raw in deviceIds)
        {
            var id = raw?.Trim() ?? "";
            if (id.Length == 0 || string.Equals(id, localId, StringComparison.Ordinal)) continue;
            var peerIds = peers.List().OfType<JsonObject>()
                .Where(p => S(p["remoteDeviceId"]) == id || S(p["peerId"]) == id)
                .Select(p => S(p["peerId"]))
                .ToArray();
            foreach (var pid in peerIds)
            {
                RemoveCachedPeerRoots(pid);
                app.WindowsReplicas?.RemoveForDevice(pid);
            }
            app.WindowsReplicas?.RemoveForDevice(id);
            app.LanSync?.Revoke(id);
            RecordRevocation(id);
            revokedAny = true;
        }
        if (revokedAny)
        {
            NotifyChanged();
            _ = Task.Run(() => Synchronize(waitIfBusy: false));
        }
    }

    internal JsonObject HandleMesh(string operation, string actor, JsonObject request, Action<Action> authorization)
    {
        if (Integer(request, "meshSyncProtocol", 1) != 1) throw new GroupSyncException("upgrade_required");
        if (operation == "mesh_gossip")
        {
            var remoteName = app.LanSync?.DeviceNames().GetValueOrDefault(actor, actor) ?? actor;
            if (request["self"] is JsonObject selfObj)
            {
                selfObj["deviceId"] = actor;
                var wrapper = new JsonObject { [actor] = selfObj.DeepClone() };
                ApplyRemoteDirectory(wrapper, null, remoteName, null);
            }
            ApplyRemoteDirectory(
                request["directory"] as JsonObject,
                request["revoked"] as JsonObject,
                remoteName,
                request["folderCatalog"] as JsonObject);
            UpdateSelfDirectoryEntry();
            ReconcileLocalFolderBindings(triggerSync: false);
            var (meshId, _, _) = peers.MeshIdentity();
            var (directory, revoked, folderCatalog) = peers.MeshStateSnapshot();
            NotifyChanged();
            return new JsonObject
            {
                ["meshSyncProtocol"] = 1,
                ["meshFolderProtocol"] = MeshFolderCatalog.ProtocolVersion,
                ["meshId"] = meshId,
                ["deviceId"] = feature?.DeviceId ?? "",
                ["directory"] = directory,
                ["revoked"] = revoked,
                ["folderCatalog"] = folderCatalog,
            };
        }

        if (operation == "mesh_folder_art")
            return AutomaticFolderArt(request, authorization);

        if (operation == "mesh_conflict_choices")
        {
            authorization(() => { });
            return app.WindowsReplicas?.HandleConflictChoices(actor, request)
                ?? new JsonObject
                {
                    ["meshSyncProtocol"] = 1,
                    ["mappingFound"] = false,
                    ["mappingActive"] = false,
                    ["mappingPaused"] = false,
                    ["choices"] = new JsonArray(),
                    ["next"] = 0,
                    ["hasMore"] = false,
                };
        }

        if (operation == "mesh_pull")
        {
            var afterSeq = Integer(request, "afterSeq", 0);
            var limit = request.ContainsKey("limit") ? (int)Integer(request, "limit", 1) : MeshJournal.PageSize;
            // Only re-capture local library changes on the first page (afterSeq == 0) or initial pull;
            // subsequent pages read directly from the SQLite cursor index without rescanning the library.
            var needsCapture = afterSeq == 0 || request["refresh"]?.GetValue<bool>() == true;
            var includeCovers = N(request["artistCoverProtocol"]) == 1;
            var includeFolderCovers = N(request["folderCoverProtocol"]) == 1;
            var includeFolderPlayback = N(request["folderPlaybackProtocol"]) == 1;
            return Frame(() => mesh.PullPage(afterSeq, limit, includeCovers, includeFolderCovers, includeFolderPlayback), authorization, captureLocal: needsCapture, applyPending: false);
        }

        if (operation == "mesh_push")
        {
            var list = (request["mutations"] as JsonArray ?? throw new GroupSyncException("invalid_contract"))
                .Select(n => GroupSyncContract.ReadMutation(n as JsonObject ?? throw new GroupSyncException("invalid_contract")))
                .ToArray();
            return Frame(() => mesh.MergeIncoming(list), authorization, captureLocal: list.Any(m => GroupUserData.IsArtistCover(m.Key) || GroupUserData.IsFolderCover(m.Key)), applyPending: true);
        }

        throw new GroupSyncException("unsupported_mesh_operation");
    }

    public async Task<JsonObject> Synchronize(string? onlyPeerId = null, CancellationToken cancellation = default, bool waitIfBusy = true)
    {
        if (feature is null) return Status();
        EnsureMeshInitialized();
        var targets = onlyPeerId is not null
            ? new[] { onlyPeerId }
            : peers.SyncEnabledPeerIds().ToArray();
        if (targets.Length == 0) return Status();
        if (waitIfBusy) await network.WaitAsync(cancellation);
        else if (!await network.WaitAsync(0, cancellation)) return Status();

        BeginSyncActivity();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellation);
        try
        {
            await Task.Run(CaptureLocal, linked.Token);
            UpdateSelfDirectoryEntry();
            string? firstError = null;
            bool anySuccess = false;
            foreach (var peerId in targets)
            {
                linked.Token.ThrowIfCancellationRequested();
                try
                {
                    await SynchronizeSinglePeer(peerId, linked.Token);
                    peers.UpdatePeerOutcome(peerId, "", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    anySuccess = true;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) when (e is IOException or ArgumentException or System.Net.Sockets.SocketException or System.Text.Json.JsonException)
                {
                    var code = e is LanPeerException pe ? pe.Code : e is GroupSyncException ge ? ge.Code : "connection_failed";
                    peers.UpdatePeerOutcome(peerId, code, null);
                    firstError ??= code;
                }
            }
            if (anySuccess) lastSuccess = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lastError = firstError ?? "";
        }
        catch (OperationCanceledException)
        {
            lastError = "cancelled";
        }
        catch (GroupSyncException e)
        {
            lastError = e.Code;
        }
        finally
        {
            network.Release();
            EndSyncActivity();
        }
        NotifyChanged();
        return Status();
    }

    async Task SynchronizeSinglePeer(string peerId, CancellationToken cancellation)
    {
        var connection = peers.TryConnection(peerId);
        if (connection is null) return;
        await using var client = CreatePeerClient(peerId, connection);
        var caps = await client.Call("capabilities", null, cancellation);
        var remoteDeviceId = S(caps["deviceId"]);
        if (remoteDeviceId.Length == 0) remoteDeviceId = S(connection["remoteDeviceId"]);
        if (remoteDeviceId.Length == 0) remoteDeviceId = peerId;
        var remoteName = S(connection["name"]);
        peers.UpdatePeerCredentials(
            peerId,
            S(connection["token"]),
            remoteDeviceId,
            null,
            S(connection["host"]),
            connection["port"]?.GetValue<int>(),
            caps["lanEndpoints"] as JsonArray,
            caps["externalEndpoint"] as JsonObject);

        // 1. Exchange mesh directory, folder catalog & revocations (auto-introducing all devices in the mesh).
        if (caps["meshSyncProtocol"]?.GetValue<int>() >= 1)
        {
            ReconcileLocalFolderBindings(triggerSync: false);
            var (meshId, _, _) = peers.MeshIdentity();
            var (directory, revoked, folderCatalog) = peers.MeshStateSnapshot();
            var gossipReply = await client.Call("mesh_gossip", new JsonObject
            {
                ["meshSyncProtocol"] = 1,
                ["meshFolderProtocol"] = MeshFolderCatalog.ProtocolVersion,
                ["meshId"] = meshId,
                ["self"] = BuildSelfDirectoryEntry(),
                ["directory"] = directory,
                ["revoked"] = revoked,
                ["folderCatalog"] = folderCatalog,
            }, cancellation);
            var remoteCatalog = gossipReply["folderCatalog"] as JsonObject;
            ApplyRemoteDirectory(
                gossipReply["directory"] as JsonObject,
                gossipReply["revoked"] as JsonObject,
                remoteName,
                remoteCatalog);

            // 2. Refresh this peer's advertised shared music folders for peer-to-peer file binding.
            try
            {
                var rootsReply = await client.Call("roots", null, cancellation);
                if (rootsReply["roots"] is JsonArray rootsArr)
                {
                    SaveCachedPeerRoots(peerId, rootsArr);
                    if (remoteCatalog?[remoteDeviceId] is null)
                    {
                        peers.UpsertFallbackRemoteFolderCatalog(remoteDeviceId, rootsArr, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        app.WindowsReplicas?.ReconcileAutoBindings();
                    }
                }
            }
            catch (Exception e) when (e is IOException or ArgumentException) { }

            if (caps["replicaConflictSyncProtocol"]?.GetValue<int>() >= 1 && app.WindowsReplicas is not null)
            {
                try
                {
                    await app.WindowsReplicas.SyncConflictChoicesWithPeerAsync(client, peerId, remoteDeviceId, cancellation);
                }
                catch (Exception e) when (e is IOException or ArgumentException) { }
            }

            // 3. Peer-to-peer CRDT register pull & push.
            // A peer upgraded from a filtered stream must also receive choices before its old cursor.
            var covers = N(caps["artistCoverProtocol"]) == 1;
            var folders = N(caps["folderCoverProtocol"]) == 1;
            var folderPlayback = N(caps["folderPlaybackProtocol"]) == 1;
            var cursorKey = folderPlayback ? "folder-playback-v1:" + remoteDeviceId
                : folders ? "folder-cover-v1:" + remoteDeviceId
                : covers ? "artist-cover-v1:" + remoteDeviceId
                : remoteDeviceId;
            var cursor = await Task.Run(() => { lock (app.Db.Gate) return mesh.ReadPeerCursor(cursorKey); }, cancellation);
            var pullSeq = cursor.PullSeq;
            var pushSeq = cursor.PushSeq;
            var remoteIncarnation = cursor.RemoteIncarnation;

            for (int batch = 0; batch < 200; batch++)
            {
                var pullArgs = new JsonObject
                {
                    ["meshSyncProtocol"] = 1,
                    ["artistCoverProtocol"] = 1, ["folderCoverProtocol"] = 1, ["folderPlaybackProtocol"] = 1,
                    ["afterSeq"] = pullSeq,
                    ["limit"] = MeshJournal.PageSize,
                };
                if (batch == 0) pullArgs["refresh"] = true;
                var page = await client.Call("mesh_pull", pullArgs, cancellation);
                var inc = S(page["incarnation"]);
                if (inc.Length > 0 && remoteIncarnation.Length > 0 && inc != remoteIncarnation)
                {
                    // Remote peer was wiped/reinstalled: reset cursors and restart from 0.
                    remoteIncarnation = inc;
                    pullSeq = 0;
                    pushSeq = 0;
                    page = await client.Call("mesh_pull", new JsonObject { ["meshSyncProtocol"] = 1, ["artistCoverProtocol"] = 1, ["folderCoverProtocol"] = 1, ["folderPlaybackProtocol"] = 1, ["afterSeq"] = 0, ["limit"] = MeshJournal.PageSize, ["refresh"] = true }, cancellation);
                }
                else if (inc.Length > 0)
                {
                    remoteIncarnation = inc;
                }
                var rows = (page["rows"] as JsonArray ?? [])
                    .OfType<JsonObject>()
                    .Select(r => GroupSyncContract.ReadMutation(r["mutation"]!.AsObject()))
                    .ToArray();
                if (rows.Length > 0)
                {
                    await Task.Run(() => Frame(() => mesh.MergeIncoming(rows), captureLocal: rows.Any(m => GroupUserData.IsArtistCover(m.Key) || GroupUserData.IsFolderCover(m.Key) || GroupUserData.IsFolderPlayback(m.Key)), applyPending: true), cancellation);
                }
                pullSeq = Integer(page, "next");
                if (page["hasMore"]?.GetValue<bool>() != true) break;
            }

            for (int batch = 0; batch < 200; batch++)
            {
                var localPage = await Task.Run(() => { lock (app.Db.Gate) return mesh.PullPage(pushSeq, MeshJournal.PageSize, covers, folders, folderPlayback); }, cancellation);
                var rows = localPage["rows"]!.AsArray().OfType<JsonObject>().ToArray();
                if (rows.Length == 0)
                {
                    pushSeq = Integer(localPage, "next");
                    if (localPage["hasMore"]?.GetValue<bool>() == true) continue;
                    break;
                }
                var mutations = new JsonArray(rows.Select(r => r["mutation"]!.DeepClone()).ToArray());
                var pushReply = await client.Call("mesh_push", new JsonObject
                {
                    ["meshSyncProtocol"] = 1,
                    ["mutations"] = mutations,
                }, cancellation);
                var inc = S(pushReply["incarnation"]);
                if (inc.Length > 0) remoteIncarnation = inc;
                pushSeq = Integer(localPage, "next");
                if (localPage["hasMore"]?.GetValue<bool>() != true) break;
            }

            var finalInc = remoteIncarnation;
            var finalPull = pullSeq;
            var finalPush = pushSeq;
            await Task.Run(() =>
            {
                lock (app.Db.Gate)
                    app.Db.InTransaction(() => mesh.SavePeerCursor(cursorKey, finalInc, finalPull, finalPush));
            }, cancellation);
        }

        // 4. Synchronize personal learning events via protocol 3 delta.
        await SynchronizeLearning(client, remoteDeviceId, cancellation);
    }

    async Task SynchronizeLearning(LanPeerClient client, string peerKey, CancellationToken cancellation)
    {
        var service = app.Preferences;
        var store = service.Store;
        var peer = "mesh:" + peerKey;
        var upload = long.TryParse(store.Local("upload:" + peer), out var stored) ? stored : 0;
        for (int batch = 0; batch < 100; batch++)
        {
            var page = store.Page(upload);
            var reply = await client.Call("preference_delta", new JsonObject
            {
                ["protocol"] = 3,
                ["sender"] = store.DeviceId,
                ["page"] = page,
                ["after"] = store.Cursor(peer),
            }, cancellation);
            service.Delta(new JsonObject { ["protocol"] = 3, ["sender"] = peer, ["page"] = reply, ["after"] = 0L });
            upload = Integer(reply, "acceptedCursor");
            store.SetLocal("upload:" + peer, upload.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (reply["hasMore"]?.GetValue<bool>() != true && page["hasMore"]?.GetValue<bool>() != true) break;
        }
    }

    // Legacy compatibility shims kept for existing callers/tests.
    internal void Revoke(string actor) => RecordRevocation(actor);
}
