using System.Security.Cryptography;
using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;
using JeekMusic.Covers;
using JeekMusic.Library;

namespace JeekMusic.Sync;

public sealed partial class SyncFeature
{
    // Choices use the local volume identity on disk. Only a mapped collection and a
    // directory relative to its root may enter the mesh, including for the root itself.
    bool ProjectFolderCovers(GroupContext context, Dictionary<string, GroupSeed>? output)
    {
        const string pending = "folder-pending";
        var rows = _app.Library.SyncRows;
        var local = new Dictionary<string, string>();
        if (output is not null)
        {
            using var cmd = _app.Db.Command("SELECT key,value FROM kv WHERE key GLOB 'folder-cover:folder:*' AND value IS NOT NULL");
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) local.Add(reader.GetString(0), reader.GetString(1));
        }
        var hasPending = rows.Count(pending) != 0;
        if (local.Count == 0 && !hasPending) return false;
        var changed = false;
        void Visit(DirNode node, string prefix)
        {
            var key = prefix + node.Dir.Replace('\\', '/');
            if (!GroupUserData.ValidFolderKey(key)) return;
            var id = CoverService.FolderKey(node);
            if (hasPending && rows.Read(pending, key) is { } received)
            {
                // A previously unmapped choice can be resolved after a later scan.
                if (!local.ContainsKey(id))
                {
                    _app.Db.SetValue(id, received.Length == 0 ? "" : "mesh:" + received);
                    changed = true;
                }
                rows.Delete(pending, key);
            }
            if (output is not null && local.TryGetValue(id, out var choice))
            {
                if (choice.Length == 0) output[key] = new(null);
                else if (choice.StartsWith("mesh:", StringComparison.Ordinal)) output[key] = new(choice[5..]);
                else if (choice.StartsWith("image:", StringComparison.Ordinal))
                    output[key] = new(CoverService.FolderPayload("", choice[6..]));
                else if (_app.Library.ByKey(choice) is { } song && song.FolderId == node.Folder.Id &&
                    song.Dir.StartsWith(node.Dir, StringComparison.OrdinalIgnoreCase) &&
                    GroupUserData.IsCoverReference(key[GroupUserData.FolderCoverPrefix.Length..] + CoverService.RelativeSong(node, song)) &&
                    _app.CoverArt.FolderThumbnailAsync(node, song).GetAwaiter().GetResult() is { } thumbnail)
                {
                    var payload = CoverService.FolderPayload(CoverService.RelativeSong(node, song), thumbnail);
                    _app.Db.SetValue(id, "mesh:" + payload);
                    output[key] = new(payload);
                }
            }
            foreach (var child in node.Children) Visit(child, prefix);
        }
        foreach (var root in _app.Library.Snapshot.Roots)
            if (context.FolderRoots?.GetValueOrDefault(root.Folder.Id) is { } prefix)
                Visit(root, prefix);
        return changed;
    }
}

public sealed partial class GroupSyncService
{
    // Automatic art is a derived preview, never a competing manual edit. Use the
    // same candidates and thumbnail cache as the desktop even for partial replicas.
    JsonObject AutomaticFolderArt(JsonObject request, Action<Action> authorization)
    {
        var rootId = S(request["rootId"]);
        var input = request["items"] as JsonArray;
        if (input is null || input.Count > 24) throw new GroupSyncException("invalid_contract");
        var snapshot = app.Library.Snapshot;
        var root = snapshot.Roots.SingleOrDefault(r => r.Folder.Available &&
            app.LanSync.Reference(r.Folder.Id, "") == "root:" + rootId + "/");
        var items = new JsonArray();
        var images = new JsonObject();
        if (root is not null && CollectionIdForRoot(rootId) == S(request["collectionId"]))
        {
            foreach (var item in input)
            {
                var path = S(item?["path"]);
                if (!GroupUserData.ValidFolderKey("folder-cover:collection:" + rootId + "/" + path) ||
                    snapshot.Node(root.Folder.Id, path.Replace('/', '\\')) is not { } node ||
                    node.Dir.Replace('\\', '/') != path) continue;
                var image = app.CoverArt.FolderThumbnailAsync(node).GetAwaiter().GetResult();
                var hash = image is null ? "" : Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(image)));
                items.Add((JsonNode)new JsonObject { ["path"] = path, ["hash"] = hash });
                if (image is not null && hash != S(item?["hash"])) images[hash] = image;
            }
        }
        authorization(() => { });
        return new JsonObject { ["items"] = items, ["images"] = images };
    }
}
