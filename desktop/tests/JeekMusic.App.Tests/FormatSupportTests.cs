using JeekMusic.Library;
using JeekMusic.Sync;

namespace JeekMusic.App.Tests;

public sealed class FormatSupportTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "jeek-format-tests-" + Guid.NewGuid().ToString("N"));
    public FormatSupportTests() => Directory.CreateDirectory(_root);

    string WriteBytes(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Theory]
    [InlineData(".ape")]
    [InlineData(".wv")]
    [InlineData(".tak")]
    [InlineData(".wma")]
    [InlineData(".aif")]
    [InlineData(".aiff")]
    [InlineData(".mpc")]
    [InlineData(".flac")]
    [InlineData(".wav")]
    [InlineData(".mp3")]
    [InlineData(".m4a")]
    [InlineData(".ogg")]
    [InlineData(".oga")]
    [InlineData(".opus")]
    public void CueLocatorAndLanSyncSupportAllAlignedFormats(string ext)
    {
        Assert.Contains(ext, CueLocator.ImageExtensions);
        Assert.True(LanFileContent.Supported("Album/track" + ext));
    }

    [Fact]
    public async Task LanFileContentAcceptsValidSignaturesForExtendedAudioFormats()
    {
        var samples = new (string name, byte[] header)[]
        {
            ("a.ape", [0x4d, 0x41, 0x43, 0x20, 0x98, 0x0f, 0x00, 0x00]),
            ("b.ape", [0x49, 0x44, 0x33, 0x03, 0x00, 0x00, 0x00, 0x00]),
            ("c.wv", [0x77, 0x76, 0x70, 0x6b, 0x00, 0x00, 0x00, 0x00]),
            ("d.tak", [0x74, 0x42, 0x61, 0x4b, 0x00, 0x00, 0x00, 0x00]),
            ("e.wma", [0x30, 0x26, 0xb2, 0x75, 0x8e, 0x66, 0xcf, 0x11, 0xa6, 0xd9, 0x00, 0xaa, 0x00, 0x62, 0xce, 0x6c]),
            ("f.aif", [0x46, 0x4f, 0x52, 0x4d, 0x00, 0x00, 0x00, 0x10, 0x41, 0x49, 0x46, 0x46]),
            ("g.aiff", [0x46, 0x4f, 0x52, 0x4d, 0x00, 0x00, 0x00, 0x10, 0x41, 0x49, 0x46, 0x43]),
            ("h.mpc", [0x4d, 0x50, 0x43, 0x4b, 0x00, 0x00, 0x00, 0x00]),
            ("i.mpc", [0x4d, 0x50, 0x2b, 0x07, 0x00, 0x00, 0x00, 0x00]),
        };

        foreach (var (name, header) in samples)
        {
            var path = WriteBytes(name, header);
            var deps = await LanFileContent.Validate(path, "Album/" + name, CancellationToken.None);
            Assert.Empty(deps);
        }
    }

    [Theory]
    [InlineData("fake.ape", new byte[] { 0x4d, 0x5a, 0x90, 0x00 })] // MZ executable
    [InlineData("fake.wv", new byte[] { 0x7f, 0x45, 0x4c, 0x46 })]  // ELF binary
    [InlineData("fake.tak", new byte[] { 0x00, 0x01, 0x02, 0x03 })] // wrong magic
    [InlineData("fake.wma", new byte[] { 0x52, 0x49, 0x46, 0x46 })] // RIFF masquerading as WMA
    [InlineData("fake.aiff", new byte[] { 0x46, 0x4f, 0x52, 0x4d, 0, 0, 0, 0, 0x57, 0x41, 0x56, 0x45 })] // FORM..WAVE
    [InlineData("fake.mpc", new byte[] { 0x23, 0x21, 0x2f, 0x62 })] // #! script
    public async Task LanFileContentRejectsSpoofedOrExecutableExtendedFiles(string name, byte[] header)
    {
        var path = WriteBytes(name, header);
        await Assert.ThrowsAsync<IOException>(() => LanFileContent.Validate(path, "Album/" + name, CancellationToken.None));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
