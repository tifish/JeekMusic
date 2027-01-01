using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless;
using JeekMusic.Automation;
using JeekMusic.Core.Sync;
using JeekMusic.Library;
using JeekMusic.Playback;
using JeekMusic.Settings;
using JeekMusic.Sync;

namespace JeekMusic.App.Tests;

[Collection("Avalonia UI")]
public sealed class MeshFolderSyncToggleTests
{
    sealed class TestNode : IDisposable
    {
        public string RootDir { get; }
        public AppServices App { get; }
        public SyncFeature Sync { get; }
        public McpTools Tools { get; }

        public TestNode(string name)
        {
            RootDir = Path.Combine(Path.GetTempPath(), $"jeek-mesh-toggle-{name}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(RootDir);
            var dbPath = Path.Combine(RootDir, "library.db");
            var settingsPath = Path.Combine(RootDir, "settings.json");
            var lanConfigPath = Path.Combine(RootDir, "lan-sync.json");
            var peerStorePath = Path.Combine(RootDir, "sync-peers.json");

            App = new AppServices(
                new SettingsStore(settingsPath),
                new LibraryDb(dbPath),
                source => new PlayerService(source, o => new OutputModeSwitchTests.FakeEngine(o), new OutputModeSwitchTests.FakeEndpointVolume()),
                owner => new LanSyncService(owner, null, lanConfigPath, autoStart: false),
                peerStorePath: peerStorePath);
            Sync = new SyncFeature();
            Sync.AttachForTests(App, $"pc-{name}-{Guid.NewGuid():N}"[..20]);
            Tools = new McpTools(App);
        }

        static int FreeLoopbackPort()
        {
            using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            return ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        }

        public async Task StartLanAsync()
        {
            var port = FreeLoopbackPort();
            App.LanSync.Configure("127.0.0.1", port);
            await App.LanSync.StartAsync(port);
            Assert.True(App.LanSync.Port > 0);
        }

        public void Dispose()
        {
            try { App.LanSync.Stop(); } catch { }
            try { App.Dispose(); } catch { }
            try { if (Directory.Exists(RootDir)) Directory.Delete(RootDir, true); } catch { }
        }
    }

    static void WriteSilentWav(string path, byte fill = 0x11, int sampleCount = 8000)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var dataSize = sampleCount * 2;
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.ASCII);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataSize);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // mono
        bw.Write(8000);     // sample rate
        bw.Write(16000);    // byte rate
        bw.Write((short)2); // block align
        bw.Write((short)16); // bits per sample
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataSize);
        var buf = new byte[dataSize];
        Array.Fill(buf, fill);
        bw.Write(buf);
    }

    static async Task PairNodesAsync(TestNode server, TestNode client)
    {
        var invite = server.App.LanSync.Invite("127.0.0.1");
        await client.App.GroupSync.Pair(invite);
        var reverseInvite = client.App.LanSync.Invite("127.0.0.1");
        await server.App.GroupSync.Pair(reverseInvite);
    }

    static async Task SyncCollectionAndWaitAsync(TestNode node, string collectionId)
    {
        node.App.WindowsReplicas.ReconcileAutoBindings();
        await node.App.WindowsReplicas.SynchronizeCollection(collectionId);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var status = node.App.WindowsReplicas.Status();
            var active = status["mappings"]!.AsArray().OfType<JsonObject>()
                .Where(m => m["collectionId"]?.GetValue<string>() == collectionId && m["state"]?.GetValue<string>() != "unbound")
                .ToArray();
            if (active.Length == 0 || active.All(m => m["state"]?.GetValue<string>() is "idle" or "paused" or "waiting"))
                break;
            await Task.Delay(50);
        }
        await node.App.WindowsReplicas.SynchronizeCollection(collectionId);
        deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var status = node.App.WindowsReplicas.Status();
            var active = status["mappings"]!.AsArray().OfType<JsonObject>()
                .Where(m => m["collectionId"]?.GetValue<string>() == collectionId && m["state"]?.GetValue<string>() != "unbound")
                .ToArray();
            if (active.Length == 0 || active.All(m => m["state"]?.GetValue<string>() is "idle" or "paused" or "waiting"))
                break;
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task UniqueFolderDisabledNeverAppearsInMeshOrPeerCatalogOrMetadata()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(async () =>
        {
            using var nodeA = new TestNode("a");
            using var nodeB = new TestNode("b");
            await nodeA.StartLanAsync();
            await nodeB.StartLanAsync();
            await PairNodesAsync(nodeA, nodeB);

            var sharedDir = Path.Combine(nodeA.RootDir, "Music", "SharedPop");
            var privateDir = Path.Combine(nodeA.RootDir, "Music", "SecretOnlyA");
            WriteSilentWav(Path.Combine(sharedDir, "pop.wav"), 0x22);
            WriteSilentWav(Path.Combine(privateDir, "secret.wav"), 0x33);

            await nodeA.App.Library.AddFolderAsync(sharedDir, replaceChildren: false);
            await nodeA.App.Library.AddFolderAsync(privateDir, replaceChildren: false);

            var foldersA = nodeA.App.Db.Folders();
            var sharedFolder = Assert.Single(foldersA, f => f.DisplayName == "SharedPop");
            var privateFolder = Assert.Single(foldersA, f => f.DisplayName == "SecretOnlyA");

            // Disable sync for unique folder SecretOnlyA before metadata capture & gossip.
            var toggleRes = await nodeA.Tools.CallAsync("sync_collections", new JsonObject
            {
                ["action"] = "set_folder_sync",
                ["folderId"] = privateFolder.Id,
                ["enabled"] = false,
            });
            Assert.False(toggleRes["syncEnabled"]!.GetValue<bool>());
            Assert.False(toggleRes["boundToMesh"]!.GetValue<bool>());

            // Add tag overrides, lyrics offsets, and a playlist containing BOTH tracks on Node A.
            var popTrack = Assert.Single(nodeA.App.Library.Snapshot.Tracks, t => t.FolderId == sharedFolder.Id);
            var secretTrack = Assert.Single(nodeA.App.Library.Snapshot.Tracks, t => t.FolderId == privateFolder.Id);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            nodeA.App.Db.SetTagOverride(popTrack.TrackKey, "MOOD", "SPORT", now);
            nodeA.App.Db.SetLyricsOffset(popTrack.TrackKey, 150, now);
            nodeA.App.Db.SetTagOverride(secretTrack.TrackKey, "MOOD", "RELAX", now);
            nodeA.App.Db.SetLyricsOffset(secretTrack.TrackKey, 999, now);
            var pid = nodeA.App.Db.CreatePlaylist("MixedList", "uid-mixed-1", now);
            nodeA.App.Db.SetPlaylistItems(pid, [(popTrack.TrackKey, null), (secretTrack.TrackKey, null)], now, "MixedList");

            nodeA.App.GroupSync.ReconcileLocalFolderBindings(triggerSync: false);
            nodeA.App.GroupSync.CaptureLocal();

            // Sync A <-> B over real TLS.
            await nodeB.App.GroupSync.Synchronize();
            await nodeA.App.GroupSync.Synchronize();

            // 1. Node A local state: SecretOnlyA appears in list_folders / LocalFolders with syncEnabled=false,
            //    but is absent from MeshFolders, localRoots, folderCatalog, and LanSync.Reference.
            var mcpFolders = (await nodeA.Tools.CallAsync("list_folders", new JsonObject()))["folders"]!.AsArray();
            var mcpPrivate = Assert.Single(mcpFolders.OfType<JsonObject>(), f => f["id"]!.GetValue<long>() == privateFolder.Id);
            Assert.False(mcpPrivate["syncEnabled"]!.GetValue<bool>());
            Assert.False(mcpPrivate["boundToMesh"]!.GetValue<bool>());

            var mcpShared = Assert.Single(mcpFolders.OfType<JsonObject>(), f => f["id"]!.GetValue<long>() == sharedFolder.Id);
            Assert.True(mcpShared["syncEnabled"]!.GetValue<bool>());
            Assert.True(mcpShared["boundToMesh"]!.GetValue<bool>());

            Assert.Null(nodeA.App.LanSync.Reference(privateFolder.Id, "secret.wav"));
            Assert.NotNull(nodeA.App.LanSync.Reference(sharedFolder.Id, "pop.wav"));

            var colsA = nodeA.App.GroupSync.Collections();
            Assert.DoesNotContain(colsA["meshFolders"]!.AsArray().OfType<JsonObject>(), f => f["name"]!.GetValue<string>() == "SecretOnlyA");
            Assert.DoesNotContain(colsA["localRoots"]!.AsArray().OfType<JsonObject>(), r => r["folderId"]!.GetValue<long>() == privateFolder.Id);
            Assert.DoesNotContain("SecretOnlyA", colsA["folderCatalog"]!.ToJsonString(), StringComparison.OrdinalIgnoreCase);

            // 2. Node B (peer): SecretOnlyA MUST NOT appear in MeshFolders, folderCatalog, FetchPeerRoots, or personal metadata!
            var colsB = nodeB.App.GroupSync.Collections();
            var meshFoldersB = colsB["meshFolders"]!.AsArray().OfType<JsonObject>().ToArray();
            Assert.Single(meshFoldersB);
            Assert.Equal("SharedPop", meshFoldersB[0]["name"]!.GetValue<string>());
            Assert.DoesNotContain("SecretOnlyA", colsB["folderCatalog"]!.ToJsonString(), StringComparison.OrdinalIgnoreCase);

            var peerAOnB = Assert.Single(nodeB.App.GroupSync.Peers().OfType<JsonObject>());
            var liveRootsFromA = await nodeB.App.GroupSync.FetchPeerRoots(peerAOnB["peerId"]!.GetValue<string>());
            Assert.Single(liveRootsFromA);
            Assert.Equal("SharedPop", liveRootsFromA[0]!["name"]!.GetValue<string>());

            var tagsOnB = nodeB.App.Db.TagOverrides();
            Assert.DoesNotContain(tagsOnB, t => t.TrackKey.Contains("secret", StringComparison.OrdinalIgnoreCase) || t.TrackKey.Contains("SecretOnlyA", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(tagsOnB, t => t.TrackKey.Contains("pop.wav", StringComparison.OrdinalIgnoreCase) && t.Value == "SPORT");

            var offsetsOnB = nodeB.App.Db.LyricsOffsets();
            Assert.DoesNotContain(offsetsOnB, o => o.TrackKey.Contains("secret", StringComparison.OrdinalIgnoreCase) || o.OffsetMs == 999);
            Assert.Contains(offsetsOnB, o => o.TrackKey.Contains("pop.wav", StringComparison.OrdinalIgnoreCase) && o.OffsetMs == 150);

            var playlistOnB = Assert.Single(nodeB.App.Db.Playlists(), p => p.Uid == "uid-mixed-1");
            var itemsOnB = nodeB.App.Db.PlaylistItems(playlistOnB.Id);
            Assert.Single(itemsOnB);
            Assert.DoesNotContain(itemsOnB, i => (i.ForeignRef ?? i.TrackKey).Contains("secret", StringComparison.OrdinalIgnoreCase));

            // 3. Node A's local playlist MUST still retain its local unsynced track!
            var itemsOnA = nodeA.App.Db.PlaylistItems(pid);
            Assert.Equal(2, itemsOnA.Count);
            Assert.Contains(itemsOnA, i => i.TrackKey == secretTrack.TrackKey);
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SharedSameNameFolderDisabledIsolatesFilesAndMetadataAndCanReenableCleanly()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(async () =>
        {
            using var nodeA = new TestNode("same-a");
            using var nodeB = new TestNode("same-b");
            await nodeA.StartLanAsync();
            await nodeB.StartLanAsync();
            await PairNodesAsync(nodeA, nodeB);

            var rockA = Path.Combine(nodeA.RootDir, "LibA", "Rock");
            var rockB = Path.Combine(nodeB.RootDir, "LibB", "Rock");
            var rockCid = MeshFolderCatalog.CollectionIdForName("Rock");
            WriteSilentWav(Path.Combine(rockA, "shared.wav"), 0x44);
            Directory.CreateDirectory(rockB);

            await nodeA.App.Library.AddFolderAsync(rockA, replaceChildren: false);
            await nodeB.App.Library.AddFolderAsync(rockB, replaceChildren: false);
            var folderA = Assert.Single(nodeA.App.Db.Folders(), f => f.DisplayName == "Rock");
            var folderB = Assert.Single(nodeB.App.Db.Folders(), f => f.DisplayName == "Rock");

            // Initial sync ON on both nodes: shared.wav and its metadata propagate A -> B.
            nodeA.App.GroupSync.ReconcileLocalFolderBindings(triggerSync: false);
            nodeB.App.GroupSync.ReconcileLocalFolderBindings(triggerSync: false);
            var sharedTrackA = Assert.Single(nodeA.App.Library.Snapshot.Tracks, t => t.FolderId == folderA.Id);
            var t0 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            nodeA.App.Db.SetTagOverride(sharedTrackA.TrackKey, "MOOD", "SPORT", t0);
            nodeA.App.Db.SetLyricsOffset(sharedTrackA.TrackKey, 300, t0);
            nodeA.App.GroupSync.CaptureLocal();

            await nodeB.App.GroupSync.Synchronize();
            await nodeA.App.GroupSync.Synchronize();
            await SyncCollectionAndWaitAsync(nodeB, rockCid);
            Assert.True(File.Exists(Path.Combine(rockB, "shared.wav")), $"Expected shared.wav on B. Status: {nodeB.App.WindowsReplicas.Status().ToJsonString()}");

            await nodeB.App.Library.RescanAsync(full: false);
            await nodeB.App.GroupSync.Synchronize();
            var sharedTrackB = Assert.Single(nodeB.App.Library.Snapshot.Tracks, t => t.FolderId == folderB.Id);
            Assert.Equal("SPORT", nodeB.App.Db.GetTagOverride(sharedTrackB.TrackKey, "MOOD")?.Value);
            Assert.Equal(300, nodeB.App.Db.GetLyricsOffset(sharedTrackB.TrackKey)?.OffsetMs);

            // Capture A's rootId for Rock BEFORE disabling sync on A.
            var rootIdA = Assert.Single(nodeA.App.GroupSync.Collections()["localRoots"]!.AsArray().OfType<JsonObject>())["rootId"]!.GetValue<string>();

            // Turn OFF sync for Rock on Node A!
            var offResult = await nodeA.Tools.CallAsync("sync_collections", new JsonObject
            {
                ["action"] = "set_folder_sync",
                ["folderId"] = folderA.Id,
                ["enabled"] = false,
            });
            Assert.False(offResult["syncEnabled"]!.GetValue<bool>());

            // Local file on A MUST NOT be deleted!
            Assert.True(File.Exists(Path.Combine(rockA, "shared.wav")));

            // Direct LAN access from B to A's previously known rootId MUST be rejected!
            var peerAOnB = Assert.Single(nodeB.App.GroupSync.Peers().OfType<JsonObject>());
            var peerIdAOnB = peerAOnB["peerId"]!.GetValue<string>();
            await using (var directClient = nodeB.App.GroupSync.CreatePeerClient(peerIdAOnB, nodeB.App.GroupSync.PeerConnection(peerIdAOnB)))
            {
                var ex = await Assert.ThrowsAnyAsync<Exception>(() => directClient.Call("tree", new JsonObject
                {
                    ["rootId"] = rootIdA,
                    ["path"] = "",
                }));
                Assert.True(
                    ex.Message.Contains("request_refused", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("not shared", StringComparison.OrdinalIgnoreCase),
                    $"Unexpected rejection message: {ex.Message}");
            }

            // Gossip updated catalog so B learns A no longer syncs Rock.
            await nodeB.App.GroupSync.Synchronize();
            await nodeA.App.GroupSync.Synchronize();

            // Node A's MeshFolders still shows Rock (from B), marked localBound=false, localDisabled=true.
            var rockRowOnA = Assert.Single(nodeA.App.GroupSync.MeshFolders().OfType<JsonObject>(), f => f["collectionId"]!.GetValue<string>() == rockCid);
            Assert.False(rockRowOnA["localBound"]!.GetValue<bool>());
            Assert.True(rockRowOnA["localDisabled"]!.GetValue<bool>());
            Assert.Equal("local_disabled", rockRowOnA["phase"]!.GetValue<string>());

            // Node B's files & metadata MUST NOT be deleted by Node A disabling sync!
            Assert.True(File.Exists(Path.Combine(rockB, "shared.wav")));
            Assert.Equal("SPORT", nodeB.App.Db.GetTagOverride(sharedTrackB.TrackKey, "MOOD")?.Value);
            Assert.Equal(300, nodeB.App.Db.GetLyricsOffset(sharedTrackB.TrackKey)?.OffsetMs);

            // While sync is OFF on A:
            // - Node A adds only_on_a.wav and edits local tag to FOCUS
            // - Node B adds only_on_b.wav and edits tag to RELAX
            WriteSilentWav(Path.Combine(rockA, "only_on_a.wav"), 0x55);
            WriteSilentWav(Path.Combine(rockB, "only_on_b.wav"), 0x66);
            await nodeA.App.Library.RescanAsync(full: false);
            await nodeB.App.Library.RescanAsync(full: false);
            var t1 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5000;
            nodeA.App.Db.SetTagOverride(sharedTrackA.TrackKey, "MOOD", "FOCUS", t1);
            nodeB.App.Db.SetTagOverride(sharedTrackB.TrackKey, "MOOD", "RELAX", t1 + 1000);
            nodeA.App.GroupSync.CaptureLocal();
            nodeB.App.GroupSync.CaptureLocal();

            await nodeA.App.GroupSync.Synchronize();
            await nodeB.App.GroupSync.Synchronize();
            await SyncCollectionAndWaitAsync(nodeA, rockCid);
            await SyncCollectionAndWaitAsync(nodeB, rockCid);

            // Strict isolation while sync is OFF on A:
            Assert.False(File.Exists(Path.Combine(rockB, "only_on_a.wav")));
            Assert.False(File.Exists(Path.Combine(rockA, "only_on_b.wav")));
            Assert.True(File.Exists(Path.Combine(rockA, "only_on_a.wav")));
            Assert.True(File.Exists(Path.Combine(rockB, "only_on_b.wav")));
            Assert.Equal("FOCUS", nodeA.App.Db.GetTagOverride(sharedTrackA.TrackKey, "MOOD")?.Value);
            Assert.Equal("RELAX", nodeB.App.Db.GetTagOverride(sharedTrackB.TrackKey, "MOOD")?.Value);

            // Turn sync BACK ON for Rock on Node A!
            var onResult = await nodeA.Tools.CallAsync("sync_collections", new JsonObject
            {
                ["action"] = "set_folder_sync",
                ["folderId"] = folderA.Id,
                ["enabled"] = true,
            });
            Assert.True(onResult["syncEnabled"]!.GetValue<bool>());
            Assert.True(onResult["boundToMesh"]!.GetValue<bool>());

            // Same stable rootId is restored!
            var restoredRootIdA = Assert.Single(nodeA.App.GroupSync.Collections()["localRoots"]!.AsArray().OfType<JsonObject>())["rootId"]!.GetValue<string>();
            Assert.Equal(rootIdA, restoredRootIdA);

            // Sync resumes cleanly in BOTH directions!
            await nodeA.App.GroupSync.Synchronize();
            await nodeB.App.GroupSync.Synchronize();
            await SyncCollectionAndWaitAsync(nodeA, rockCid);
            await SyncCollectionAndWaitAsync(nodeB, rockCid);

            Assert.True(File.Exists(Path.Combine(rockB, "only_on_a.wav")));
            Assert.True(File.Exists(Path.Combine(rockA, "only_on_b.wav")));
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TogglePreservesOverrideNameResolvesLocalConflictAndHonorsLegacyUnbound()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(async () =>
        {
            using var node = new TestNode("compat");
            await node.StartLanAsync();

            // 1. Legacy folder defaults to syncEnabled = true.
            var dir1 = Path.Combine(node.RootDir, "Drive1", "Classical");
            var dir2 = Path.Combine(node.RootDir, "Drive2", "Classical");
            var customDir = Path.Combine(node.RootDir, "Drive1", "LocalLeaf");
            Directory.CreateDirectory(dir1);
            Directory.CreateDirectory(dir2);
            Directory.CreateDirectory(customDir);

            await node.App.Library.AddFolderAsync(dir1, replaceChildren: false);
            var f1 = Assert.Single(node.App.Db.Folders());
            Assert.True(node.App.GroupSync.IsFolderSyncEnabled(f1.Id));

            // 2. Adding a second same-name local folder creates a conflict; disabling one resolves it!
            await node.App.Library.AddFolderAsync(dir2, replaceChildren: false);
            var f2 = Assert.Single(node.App.Db.Folders(), f => f.Id != f1.Id);
            var (_, conflicts) = node.App.GroupSync.ComputeLocalMeshFolders();
            Assert.Single(conflicts);

            node.App.GroupSync.SetFolderSyncEnabled(f2.Id, false);
            var (boundAfterResolve, conflictsAfterResolve) = node.App.GroupSync.ComputeLocalMeshFolders();
            Assert.Empty(conflictsAfterResolve);
            var classicalBound = Assert.Single(boundAfterResolve, b => b.Name == "Classical");
            Assert.Equal(f1.Id, classicalBound.FolderId);

            // 3. Explicit custom override name is preserved across OFF -> ON toggle.
            await node.App.GroupSync.BindMeshFolderAsync("CustomMeshName", customDir);
            var fCustom = Assert.Single(node.App.Db.Folders(), f => f.Root.TrimEnd('\\').Equals(customDir, StringComparison.OrdinalIgnoreCase));
            node.App.GroupSync.SetFolderSyncEnabled(fCustom.Id, false);
            Assert.DoesNotContain(node.App.GroupSync.ComputeLocalMeshFolders().Bound, b => b.FolderId == fCustom.Id);

            var reenabled = node.App.GroupSync.SetFolderSyncEnabled(fCustom.Id, true);
            Assert.Equal("CustomMeshName", reenabled["meshName"]!.GetValue<string>());
            Assert.True(reenabled["boundToMesh"]!.GetValue<bool>());

            // 4. Legacy persisted mesh_folder_unbound is honored on reload.
            Assert.False(node.App.GroupSync.IsFolderSyncEnabled(f2.Identity));
            var rawUnbound = node.App.Db.GetValue("mesh_folder_unbound");
            Assert.NotNull(rawUnbound);
            Assert.Contains(f2.Identity, rawUnbound);
            return 0;
        }, CancellationToken.None);
    }
}
