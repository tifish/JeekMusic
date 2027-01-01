using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless;
using JeekMusic.Automation;
using JeekMusic.Core.Queue;
using JeekMusic.Library;
using JeekMusic.Playback;
using JeekMusic.Settings;
using JeekMusic.Sync;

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
}
