using JeekMusic.Core.Library;
using JeekMusic.Covers;
using JeekMusic.Library;
using JeekMusic.Settings;

namespace JeekMusic.App.Tests;

public sealed class TagSanitizerBuilderTests
{
    static readonly LibraryFolder Folder = new()
    {
        Id = 1,
        VolumeId = "vol-1",
        PathInVolume = @"\Audiobooks\",
        Root = @"D:\Audiobooks\",
        DisplayName = "Audiobooks",
    };

    static readonly ScanConfig Config = new(ArtistSplitConfig.Default, InferFromFileName: true, FileNameFormat.ARTIST_TITLE, LegacyCharset: null);

    [Fact]
    public void UrlAdTitleAndAlbumFallBackDirectlyToFileName()
    {
        var builder = new TrackBuilder(Config);
        var file = new AudioFile(Folder, @"凡人修仙传\", "凡人修仙传 - 第001集.mp3", 100, 2048);
        var tags = new TrackTags("www.ting89.com", ["https://www.ting89.com"], "http://www.ting89.com", "www.ting89.com", 1, null, null, null, 60000, 128, 44100, null, 2, "mp3", false, false, null);

        var track = builder.Build(file, tags, existingId: 0);

        Assert.Equal("凡人修仙传 - 第001集", track.Title);
        Assert.Equal("www.ting89.com", track.TitleTag);
        Assert.Null(track.Album);
        Assert.Null(track.AlbumArtist);
        Assert.Null(track.AlbumKey);
        Assert.Equal("", track.ArtistDisplay);
        Assert.Empty(track.Artists);
        Assert.False(track.ArtistInferred);
        Assert.Equal(["凡人修仙传 - 第001集.jpg"], CoverService.HiddenNames(track));
    }

    [Fact]
    public void UrlAdTitlePreservesLegitimateNarratorArtist()
    {
        var builder = new TrackBuilder(Config);
        var file = new AudioFile(Folder, "", "第002集 拜师.mp3", 100, 2048);
        var tags = new TrackTags("幻听网 www.520tingshu.com", ["艾宝良"], "【520tingshu.com】", null, 2, null, null, null, 60000, 128, 44100, null, 2, "mp3", false, false, null);

        var track = builder.Build(file, tags, existingId: 0);

        Assert.Equal("第002集 拜师", track.Title);
        Assert.Null(track.Album);
        Assert.Null(track.AlbumKey);
        Assert.Equal("艾宝良", track.ArtistDisplay);
        Assert.Equal(["艾宝良"], track.Artists);
    }

    [Fact]
    public void NormalEmptyTagsStillInferFromFileName()
    {
        var builder = new TrackBuilder(Config);
        var file = new AudioFile(Folder, "", "周杰伦 - 晴天.mp3", 100, 2048);
        var tags = new TrackTags(null, [], "叶惠美", null, 3, null, null, null, 269000, 320, 44100, null, 2, "mp3", false, false, null);

        var track = builder.Build(file, tags, existingId: 0);

        Assert.Equal("晴天", track.Title);
        Assert.Equal("周杰伦", track.ArtistDisplay);
        Assert.Equal("叶惠美", track.Album);
        Assert.True(track.ArtistInferred);
    }

    [Fact]
    public void StartupSanitizerCleansExistingDatabaseTracksWithoutRescan()
    {
        var temp = Path.Combine(Path.GetTempPath(), "jeek-url-tag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using var db = new LibraryDb(Path.Combine(temp, "library.db"));
            var settings = new SettingsStore(Path.Combine(temp, "settings.json"));
            var folderId = db.AddFolder("vol-1", @"\Audiobooks\", @"D:\Audiobooks\", "Audiobooks");
            db.InTransaction(() =>
            {
                db.ReplaceFile(db.CurrentTransaction!, folderId, "", "三体 - 第001集.mp3", [
                    new Track
                    {
                        TrackKey = "vol-1|\\audiobooks\\三体 - 第001集.mp3",
                        FolderId = folderId,
                        Dir = "",
                        FileName = "三体 - 第001集.mp3",
                        TitleTag = "http://www.ting89.com",
                        Title = "http://www.ting89.com",
                        Album = "www.ting89.com",
                        AlbumArtist = "www.ting89.com",
                        AlbumKey = "d:www.ting89.com|vol-1:\\Audiobooks\\",
                        ArtistRaw = "www.ting89.com",
                        ArtistDisplay = "www.ting89.com",
                        Artists = ["www.ting89.com"],
                        Mtime = 100,
                        Size = 2048,
                        SortTitle = "http://www.ting89.com",
                        SortFile = "三体 - 第001集.mp3",
                        SortArtist = "www.ting89.com",
                    },
                ]);
            });

            using var library = new LibraryService(db, settings);
            Assert.Equal(1, library.SanitizeUrlAdTagsCore());
            Assert.Equal(0, library.SanitizeUrlAdTagsCore());

            var cleaned = Assert.Single(db.AllTracks());
            Assert.Equal("三体 - 第001集", cleaned.Title);
            Assert.Null(cleaned.Album);
            Assert.Null(cleaned.AlbumArtist);
            Assert.Null(cleaned.AlbumKey);
            Assert.Equal("", cleaned.ArtistDisplay);
            Assert.Empty(cleaned.Artists);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }
}
