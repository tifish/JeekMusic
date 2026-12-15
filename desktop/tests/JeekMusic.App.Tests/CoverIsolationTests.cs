using Avalonia.Headless;
using Avalonia.Threading;
using JeekMusic.Core.Library;
using JeekMusic.Core.Online;
using JeekMusic.Covers;
using JeekMusic.Library;
using JeekMusic.Online;
using JeekMusic.Settings;
using SkiaSharp;
using OnlineSource = JeekMusic.Core.Online.OnlineSource;

namespace JeekMusic.App.Tests;

[Collection("Avalonia UI")]
public sealed class CoverIsolationTests
{
    static async Task Run(Action test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(test, default);
    }

    static byte[] SolidJpeg(byte r, byte g, byte b)
    {
        using var bmp = new SKBitmap(32, 32);
        using (var canvas = new SKCanvas(bmp)) canvas.Clear(new SKColor(r, g, b));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    sealed class CoverFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "jeek-cover-iso-" + Guid.NewGuid().ToString("N"));
        public LibraryDb Db { get; }
        public SettingsStore Settings { get; }
        public LibraryService Library { get; }
        public CoverService Covers { get; }
        readonly long _folderId;

        public CoverFixture()
        {
            Directory.CreateDirectory(Root);
            Db = new LibraryDb(Path.Combine(Root, "library.db"));
            Settings = new SettingsStore(Path.Combine(Root, "settings.json"));
            _folderId = Db.AddFolder("vol-1", @"\Singles\", Root + @"\", "Singles");
            Library = new LibraryService(Db, Settings);
            Covers = new CoverService(Library, Settings);
        }

        public Track AddTrack(string fileName, string title, string artist, string? album, string? albumArtist = null, long durationMs = 229_001, byte[]? sidecarCover = null)
        {
            var audioPath = Path.Combine(Root, fileName);
            File.WriteAllBytes(audioPath, [0x01, 0x02, 0x03]);
            if (sidecarCover is not null)
                File.WriteAllBytes(Path.Combine(Root, Path.GetFileNameWithoutExtension(fileName) + ".jpg"), sidecarCover);
            var info = new FileInfo(audioPath);
            var albumKey = AlbumKeys.Of(album, albumArtist, "vol-1", @"\Singles\");
            var key = "vol-1|" + (@"\singles\" + fileName).ToLowerInvariant();
            using var tx = Db.Begin();
            Db.ReplaceFile(tx, _folderId, "", fileName, [new Track
            {
                FolderId = _folderId,
                TrackKey = key,
                Dir = "",
                FileName = fileName,
                TitleTag = title,
                Title = title,
                Album = album,
                AlbumArtist = albumArtist,
                AlbumKey = albumKey,
                ArtistRaw = artist,
                ArtistDisplay = artist,
                Artists = [artist],
                DurationMs = durationMs,
                Mtime = info.LastWriteTimeUtc.Ticks,
                Size = info.Length,
                SortTitle = title,
                SortFile = fileName,
                SortArtist = artist,
            }]);
            tx.Commit();
            Library.RebuildSnapshot();
            Dispatcher.UIThread.RunJobs();
            return Library.Snapshot.Tracks.Single(t => t.TrackKey == key);
        }

        public void Dispose()
        {
            Db.Dispose();
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    [Fact]
    public Task SameAlbumWithoutAlbumArtistDoesNotShareCoverAcrossDifferentArtists() => Run(() =>
    {
        using var f = new CoverFixture();
        var yuyiCover = SolidJpeg(220, 40, 40);
        var yuyi = f.AddTrack("于奕 - 大梦归.mp3", "大梦归", "于奕", "大梦归", albumArtist: null, durationMs: 219_611, sidecarCover: yuyiCover);
        var zhoushen = f.AddTrack("周深 - 大梦归.ogg", "大梦归", "周深", "大梦归", albumArtist: null, durationMs: 229_001, sidecarCover: null);

        // Both tracks have the same directory-scoped AlbumKey, but must have distinct CoverKey / CacheKey.
        Assert.Equal(yuyi.AlbumKey, zhoushen.AlbumKey);
        Assert.NotEqual(CoverService.CoverKey(yuyi), CoverService.CoverKey(zhoushen));
        Assert.NotEqual(CoverService.CacheKey(yuyi), CoverService.CacheKey(zhoushen));

        // 周深 must NOT inherit 于奕 into AlbumOf or borrow 于奕's cover.
        Assert.Equal([zhoushen.Id], f.Covers.AlbumOf(zhoushen).Select(t => t.Id).ToArray());
        Assert.Equal([yuyi.Id], f.Covers.AlbumOf(yuyi).Select(t => t.Id).ToArray());
        Assert.Null(f.Covers.AlbumImage(zhoushen));
        Assert.Equal(yuyiCover, f.Covers.AlbumImage(yuyi));
    });

    [Fact]
    public Task SameAlbumWithoutAlbumArtistPreservesDistinctOwnCoversForEachArtist() => Run(() =>
    {
        using var f = new CoverFixture();
        var coverA = SolidJpeg(20, 180, 40);
        var coverB = SolidJpeg(40, 80, 220);
        var he = f.AddTrack("何杰玲 - 广寒宫.mp3", "广寒宫", "何杰玲", "广寒宫", albumArtist: null, sidecarCover: coverA);
        var wu = f.AddTrack("吴碧霞 - 广寒宫.mp3", "广寒宫", "吴碧霞", "广寒宫", albumArtist: null, sidecarCover: coverB);

        Assert.Equal(he.AlbumKey, wu.AlbumKey);
        Assert.NotEqual(CoverService.CacheKey(he), CoverService.CacheKey(wu));
        Assert.Equal(coverA, f.Covers.AlbumImage(he));
        Assert.Equal(coverB, f.Covers.AlbumImage(wu));
    });

    [Fact]
    public Task SameArtistWithoutAlbumArtistStillSharesCoverIncludingTraditionalSimplified() => Run(() =>
    {
        using var f = new CoverFixture();
        var cover = SolidJpeg(100, 100, 200);
        var t1 = f.AddTrack("陈奕迅 - 浮夸.mp3", "浮夸", "陈奕迅", "U87", albumArtist: null, sidecarCover: cover);
        var t2 = f.AddTrack("陳奕迅 - 夕阳无限好.mp3", "夕阳无限好", "陳奕迅", "U87", albumArtist: null, sidecarCover: null);

        Assert.Equal(CoverService.CoverKey(t1), CoverService.CoverKey(t2));
        Assert.Equal(2, f.Covers.AlbumOf(t2).Count);
        Assert.Equal(cover, f.Covers.AlbumImage(t2));
    });

    [Fact]
    public Task ExplicitAlbumArtistStillSharesCoverAcrossDifferentTrackArtists() => Run(() =>
    {
        using var f = new CoverFixture();
        var cover = SolidJpeg(240, 200, 60);
        var t1 = f.AddTrack("01.mp3", "Song 1", "Singer A", "Best Compilation", albumArtist: "Various Artists", sidecarCover: cover);
        var t2 = f.AddTrack("02.mp3", "Song 2", "Singer B", "Best Compilation", albumArtist: "Various Artists", sidecarCover: null);

        Assert.Equal(CoverService.CoverKey(t1), CoverService.CoverKey(t2));
        Assert.Equal(2, f.Covers.AlbumOf(t2).Count);
        Assert.Equal(cover, f.Covers.AlbumImage(t2));
    });

    [Fact]
    public void CoverClientRejectsShortFakeClipAndPrefersExactArtistAndDuration()
    {
        var temp = Path.Combine(Path.GetTempPath(), "jeek-cover-client-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var client = new CoverClient(new SettingsStore(Path.Combine(temp, "settings.json")), new NetEaseMusic(), new QqMusic());

            // NetEase real-world response: 于奕 (artist mismatch) + 31s fan clip 周深-, 拾夕. (duration mismatch)
            var neteaseCandidates = new[]
            {
                new CoverCandidate(OnlineSource.NETEASE, "大梦归", "于奕", "大梦归", "https://t/1", ["https://i/1"], DurationMs: 219_559),
                new CoverCandidate(OnlineSource.NETEASE, "大梦归", "周深-, 拾夕.", "大梦归", "https://t/2", ["https://i/2"], DurationMs: 31_616),
            };
            Assert.Empty(client.SelectBestCandidates(neteaseCandidates, "大梦归", "周深", "大梦归", durationMs: 229_001));

            // iTunes TW real-world response: official single vs instrumental vs collaboration
            var itunesCandidates = new[]
            {
                new CoverCandidate(OnlineSource.ITUNES, "大夢歸 (伴奏版)", "周深", "大夢歸(電視劇《蘭香如故》主題曲) - Single", "https://t/inst", ["https://i/inst"], DurationMs: 229_001),
                new CoverCandidate(OnlineSource.ITUNES, "大夢歸", "周深, 拾夕", "大夢歸", "https://t/collab", ["https://i/collab"], DurationMs: 229_001),
                new CoverCandidate(OnlineSource.ITUNES, "大夢歸", "周深", "大夢歸(電視劇《蘭香如故》主題曲) - Single", "https://t/official", ["https://i/official"], DurationMs: 229_001),
            };
            var selected = client.SelectBestCandidates(itunesCandidates, "大梦归", "周深", "大梦归", durationMs: 229_001);
            Assert.Equal("https://t/official", selected[0].ThumbUrl);

            // Candidate without duration (e.g. MusicBrainz release group) is still accepted.
            var mbCandidates = new[]
            {
                new CoverCandidate(OnlineSource.MUSICBRAINZ, "大梦归", "周深", "大梦归", "https://t/mb", ["https://i/mb"], DurationMs: null),
            };
            Assert.Single(client.SelectBestCandidates(mbCandidates, "大梦归", "周深", "大梦归", durationMs: 229_001));
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void OnlineLyricsSelectionPrefersExactArtistAndClosestDuration()
    {
        var temp = Path.Combine(Path.GetTempPath(), "jeek-lyrics-client-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var client = new OnlineLyricsClient(new SettingsStore(Path.Combine(temp, "settings.json")), new LrcLibClient(), new NetEaseMusic(), new QqMusic());
            var songs = new[]
            {
                new OnlineSong(OnlineSource.NETEASE, "short", "大梦归", "周深-, 拾夕.", "大梦归", 31_616, null, null),
                new OnlineSong(OnlineSource.QQ, "collab", "大梦归", "周深, 其他人", "大梦归", 229_000, null, null),
                new OnlineSong(OnlineSource.QQ, "exact-far", "大梦归", "周深", "大梦归", 232_000, null, null),
                new OnlineSong(OnlineSource.QQ, "exact-close", "大梦归", "周深", "大梦归", 229_001, null, null),
            };
            var selected = client.SelectBestSongs(songs, "大梦归", "周深", durationSec: 229);
            Assert.Equal(["exact-close", "exact-far", "collab"], selected.Select(s => s.Id).ToArray());
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }
}
