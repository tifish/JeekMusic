using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless;
using JeekMusic.Automation;
using JeekMusic.Core.Queue;
using JeekMusic.Library;
using JeekMusic.Playback;
using JeekMusic.Settings;
using JeekMusic.Sync;
using JeekMusic.UI.ViewModels;

namespace JeekMusic.App.Tests;

[Collection("Avalonia UI")]
public sealed class FolderPlaybackTests
{
    sealed class TestNode : IDisposable
    {
        public string RootDir { get; }
        public string DbPath { get; }
        public AppServices App { get; }
        public SyncFeature Sync { get; }
        public McpTools Tools { get; }
        public OutputModeSwitchTests.FakeEngine? Engine { get; private set; }

        public TestNode(string name, string? existingRoot = null)
        {
            RootDir = existingRoot ?? Path.Combine(Path.GetTempPath(), $"jeek-folder-pb-{name}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(RootDir);
            DbPath = Path.Combine(RootDir, "library.db");
            var settingsPath = Path.Combine(RootDir, "settings.json");
            var lanConfigPath = Path.Combine(RootDir, "lan-sync.json");
            var peerStorePath = Path.Combine(RootDir, "sync-peers.json");

            App = new AppServices(
                new SettingsStore(settingsPath),
                new LibraryDb(DbPath),
                source => new PlayerService(source, o => Engine = new OutputModeSwitchTests.FakeEngine(o), new OutputModeSwitchTests.FakeEndpointVolume()),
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

        public void CloseAppOnly()
        {
            try { App.LanSync.Stop(); } catch { }
            try { App.Dispose(); } catch { }
        }

        public void Dispose()
        {
            CloseAppOnly();
            try { if (Directory.Exists(RootDir)) Directory.Delete(RootDir, true); } catch { }
        }
    }

    static void WriteSilentWav(string path, int durationSeconds = 120)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sampleRate = 8000;
        var sampleCount = sampleRate * durationSeconds;
        var dataSize = sampleCount * 2;
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.ASCII);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataSize);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataSize);
        var chunk = new byte[16000];
        var remaining = dataSize;
        while (remaining > 0)
        {
            var n = Math.Min(remaining, chunk.Length);
            bw.Write(chunk, 0, n);
            remaining -= n;
        }
    }

    static async Task PairNodesAsync(TestNode server, TestNode client)
    {
        var invite = server.App.LanSync.Invite("127.0.0.1");
        await client.App.GroupSync.Pair(invite);
        var reverseInvite = client.App.LanSync.Invite("127.0.0.1");
        await server.App.GroupSync.Pair(reverseInvite);
    }

    [Fact]
    public async Task IndependentPerFolderPersistenceResumeFallbackAndRestart()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(async () =>
        {
            var sharedRoot = Path.Combine(Path.GetTempPath(), $"jeek-folder-pb-restart-{Guid.NewGuid():N}");
            Directory.CreateDirectory(sharedRoot);
            try
            {
                var folderAPath = Path.Combine(sharedRoot, "FolderA");
                var folderBPath = Path.Combine(sharedRoot, "FolderB");
                WriteSilentWav(Path.Combine(folderAPath, "a1.wav"), 120);
                WriteSilentWav(Path.Combine(folderAPath, "a2.wav"), 120);
                WriteSilentWav(Path.Combine(folderBPath, "b1.wav"), 120);
                WriteSilentWav(Path.Combine(folderBPath, "b2.wav"), 120);

                long folderAId, folderBId;
                string trackA2Key, trackB2Key;
                long savedUpdatedAtA;

                using (var node = new TestNode("local", sharedRoot))
                {
                    await node.App.Library.AddFolderAsync(folderAPath, replaceChildren: false);
                    await node.App.Library.AddFolderAsync(folderBPath, replaceChildren: false);
                    var snap = node.App.Library.Snapshot;
                    folderAId = snap.Folders.Single(f => f.Root.StartsWith(folderAPath, StringComparison.OrdinalIgnoreCase)).Id;
                    folderBId = snap.Folders.Single(f => f.Root.StartsWith(folderBPath, StringComparison.OrdinalIgnoreCase)).Id;

                    var tracksA = snap.ByKey.Values.Where(t => t.FolderId == folderAId).OrderBy(t => t.FileName).ToList();
                    var tracksB = snap.ByKey.Values.Where(t => t.FolderId == folderBId).OrderBy(t => t.FileName).ToList();
                    Assert.Equal(2, tracksA.Count);
                    Assert.Equal(2, tracksB.Count);
                    trackA2Key = tracksA[1].TrackKey;
                    trackB2Key = tracksB[1].TrackKey;

                    // Play Folder A at track a2, simulate playback to 42s and pause
                    var srcA = new QueueSource.Folder(folderAId, "");
                    node.App.Player.Play(new QueueContext(srcA, "FolderA"), tracksA.Select(t => t.Id).ToList(), startIndex: 1, shuffle: false);
                    node.Engine!.Emit(Mpv.EventId.FileLoaded);
                    node.Engine.Properties["time-pos"] = "42";
                    node.App.Player.Pause();

                    var pbA = node.App.Db.GetFolderPlayback(folderAId, "");
                    Assert.NotNull(pbA);
                    Assert.Equal(trackA2Key, pbA!.TrackKey);
                    Assert.Equal(42_000, pbA.PositionMs);
                    savedUpdatedAtA = pbA.UpdatedAt;

                    // Switch to Folder B at track b2, seek to 17s
                    var srcB = new QueueSource.Folder(folderBId, "");
                    node.App.Player.Play(new QueueContext(srcB, "FolderB"), tracksB.Select(t => t.Id).ToList(), startIndex: 1, shuffle: false);
                    node.Engine!.Emit(Mpv.EventId.FileLoaded);
                    node.App.Player.Seek(TimeSpan.FromSeconds(17));

                    var pbB = node.App.Db.GetFolderPlayback(folderBId, "");
                    Assert.NotNull(pbB);
                    Assert.Equal(trackB2Key, pbB!.TrackKey);
                    Assert.Equal(17_000, pbB.PositionMs);

                    // Folder A record remains intact and independent
                    var pbAAfter = node.App.Db.GetFolderPlayback(folderAId, "");
                    Assert.NotNull(pbAAfter);
                    Assert.Equal(trackA2Key, pbAAfter!.TrackKey);
                    Assert.Equal(42_000, pbAAfter.PositionMs);

                    // Resolve resume for Folder A and Folder B
                    var resumeA = node.App.QueuePersistence.ResolveFolderResume(srcA, tracksA);
                    Assert.NotNull(resumeA);
                    Assert.Equal(1, resumeA!.Value.Index);
                    Assert.Equal(TimeSpan.FromSeconds(42), resumeA.Value.Position);

                    var resumeB = node.App.QueuePersistence.ResolveFolderResume(srcB, tracksB);
                    Assert.NotNull(resumeB);
                    Assert.Equal(1, resumeB!.Value.Index);
                    Assert.Equal(TimeSpan.FromSeconds(17), resumeB.Value.Position);

                    // Missing / deleted track falls back gracefully (null, no throw)
                    Assert.Null(node.App.QueuePersistence.ResolveFolderResume(srcA, [tracksA[0]]));

                    // MCP list_folders reports playback info
                    var foldersJson = node.Tools.Call("list_folders", new JsonObject());
                    var mcpFolderA = foldersJson["folders"]!.AsArray().OfType<JsonObject>().Single(f => f["id"]!.GetValue<long>() == folderAId);
                    Assert.Equal(42_000, mcpFolderA["playback"]!["positionMs"]!.GetValue<long>());
                    Assert.Equal(trackA2Key, mcpFolderA["playback"]!["trackKey"]!.GetValue<string>());

                    // Save queue for restart check
                    node.App.QueuePersistence.SaveQueue();
                    node.CloseAppOnly();
                }

                // Reopen database & app: folder_playback persists across restart and Restore does not bump updated_at
                using (var reopened = new TestNode("local-reopen", sharedRoot))
                {
                    await reopened.App.Library.StartAsync();
                    reopened.App.QueuePersistence.Restore(reopened.App.Library.Snapshot);

                    var pbA = reopened.App.Db.GetFolderPlayback(folderAId, "");
                    var pbB = reopened.App.Db.GetFolderPlayback(folderBId, "");
                    Assert.NotNull(pbA);
                    Assert.NotNull(pbB);
                    Assert.Equal(trackA2Key, pbA!.TrackKey);
                    Assert.Equal(42_000, pbA.PositionMs);
                    Assert.Equal(savedUpdatedAtA, pbA.UpdatedAt);
                    Assert.Equal(trackB2Key, pbB!.TrackKey);
                    Assert.Equal(17_000, pbB.PositionMs);
                }
            }
            finally
            {
                try { if (Directory.Exists(sharedRoot)) Directory.Delete(sharedRoot, true); } catch { }
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DualNodeMeshSyncLwwNonInterruptingAndPerFolderToggleIsolation()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(async () =>
        {
            using var pcA = new TestNode("a");
            using var pcB = new TestNode("b");
            await pcA.StartLanAsync();
            await pcB.StartLanAsync();
            await PairNodesAsync(pcA, pcB);

            var musicA = Path.Combine(pcA.RootDir, "Music");
            var musicB = Path.Combine(pcB.RootDir, "Music");
            WriteSilentWav(Path.Combine(musicA, "01.wav"), 120);
            WriteSilentWav(Path.Combine(musicA, "02.wav"), 120);
            WriteSilentWav(Path.Combine(musicB, "01.wav"), 120);
            WriteSilentWav(Path.Combine(musicB, "02.wav"), 120);

            var otherB = Path.Combine(pcB.RootDir, "Other");
            WriteSilentWav(Path.Combine(otherB, "other.wav"), 120);

            await pcA.App.Library.AddFolderAsync(musicA, replaceChildren: false);
            await pcB.App.Library.AddFolderAsync(musicB, replaceChildren: false);
            await pcB.App.Library.AddFolderAsync(otherB, replaceChildren: false);

            var folderA = pcA.App.Library.Snapshot.Folders.Single(f => f.Root.StartsWith(musicA, StringComparison.OrdinalIgnoreCase));
            var folderB = pcB.App.Library.Snapshot.Folders.Single(f => f.Root.StartsWith(musicB, StringComparison.OrdinalIgnoreCase));
            var otherFolderB = pcB.App.Library.Snapshot.Folders.Single(f => f.Root.StartsWith(otherB, StringComparison.OrdinalIgnoreCase));

            var a01 = pcA.App.Library.Snapshot.ByKey.Values.Single(t => t.FolderId == folderA.Id && t.FileName == "01.wav");
            var a02 = pcA.App.Library.Snapshot.ByKey.Values.Single(t => t.FolderId == folderA.Id && t.FileName == "02.wav");
            var b01 = pcB.App.Library.Snapshot.ByKey.Values.Single(t => t.FolderId == folderB.Id && t.FileName == "01.wav");
            var b02 = pcB.App.Library.Snapshot.ByKey.Values.Single(t => t.FolderId == folderB.Id && t.FileName == "02.wav");
            var bOther = pcB.App.Library.Snapshot.ByKey.Values.Single(t => t.FolderId == otherFolderB.Id);

            // Verify sync_mesh status exposes folderPlaybackProtocol = 1
            var meshStatus = await pcA.Tools.CallAsync("sync_mesh", new JsonObject { ["action"] = "status" });
            Assert.Equal(1, meshStatus["folderPlaybackProtocol"]!.GetValue<int>());

            // 1. Both devices edit "Music" independently: PC-B has the newer timestamp (20_000 > 10_000)
            pcA.App.Db.SetFolderPlayback(folderA.Id, "", a02.TrackKey, 35_000, updatedAt: 10_000);
            pcB.App.Db.SetFolderPlayback(folderB.Id, "", b01.TrackKey, 80_000, updatedAt: 20_000);

            // Start active playback on PC-B in "Other" folder to verify incoming remote updates never interrupt foreground audio
            pcB.App.Player.Play(new QueueContext(new QueueSource.Folder(otherFolderB.Id, ""), "Other"), [bOther.Id], 0, false);
            pcB.Engine!.Emit(Mpv.EventId.FileLoaded);
            Assert.Equal(bOther.Id, pcB.App.Player.CurrentTrack?.Id);

            await pcA.App.GroupSync.Synchronize();
            await pcB.App.GroupSync.Synchronize();

            // Both converge to PC-B's newer 20_000 record (01.wav @ 80_000ms)
            var syncedA = pcA.App.Db.GetFolderPlayback(folderA.Id, "");
            var syncedB = pcB.App.Db.GetFolderPlayback(folderB.Id, "");
            Assert.NotNull(syncedA);
            Assert.NotNull(syncedB);
            Assert.Equal(a01.TrackKey, syncedA!.TrackKey);
            Assert.Equal(80_000, syncedA.PositionMs);
            Assert.Equal(20_000, syncedA.UpdatedAt);
            Assert.Equal(b01.TrackKey, syncedB!.TrackKey);
            Assert.Equal(80_000, syncedB.PositionMs);

            // 2. Now PC-A makes a newer edit (02.wav @ 55_000ms at T=30_000) -> sync -> PC-B updates DB without interrupting active "Other" track
            pcA.App.Db.SetFolderPlayback(folderA.Id, "", a02.TrackKey, 55_000, updatedAt: 30_000);
            await pcA.App.GroupSync.Synchronize();
            await pcB.App.GroupSync.Synchronize();

            syncedB = pcB.App.Db.GetFolderPlayback(folderB.Id, "");
            Assert.NotNull(syncedB);
            Assert.Equal(b02.TrackKey, syncedB!.TrackKey);
            Assert.Equal(55_000, syncedB.PositionMs);
            Assert.Equal(30_000, syncedB.UpdatedAt);
            Assert.Equal(bOther.Id, pcB.App.Player.CurrentTrack?.Id);

            // 3. Disable sync for "Music" on PC-B: local edits do not upload, remote edits do not apply, no deletion broadcast
            pcB.App.GroupSync.SetFolderSyncEnabled(folderB.Id, false);
            pcB.App.Db.SetFolderPlayback(folderB.Id, "", b01.TrackKey, 12_000, updatedAt: 40_000);
            pcA.App.Db.SetFolderPlayback(folderA.Id, "", a02.TrackKey, 99_000, updatedAt: 50_000);

            await pcB.App.GroupSync.Synchronize();
            await pcA.App.GroupSync.Synchronize();

            // PC-A still has its 50_000 state (unaffected by PC-B disabling sync or editing locally)
            syncedA = pcA.App.Db.GetFolderPlayback(folderA.Id, "");
            Assert.Equal(a02.TrackKey, syncedA!.TrackKey);
            Assert.Equal(99_000, syncedA.PositionMs);
            Assert.Equal(50_000, syncedA.UpdatedAt);

            // PC-B still has its local 40_000 state (did not apply PC-A's 50_000 while sync disabled)
            syncedB = pcB.App.Db.GetFolderPlayback(folderB.Id, "");
            Assert.Equal(b01.TrackKey, syncedB!.TrackKey);
            Assert.Equal(12_000, syncedB.PositionMs);
            Assert.Equal(40_000, syncedB.UpdatedAt);

            // 4. Re-enable sync on PC-B -> converges to PC-A's winning 50_000 state
            pcB.App.GroupSync.SetFolderSyncEnabled(folderB.Id, true);
            await pcB.App.GroupSync.Synchronize();
            syncedB = pcB.App.Db.GetFolderPlayback(folderB.Id, "");
            Assert.Equal(b02.TrackKey, syncedB!.TrackKey);
            Assert.Equal(99_000, syncedB.PositionMs);
            Assert.Equal(50_000, syncedB.UpdatedAt);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DirectOnlyFoldersNavCountsPlaybackProgressAndMcpContext()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ShortcutTestApplication));
        await session.Dispatch(() =>
        {
            using var h = new PlayingVisibilityTests.Harness();
            var folderId = h.Track(0).FolderId;
            var root = Path.GetDirectoryName(h.App.Library.PathOf(h.Track(0)))!;
            Directory.CreateDirectory(Path.Combine(root, "Child"));
            Directory.CreateDirectory(Path.Combine(root, "Group", "Leaf"));

            using (var tx = h.App.Db.Begin())
            {
                foreach (var (dir, file) in new[]
                {
                    ("Child\\", "child-a.wav"),
                    ("Child\\", "child-b.wav"),
                    ("Group\\Leaf\\", "leaf-a.wav"),
                })
                {
                    File.WriteAllBytes(Path.Combine(root, dir, file), []);
                    h.App.Db.ReplaceFile(tx, folderId, dir, file,
                    [
                        new Track
                        {
                            FolderId = folderId, Dir = dir, FileName = file, TrackKey = dir + file,
                            Title = file, ArtistDisplay = "", DurationMs = 120_000,
                        }
                    ]);
                }
                tx.Commit();
            }

            h.App.Db.SetTags([("Group\\Leaf\\leaf-a.wav", "MOOD", "SPORT", "MANUAL")]);
            h.App.Library.RebuildSnapshot();
            h.Wait(() => h.App.Library.Snapshot.Tracks.Count == 263 && !h.Vm.ComputingRows);

            var snap = h.App.Library.Snapshot;
            var childTracks = snap.Tracks.Where(t => t.Dir == "Child\\").OrderBy(t => t.FileName).ToArray();
            var leafTrack = snap.Tracks.Single(t => t.Dir == "Group\\Leaf\\");

            // 1. ListBuilder returns only direct tracks for every folder level.
            Assert.Equal(260, ListBuilder.Tracks(snap, new QueueSource.Folder(folderId, ""), h.App.Settings.Current, h.App.Playlists).Count);
            Assert.Equal(childTracks.Select(t => t.Id), ListBuilder.Tracks(snap, new QueueSource.Folder(folderId, "Child\\"), h.App.Settings.Current, h.App.Playlists).Select(t => t.Id));
            Assert.Empty(ListBuilder.Tracks(snap, new QueueSource.Folder(folderId, "Group\\"), h.App.Settings.Current, h.App.Playlists));
            Assert.Equal([leafTrack.Id], ListBuilder.Tracks(snap, new QueueSource.Folder(folderId, "Group\\Leaf\\"), h.App.Settings.Current, h.App.Playlists).Select(t => t.Id));

            // 2. Nav tree keeps branches with descendant music while showing direct counts only.
            static IEnumerable<NavNode> AllNavNodes(IEnumerable<NavNode> nodes) => nodes.SelectMany(n => AllNavNodes(n.Children).Prepend(n));
            NavNode? FindFolder(string dir) => AllNavNodes(h.Vm.Nav).FirstOrDefault(n => n.Kind == NavKind.Folder && n.FolderId == folderId && n.Dir == dir);

            Assert.Equal("260", FindFolder("")!.CountText);
            Assert.Equal("2", FindFolder("Child\\")!.CountText);
            Assert.Equal("0", FindFolder("Group\\")!.CountText);
            Assert.Equal("1", FindFolder("Group\\Leaf\\")!.CountText);

            // Filtered nav tree keeps intermediate directory visible when only a descendant matches.
            h.Vm.SetTagFilter(["SPORT"]);
            h.Wait(() => !h.Vm.ComputingRows);
            Assert.Equal("0", FindFolder("")!.CountText);
            Assert.Null(FindFolder("Child\\"));
            Assert.Equal("0", FindFolder("Group\\")!.CountText);
            Assert.Equal("1", FindFolder("Group\\Leaf\\")!.CountText);
            h.Vm.SetTagFilter([]);
            h.Wait(() => !h.Vm.ComputingRows);

            // 3. PlayAll and Shuffle only queue direct tracks, and folder_playback stays strictly per-dir.
            h.Vm.Navigate(new NavTarget.Folder(folderId, ""));
            h.Wait(() => !h.Vm.ComputingRows && h.Rows.Count == 260);
            Assert.All(h.Rows, r => Assert.Equal("", r.Track!.Dir));

            h.Window.PlayAll(shuffle: null);
            h.Ready();
            Assert.Equal(260, h.Player.Queue.Items.Count);
            Assert.All(h.Player.Queue.Items, item => Assert.Equal("", h.App.Library.ById(item.TrackId)!.Dir));

            h.Engine.Properties["time-pos"] = "30";
            h.Player.Pause();
            h.Pump();
            var rootPb = h.App.Db.GetFolderPlayback(folderId, "");
            Assert.NotNull(rootPb);
            Assert.Equal(h.Track(0).TrackKey, rootPb!.TrackKey);
            Assert.Equal(30_000, rootPb.PositionMs);

            // Descendant track must never overwrite parent/root folder_playback.
            h.Player.Play(new QueueContext(new QueueSource.Folder(folderId, ""), "Root"), [childTracks[0].Id], 0, false);
            h.Ready();
            h.Engine.Properties["time-pos"] = "77";
            h.App.QueuePersistence.SaveFolderPlayback();
            var rootPbAfter = h.App.Db.GetFolderPlayback(folderId, "");
            Assert.Equal(h.Track(0).TrackKey, rootPbAfter!.TrackKey);
            Assert.Equal(30_000, rootPbAfter.PositionMs);

            // Child folder has its own direct-only list, playback queue, progress, and MCP recursive=false.
            h.Vm.Navigate(new NavTarget.Folder(folderId, "Child\\"));
            h.Wait(() => !h.Vm.ComputingRows && h.Rows.Count == 2);
            h.Window.PlayAll(shuffle: null);
            h.Ready();
            Assert.Equal(childTracks.Select(t => t.Id), h.Player.Queue.Items.Select(i => i.TrackId));
            var mcpCtx = h.Tools.Call("get_queue", new())["sourceState"]!["context"]!;
            Assert.Equal("folder", mcpCtx["kind"]!.GetValue<string>());
            Assert.Equal("Child\\", mcpCtx["dir"]!.GetValue<string>());
            Assert.False(mcpCtx["recursive"]!.GetValue<bool>());

            h.Player.Next();
            h.Ready();
            h.Engine.Properties["time-pos"] = "18";
            h.Player.Pause();
            h.Pump();
            var childPb = h.App.Db.GetFolderPlayback(folderId, "Child\\");
            Assert.NotNull(childPb);
            Assert.Equal(childTracks[1].TrackKey, childPb!.TrackKey);
            Assert.Equal(18_000, childPb.PositionMs);

            // Sequential PlayAll resumes root and Child independently.
            h.Vm.Navigate(new NavTarget.Folder(folderId, ""));
            h.Wait(() => !h.Vm.ComputingRows && h.Rows.Count == 260);
            h.Window.PlayAll(shuffle: false);
            h.Ready();
            Assert.Equal(h.Track(0).Id, h.Player.CurrentTrack!.Id);
            Assert.Equal(30_000, (long)h.Player.Position.TotalMilliseconds);

            h.Vm.Navigate(new NavTarget.Folder(folderId, "Child\\"));
            h.Wait(() => !h.Vm.ComputingRows && h.Rows.Count == 2);
            h.Window.PlayAll(shuffle: false);
            h.Ready();
            Assert.Equal(childTracks[1].Id, h.Player.CurrentTrack!.Id);
            Assert.Equal(18_000, (long)h.Player.Position.TotalMilliseconds);

            // Shuffle in Child folder only includes Child tracks.
            h.Window.PlayAll(shuffle: true);
            h.Ready();
            Assert.Equal(2, h.Player.Queue.Items.Count);
            Assert.All(h.Player.Queue.Items, item => Assert.Equal("Child\\", h.App.Library.ById(item.TrackId)!.Dir));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FolderSwitchHighlightsAutoScrollsOnceAndClickResumesSafely()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ShortcutTestApplication));
        await session.Dispatch(() =>
        {
            using var h = new PlayingVisibilityTests.Harness();
            var folderId = h.Track(0).FolderId;
            var root = Path.GetDirectoryName(h.App.Library.PathOf(h.Track(0)))!;
            Directory.CreateDirectory(Path.Combine(root, "Child"));

            using (var tx = h.App.Db.Begin())
            {
                foreach (var file in new[] { "child-a.wav", "child-b.wav" })
                {
                    File.WriteAllBytes(Path.Combine(root, "Child\\", file), []);
                    h.App.Db.ReplaceFile(tx, folderId, "Child\\", file,
                    [
                        new Track
                        {
                            FolderId = folderId, Dir = "Child\\", FileName = file, TrackKey = "Child\\" + file,
                            Title = file, ArtistDisplay = "", DurationMs = 120_000,
                        }
                    ]);
                }
                tx.Commit();
            }

            h.App.Library.RebuildSnapshot();
            h.Wait(() => h.App.Library.Snapshot.Tracks.Count == 262 && !h.Vm.ComputingRows);
            var childTracks = h.App.Library.Snapshot.Tracks.Where(t => t.Dir == "Child\\").OrderBy(t => t.FileName).ToArray();

            // Remember offscreen Track(220) @ 42s for root folder, while playing Child folder.
            h.App.Db.SetFolderPlayback(folderId, "", h.Track(220).TrackKey, 42_000, updatedAt: 10_000);
            h.Vm.Navigate(new NavTarget.Folder(folderId, "Child\\"));
            h.Wait(() => !h.Vm.ComputingRows && h.Rows.Count == 2);
            Assert.Null(h.Vm.RememberedTrackId);
            Assert.All(h.Rows, r => Assert.False(r.IsRemembered));

            h.Window.PlayFrom(childTracks[0]);
            h.Ready();
            Assert.Equal(childTracks[0].Id, h.Player.CurrentTrack!.Id);

            // 1. Switching into root folder highlights Track(220) and auto-scrolls it into view once.
            h.Vm.Navigate(new NavTarget.Folder(folderId, ""));
            h.Wait(() => !h.Vm.ComputingRows && h.Rows.Count == 260);
            h.Wait(() => h.Tools.Call("get_diagnostics", new())["rememberedVisibility"]!["positionPending"]!.GetValue<bool>() == false);
            h.Pump();

            Assert.Equal(h.Track(220).Id, h.Vm.RememberedTrackId);
            Assert.True(h.Rows[220].IsRemembered);
            Assert.True(h.Rows[220].IsRememberedOnly);
            Assert.Equal(42_000, h.Rows[220].RememberedPositionMs);
            Assert.False(h.Rows[0].IsRemembered);

            var diag = h.Tools.Call("get_diagnostics", new())["rememberedVisibility"]!;
            Assert.True(diag["currentFullyVisible"]!.GetValue<bool>());
            Assert.Equal(h.Track(220).Id, diag["requestedTrackId"]!.GetValue<long>());

            var realized220 = h.Realized.FirstOrDefault(r => ReferenceEquals(r.DataContext, h.Rows[220]));
            Assert.NotNull(realized220);
            Assert.Contains("remembered", realized220!.Classes);
            Assert.DoesNotContain("current", realized220.Classes);

            // 2. Manual scroll to top must NOT be pulled back by background recompute or DB/sync updates.
            h.ScrollTo(0);
            var topBefore = h.FirstVisible();
            var reqBefore = diag["requestVersion"]!.GetValue<long>();

            h.App.Db.SetFolderPlayback(folderId, "", h.Track(225).TrackKey, 55_000, updatedAt: 20_000);
            h.Pump();
            Assert.Equal(h.Track(225).Id, h.Vm.RememberedTrackId);
            Assert.False(h.Rows[220].IsRemembered);
            Assert.True(h.Rows[225].IsRemembered);
            Assert.Equal(55_000, h.Rows[225].RememberedPositionMs);
            Assert.Equal(topBefore, h.FirstVisible());
            Assert.Equal(reqBefore, h.Tools.Call("get_diagnostics", new())["rememberedVisibility"]!["requestVersion"]!.GetValue<long>());

            h.Vm.Recompute();
            h.Wait(() => !h.Vm.ComputingRows);
            h.Pump();
            Assert.Equal(topBefore, h.FirstVisible());
            Assert.Equal(reqBefore, h.Tools.Call("get_diagnostics", new())["rememberedVisibility"]!["requestVersion"]!.GetValue<long>());

            // 3. Clicking the remembered track (while currently playing Child) switches to root and resumes at 55s.
            h.Window.PlayFrom(h.Track(225));
            h.Ready();
            Assert.Equal(h.Track(225).Id, h.Player.CurrentTrack!.Id);
            Assert.Equal(55_000, (long)h.Player.Position.TotalMilliseconds);
            Assert.True(h.Rows[225].IsCurrent);
            Assert.False(h.Rows[225].IsRememberedOnly);

            // 4. Clicking the SAME track while already playing or paused in the same folder does NOT reset progress.
            h.Engine.Properties["time-pos"] = "78";
            h.Pump();
            h.Window.PlayFrom(h.Track(225));
            h.Pump();
            Assert.True(h.Player.IsPlaying);
            Assert.Equal(78_000, (long)h.Player.Position.TotalMilliseconds);

            h.Player.Pause();
            h.Pump();
            Assert.False(h.Player.IsPlaying);
            Assert.Equal(78_000, (long)h.Player.Position.TotalMilliseconds);

            h.Window.PlayFrom(h.Track(225));
            h.Ready();
            Assert.True(h.Player.IsPlaying);
            Assert.Equal(78_000, (long)h.Player.Position.TotalMilliseconds);

            // 5. Clicking a DIFFERENT track in the same folder starts from 0ms.
            h.Vm.Navigate(new NavTarget.Folder(folderId, "Child\\"));
            h.Wait(() => !h.Vm.ComputingRows && h.Rows.Count == 2);
            h.Window.PlayFrom(childTracks[1]);
            h.Ready();

            h.Vm.Navigate(new NavTarget.Folder(folderId, ""));
            h.Wait(() => !h.Vm.ComputingRows && h.Rows.Count == 260);
            h.Window.PlayFrom(h.Track(10));
            h.Ready();
            Assert.Equal(h.Track(10).Id, h.Player.CurrentTrack!.Id);
            Assert.Equal(0, (long)h.Player.Position.TotalMilliseconds);

            // 6. Deleted or filtered-out remembered track does not throw or highlight anything.
            h.App.Db.SetFolderPlayback(folderId, "", "non-existent.wav", 33_000, updatedAt: 90_000);
            h.Pump();
            Assert.Null(h.Vm.RememberedTrackId);
            Assert.All(h.Rows, r => Assert.False(r.IsRemembered));

            h.App.Db.SetFolderPlayback(folderId, "", h.Track(225).TrackKey, 60_000, updatedAt: 95_000);
            h.Pump();
            Assert.Equal(h.Track(225).Id, h.Vm.RememberedTrackId);

            h.Vm.SetTagFilter(["SPORT"]);
            h.Wait(() => !h.Vm.ComputingRows);
            Assert.Null(h.Vm.RememberedTrackId);
            Assert.All(h.Rows, r => Assert.False(r.IsRemembered));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MeshSyncUpdatesFolderHighlightAndClickResumeInOpenWindow()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(async () =>
        {
            using var pcA = new TestNode("ui-a");
            using var pcB = new TestNode("ui-b");
            await pcA.StartLanAsync();
            await pcB.StartLanAsync();
            await PairNodesAsync(pcA, pcB);

            var musicA = Path.Combine(pcA.RootDir, "Music");
            var musicB = Path.Combine(pcB.RootDir, "Music");
            foreach (var name in new[] { "01.wav", "02.wav", "03.wav" })
            {
                WriteSilentWav(Path.Combine(musicA, name), 120);
                WriteSilentWav(Path.Combine(musicB, name), 120);
            }

            await pcA.App.Library.AddFolderAsync(musicA, replaceChildren: false);
            await pcB.App.Library.AddFolderAsync(musicB, replaceChildren: false);

            var folderA = pcA.App.Library.Snapshot.Folders.Single(f => f.Root.StartsWith(musicA, StringComparison.OrdinalIgnoreCase));
            var folderB = pcB.App.Library.Snapshot.Folders.Single(f => f.Root.StartsWith(musicB, StringComparison.OrdinalIgnoreCase));
            var a03 = pcA.App.Library.Snapshot.ByKey.Values.Single(t => t.FolderId == folderA.Id && t.FileName == "03.wav");
            var b01 = pcB.App.Library.Snapshot.ByKey.Values.Single(t => t.FolderId == folderB.Id && t.FileName == "01.wav");
            var b03 = pcB.App.Library.Snapshot.ByKey.Values.Single(t => t.FolderId == folderB.Id && t.FileName == "03.wav");

            pcB.App.Db.SetFolderPlayback(folderB.Id, "", b01.TrackKey, 15_000, updatedAt: 10_000);

            var winB = new UI.MainWindow(pcB.App);
            try
            {
                winB.Show();
                winB.ViewModel.Navigate(new NavTarget.Folder(folderB.Id, ""), history: false);
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while ((winB.ViewModel.ComputingRows || winB.ViewModel.Rows.Count != 3) && DateTime.UtcNow < deadline)
                {
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    await Task.Delay(10);
                }
                Assert.Equal(b01.Id, winB.ViewModel.RememberedTrackId);

                // Remote peer updates Music folder playback to 03.wav @ 64s with newer timestamp
                pcA.App.Db.SetFolderPlayback(folderA.Id, "", a03.TrackKey, 64_000, updatedAt: 50_000);
                await pcA.App.GroupSync.Synchronize();
                await pcB.App.GroupSync.Synchronize();
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();

                // Open folder view on PC-B reflects the latest synced highlight & click-resume target
                Assert.Equal(b03.Id, winB.ViewModel.RememberedTrackId);
                var row03 = winB.ViewModel.Rows.Single(r => r.Track?.Id == b03.Id);
                Assert.True(row03.IsRemembered);
                Assert.Equal(64_000, row03.RememberedPositionMs);

                winB.PlayFrom(b03);
                pcB.Engine!.Emit(Mpv.EventId.FileLoaded);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.Equal(b03.Id, pcB.App.Player.CurrentTrack!.Id);
                Assert.Equal(64_000, (long)pcB.App.Player.Position.TotalMilliseconds);
            }
            finally
            {
                winB.ExitRequested = true;
                winB.Close();
            }
        }, CancellationToken.None);
    }
}
