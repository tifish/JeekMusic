using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;
using JeekMusic.Infrastructure;
using JeekMusic.Library;

namespace JeekMusic.Sync;

/// <summary>
/// Mesh folder-name catalog, Windows library auto-linking, unified Mesh device directory,
/// and deterministic collectionId binding ("fn_" + SHA-256 prefix of normalized folder name).
/// </summary>
public sealed partial class GroupSyncService
{
    readonly Lock peerRootsGate = new();
    readonly Lock reconcileGate = new();
    readonly Dictionary<string, JsonArray> cachedPeerRoots = new(StringComparer.Ordinal);

    internal sealed record LocalMeshFolder(
        string CollectionId,
        string Name,
        long FolderId,
        string FolderIdentity,
        string RootPath,
        string RootId,
        bool Available,
        bool IsExplicitOverride,
        IReadOnlyList<LibraryFolder> ShadowedDuplicates);

    internal sealed record LocalNameConflict(
        string CollectionId,
        string Name,
        IReadOnlyList<LibraryFolder> Candidates);

    internal Dictionary<long, string> BoundFolderCollections()
    {
        var (bound, _) = ComputeLocalMeshFolders(includeRootIds: false);
        var map = new Dictionary<long, string>(bound.Count);
        foreach (var item in bound) map[item.FolderId] = item.CollectionId;
        return map;
    }

    internal string CollectionIdForRoot(string rootId)
    {
        lock (app.Db.Gate)
        {
            var bindings = Bindings();
            if (bindings.TryGetValue(rootId, out var bound) && bound.Length > 0) return bound;
        }
        var (boundFolders, _) = ComputeLocalMeshFolders(includeRootIds: true);
        var match = boundFolders.FirstOrDefault(f => f.RootId == rootId);
        return match?.CollectionId ?? rootId;
    }

    JsonObject ReadOverridesLocked()
    {
        var raw = app.Db.GetValue("mesh_folder_overrides");
        if (string.IsNullOrWhiteSpace(raw)) return new JsonObject();
        try { return JsonNode.Parse(raw) as JsonObject ?? new JsonObject(); }
        catch { return new JsonObject(); }
    }

    void SaveOverridesLocked(JsonObject overrides) =>
        app.Db.SetValue("mesh_folder_overrides", overrides.ToJsonString());

    HashSet<string> ReadUnboundIdentitiesLocked()
    {
        var raw = app.Db.GetValue("mesh_folder_unbound");
        if (string.IsNullOrWhiteSpace(raw)) return new HashSet<string>(StringComparer.Ordinal);
        try
        {
            return (JsonNode.Parse(raw) as JsonArray ?? [])
                .Select(S)
                .Where(s => s.Length > 0)
                .ToHashSet(StringComparer.Ordinal);
        }
        catch { return new HashSet<string>(StringComparer.Ordinal); }
    }

    void SaveUnboundIdentitiesLocked(HashSet<string> unbound) =>
        app.Db.SetValue("mesh_folder_unbound", new JsonArray(unbound.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()).ToJsonString());

    internal (IReadOnlyList<LocalMeshFolder> Bound, IReadOnlyList<LocalNameConflict> Conflicts) ComputeLocalMeshFolders(bool includeRootIds = false)
    {
        var folders = app.Db.Folders();
        JsonObject overrides;
        HashSet<string> unbound;
        lock (app.Db.Gate)
        {
            overrides = ReadOverridesLocked();
            unbound = ReadUnboundIdentitiesLocked();
            var liveIdentities = folders.Select(f => f.Identity).Where(i => i.Length > 0).ToHashSet(StringComparer.Ordinal);
            bool cleanedOverrides = false;
            foreach (var key in overrides.Select(p => p.Key).ToArray())
            {
                var id = S(overrides[key]?["folderIdentity"]);
                if (id.Length == 0 || !liveIdentities.Contains(id)) { overrides.Remove(key); cleanedOverrides = true; }
            }
            if (cleanedOverrides) SaveOverridesLocked(overrides);
            if (unbound.RemoveWhere(id => !liveIdentities.Contains(id)) > 0) SaveUnboundIdentitiesLocked(unbound);
        }

        Dictionary<string, string> rootByIdentity = new(StringComparer.Ordinal);
        if (includeRootIds && app.LanSync is not null)
        {
            var diag = app.LanSync.Diagnostics();
            foreach (var r in diag["roots"]!.AsArray().OfType<JsonObject>())
            {
                if (r["revoked"]?.GetValue<bool>() == true) continue;
                var fid = r["folderId"]?.GetValue<long>() ?? 0L;
                var folder = folders.FirstOrDefault(f => f.Id == fid);
                if (folder is not null && !string.IsNullOrEmpty(folder.Identity))
                    rootByIdentity[folder.Identity] = S(r["rootId"]);
            }
        }

        var byIdentity = folders.Where(f => !string.IsNullOrEmpty(f.Identity))
            .GroupBy(f => f.Identity, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var claimedIdentities = new HashSet<string>(StringComparer.Ordinal);
        var boundByCollection = new Dictionary<string, (string Name, LibraryFolder Folder, bool Explicit, List<LibraryFolder> Shadowed)>(StringComparer.Ordinal);

        // 1. Apply explicit user overrides first (skipping folders explicitly disabled from sync).
        foreach (var pair in overrides)
        {
            if (pair.Value is not JsonObject obj) continue;
            var folderIdentity = S(obj["folderIdentity"]);
            if (unbound.Contains(folderIdentity)) continue;
            if (!byIdentity.TryGetValue(folderIdentity, out var folder)) continue;
            if (!MeshFolderCatalog.TryNormalizeName(S(obj["name"]), out var name))
                name = MeshFolderCatalog.DeriveLocalFolderName(folder.Root, folder.DisplayName);
            var cid = MeshFolderCatalog.CollectionIdForName(name);
            if (boundByCollection.ContainsKey(cid) || !claimedIdentities.Add(folderIdentity)) continue;
            boundByCollection[cid] = (name, folder, true, []);
        }

        // 2. Auto-join remaining non-unbound Windows library folders by leaf directory name (Rule 3).
        var autoGroups = new Dictionary<string, (string Name, List<LibraryFolder> Folders)>(StringComparer.Ordinal);
        foreach (var folder in folders.OrderBy(f => f.Id))
        {
            if (string.IsNullOrEmpty(folder.Identity)) continue;
            if (claimedIdentities.Contains(folder.Identity) || unbound.Contains(folder.Identity)) continue;
            var name = MeshFolderCatalog.DeriveLocalFolderName(folder.Root, folder.DisplayName);
            var cid = MeshFolderCatalog.CollectionIdForName(name);
            if (boundByCollection.TryGetValue(cid, out var existing))
            {
                existing.Shadowed.Add(folder);
                continue;
            }
            if (!autoGroups.TryGetValue(cid, out var grp))
            {
                autoGroups[cid] = (name, [folder]);
            }
            else
            {
                grp.Folders.Add(folder);
            }
        }

        var conflicts = new List<LocalNameConflict>();
        foreach (var (cid, (name, groupFolders)) in autoGroups)
        {
            if (groupFolders.Count == 1)
            {
                boundByCollection[cid] = (name, groupFolders[0], false, []);
            }
            else if (groupFolders.Count > 1)
            {
                conflicts.Add(new LocalNameConflict(cid, name, groupFolders));
            }
        }

        var boundList = boundByCollection
            .Select(p =>
            {
                var (name, folder, isExplicit, shadowed) = p.Value;
                var avail = folder.Available && Directory.Exists(folder.Root);
                var rootId = rootByIdentity.GetValueOrDefault(folder.Identity, "");
                return new LocalMeshFolder(p.Key, name, folder.Id, folder.Identity, folder.Root, rootId, avail, isExplicit, shadowed);
            })
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.CollectionId, StringComparer.Ordinal)
            .ToArray();

        return (boundList, conflicts);
    }

    internal bool IsFolderBoundToMesh(string folderIdentity)
    {
        if (string.IsNullOrEmpty(folderIdentity)) return false;
        var (bound, _) = ComputeLocalMeshFolders(includeRootIds: false);
        return bound.Any(b => b.FolderIdentity == folderIdentity);
    }

    public bool IsFolderSyncEnabled(string? folderIdentity)
    {
        if (string.IsNullOrEmpty(folderIdentity)) return false;
        lock (app.Db.Gate) return !ReadUnboundIdentitiesLocked().Contains(folderIdentity);
    }

    public bool IsFolderSyncEnabled(long folderId)
    {
        var folder = app.Db.Folders().FirstOrDefault(f => f.Id == folderId);
        return folder is not null && IsFolderSyncEnabled(folder.Identity);
    }

    public JsonArray LocalFolders()
    {
        var folders = app.Db.Folders();
        var (bound, conflicts) = ComputeLocalMeshFolders(includeRootIds: true);
        var boundByIdentity = bound.ToDictionary(b => b.FolderIdentity, StringComparer.Ordinal);
        var conflictIdentities = conflicts.SelectMany(c => c.Candidates).Select(f => f.Identity).ToHashSet(StringComparer.Ordinal);
        JsonObject overrides;
        HashSet<string> unbound;
        lock (app.Db.Gate)
        {
            overrides = ReadOverridesLocked();
            unbound = ReadUnboundIdentitiesLocked();
        }
        var overrideNameByIdentity = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in overrides)
        {
            if (pair.Value is not JsonObject obj) continue;
            var id = S(obj["folderIdentity"]);
            if (id.Length > 0 && MeshFolderCatalog.TryNormalizeName(S(obj["name"]), out var overrideName))
                overrideNameByIdentity[id] = overrideName;
        }

        var result = new JsonArray();
        foreach (var f in folders.OrderBy(f => f.Id))
        {
            var syncEnabled = !string.IsNullOrEmpty(f.Identity) && !unbound.Contains(f.Identity);
            boundByIdentity.TryGetValue(f.Identity, out var boundInfo);
            var meshName = boundInfo?.Name
                ?? overrideNameByIdentity.GetValueOrDefault(f.Identity)
                ?? MeshFolderCatalog.DeriveLocalFolderName(f.Root, f.DisplayName);
            var collectionId = boundInfo?.CollectionId ?? MeshFolderCatalog.CollectionIdForName(meshName);
            result.Add((JsonNode)new JsonObject
            {
                ["folderId"] = f.Id,
                ["name"] = f.DisplayName,
                ["meshName"] = meshName,
                ["collectionId"] = collectionId,
                ["localRoot"] = f.Root,
                ["available"] = f.Available && Directory.Exists(f.Root),
                ["syncEnabled"] = syncEnabled,
                ["boundToMesh"] = boundInfo is not null,
                ["hasNameConflict"] = conflictIdentities.Contains(f.Identity),
            });
        }
        return result;
    }

    public JsonObject SetFolderSyncEnabled(long folderId, bool enabled)
    {
        var folder = app.Db.Folders().FirstOrDefault(f => f.Id == folderId)
            ?? throw new ArgumentException("Unknown library folder");
        if (string.IsNullOrEmpty(folder.Identity))
            throw new InvalidOperationException("Library folder identity is unavailable");

        if (!enabled)
        {
            var (bound, _) = ComputeLocalMeshFolders(includeRootIds: true);
            var existing = bound.FirstOrDefault(b => b.FolderIdentity == folder.Identity);
            if (existing is not null)
            {
                app.WindowsReplicas?.UnbindCollection(existing.CollectionId);
                ForgetCollectionProjection(existing.CollectionId);
            }

            lock (app.Db.Gate)
            {
                var unbound = ReadUnboundIdentitiesLocked();
                if (unbound.Add(folder.Identity)) SaveUnboundIdentitiesLocked(unbound);

                if (existing is not null)
                {
                    var bindings = JsonNode.Parse(app.Db.GetValue("group_collection_bindings") ?? "{}")!.AsObject();
                    bool removedBinding = false;
                    foreach (var key in bindings.Select(p => p.Key).ToArray())
                    {
                        if (key == existing.RootId || S(bindings[key]) == existing.CollectionId)
                        {
                            bindings.Remove(key);
                            removedBinding = true;
                        }
                    }
                    if (removedBinding) app.Db.SetValue("group_collection_bindings", bindings.ToJsonString());
                }
            }

            app.LanSync?.InvalidateReferenceCache();
            app.LanSync?.ReconcileRoots();
            ReconcileLocalFolderBindings(triggerSync: true);
            NotifyChanged();
        }
        else
        {
            lock (app.Db.Gate)
            {
                var unbound = ReadUnboundIdentitiesLocked();
                if (unbound.Remove(folder.Identity)) SaveUnboundIdentitiesLocked(unbound);
            }

            app.LanSync?.InvalidateReferenceCache();
            app.LanSync?.ReconcileRoots();
            ReconcileLocalFolderBindings(triggerSync: true);
            var (boundAfter, _) = ComputeLocalMeshFolders(includeRootIds: true);
            var active = boundAfter.FirstOrDefault(b => b.FolderIdentity == folder.Identity);
            if (active is not null)
            {
                ReapplyCollectionFolderPlayback(active.CollectionId);
                CaptureLocal();
                _ = Task.Run(() => app.WindowsReplicas?.SynchronizeCollection(active.CollectionId) ?? Task.CompletedTask);
            }
            NotifyChanged();
        }

        var (finalBound, finalConflicts) = ComputeLocalMeshFolders(includeRootIds: true);
        var finalItem = finalBound.FirstOrDefault(b => b.FolderIdentity == folder.Identity);
        var meshName = finalItem?.Name ?? MeshFolderCatalog.DeriveLocalFolderName(folder.Root, folder.DisplayName);
        var collectionId = finalItem?.CollectionId ?? MeshFolderCatalog.CollectionIdForName(meshName);
        return new JsonObject
        {
            ["folderId"] = folder.Id,
            ["name"] = folder.DisplayName,
            ["meshName"] = meshName,
            ["collectionId"] = collectionId,
            ["syncEnabled"] = enabled,
            ["boundToMesh"] = finalItem is not null,
            ["hasNameConflict"] = finalConflicts.Any(c => c.Candidates.Any(x => x.Id == folder.Id)),
        };
    }

    internal string? MeshDisplayNameForFolder(LibraryFolder folder)
    {
        var (bound, _) = ComputeLocalMeshFolders(includeRootIds: false);
        return bound.FirstOrDefault(b => b.FolderIdentity == folder.Identity)?.Name;
    }

    internal IReadOnlyList<LocalMeshFolder> LocalBoundFoldersSnapshot()
    {
        var (bound, _) = ComputeLocalMeshFolders(includeRootIds: true);
        return bound;
    }

    internal void ReconcileLocalFolderBindings(bool triggerSync = false)
    {
        if (feature is null || lifetime.IsCancellationRequested) return;
        bool catalogChanged;
        lock (reconcileGate)
        {
            var (bound, _) = ComputeLocalMeshFolders(includeRootIds: false);
            var localCatalogFolders = new JsonArray();
            foreach (var item in bound)
            {
                var rootId = app.LanSync.EnsureRootIdentity(item.FolderId);
                string? currentCollection;
                lock (app.Db.Gate) currentCollection = Bindings().GetValueOrDefault(rootId);
                if (!string.Equals(currentCollection, item.CollectionId, StringComparison.Ordinal))
                {
                    try
                    {
                        BindReplicaIdentity(item.FolderId, item.CollectionId, allowRebind: true);
                        app.WindowsReplicas?.UpdateLocalCollectionId(rootId, item.CollectionId);
                    }
                    catch (Exception e)
                    {
                        Log.Warn("sync", $"Failed to bind mesh folder '{item.Name}' ({item.CollectionId})", e);
                    }
                }
                localCatalogFolders.Add((JsonNode)new JsonObject
                {
                    ["name"] = item.Name,
                    ["collectionId"] = item.CollectionId,
                    ["rootId"] = rootId,
                    ["available"] = item.Available,
                });
            }

            catalogChanged = peers.UpsertLocalFolderCatalog(LocalDeviceId, localCatalogFolders, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        app.LanSync?.ReconcileRoots();
        app.WindowsReplicas?.ReconcileAutoBindings();
        if (catalogChanged)
        {
            NotifyChanged();
            if (triggerSync && peers.SyncEnabledPeerIds().Count > 0)
                _ = Task.Run(() => Synchronize(waitIfBusy: false));
        }
    }

    public async Task<JsonObject> BindMeshFolderAsync(string folderName, string localPath)
    {
        var validName = MeshFolderCatalog.ValidateName(folderName);
        var collectionId = MeshFolderCatalog.CollectionIdForName(validName);
        if (string.IsNullOrWhiteSpace(localPath) || !Directory.Exists(localPath))
            throw new ArgumentException("Local directory does not exist");

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath));
        var folder = app.Db.Folders().FirstOrDefault(f =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(f.Root)).Equals(fullPath, StringComparison.OrdinalIgnoreCase));
        if (folder is null)
        {
            await app.Library.AddFolderAsync(fullPath, replaceChildren: false);
            folder = app.Db.Folders().FirstOrDefault(f =>
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(f.Root)).Equals(fullPath, StringComparison.OrdinalIgnoreCase));
            if (folder is null)
            {
                // Might already be contained inside an existing parent library folder
                throw new InvalidOperationException("Selected directory is already covered by an existing library folder or could not be added");
            }
        }

        var (existingBound, _) = ComputeLocalMeshFolders(includeRootIds: true);
        var previousForCollection = existingBound.FirstOrDefault(b => b.CollectionId == collectionId);
        if (previousForCollection is not null && previousForCollection.FolderIdentity != folder.Identity)
        {
            app.WindowsReplicas?.UnbindCollection(collectionId);
        }

        lock (app.Db.Gate)
        {
            var overrides = ReadOverridesLocked();
            foreach (var key in overrides.Select(p => p.Key).ToArray())
            {
                if (key != collectionId && S(overrides[key]?["folderIdentity"]) == folder.Identity)
                    overrides.Remove(key);
            }
            overrides[collectionId] = new JsonObject
            {
                ["name"] = validName,
                ["folderIdentity"] = folder.Identity,
            };
            SaveOverridesLocked(overrides);

            var unbound = ReadUnboundIdentitiesLocked();
            if (unbound.Remove(folder.Identity)) SaveUnboundIdentitiesLocked(unbound);

            // Release any previous root binding for this collectionId so the new folder can own it cleanly.
            var bindings = JsonNode.Parse(app.Db.GetValue("group_collection_bindings") ?? "{}")!.AsObject();
            var newRootId = app.LanSync.EnsureRootIdentity(folder.Id);
            bool changedBindings = false;
            foreach (var key in bindings.Select(p => p.Key).ToArray())
            {
                if (key != newRootId && S(bindings[key]) == collectionId)
                {
                    bindings.Remove(key);
                    changedBindings = true;
                }
            }
            if (changedBindings) app.Db.SetValue("group_collection_bindings", bindings.ToJsonString());
        }

        app.LanSync?.InvalidateReferenceCache();
        ReconcileLocalFolderBindings(triggerSync: true);
        _ = Task.Run(() => app.WindowsReplicas?.SynchronizeCollection(collectionId) ?? Task.CompletedTask);
        NotifyChanged();
        return new JsonObject
        {
            ["collectionId"] = collectionId,
            ["name"] = validName,
            ["folderId"] = folder.Id,
            ["localRoot"] = folder.Root,
        };
    }

    public JsonObject ResolveLocalFolderConflict(string collectionId, long folderId)
    {
        var folder = app.Db.Folders().FirstOrDefault(f => f.Id == folderId)
            ?? throw new ArgumentException("Unknown library folder");
        var name = MeshFolderCatalog.DeriveLocalFolderName(folder.Root, folder.DisplayName);
        var derivedCollectionId = MeshFolderCatalog.CollectionIdForName(name);
        if (!string.Equals(derivedCollectionId, collectionId, StringComparison.Ordinal))
            throw new ArgumentException("Folder name does not match conflict collectionId");

        lock (app.Db.Gate)
        {
            var overrides = ReadOverridesLocked();
            overrides[collectionId] = new JsonObject
            {
                ["name"] = name,
                ["folderIdentity"] = folder.Identity,
            };
            SaveOverridesLocked(overrides);
            var unbound = ReadUnboundIdentitiesLocked();
            if (unbound.Remove(folder.Identity)) SaveUnboundIdentitiesLocked(unbound);
        }

        app.LanSync?.InvalidateReferenceCache();
        ReconcileLocalFolderBindings(triggerSync: true);
        _ = Task.Run(() => app.WindowsReplicas?.SynchronizeCollection(collectionId) ?? Task.CompletedTask);
        NotifyChanged();
        return new JsonObject
        {
            ["collectionId"] = collectionId,
            ["name"] = name,
            ["folderId"] = folder.Id,
            ["localRoot"] = folder.Root,
        };
    }

    public void ClearMeshFolderLocalPath(string collectionId)
    {
        app.WindowsReplicas?.UnbindCollection(collectionId);
        var (bound, _) = ComputeLocalMeshFolders(includeRootIds: true);
        var existing = bound.FirstOrDefault(b => b.CollectionId == collectionId);
        ForgetCollectionProjection(collectionId);

        lock (app.Db.Gate)
        {
            var overrides = ReadOverridesLocked();
            if (overrides.Remove(collectionId)) SaveOverridesLocked(overrides);
            if (existing is not null)
            {
                var unbound = ReadUnboundIdentitiesLocked();
                unbound.Add(existing.FolderIdentity);
                foreach (var dup in existing.ShadowedDuplicates)
                    unbound.Add(dup.Identity);
                SaveUnboundIdentitiesLocked(unbound);
            }

            var bindings = JsonNode.Parse(app.Db.GetValue("group_collection_bindings") ?? "{}")!.AsObject();
            bool removedBinding = false;
            foreach (var key in bindings.Select(p => p.Key).ToArray())
            {
                if (S(bindings[key]) == collectionId)
                {
                    bindings.Remove(key);
                    removedBinding = true;
                }
            }
            if (removedBinding) app.Db.SetValue("group_collection_bindings", bindings.ToJsonString());
        }

        app.LanSync?.InvalidateReferenceCache();
        app.LanSync?.ReconcileRoots();
        ReconcileLocalFolderBindings(triggerSync: true);
        NotifyChanged();
    }

    public JsonArray MeshDevices()
    {
        UpdateSelfDirectoryEntry();
        var (directory, revoked, folderCatalog) = peers.MeshStateSnapshot();
        var peerRows = peers.List().OfType<JsonObject>().ToArray();
        var lanDevices = app.LanSync is not null
            ? app.LanSync.Diagnostics()["devices"]!.AsArray().OfType<JsonObject>().ToArray()
            : [];

        var byId = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var localId = LocalDeviceId;

        JsonArray FoldersForDevice(string deviceId)
        {
            var arr = new JsonArray();
            if (folderCatalog[deviceId] is JsonObject entry && entry["folders"] is JsonArray list)
            {
                foreach (var f in list.OfType<JsonObject>())
                {
                    arr.Add((JsonNode)new JsonObject
                    {
                        ["name"] = S(f["name"]),
                        ["collectionId"] = S(f["collectionId"]),
                        ["rootId"] = S(f["rootId"]),
                        ["available"] = f["available"]?.GetValue<bool>() ?? true,
                    });
                }
            }
            return arr;
        }

        string FormatEndpoints(JsonObject? obj)
        {
            if (obj is null) return "";
            var host = S(obj["host"]);
            var port = obj["port"]?.GetValue<int>() ?? 0;
            if (host.Length > 0 && port > 0) return $"{host}:{port}";
            if (obj["lanEndpoints"] is JsonArray lan && lan.OfType<JsonObject>().FirstOrDefault() is { } first)
                return $"{S(first["host"])}:{first["port"]}";
            if (obj["externalEndpoint"] is JsonObject ext)
                return $"{S(ext["host"])}:{ext["port"]}";
            return "";
        }

        if (localId.Length > 0)
        {
            var selfEntry = BuildSelfDirectoryEntry();
            byId[localId] = new JsonObject
            {
                ["deviceId"] = localId,
                ["shortId"] = localId.Length > 8 ? localId[^8..] : localId,
                ["name"] = LocalDeviceName,
                ["platform"] = "windows",
                ["isSelf"] = true,
                ["source"] = "self",
                ["introducedBy"] = "",
                ["peerId"] = "",
                ["endpoint"] = FormatEndpoints(selfEntry),
                ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["lastSuccess"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["lastError"] = "",
                ["syncEnabled"] = true,
                ["connectable"] = true,
                ["folders"] = FoldersForDevice(localId),
            };
        }

        foreach (var pair in directory)
        {
            var id = pair.Key;
            if (id == localId || revoked[id] is not null || pair.Value is not JsonObject entry) continue;
            var name = S(entry["name"]);
            if (name.Length == 0) name = id[..Math.Min(8, id.Length)];
            var platform = S(entry["platform"]) is "android" or "windows" ? S(entry["platform"]) : "windows";
            byId[id] = new JsonObject
            {
                ["deviceId"] = id,
                ["shortId"] = id.Length > 8 ? id[^8..] : id,
                ["name"] = name,
                ["platform"] = platform,
                ["isSelf"] = false,
                ["source"] = "mesh",
                ["introducedBy"] = S(entry["introducedBy"]),
                ["peerId"] = "",
                ["endpoint"] = FormatEndpoints(entry),
                ["updatedAt"] = N(entry["updatedAt"]),
                ["lastSuccess"] = 0L,
                ["lastError"] = "",
                ["syncEnabled"] = true,
                ["connectable"] = S(entry["pin"]).Length == 64,
                ["folders"] = FoldersForDevice(id),
            };
        }

        foreach (var peer in peerRows)
        {
            var id = S(peer["remoteDeviceId"]);
            if (id.Length == 0) id = S(peer["peerId"]);
            if (id.Length == 0 || id == localId || revoked[id] is not null) continue;
            if (!byId.TryGetValue(id, out var row))
            {
                var name = S(peer["name"]);
                if (name.Length == 0) name = id[..Math.Min(8, id.Length)];
                row = new JsonObject
                {
                    ["deviceId"] = id,
                    ["shortId"] = id.Length > 8 ? id[^8..] : id,
                    ["name"] = name,
                    ["platform"] = S(peer["platform"]) is "android" or "windows" ? S(peer["platform"]) : "windows",
                    ["isSelf"] = false,
                    ["updatedAt"] = N(peer["lastSuccess"]),
                    ["folders"] = FoldersForDevice(id),
                };
                byId[id] = row;
            }
            row["peerId"] = S(peer["peerId"]);
            row["source"] = S(peer["source"]).Length > 0 ? S(peer["source"]) : "paired";
            if (S(peer["introducedBy"]).Length > 0) row["introducedBy"] = S(peer["introducedBy"]);
            var ep = FormatEndpoints(peer);
            if (ep.Length > 0) row["endpoint"] = ep;
            row["syncEnabled"] = peer["syncEnabled"]?.GetValue<bool>() ?? true;
            row["lastSuccess"] = N(peer["lastSuccess"]);
            row["lastError"] = S(peer["lastError"]);
            row["connectable"] = true;
            if (N(peer["lastSuccess"]) > N(row["updatedAt"])) row["updatedAt"] = N(peer["lastSuccess"]);
        }

        foreach (var dev in lanDevices)
        {
            var id = S(dev["id"]);
            if (id.Length == 0 || id == localId || revoked[id] is not null) continue;
            if (!byId.TryGetValue(id, out var row))
            {
                var name = S(dev["name"]);
                if (name.Length == 0) name = id[..Math.Min(8, id.Length)];
                byId[id] = new JsonObject
                {
                    ["deviceId"] = id,
                    ["shortId"] = id.Length > 8 ? id[^8..] : id,
                    ["name"] = name,
                    ["platform"] = "android",
                    ["isSelf"] = false,
                    ["source"] = "paired",
                    ["introducedBy"] = "",
                    ["peerId"] = "",
                    ["endpoint"] = "",
                    ["updatedAt"] = 0L,
                    ["lastSuccess"] = 0L,
                    ["lastError"] = "",
                    ["syncEnabled"] = true,
                    ["connectable"] = false,
                    ["folders"] = FoldersForDevice(id),
                };
            }
            else if (S(row["source"]) == "mesh")
            {
                row["source"] = "paired";
            }
        }

        var nameCounts = byId.Values
            .GroupBy(r => S(r["name"]).Trim().ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var sorted = byId.Values
            .OrderByDescending(r => r["isSelf"]?.GetValue<bool>() == true)
            .ThenByDescending(r => r["connectable"]?.GetValue<bool>() == true)
            .ThenByDescending(r => N(r["updatedAt"]))
            .ThenBy(r => S(r["name"]), StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => S(r["deviceId"]), StringComparer.Ordinal)
            .ToArray();

        var result = new JsonArray();
        foreach (var row in sorted)
        {
            var key = S(row["name"]).Trim().ToLowerInvariant();
            row["isDuplicateName"] = nameCounts.GetValueOrDefault(key, 0) > 1;
            result.Add((JsonNode)row);
        }
        return result;
    }

    public JsonArray MeshFolders()
    {
        var (directory, _, folderCatalog) = peers.MeshStateSnapshot();
        var (localBound, localConflicts) = ComputeLocalMeshFolders(includeRootIds: true);
        var localByCollection = localBound.ToDictionary(b => b.CollectionId, StringComparer.Ordinal);
        var conflictsByCollection = localConflicts.ToDictionary(c => c.CollectionId, StringComparer.Ordinal);
        var disabledLocalByCollection = new Dictionary<string, (long FolderId, string RootPath)>(StringComparer.Ordinal);
        foreach (var lf in LocalFolders().OfType<JsonObject>())
        {
            if (lf["syncEnabled"]?.GetValue<bool>() != false) continue;
            var cid = S(lf["collectionId"]);
            if (cid.Length > 0 && !disabledLocalByCollection.ContainsKey(cid))
                disabledLocalByCollection[cid] = (lf["folderId"]?.GetValue<long>() ?? 0L, S(lf["localRoot"]));
        }

        var aggregated = MeshFolderCatalog.AggregateFolders(folderCatalog, directory, LocalDeviceId, LocalDeviceName, "windows");
        var replicaMappings = app.WindowsReplicas is not null
            ? app.WindowsReplicas.Status()["mappings"]!.AsArray().OfType<JsonObject>()
                .Where(m => S(m["state"]) != "unbound")
                .GroupBy(m => S(m["collectionId"]), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal)
            : new Dictionary<string, JsonObject[]>(StringComparer.Ordinal);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new JsonArray();

        void AddFolderRow(
            string collectionId,
            string name,
            IReadOnlyList<MeshFolderCatalog.DeviceBinding> devices,
            LocalMeshFolder? local,
            LocalNameConflict? nameConflict)
        {
            var mappings = replicaMappings.GetValueOrDefault(collectionId, []);
            var totalConflicts = mappings.Sum(m => N(m["conflicts"]));
            var unresolvedConflicts = mappings.Sum(m => m.ContainsKey("unresolvedConflicts") ? N(m["unresolvedConflicts"]) : N(m["conflicts"]));
            var totalPending = mappings.Sum(m => N(m["pendingTransactions"]));
            var phase = "unassigned";
            var lastError = "";
            if (nameConflict is not null)
            {
                phase = "local_name_conflict";
            }
            else if (local is not null)
            {
                if (!local.Available) phase = "offline";
                else if (mappings.Length == 0) phase = devices.Count > 1 ? "ready" : "local_only";
                else if (mappings.Any(m => S(m["state"]) is "reconciling" or "scanning" or "binding")) phase = "syncing";
                else if (unresolvedConflicts > 0) phase = "conflict";
                else if (totalConflicts > 0) phase = mappings.All(m => S(m["state"]) == "paused") ? "paused" : "syncing";
                else if (mappings.Any(m => S(m["state"]) == "waiting")) phase = "waiting";
                else if (mappings.All(m => S(m["state"]) == "paused")) phase = "paused";
                else phase = "idle";
                lastError = mappings.Select(m => S(m["lastError"])).FirstOrDefault(e => e.Length > 0) ?? "";
            }

            var devArr = new JsonArray();
            foreach (var d in devices)
            {
                devArr.Add((JsonNode)new JsonObject
                {
                    ["deviceId"] = d.DeviceId,
                    ["name"] = d.DeviceName,
                    ["platform"] = d.Platform,
                    ["rootId"] = d.RootId,
                    ["available"] = d.Available,
                    ["isSelf"] = d.IsSelf,
                });
            }

            var conflictPaths = new JsonArray();
            if (nameConflict is not null)
            {
                foreach (var c in nameConflict.Candidates)
                {
                    conflictPaths.Add((JsonNode)new JsonObject
                    {
                        ["folderId"] = c.Id,
                        ["root"] = c.Root,
                        ["available"] = c.Available && Directory.Exists(c.Root),
                    });
                }
            }

            var shadowedPaths = new JsonArray();
            if (local is not null)
            {
                foreach (var s in local.ShadowedDuplicates)
                {
                    shadowedPaths.Add((JsonNode)new JsonObject
                    {
                        ["folderId"] = s.Id,
                        ["root"] = s.Root,
                    });
                }
            }

            var mapArr = new JsonArray(mappings.Select(m => m.DeepClone()).ToArray());

            (long FolderId, string RootPath) disabledMatch = default;
            var hasDisabledMatch = local is null && disabledLocalByCollection.TryGetValue(collectionId, out disabledMatch);
            if (hasDisabledMatch && nameConflict is null) phase = "local_disabled";
            result.Add((JsonNode)new JsonObject
            {
                ["collectionId"] = collectionId,
                ["name"] = name,
                ["localBound"] = local is not null,
                ["localFolderId"] = local?.FolderId ?? (hasDisabledMatch ? disabledMatch.FolderId : 0L),
                ["localRoot"] = local?.RootPath ?? (hasDisabledMatch ? disabledMatch.RootPath : ""),
                ["localRootId"] = local?.RootId ?? "",
                ["localAvailable"] = local?.Available ?? false,
                ["localDisabled"] = hasDisabledMatch,
                ["phase"] = phase,
                ["lastError"] = lastError,
                ["conflicts"] = totalConflicts,
                ["unresolvedConflicts"] = unresolvedConflicts,
                ["pendingTransactions"] = totalPending,
                ["devices"] = devArr,
                ["mappings"] = mapArr,
                ["localNameConflicts"] = conflictPaths,
                ["shadowedDuplicates"] = shadowedPaths,
            });
        }

        foreach (var item in aggregated)
        {
            seen.Add(item.CollectionId);
            localByCollection.TryGetValue(item.CollectionId, out var local);
            conflictsByCollection.TryGetValue(item.CollectionId, out var conflict);
            AddFolderRow(item.CollectionId, item.Name, item.Devices, local, conflict);
        }

        foreach (var conflict in localConflicts)
        {
            if (seen.Add(conflict.CollectionId))
                AddFolderRow(conflict.CollectionId, conflict.Name, [], null, conflict);
        }

        return result;
    }

    internal void SaveCachedPeerRoots(string peerId, JsonArray roots)
    {
        lock (peerRootsGate) cachedPeerRoots[peerId] = roots.DeepClone().AsObjectOrArray();
        NotifyChanged();
    }

    internal void RemoveCachedPeerRoots(string peerId)
    {
        lock (peerRootsGate) cachedPeerRoots.Remove(peerId);
    }

    public async Task<JsonArray> FetchPeerRoots(string peerId, CancellationToken cancellation = default)
    {
        await using var client = CreatePeerClient(peerId);
        var reply = await client.Call("roots", null, cancellation);
        var roots = (reply["roots"] as JsonArray)?.DeepClone().AsArray() ?? new JsonArray();
        SaveCachedPeerRoots(peerId, roots);
        var conn = peers.TryConnection(peerId);
        var remoteDeviceId = S(conn?["remoteDeviceId"]);
        if (remoteDeviceId.Length > 0)
        {
            peers.UpsertFallbackRemoteFolderCatalog(remoteDeviceId, roots, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            app.WindowsReplicas?.ReconcileAutoBindings();
        }
        return roots;
    }

    public JsonArray CachedPeerRoots(string peerId)
    {
        lock (peerRootsGate)
        {
            return cachedPeerRoots.TryGetValue(peerId, out var arr) ? arr.DeepClone().AsArray() : new JsonArray();
        }
    }

    public JsonObject Collections()
    {
        var localRoots = new JsonArray();
        if (app.LanSync is not null)
        {
            var boundIds = LocalBoundFoldersSnapshot().Select(f => f.FolderId).ToHashSet();
            var diag = app.LanSync.Diagnostics();
            foreach (var r in diag["roots"]!.AsArray().OfType<JsonObject>())
            {
                if (r["revoked"]?.GetValue<bool>() == true) continue;
                var fid = r["folderId"]?.GetValue<long>() ?? 0L;
                if (!boundIds.Contains(fid)) continue;
                var rootId = S(r["rootId"]);
                localRoots.Add((JsonNode)new JsonObject
                {
                    ["rootId"] = rootId,
                    ["collectionId"] = CollectionIdForRoot(rootId),
                    ["folderId"] = r["folderId"]?.DeepClone(),
                    ["name"] = r["name"]?.DeepClone(),
                    ["available"] = r["available"]?.DeepClone(),
                });
            }
        }
        var remoteByPeer = new JsonObject();
        lock (peerRootsGate)
        {
            foreach (var (peerId, arr) in cachedPeerRoots)
                remoteByPeer[peerId] = arr.DeepClone();
        }
        lock (app.Db.Gate)
        {
            return new JsonObject
            {
                ["mode"] = "mesh",
                ["meshFolderProtocol"] = MeshFolderCatalog.ProtocolVersion,
                ["localRoots"] = localRoots,
                ["localFolders"] = LocalFolders(),
                ["remoteRoots"] = remoteByPeer,
                ["meshFolders"] = MeshFolders(),
                ["folderCatalog"] = peers.MeshFolderCatalogSnapshot(),
                ["bindings"] = JsonNode.Parse(app.Db.GetValue("group_collection_bindings") ?? "{}"),
            };
        }
    }

    internal JsonObject RequireRemoteRoot(string peerId, string rootIdOrCollectionId)
    {
        lock (peerRootsGate)
        {
            if (cachedPeerRoots.TryGetValue(peerId, out var arr))
            {
                var found = arr.OfType<JsonObject>().FirstOrDefault(r =>
                    S(r["rootId"]) == rootIdOrCollectionId || S(r["collectionId"]) == rootIdOrCollectionId);
                if (found is not null) return found.DeepClone().AsObject();
            }
        }
        var conn = peers.TryConnection(peerId);
        var remoteDeviceId = S(conn?["remoteDeviceId"]);
        if (remoteDeviceId.Length > 0)
        {
            var catalog = peers.MeshFolderCatalogSnapshot();
            if (catalog[remoteDeviceId]?["folders"] is JsonArray folders)
            {
                var match = folders.OfType<JsonObject>().FirstOrDefault(f =>
                    S(f["rootId"]) == rootIdOrCollectionId || S(f["collectionId"]) == rootIdOrCollectionId);
                if (match is not null && MeshFolderCatalog.IsValidRootId(S(match["rootId"])))
                    return match.DeepClone().AsObject();
            }
        }
        throw new GroupSyncException("collection_unavailable");
    }

    internal JsonObject PeerConnection(string peerId) => peers.Connection(peerId);

    internal bool IsPeerSyncEnabled(string peerId)
    {
        var conn = peers.TryConnection(peerId);
        if (conn is null) return false;
        return conn["syncEnabled"]?.GetValue<bool>() ?? true;
    }

    internal JsonObject FolderCatalogSnapshot() => peers.MeshFolderCatalogSnapshot();

    void BindCollectionIdentity(string root, string collection, SyncFeature.GroupContext before, SyncFeature.GroupContext after, bool allowRebind = false)
    {
        var bindings = JsonNode.Parse(app.Db.GetValue("group_collection_bindings") ?? "{}")!.AsObject();
        if (!allowRebind && bindings[root] is not null && S(bindings[root]) != collection)
            throw new GroupSyncException("collection_already_bound");
        if (bindings.Any(p => p.Key != root && S(p.Value) == collection))
            throw new GroupSyncException("collection_already_bound");
        bindings[root] = collection;
        app.Db.SetValue("group_collection_bindings", bindings.ToJsonString());
        var references = before.References
            .Where(p => after.References.TryGetValue(p.Key, out var next) && next != p.Value)
            .ToDictionary(p => p.Value, p => after.References[p.Key], StringComparer.Ordinal);
        var projection = feature!.GroupProjection(after);
        mesh.RebindReferences(reference => references.GetValueOrDefault(reference, reference), projection);
        mesh.Capture(projection);
        mesh.ReapplyCaches(projection, key => CanReplayCache(after, key));
        projectedLibraryVersion = -1;
    }

    internal JsonObject BindReplicaIdentity(long folderId, string collection, bool allowRebind = false)
    {
        EnsureMeshInitialized();
        var before = feature!.PrepareGroupContext(Bindings());
        CaptureLocal();
        var root = app.LanSync.EnsureRootIdentity(folderId);
        var existing = Bindings();
        if (existing.TryGetValue(root, out var boundCollection) && boundCollection == collection)
            return new JsonObject { ["localRootId"] = root, ["collectionId"] = collection };
        var prospective = existing.ToDictionary(p => p.Key, p => p.Value);
        prospective[root] = collection;
        var after = feature.PrepareGroupContext(prospective);
        return Frame(() =>
        {
            BindCollectionIdentity(root, collection, before, after, allowRebind);
            return new JsonObject { ["localRootId"] = root, ["collectionId"] = collection };
        }, initialContext: before, resultingContext: after);
    }
}

file static class JsonArrayExtensions
{
    public static JsonArray AsObjectOrArray(this JsonNode node) => node.AsArray();
}
