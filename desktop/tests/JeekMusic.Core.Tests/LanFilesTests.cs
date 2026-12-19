using JeekMusic.Core.Library;
using JeekMusic.Core.Sync;

namespace JeekMusic.Core.Tests;

public sealed class LanFilesTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "jeek-lan-tests-" + Guid.NewGuid().ToString("N"));
    public LanFilesTests() => Directory.CreateDirectory(_root);
    void Put(string path, string text) { var full = Path.Combine(_root, path); Directory.CreateDirectory(Path.GetDirectoryName(full)!); File.WriteAllText(full, text); }
    [Fact]
    public async Task TraversalStopsDuringEnumerationAndBeforeOversizedHashing()
    {
        Put("A/one.wav", "1234"); Put("A/two.wav", "1234"); Put("B/three.wav", "1234");
        await Assert.ThrowsAsync<IOException>(() => LanFiles.Manifest(_root, [""], budget: new(Files: 2)));
        await Assert.ThrowsAsync<IOException>(() => LanFiles.Manifest(_root, [""], budget: new(Bytes: 3)));
        await Assert.ThrowsAsync<IOException>(() => LanFiles.Manifest(_root, [""], budget: new(Visited: 2)));
        await Assert.ThrowsAsync<IOException>(() => LanFiles.Manifest(_root, [""], budget: new(Memory: 128)));
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LanFiles.Manifest(_root, [""], cancel.Token));
        Assert.Equal(3, (await LanFiles.Manifest(_root, ["", "A"])).Count);
    }
    [Theory]
    [InlineData("../secret.wav")][InlineData("/absolute")][InlineData("C:/Music")][InlineData("a\\b")]
    [InlineData("a/../b")][InlineData("a//b")][InlineData("CON.wav")][InlineData("a./x")][InlineData("x /.cue")][InlineData(".jeekmusic/state.json")]
    public void RejectsNonportableOrEscapingPaths(string path) => Assert.Throws<IOException>(() => LanFiles.Relative(path));
    [Fact]
    public async Task SelectionNeverEnumeratesOrTransfersUnselectedLibrary()
    {
        Put("Karajan/Album/song.wav", "audio"); Put("Celtic/song.flac", "other"); Put("Private/song.wav", "never"); Put("Karajan/Album/notes.txt", "not music");
        var files = await LanFiles.Manifest(_root, ["Karajan", "Celtic"]);
        Assert.Equal(["Celtic/song.flac", "Karajan/Album/song.wav"], files.Select(f => f.Path));
        Assert.All(files, f => Assert.Empty(f.Hash));
    }
    [Fact]
    public async Task MetadataTreatsSameSizeSameTimeAsEqualButAnyMtimeChangeAsChanged()
    {
        Put("one.wav", "aaaa"); var full = Path.Combine(_root, "one.wav");
        var initial = Assert.Single(await LanFiles.Manifest(_root, [""])); var time = File.GetLastWriteTimeUtc(full);
        File.WriteAllText(full, "bbbb"); File.SetLastWriteTimeUtc(full, time);
        var content = Assert.Single(await LanFiles.Manifest(_root, [""]));
        Assert.Equal(initial.ModifiedNs, content.ModifiedNs); Assert.Equal(initial.Size, content.Size); Assert.Equal(FileMetadata.Version(initial.Size,initial.ModifiedNs),FileMetadata.Version(content.Size,content.ModifiedNs));
        File.SetLastWriteTimeUtc(full, time.AddHours(-1)); var timestamp = Assert.Single(await LanFiles.Manifest(_root, [""]));
        Assert.Equal(content.Hash, timestamp.Hash); Assert.NotEqual(content.ModifiedNs, timestamp.ModifiedNs);
    }
    [Fact]
    public async Task CueDependenciesAndSidecarsAreIncludedWithoutWholeLibrary()
    {
        Put("Chosen/album.cue", "FILE \"../Shared/disc.wav\" WAVE\nTRACK 01 AUDIO\n INDEX 01 00:00:00\n");
        Put("Shared/disc.wav", "audio"); Put("Shared/cover.jpg", "cover"); Put("Other/unselected.wav", "never");
        var files = await LanFiles.Manifest(_root, ["Chosen"],cueCacheDirectory:Path.Combine(_root,".cue-cache"));
        var reads=FileMetadata.SidecarParseBytes;var again=await LanFiles.Manifest(_root,["Chosen"],cueCacheDirectory:Path.Combine(_root,".cue-cache"));Assert.Equal(reads,FileMetadata.SidecarParseBytes);Assert.Equal(files.Count,again.Count);Assert.All(again,f=>Assert.Empty(f.Hash));
        Assert.Contains(files, f => f.Path == "Shared/disc.wav"); Assert.Contains(files, f => f.Path == "Shared/cover.jpg"); Assert.DoesNotContain(files, f => f.Path.StartsWith("Other/"));
        Assert.Contains("Shared/disc.wav", files.Single(f => f.Path.EndsWith(".cue")).Dependencies!);
    }
    [Fact]
    public async Task CueSupportsGbkEncodingBomFirstLineAndCue5ExtensionMismatch()
    {
        var gbkCue = "PERFORMER \"阿卡多\"\r\nTITLE \"魔鬼的颤音\"\r\nFILE \"Accardo.wav\" WAVE\r\n  TRACK 01 AUDIO\r\n    TITLE \"第一首\"\r\n    INDEX 01 00:00:00\r\n  TRACK 02 AUDIO\r\n    TITLE \"第二首\"\r\n    INDEX 01 03:00:00\r\n";
        var fullCue = Path.Combine(_root, "Accardo/Accardo.cue");
        Directory.CreateDirectory(Path.GetDirectoryName(fullCue)!);
        File.WriteAllBytes(fullCue, JeekMusic.Core.Text.Encodings.Gbk.GetBytes(gbkCue));
        Put("Accardo/Accardo.flac", "fLaC-fake");

        // UTF-8 BOM 且首行即为 FILE 声明
        var bomCue = Path.Combine(_root, "BomFirst/disc.cue");
        Directory.CreateDirectory(Path.GetDirectoryName(bomCue)!);
        File.WriteAllBytes(bomCue, [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes("FILE \"disc.flac\" WAVE\nTRACK 01 AUDIO\n INDEX 01 00:00:00\nTRACK 02 AUDIO\n INDEX 01 02:00:00\n")]);
        Put("BomFirst/disc.flac", "fLaC-fake");

        var cacheDir = Path.Combine(_root, ".cue-cache");
        var files = await LanFiles.Manifest(_root, ["Accardo", "BomFirst"], cueCacheDirectory: cacheDir);
        var accardoEntry = files.Single(f => f.Path == "Accardo/Accardo.cue");
        Assert.Contains("Accardo/Accardo.flac", accardoEntry.Dependencies!);
        var bomEntry = files.Single(f => f.Path == "BomFirst/disc.cue");
        Assert.Contains("BomFirst/disc.flac", bomEntry.Dependencies!);
    }
    [Theory]
    [InlineData("../outside.wav")][InlineData("C:\\outside.wav")][InlineData("/outside.wav")][InlineData("..\\outside.wav")]
    public async Task CueCannotEscapeRoot(string dependency)
    {
        Put("album.cue", $"FILE \"{dependency}\" WAVE\n");
        await Assert.ThrowsAsync<IOException>(() => LanFiles.Manifest(_root, [""],cueCacheDirectory:Path.Combine(_root,".cue-cache")));
    }
    [Fact]
    public void RejectsCaseAndUnicodeCollisions()
    {
        Assert.Throws<IOException>(() => LanFiles.CheckCollisions(["A.wav", "a.wav"]));
        Assert.Throws<IOException>(() => LanFiles.CheckCollisions(["é.wav", "e\u0301.wav"]));
    }
    [Fact]
    public void RootReferencesNeverUseSuffixFallbackInEitherDirection()
    {
        var matcher = new BackupRefs.Matcher(new Dictionary<string, string> { ["root:aaa/A/song.wav"] = "managed", ["Other/song.wav"] = "ordinary" });
        Assert.Null(matcher.Match("root:bbb/A/song.wav"));
        Assert.Equal("managed", matcher.Match("root:aaa/A/song.wav"));
        Assert.Equal("ordinary", matcher.Match("song.wav"));
        Assert.Null(new BackupRefs.Matcher(new Dictionary<string, string> { ["root:aaa/A/song.wav"] = "managed" }).Match("song.wav"));
    }
    [Fact]
    public async Task JunctionIsNotFollowedOrAcceptedAsRoot()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = Path.Combine(_root, "Real"); Directory.CreateDirectory(target); Put("Real/song.wav", "audio");
        var link = Path.Combine(_root, "Link");
        // A junction does not need administrator/developer-mode privileges on Windows.
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") { Arguments = $"/c mklink /J \"{link}\" \"{target}\"", CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
        process!.WaitForExit(); Assert.Equal(0, process.ExitCode);
        Assert.Throws<IOException>(() => LanFiles.Resolve(_root, "Link/song.wav"));
        Assert.Throws<IOException>(() => LanFiles.Resolve(link, "", true));
        var files = await LanFiles.Manifest(_root, [""]); Assert.Single(files);
        Directory.Delete(link);
    }
    [Fact]
    public async Task ManifestIncludesDesktopAlignedLosslessAndCompressedAudioFormats()
    {
        var names = new[] { "a.ape", "b.wv", "c.tak", "d.wma", "e.aif", "f.aiff", "g.mpc", "ignore.txt" };
        foreach (var n in names) Put("Formats/" + n, "data");
        var files = await LanFiles.Manifest(_root, ["Formats"]);
        Assert.Equal(
            ["Formats/a.ape", "Formats/b.wv", "Formats/c.tak", "Formats/d.wma", "Formats/e.aif", "Formats/f.aiff", "Formats/g.mpc"],
            files.Select(f => f.Path));
    }
    [Theory]
    [InlineData("album.ape")]
    [InlineData("album.wv")]
    [InlineData("album.tak")]
    [InlineData("album.wma")]
    [InlineData("album.aiff")]
    [InlineData("album.mpc")]
    [InlineData("album.mp3")]
    [InlineData("album.m4a")]
    [InlineData("album.opus")]
    public void ResolveCueDependencySupportsCue5FallbackForExtendedFormats(string actualName)
    {
        Put("Album/" + actualName, "audio");
        var resolved = LanFiles.ResolveCueDependency(_root, "Album/album.wav");
        Assert.Equal("Album/" + actualName, resolved);
        Assert.True(CueResolver.IsImage(actualName));
        Assert.True(CueResolver.IsCandidate(actualName, 10 * 60_000L));
    }
    public void Dispose() => Directory.Delete(_root, true);
}
