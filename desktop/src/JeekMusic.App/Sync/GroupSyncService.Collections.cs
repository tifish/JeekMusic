using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;

namespace JeekMusic.Sync;

/// <summary>
/// Peer-to-peer shared music folder (collection) identity and remote root discovery.
/// Every PC automatically shares its registered library folders with a stable collectionId
/// (defaulting to its rootId, or adopting the shared collectionId when bound to a peer's folder).
/// </summary>
public sealed partial class GroupSyncService
{
    readonly Lock peerRootsGate = new();
    readonly Dictionary<string, JsonArray> cachedPeerRoots = new(StringComparer.Ordinal);

    internal Microsoft.Win32.SafeHandles.SafeFileHandle? PinCollectionRoot(string rootId, string path) => null;

    internal string CollectionIdForRoot(string rootId)
    {
        lock (app.Db.Gate)
        {
            var bindings = Bindings();
            return bindings.GetValueOrDefault(rootId, rootId);
        }
    }

    internal string? CollectionForRoot(string rootId) => CollectionIdForRoot(rootId);
    internal string? CollectionNameForRoot(string rootId) => null;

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
            var diag = app.LanSync.Diagnostics();
            foreach (var r in diag["roots"]!.AsArray().OfType<JsonObject>())
            {
                if (r["revoked"]?.GetValue<bool>() == true) continue;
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
                ["localRoots"] = localRoots,
                ["remoteRoots"] = remoteByPeer,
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
        throw new GroupSyncException("collection_unavailable");
    }

    internal JsonObject PeerConnection(string peerId) => peers.Connection(peerId);

    internal bool IsPeerSyncEnabled(string peerId)
    {
        var conn = peers.TryConnection(peerId);
        if (conn is null) return false;
        return conn["syncEnabled"]?.GetValue<bool>() ?? (S(conn["source"]) != "mesh");
    }

    void BindCollectionIdentity(string root, string collection, SyncFeature.GroupContext before, SyncFeature.GroupContext after)
    {
        var bindings = JsonNode.Parse(app.Db.GetValue("group_collection_bindings") ?? "{}")!.AsObject();
        if (bindings[root] is not null && S(bindings[root]) != collection)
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

    internal JsonObject BindReplicaIdentity(long folderId, string collection)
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
            BindCollectionIdentity(root, collection, before, after);
            return new JsonObject { ["localRootId"] = root, ["collectionId"] = collection };
        }, initialContext: before, resultingContext: after);
    }
}

file static class JsonArrayExtensions
{
    public static JsonArray AsObjectOrArray(this JsonNode node) => node.AsArray();
}
