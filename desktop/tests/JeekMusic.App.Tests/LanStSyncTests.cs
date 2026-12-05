using JeekMusic.Core.Sync;
using JeekMusic.Sync;
using JeekTools.Sync;
using Xunit;

namespace JeekMusic.App.Tests;

public sealed class LanStSyncTests
{
    [Fact]
    public async Task LanFiles_honors_stignore_for_manifest_directories_and_refresh()
    {
        var temp = Directory.CreateTempSubdirectory("jeekmusic-stignore-");
        try
        {
            Directory.CreateDirectory(Path.Combine(temp.FullName, "AlbumA"));
            Directory.CreateDirectory(Path.Combine(temp.FullName, "TempDownloads"));
            await File.WriteAllTextAsync(Path.Combine(temp.FullName, ".stignore"), """
                // Syncthing ignore rules
                TempDownloads/
                !keep.mp3
                *_draft.mp3
                """);
            await File.WriteAllBytesAsync(Path.Combine(temp.FullName, "AlbumA", "01.mp3"), [1, 2, 3, 4]);
            await File.WriteAllBytesAsync(Path.Combine(temp.FullName, "AlbumA", "02_draft.mp3"), [5, 6, 7, 8]);
            await File.WriteAllBytesAsync(Path.Combine(temp.FullName, "keep.mp3"), [9, 10, 11, 12]);
            await File.WriteAllBytesAsync(Path.Combine(temp.FullName, "TempDownloads", "ignored.mp3"), [13, 14, 15, 16]);

            var dirs = LanFiles.Directories(temp.FullName, "");
            Assert.Equal(["AlbumA"], dirs);

            var manifest = await LanFiles.Manifest(temp.FullName, [""]);
            Assert.Equal(["AlbumA/01.mp3", "keep.mp3"], manifest.Select(e => e.Path).ToArray());

            // Refresh drops newly ignored paths cleanly.
            await File.WriteAllTextAsync(Path.Combine(temp.FullName, ".stignore"), "AlbumA/01.mp3\nTempDownloads/\n*_draft.mp3\n");
            var refreshed = LanFiles.RefreshMetadata(temp.FullName, manifest, ["AlbumA/01.mp3"]);
            Assert.NotNull(refreshed);
            Assert.Equal(["keep.mp3"], refreshed!.Select(e => e.Path).ToArray());
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void FileReconciliation_directions_preserve_embedded_tag_edit_time_tiebreaker()
    {
        var mtimeNs = 1_700_000_000_000_000_000L;
        var baseHash = FileMetadata.Version(1000, mtimeNs);
        var baseline = new FileReconciliation.Baseline(baseHash, "v1", baseHash, Metadata: true);

        // Same mtime, different size (embedded lyrics/cover kept mtime unchanged!), newer local EditedAtMs -> upload in SendOnly and SendReceive.
        var localEdited = new FileReconciliation.State(true, FileMetadata.Version(1200, mtimeNs), EditedAtMs: 5000);
        var remoteOld = new FileReconciliation.State(true, baseHash, EditedAtMs: 1000);

        Assert.Equal("upload", FileReconciliation.Decide(baseline, localEdited, remoteOld, newestWins: true, direction: FileReconciliation.DirectionSendReceive).Action);
        Assert.Equal("upload", FileReconciliation.Decide(baseline, localEdited, remoteOld, newestWins: true, direction: FileReconciliation.DirectionSendOnly).Action);
        Assert.Equal("none", FileReconciliation.Decide(baseline, localEdited, remoteOld, newestWins: true, direction: FileReconciliation.DirectionReceiveOnly).Action);

        // SendOnly never deletes remote when local deletes a song, and never downloads remote-only songs.
        var localMissing = new FileReconciliation.State(true, null);
        Assert.Equal("none", FileReconciliation.Decide(baseline, localMissing, remoteOld, newestWins: true, direction: FileReconciliation.DirectionSendOnly).Action);
        Assert.Equal("none", FileReconciliation.Decide(null, localMissing, remoteOld, newestWins: true, direction: FileReconciliation.DirectionSendOnly).Action);

        // ReceiveOnly downloads newer remote tag edit (same mtime, larger EditedAtMs) and mirrors remote deletions locally.
        var remoteEdited = new FileReconciliation.State(true, FileMetadata.Version(1400, mtimeNs), EditedAtMs: 9000);
        var localOld = new FileReconciliation.State(true, baseHash, EditedAtMs: 1000);
        Assert.Equal("download", FileReconciliation.Decide(baseline, localOld, remoteEdited, newestWins: true, direction: FileReconciliation.DirectionReceiveOnly).Action);
        Assert.Equal("delete_local", FileReconciliation.Decide(baseline, localOld, new FileReconciliation.State(true, null), newestWins: true, direction: FileReconciliation.DirectionReceiveOnly).Action);
    }

    [Fact]
    public void SyncFingerprint_detects_embedded_tag_edit_even_when_mtime_is_preserved()
    {
        var temp = Directory.CreateTempSubdirectory("jeekmusic-fp-");
        try
        {
            var path = Path.Combine(temp.FullName, "song.flac");
            var original = new byte[200_000];
            for (var i = 0; i < original.Length; i++) original[i] = (byte)(i % 251);
            File.WriteAllBytes(path, original);
            var fixedUtc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(path, fixedUtc);
            var fp1 = SyncFingerprint.Compute(path);

            // Simulate embedding cover/lyrics in the header while preserving exact mtime!
            var edited = (byte[])original.Clone();
            edited[128] ^= 0x5A;
            File.WriteAllBytes(path, edited);
            File.SetLastWriteTimeUtc(path, fixedUtc);
            var fp2 = SyncFingerprint.Compute(path);

            Assert.NotEqual(fp1, fp2);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void LanManifestCache_invalidates_when_stignore_or_stfolder_changes()
    {
        var cache = new LanManifestCache();
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "jeekmusic-cache-test"));
        var files = new[] { new LanFiles.Entry("a.mp3", 100, 1000, "") };
        cache.Store(1, "root1", root, [""], "rev1", reliable: true, now: 1000, files);
        Assert.True(cache.TryGet("root1", root, [""], "rev1", reliable: true, now: 1100, out _));

        cache.Changed(1, ".stignore", directory: false);
        Assert.False(cache.TryGet("root1", root, [""], "rev1", reliable: true, now: 1200, out _));

        cache.Store(1, "root1", root, [""], "rev2", reliable: true, now: 1300, files);
        Assert.True(cache.TryGet("root1", root, [""], "rev2", reliable: true, now: 1400, out _));

        cache.Changed(1, ".stfolder", directory: true);
        Assert.False(cache.TryGet("root1", root, [""], "rev2", reliable: true, now: 1500, out _));
    }

    [Fact]
    public async Task LanDiscoveryBeacon_answers_jeekmusic_probe()
    {
        const int port = 47925;
        const string fp = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
        using var beacon = new LanDiscoveryBeacon(
            service: "jeekmusic",
            certificateFingerprint: fp,
            getAdvertisement: () => ("MusicPC", 39843, ["192.168.1.9:39843"]),
            discoveryPort: port);
        beacon.Start();

        var reply = await LanDiscoveryBeacon.ProbeAsync(
            service: "jeekmusic",
            fingerprintPrefix: fp[..16],
            timeout: TimeSpan.FromMilliseconds(1500),
            discoveryPort: port,
            targetAddress: System.Net.IPAddress.Loopback);
        Assert.NotNull(reply);
        Assert.Equal("jeekmusic", reply!.Service);
        Assert.Equal(39843, reply.Port);
        Assert.Contains("192.168.1.9:39843", reply.Hosts);
    }
}
