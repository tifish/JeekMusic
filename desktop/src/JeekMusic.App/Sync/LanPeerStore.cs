using System.Text;
using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;
using JeekTools.Sync;
using JeekMusic.Infrastructure;
using JeekMusic.Platform;

namespace JeekMusic.Sync;

/// <summary>
/// Device-local credentials and mesh trust state (meshKey, acceptedKeys, directory, revoked tombstones).
/// Tokens and mesh keys are DPAPI-protected at rest and never exposed in diagnostics or MCP output.
/// </summary>
internal sealed class LanPeerStore
{
    private const string DpapiPrefix = "dpapi:";
    private static readonly byte[] TokenEntropy = Encoding.UTF8.GetBytes("JeekMusic.LanPeerStore.Token.v1");

    readonly Lock gate = new();
    readonly string path;
    readonly Dictionary<string, string> _secretCache = new(StringComparer.Ordinal);
    JsonObject? _cachedState;
    long _cachedWriteTicks;
    long _cachedLength = -1;

    public LanPeerStore() : this(Path.Combine(AppPaths.DataDir, "sync-peers.json")) { }
    internal LanPeerStore(string storePath) { path = storePath; }

    static string S(JsonNode? node) => node?.GetValue<string>() ?? "";
    static long N(JsonNode? node) => SyncMerge.Number(node);

    static string ProtectSecret(string secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return secret;
        return DpapiPrefix + Convert.ToBase64String(Win32.ProtectCurrentUser(Encoding.UTF8.GetBytes(secret), TokenEntropy));
    }

    string UnprotectSecret(string stored)
    {
        if (!stored.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return stored;
        if (_secretCache.TryGetValue(stored, out var cached)) return cached;
        var cipher = Convert.FromBase64String(stored[DpapiPrefix.Length..]);
        var plain = Encoding.UTF8.GetString(Win32.UnprotectCurrentUser(cipher, TokenEntropy));
        if (_secretCache.Count >= 64) _secretCache.Clear();
        _secretCache[stored] = plain;
        return plain;
    }

    static JsonObject ProtectPeerForDisk(JsonObject connection)
    {
        var copy = connection.DeepClone().AsObject();
        if (copy["token"] is JsonValue v && v.TryGetValue<string>(out var token) && !string.IsNullOrEmpty(token))
            copy["token"] = ProtectSecret(token);
        return copy;
    }

    JsonObject UnprotectPeerFromDisk(JsonObject stored)
    {
        var copy = stored.DeepClone().AsObject();
        if (copy["token"] is JsonValue v && v.TryGetValue<string>(out var token) && !string.IsNullOrEmpty(token))
            copy["token"] = UnprotectSecret(token);
        return copy;
    }

    void Write(JsonObject state)
    {
        var temporary = path + ".tmp";
        var bytes = Encoding.UTF8.GetBytes(state.ToJsonString());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            file.Write(bytes);
            file.Flush(true);
        }
        if (!File.ReadAllBytes(temporary).AsSpan().SequenceEqual(bytes)) throw new IOException("PC settings verification failed");
        if (File.Exists(path)) File.Replace(temporary, path, path + ".prev");
        else File.Move(temporary, path);
        var info = new FileInfo(path);
        _cachedState = state.DeepClone().AsObject();
        _cachedWriteTicks = info.LastWriteTimeUtc.Ticks;
        _cachedLength = info.Length;
    }

    JsonObject Read()
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            _cachedState = null;
            _cachedLength = -1;
            var empty = new JsonObject { ["peers"] = new JsonObject(), ["mesh"] = new JsonObject() };
            return empty;
        }
        if (_cachedState is not null && _cachedWriteTicks == info.LastWriteTimeUtc.Ticks && _cachedLength == info.Length)
            return _cachedState.DeepClone().AsObject();
        var state = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        state["peers"] ??= new JsonObject();
        state["mesh"] ??= new JsonObject();
        _cachedState = state.DeepClone().AsObject();
        _cachedWriteTicks = info.LastWriteTimeUtc.Ticks;
        _cachedLength = info.Length;
        return state;
    }

    static JsonObject EnsureMeshLocked(JsonObject state, out bool mutated)
    {
        mutated = false;
        var mesh = state["mesh"] as JsonObject;
        if (mesh is null) { mesh = new JsonObject(); state["mesh"] = mesh; mutated = true; }
        if (!MeshTrust.IsValidHex32(S(mesh["meshId"])))
        {
            mesh["meshId"] = MeshTrust.GenerateIdHex();
            mutated = true;
        }
        var storedKey = S(mesh["meshKey"]);
        if (storedKey.Length == 0)
        {
            mesh["meshKey"] = ProtectSecret(MeshTrust.GenerateKeyHex());
            mutated = true;
        }
        else if (!storedKey.StartsWith(DpapiPrefix, StringComparison.Ordinal) && MeshTrust.IsValidHex64(storedKey))
        {
            mesh["meshKey"] = ProtectSecret(storedKey);
            mutated = true;
        }
        if (mesh["acceptedKeys"] is not JsonArray) { mesh["acceptedKeys"] = new JsonArray(); mutated = true; }
        if (mesh["directory"] is not JsonObject) { mesh["directory"] = new JsonObject(); mutated = true; }
        if (mesh["revoked"] is not JsonObject) { mesh["revoked"] = new JsonObject(); mutated = true; }
        if (mesh["folderCatalog"] is not JsonObject) { mesh["folderCatalog"] = new JsonObject(); mutated = true; }
        if (N(mesh["folderSyncMigration"]) < 1)
        {
            mesh["folderSyncMigration"] = 1;
            if (state["peers"] is JsonObject peers)
            {
                foreach (var pair in peers)
                {
                    if (pair.Value is not JsonObject peer) continue;
                    if (S(peer["source"]) == "mesh" && peer["syncEnabledExplicit"]?.GetValue<bool>() != true)
                        peer["syncEnabled"] = true;
                }
            }
            mutated = true;
        }
        return mesh;
    }

    public (string MeshId, string MeshKey, IReadOnlyList<string> AllKeys) MeshIdentity()
    {
        lock (gate)
        {
            var state = Read();
            var mesh = EnsureMeshLocked(state, out var mutated);
            if (mutated) Write(state);
            var meshId = S(mesh["meshId"]);
            var primary = UnprotectSecret(S(mesh["meshKey"]));
            var keys = new List<string> { primary };
            foreach (var item in mesh["acceptedKeys"]!.AsArray())
            {
                var k = UnprotectSecret(S(item));
                if (MeshTrust.IsValidHex64(k) && !keys.Contains(k, StringComparer.Ordinal)) keys.Add(k);
            }
            return (meshId, primary, keys);
        }
    }

    public void AdoptMeshKey(string meshId, string meshKey)
    {
        if (!MeshTrust.IsValidHex32(meshId) || !MeshTrust.IsValidHex64(meshKey)) return;
        lock (gate)
        {
            var state = Read();
            var mesh = EnsureMeshLocked(state, out _);
            var currentKey = UnprotectSecret(S(mesh["meshKey"]));
            var accepted = mesh["acceptedKeys"]!.AsArray()
                .Select(n => UnprotectSecret(S(n)))
                .Where(MeshTrust.IsValidHex64)
                .ToList();
            if (!string.Equals(currentKey, meshKey, StringComparison.Ordinal))
            {
                if (MeshTrust.IsValidHex64(currentKey) && !accepted.Contains(currentKey, StringComparer.Ordinal))
                    accepted.Insert(0, currentKey);
                accepted.RemoveAll(k => string.Equals(k, meshKey, StringComparison.Ordinal));
                if (accepted.Count > MeshTrust.MaxAcceptedKeys) accepted = accepted.Take(MeshTrust.MaxAcceptedKeys).ToList();
                mesh["meshKey"] = ProtectSecret(meshKey);
                mesh["acceptedKeys"] = new JsonArray(accepted.Select(k => (JsonNode?)JsonValue.Create(ProtectSecret(k))).ToArray());
            }
            mesh["meshId"] = meshId;
            Write(state);
        }
    }

    public (JsonObject Directory, JsonObject Revoked) MeshDirectorySnapshot()
    {
        lock (gate)
        {
            var state = Read();
            var mesh = EnsureMeshLocked(state, out var mutated);
            if (mutated) Write(state);
            return (mesh["directory"]!.DeepClone().AsObject(), mesh["revoked"]!.DeepClone().AsObject());
        }
    }

    public JsonObject MeshFolderCatalogSnapshot()
    {
        lock (gate)
        {
            var state = Read();
            var mesh = EnsureMeshLocked(state, out var mutated);
            if (mutated) Write(state);
            return mesh["folderCatalog"]!.DeepClone().AsObject();
        }
    }

    public (JsonObject Directory, JsonObject Revoked, JsonObject FolderCatalog) MeshStateSnapshot()
    {
        lock (gate)
        {
            var state = Read();
            var mesh = EnsureMeshLocked(state, out var mutated);
            if (mutated) Write(state);
            return (
                mesh["directory"]!.DeepClone().AsObject(),
                mesh["revoked"]!.DeepClone().AsObject(),
                mesh["folderCatalog"]!.DeepClone().AsObject());
        }
    }

    public bool UpsertLocalFolderCatalog(string localDeviceId, JsonArray folders, long nowMs)
    {
        if (!MeshTrust.IsValidDeviceId(localDeviceId)) return false;
        lock (gate)
        {
            var state = Read();
            var mesh = EnsureMeshLocked(state, out _);
            var catalog = mesh["folderCatalog"]!.AsObject();
            var existing = catalog[localDeviceId] as JsonObject;
            var candidate = MeshFolderCatalog.SanitizeDeviceFolders(new JsonObject
            {
                ["updatedAt"] = nowMs,
                ["folders"] = folders.DeepClone(),
            }, nowMs + MeshFolderCatalog.MaxFutureSkewMs);
            var existingFoldersJson = existing?["folders"]?.ToJsonString();
            var nextFoldersJson = candidate["folders"]!.ToJsonString();
            if (existing is not null && string.Equals(existingFoldersJson, nextFoldersJson, StringComparison.Ordinal))
                return false;
            var prevTs = existing is not null ? N(existing["updatedAt"]) : 0L;
            candidate["updatedAt"] = Math.Max(nowMs, prevTs + 1);
            catalog[localDeviceId] = candidate;
            Write(state);
            return true;
        }
    }

    public bool UpsertFallbackRemoteFolderCatalog(string remoteDeviceId, JsonArray roots, long nowMs)
    {
        if (!MeshTrust.IsValidDeviceId(remoteDeviceId)) return false;
        lock (gate)
        {
            var state = Read();
            var mesh = EnsureMeshLocked(state, out _);
            if (mesh["revoked"]!.AsObject()[remoteDeviceId] is not null) return false;
            var catalog = mesh["folderCatalog"]!.AsObject();
            var existing = catalog[remoteDeviceId] as JsonObject;
            var folders = new JsonArray();
            foreach (var r in roots.OfType<JsonObject>())
            {
                if (r["revoked"]?.GetValue<bool>() == true) continue;
                var name = S(r["name"]);
                if (!MeshFolderCatalog.TryNormalizeName(name, out var validName)) continue;
                folders.Add((JsonNode)new JsonObject
                {
                    ["name"] = validName,
                    ["collectionId"] = MeshFolderCatalog.CollectionIdForName(validName),
                    ["rootId"] = S(r["rootId"]),
                    ["available"] = r["available"]?.GetValue<bool>() ?? true,
                });
            }
            var candidate = MeshFolderCatalog.SanitizeDeviceFolders(new JsonObject
            {
                ["updatedAt"] = nowMs,
                ["folders"] = folders,
            }, nowMs + MeshFolderCatalog.MaxFutureSkewMs);
            if (existing is not null && string.Equals(existing["folders"]?.ToJsonString(), candidate["folders"]!.ToJsonString(), StringComparison.Ordinal))
                return false;
            var prevTs = existing is not null ? N(existing["updatedAt"]) : 0L;
            candidate["updatedAt"] = Math.Max(nowMs, prevTs + 1);
            catalog[remoteDeviceId] = candidate;
            Write(state);
            return true;
        }
    }

    public void UpsertDirectoryEntry(JsonObject entry)
    {
        var deviceId = S(entry["deviceId"]);
        if (!MeshTrust.IsValidDeviceId(deviceId)) return;
        lock (gate)
        {
            var state = Read();
            var mesh = EnsureMeshLocked(state, out _);
            var dir = mesh["directory"]!.AsObject();
            dir[deviceId] = MeshTrust.SanitizeEntry(deviceId, entry);
            Write(state);
        }
    }

    public void RecordRevocation(string deviceId, long timestampMs)
    {
        if (!MeshTrust.IsValidDeviceId(deviceId)) return;
        lock (gate)
        {
            var state = Read();
            var mesh = EnsureMeshLocked(state, out _);
            var dir = mesh["directory"]!.AsObject();
            var existingUpdatedAt = dir[deviceId] is JsonObject existingDir ? N(existingDir["updatedAt"]) : 0L;
            var revoked = mesh["revoked"]!.AsObject();
            var old = revoked[deviceId] is { } v ? N(v) : 0L;
            var effectiveTs = Math.Max(timestampMs, existingUpdatedAt + 1);
            if (effectiveTs > old) revoked[deviceId] = effectiveTs;
            dir.Remove(deviceId);
            mesh["folderCatalog"]!.AsObject().Remove(deviceId);
            var peers = state["peers"]!.AsObject();
            foreach (var key in peers.Where(p => S(p.Value?["remoteDeviceId"]) == deviceId || p.Key == deviceId).Select(p => p.Key).ToArray())
                peers.Remove(key);
            Write(state);
        }
    }

    public void ClearRevocation(string deviceId)
    {
        if (!MeshTrust.IsValidDeviceId(deviceId)) return;
        lock (gate)
        {
            var state = Read();
            var mesh = EnsureMeshLocked(state, out _);
            if (mesh["revoked"]!.AsObject().Remove(deviceId)) Write(state);
        }
    }

    public bool IsRevoked(string deviceId)
    {
        if (!MeshTrust.IsValidDeviceId(deviceId)) return false;
        lock (gate)
        {
            var state = Read();
            var mesh = EnsureMeshLocked(state, out var mutated);
            if (mutated) Write(state);
            return mesh["revoked"]!.AsObject()[deviceId] is not null;
        }
    }

    public IReadOnlyList<string> MergeMeshDirectory(
        JsonObject? remoteDirectory,
        JsonObject? remoteRevoked,
        string localDeviceId,
        string introducerName,
        string localPin,
        JsonObject? remoteFolderCatalog = null)
    {
        lock (gate)
        {
            var state = Read();
            var mesh = EnsureMeshLocked(state, out _);
            var merged = MeshTrust.MergeDirectory(
                mesh["directory"]!.AsObject(),
                mesh["revoked"]!.AsObject(),
                remoteDirectory,
                remoteRevoked,
                localDeviceId,
                introducerName);
            mesh["directory"] = merged.Directory;
            mesh["revoked"] = merged.Revoked;
            mesh["folderCatalog"] = MeshFolderCatalog.MergeCatalog(
                mesh["folderCatalog"]!.AsObject(),
                remoteFolderCatalog,
                merged.Revoked,
                localDeviceId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

            var peers = state["peers"]!.AsObject();
            foreach (var revokedId in merged.NewlyRevokedDeviceIds)
            {
                foreach (var key in peers.Where(p => S(p.Value?["remoteDeviceId"]) == revokedId || p.Key == revokedId).Select(p => p.Key).ToArray())
                    peers.Remove(key);
            }

            foreach (var discovered in merged.DiscoveredConnectablePeers)
            {
                var pin = S(discovered["pin"]);
                if (pin.Length == 0 || string.Equals(pin, localPin, StringComparison.OrdinalIgnoreCase)) continue;
                UpsertPeerFromDirectoryLocked(peers, discovered, localDeviceId, defaultSyncEnabled: true, source: "mesh", introducerName: S(discovered["introducedBy"]).Length > 0 ? S(discovered["introducedBy"]) : introducerName);
            }

            Write(state);
            return merged.NewlyRevokedDeviceIds;
        }
    }

    string UpsertPeerFromDirectoryLocked(
        JsonObject peers,
        JsonObject entry,
        string localDeviceId,
        bool defaultSyncEnabled,
        string source,
        string introducerName)
    {
        var pin = S(entry["pin"]);
        var remoteDeviceId = S(entry["deviceId"]);
        var existing = peers.FirstOrDefault(p =>
            (pin.Length > 0 && string.Equals(S(p.Value?["pin"]), pin, StringComparison.OrdinalIgnoreCase)) ||
            (remoteDeviceId.Length > 0 && string.Equals(S(p.Value?["remoteDeviceId"]), remoteDeviceId, StringComparison.Ordinal)));
        if (existing.Key is null && peers.Count >= 32) return "";
        var peerId = existing.Key ?? (pin.Length == 64 ? pin : Guid.NewGuid().ToString("N"));
        var merged = existing.Value is JsonObject obj ? UnprotectPeerFromDisk(obj) : new JsonObject();
        var isNew = existing.Key is null;

        merged["deviceId"] = localDeviceId;
        if (remoteDeviceId.Length > 0) merged["remoteDeviceId"] = remoteDeviceId;
        if (pin.Length == 64) merged["pin"] = pin;
        var name = S(entry["name"]);
        if (name.Length > 0) merged["name"] = name;
        merged["platform"] = S(entry["platform"]).Length > 0 ? S(entry["platform"]) : "windows";
        merged["authorized"] = true;
        if (isNew)
        {
            merged["source"] = source;
            if (introducerName.Length > 0) merged["introducedBy"] = introducerName;
            merged["syncEnabled"] = defaultSyncEnabled;
        }
        else if (source == "paired")
        {
            merged["source"] = "paired";
            if (defaultSyncEnabled) merged["syncEnabled"] = true;
        }

        var lan = entry["lanEndpoints"] as JsonArray;
        if (lan is { Count: > 0 })
        {
            merged["lanEndpoints"] = lan.DeepClone();
            if (S(merged["host"]).Length == 0 && lan[0] is JsonObject first)
            {
                merged["host"] = first["host"]!.DeepClone();
                merged["port"] = first["port"]!.DeepClone();
            }
        }
        if (entry["externalEndpoint"] is JsonObject ext && MeshTrust.IsValidEndpoint(ext))
        {
            merged["externalEndpoint"] = ext.DeepClone();
            if (S(merged["host"]).Length == 0)
            {
                merged["host"] = ext["host"]!.DeepClone();
                merged["port"] = ext["port"]!.DeepClone();
            }
        }
        peers[peerId] = ProtectPeerForDisk(merged);
        return peerId;
    }

    public string UpsertConnectablePeer(JsonObject entry, string localDeviceId, bool defaultSyncEnabled, string source, string introducerName)
    {
        lock (gate)
        {
            var state = Read();
            var peers = state["peers"]!.AsObject();
            var peerId = UpsertPeerFromDirectoryLocked(peers, entry, localDeviceId, defaultSyncEnabled, source, introducerName);
            if (peerId.Length > 0) Write(state);
            return peerId;
        }
    }

    public JsonObject Connection(string peerId)
    {
        lock (gate)
        {
            var entry = Read()["peers"]?[peerId] as JsonObject ?? throw new ArgumentException("Unknown PC connection");
            return UnprotectPeerFromDisk(entry);
        }
    }

    public JsonObject? TryConnection(string peerId)
    {
        lock (gate)
        {
            return Read()["peers"]?[peerId] is JsonObject entry ? UnprotectPeerFromDisk(entry) : null;
        }
    }

    public JsonArray List()
    {
        lock (gate)
        {
            var state = Read();
            var peers = state["peers"]!.AsObject();
            var items = new JsonArray();
            foreach (var p in peers)
            {
                if (p.Value is not JsonObject obj) continue;
                var syncEnabled = obj["syncEnabled"]?.GetValue<bool>() ?? true;
                items.Add((JsonNode)new JsonObject
                {
                    ["peerId"] = p.Key,
                    ["remoteDeviceId"] = obj["remoteDeviceId"]?.DeepClone(),
                    ["host"] = obj["host"]?.DeepClone(),
                    ["port"] = obj["port"]?.DeepClone(),
                    ["name"] = obj["name"]?.DeepClone(),
                    ["platform"] = obj["platform"]?.DeepClone() ?? "windows",
                    ["source"] = S(obj["source"]).Length > 0 ? S(obj["source"]) : "paired",
                    ["introducedBy"] = obj["introducedBy"]?.DeepClone(),
                    ["authorized"] = obj["authorized"]?.GetValue<bool>() ?? true,
                    ["hasToken"] = S(obj["token"]).Length > 0,
                    ["syncEnabled"] = syncEnabled,
                    ["lanEndpoints"] = obj["lanEndpoints"]?.DeepClone() ?? new JsonArray(),
                    ["externalEndpoint"] = obj["externalEndpoint"]?.DeepClone(),
                    ["lastError"] = S(obj["lastError"]),
                    ["lastSuccess"] = N(obj["lastSuccess"]),
                });
            }
            return items;
        }
    }

    public IReadOnlyList<string> SyncEnabledPeerIds()
    {
        lock (gate)
        {
            var state = Read();
            var mesh = EnsureMeshLocked(state, out var mutated);
            if (mutated) Write(state);
            var peers = state["peers"]!.AsObject();
            return peers
                .Where(p => p.Value is JsonObject obj && (obj["syncEnabled"]?.GetValue<bool>() ?? true))
                .Select(p => p.Key)
                .ToArray();
        }
    }

    public void SetSyncEnabled(string peerId, bool enabled)
    {
        lock (gate)
        {
            var state = Read();
            var peers = state["peers"]!.AsObject();
            if (peers[peerId] is not JsonObject entry) throw new ArgumentException("Unknown PC connection");
            entry["syncEnabled"] = enabled;
            entry["syncEnabledExplicit"] = true;
            Write(state);
        }
    }

    public void UpdatePeerCredentials(
        string peerId,
        string token,
        string? remoteDeviceId,
        string? name,
        string? activeHost,
        int? activePort,
        JsonArray? lanEndpoints,
        JsonObject? externalEndpoint)
    {
        lock (gate)
        {
            var state = Read();
            var peers = state["peers"]!.AsObject();
            if (peers[peerId] is not JsonObject stored) return;
            var obj = UnprotectPeerFromDisk(stored);
            if (!string.IsNullOrEmpty(token)) obj["token"] = token;
            if (!string.IsNullOrEmpty(remoteDeviceId)) obj["remoteDeviceId"] = remoteDeviceId;
            if (!string.IsNullOrEmpty(name)) obj["name"] = name;
            if (!string.IsNullOrEmpty(activeHost) && activePort is >= 1 and <= 65535)
            {
                obj["host"] = activeHost;
                obj["port"] = activePort.Value;
            }
            if (lanEndpoints is { Count: > 0 }) obj["lanEndpoints"] = lanEndpoints.DeepClone();
            if (externalEndpoint is not null && MeshTrust.IsValidEndpoint(externalEndpoint))
                obj["externalEndpoint"] = externalEndpoint.DeepClone();
            obj["authorized"] = true;
            peers[peerId] = ProtectPeerForDisk(obj);
            Write(state);
        }
    }

    public void UpdatePeerOutcome(string peerId, string lastError, long? lastSuccess)
    {
        lock (gate)
        {
            var state = Read();
            var peers = state["peers"]!.AsObject();
            if (peers[peerId] is not JsonObject stored) return;
            stored["lastError"] = lastError;
            if (lastSuccess is { } ts) stored["lastSuccess"] = ts;
            Write(state);
        }
    }

    public void Save(string peerId, JsonObject connection)
    {
        lock (gate)
        {
            var state = Read();
            var peers = state["peers"]!.AsObject();
            if (!peers.ContainsKey(peerId) && peers.Count >= 32) throw new ArgumentException("PC connection limit reached");
            peers[peerId] = ProtectPeerForDisk(connection);
            Write(state);
        }
    }

    public string SavePaired(JsonObject connection)
    {
        lock (gate)
        {
            var state = Read();
            var entries = state["peers"]!.AsObject();
            var pin = S(connection["pin"]);
            var existing = entries.FirstOrDefault(p => S(p.Value?["pin"]) == pin && pin.Length > 0);
            var peer = existing.Key ?? (pin.Length == 64 ? pin : Guid.NewGuid().ToString("N"));
            var merged = existing.Value is JsonObject obj ? UnprotectPeerFromDisk(obj) : new JsonObject();
            foreach (var pair in connection) merged[pair.Key] = pair.Value?.DeepClone();
            merged["source"] = "paired";
            merged["authorized"] = true;
            merged["syncEnabled"] ??= true;
            if (existing.Key is null) merged["syncEnabled"] = true;
            entries[peer] = ProtectPeerForDisk(merged);
            Write(state);
            return peer;
        }
    }

    public void Forget(string peerId)
    {
        lock (gate)
        {
            var state = Read();
            state["peers"]!.AsObject().Remove(peerId);
            Write(state);
        }
    }

    public static (JsonObject Connection, string Invitation) Invitation(string value, string actorId)
    {
        static ArgumentException Invalid() => new("Invalid PC invitation");
        if (value.Length is < 1 or > 450 || value.Any(c => c <= ' ' || c >= '\u007f') || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "jeeklan" || uri.Port is < 1 or > 65535 || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0) throw Invalid();
        if (uri.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.Dns) || uri.Host.Length > 253) throw Invalid();
        var parts = uri.AbsolutePath.Split('/');
        if (parts.Length != 3 || parts.Skip(1).Any(p => p.Length != 64 || p.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))) throw Invalid();
        return (new() { ["host"] = uri.Host, ["port"] = uri.Port, ["pin"] = parts[1], ["deviceId"] = actorId }, parts[2]);
    }
}
