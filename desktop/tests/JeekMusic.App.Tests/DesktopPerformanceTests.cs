using System.Diagnostics;
using JeekMusic.Core.Library;
using JeekMusic.Core.Queue;
using JeekMusic.Core.Sync;
using JeekMusic.Covers;
using JeekMusic.Library;
using JeekMusic.Settings;
using JeekMusic.Sync;
using Xunit.Abstractions;

namespace JeekMusic.App.Tests;

public sealed class DesktopPerformanceTests(ITestOutputHelper output)
{
    static (LibraryFolder Folder, List<Track> Tracks, Dictionary<string, SongTags> Tags, Dictionary<string, SingingLanguage> Languages)
        CreateSyntheticLibrary(int folderDepth = 4, int branchFactor = 4, int tracksPerLeaf = 40)
    {
        var folder = new LibraryFolder
        {
            Id = 1,
            Identity = "perf-folder-id",
            VolumeId = "{perf-vol}",
            PathInVolume = "\\Music\\",
            Root = "C:\\PerfMusic\\",
            DisplayName = "PerfMusic",
            Available = true,
        };

        var artists = new[]
        {
            "周杰伦", "林俊杰", "陈奕迅", "王菲", "邓紫棋", "张学友", "李荣浩", "薛之谦",
            "Taylor Swift", "Adele", "Coldplay", "Linkin Park", "Hans Zimmer", "久石譲", "米津玄師", "YOASOBI",
            "莫扎特", "贝多芬", "肖邦", "德彪西", "AC/DC", "Simon & Garfunkel", "王力宏", "陶喆",
        };
        var albums = new[]
        {
            "七里香", "叶惠美", "范特西", "依然范特西", "八度空间", "江南", "曹操", "学不会",
            "1989", "21", "Parachutes", "Hybrid Theory", "Interstellar", "千与千寻", "STRAY SHEEP", "THE BOOK",
            "夜曲集", "月光奏鸣曲", "交响曲第五号", "月光", "Back in Black", "Bridge Over Troubled Water",
        };
        var titles = new[]
        {
            "夜曲", "晴天", "七里香", "稻香", "青花瓷", "江南", "修炼爱情", "十年",
            "浮夸", "红豆", "泡沫", "吻别", "模特", "演员", "Love Story", "Rolling in the Deep",
            "Yellow", "Numb", "Time", "Summer", "Lemon", "夜に駆ける", "第1号交响曲", "第10号交响曲",
        };

        var dirs = new List<string> { "" };
        void BuildDirs(string prefix, int depth)
        {
            if (depth == 0) return;
            for (var i = 1; i <= branchFactor; i++)
            {
                var next = $"{prefix}目录{depth:00}_分支{i:00}\\";
                dirs.Add(next);
                BuildDirs(next, depth - 1);
            }
        }
        BuildDirs("", folderDepth);

        var tracks = new List<Track>(dirs.Count * tracksPerLeaf);
        var tags = new Dictionary<string, SongTags>(dirs.Count * tracksPerLeaf);
        var languages = new Dictionary<string, SingingLanguage>(dirs.Count * tracksPerLeaf / 2);
        long id = 1;
        foreach (var dir in dirs)
        {
            for (var i = 0; i < tracksPerLeaf; i++)
            {
                var artist = artists[(int)(id % artists.Length)];
                var album = albums[(int)(id % albums.Length)];
                var title = $"{titles[(int)(id % titles.Length)]} {i + 1}";
                var fileName = $"{i + 1:00} - {artist} - {title}.flac";
                var key = $"{folder.VolumeId}|{folder.PathInVolume.ToLowerInvariant()}{dir.ToLowerInvariant()}{fileName.ToLowerInvariant()}";
                var track = new Track
                {
                    Id = id,
                    TrackKey = key,
                    FolderId = folder.Id,
                    Dir = dir,
                    FileName = fileName,
                    TitleTag = title,
                    Title = title,
                    Album = album,
                    AlbumArtist = artist,
                    AlbumKey = AlbumKeys.Of(album, artist, folder.VolumeId, folder.PathInVolume + dir),
                    ArtistRaw = artist,
                    ArtistDisplay = artist,
                    Artists = [artist],
                    TrackNo = i + 1,
                    DiscNo = 1,
                    Year = 2000 + (int)(id % 26),
                    DurationMs = 180_000 + (id % 120) * 1000,
                    Codec = "flac",
                    SampleRate = 44100,
                    BitsPerSample = 16,
                    Channels = 2,
                    HasEmbeddedCover = false,
                    HasEmbeddedLyrics = false,
                    Mtime = DateTime.UnixEpoch.Ticks + id * TimeSpan.TicksPerSecond,
                    Size = 10_000_000 + id,
                    SortTitle = Core.Text.SortKeys.SortKey(title),
                    SortFile = Core.Text.SortKeys.SortKey(fileName),
                    SortArtist = Core.Text.SortKeys.SortKey(artist),
                };
                tracks.Add(track);
                tags[key] = new SongTags(
                    Mood: (id % 3 == 0) ? "SPORT" : "NON_SPORT",
                    Voice: (id % 4 == 0) ? "INSTRUMENTAL" : "VOCAL",
                    Genre: (id % 5 == 0) ? "CLASSICAL" : "NON_CLASSICAL",
                    MoodManual: id % 10 == 0,
                    VoiceManual: false,
                    GenreManual: false,
                    Calmness: (id % 2 == 0) ? "CALM" : "NON_CALM",
                    CalmnessManual: false);
                if (id % 2 == 0)
                    languages[key] = new SingingLanguage("known", ["zh"], "AUTO");
                id++;
            }
        }
        return (folder, tracks, tags, languages);
    }

    [Fact]
    public void BenchmarkLibrarySnapshotSearchSortFilterAndNavCount()
    {
        var (folder, tracks, tags, languages) = CreateSyntheticLibrary(folderDepth: 4, branchFactor: 4, tracksPerLeaf: 40);
        output.WriteLine($"Synthetic library: {tracks.Count} tracks");

        Core.Text.Pinyin.Preload();

        var sw = Stopwatch.StartNew();
        var snapshot = new LibrarySnapshot([folder], tracks, tags, languages);
        var snapshotMs = sw.Elapsed.TotalMilliseconds;

        // Verify DirNode.TotalTrackCount matches AllTracks().Count() everywhere
        void AssertCounts(DirNode node)
        {
            Assert.Equal(node.AllTracks().Count(), node.TotalTrackCount);
            foreach (var c in node.Children) AssertCounts(c);
        }
        AssertCounts(snapshot.Roots[0]);

        sw.Restart();
        var searchIndex = SearchIndex.For(snapshot);
        var searchIndexMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        var searchHits = ListBuilder.Search(snapshot, "zjl").ToList();
        var artistHits = SearchIndex.Artists(snapshot, "zjl").ToList();
        var searchQueryMs = sw.Elapsed.TotalMilliseconds;
        Assert.NotEmpty(searchHits);
        Assert.Contains(artistHits, a => a.Name == "周杰伦");

        sw.Restart();
        var filter = ListBuilder.FilterOf(snapshot, ["SPORT", "VOCAL", "CHINESE"])!;
        var filtered = snapshot.Tracks.Where(filter).ToList();
        var filterMs = sw.Elapsed.TotalMilliseconds;
        Assert.NotEmpty(filtered);
        Assert.All(filtered, t =>
        {
            Assert.Equal("SPORT", snapshot.Tags[t.TrackKey].Mood);
            Assert.Equal("VOCAL", snapshot.Tags[t.TrackKey].Voice);
            Assert.True(snapshot.Languages[t.TrackKey].Matches("CHINESE"));
        });

        sw.Restart();
        var recursiveSorted = ListBuilder.Sort(snapshot.Tracks.ToList(), ListKind.FolderRecursive, JeekMusic.Settings.SongSort.FileName, false);
        var recursiveSortMs = sw.Elapsed.TotalMilliseconds;
        Assert.Equal(tracks.Count, recursiveSorted.Count);
        for (var i = 1; i < recursiveSorted.Count; i++)
            Assert.True(SongOrder.CompareFile(recursiveSorted[i - 1], recursiveSorted[i], ListKind.FolderRecursive) <= 0);

        var recursiveDesc = ListBuilder.Sort(snapshot.Tracks.ToList(), ListKind.FolderRecursive, JeekMusic.Settings.SongSort.FileName, true);
        for (var i = 1; i < recursiveDesc.Count; i++)
            Assert.True(SongOrder.CompareFile(recursiveDesc[i - 1], recursiveDesc[i], ListKind.FolderRecursive) >= 0);

        sw.Restart();
        var albumSorted = ListBuilder.Sort(snapshot.Tracks.ToList(), ListKind.FolderRecursive, JeekMusic.Settings.SongSort.Album, false);
        var albumSortMs = sw.Elapsed.TotalMilliseconds;
        Assert.Equal(tracks.Count, albumSorted.Count);

        var leafDirs = tracks.Select(t => t.Dir).Distinct().ToArray();
        sw.Restart();
        for (var i = 0; i < 5000; i++)
        {
            var node = snapshot.Node(folder.Id, leafDirs[i % leafDirs.Length]);
            Assert.NotNull(node);
        }
        var nodeLookupMs = sw.Elapsed.TotalMilliseconds;
        // Also verify lookup without trailing backslash
        Assert.NotNull(snapshot.Node(folder.Id, leafDirs[1].TrimEnd('\\')));

        output.WriteLine($"Snapshot build: {snapshotMs:F1} ms");
        output.WriteLine($"SearchIndex build: {searchIndexMs:F1} ms");
        output.WriteLine($"Search query ('zjl'): {searchQueryMs:F1} ms (tracks={searchHits.Count}, artists={artistHits.Count})");
        output.WriteLine($"Tag+Language filter: {filterMs:F1} ms (matched={filtered.Count})");
        output.WriteLine($"FolderRecursive FileName sort: {recursiveSortMs:F1} ms");
        output.WriteLine($"Album sort: {albumSortMs:F1} ms");
        output.WriteLine($"5000 DirNode lookups: {nodeLookupMs:F1} ms");
    }

    [Fact]
    public async Task BenchmarkLanManifestAndDeltaAndDbBatch()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "jeek-perf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var musicDir = Path.Combine(tempRoot, "music");
            Directory.CreateDirectory(musicDir);
            for (var d = 0; d < 100; d++)
            {
                var sub = Path.Combine(musicDir, $"Group_{d / 10:00}", $"Album_{d:000}");
                Directory.CreateDirectory(sub);
                for (var f = 0; f < 20; f++)
                    File.WriteAllBytes(Path.Combine(sub, $"{f + 1:00}_track.mp3"), [(byte)f, 1, 2, 3]);
            }

            var sw = Stopwatch.StartNew();
            var dirs = LanFiles.Directories(musicDir, "");
            var subDirs = LanFiles.Directories(musicDir, "Group_00");
            var dirMs = sw.Elapsed.TotalMilliseconds;
            Assert.Equal(10, dirs.Count);
            Assert.Equal(10, subDirs.Count);

            sw.Restart();
            var manifest = await LanFiles.Manifest(musicDir, [""]);
            var manifestMs = sw.Elapsed.TotalMilliseconds;
            Assert.Equal(2000, manifest.Count);

            var syncDir = Path.Combine(tempRoot, "sync");
            using var store = new LanFileSyncStore(syncDir);
            var open = store.Open("dev-1", "owner-1", "root-1", Guid.NewGuid().ToString(), [""]);
            var scope = open["scope"]!.GetValue<string>();

            sw.Restart();
            var delta = store.Delta(scope, "", manifest, [""], _ => 1000L, CancellationToken.None);
            var deltaMs = sw.Elapsed.TotalMilliseconds;
            Assert.Equal(2000, delta["total"]!.GetValue<int>());

            var dbPath = Path.Combine(tempRoot, "lib.db");
            using var db = new LibraryDb(dbPath);
            var folderId = db.AddFolder("{perf-vol}", "\\music\\", musicDir + "\\", "Music");
            var sampleTracks = new List<Track>(2000);
            for (var i = 0; i < 2000; i++)
            {
                var relDir = $"Group_{i / 200:00}\\Album_{i / 20:000}\\";
                var fileName = $"{(i % 20) + 1:00}_track.mp3";
                sampleTracks.Add(new Track
                {
                    Id = 0,
                    TrackKey = $"perf|{i}",
                    FolderId = folderId,
                    Dir = relDir,
                    FileName = fileName,
                    Title = $"Song {i}",
                    ArtistDisplay = "Artist",
                    Artists = ["Artist"],
                    Album = $"Album {i / 20}",
                    AlbumKey = $"a:album {i / 20}|artist",
                    DurationMs = 180_000,
                    Mtime = 1000 + i,
                    Size = 4,
                    SortTitle = $"song {i}",
                    SortFile = fileName,
                    SortArtist = "artist",
                });
            }

            sw.Restart();
            var emptyIds = new Dictionary<string, long>();
            lock (db.Gate)
            {
                using var tx = db.Begin();
                using var writer = db.CreateTrackBatchWriter(tx);
                foreach (var t in sampleTracks)
                    writer.Replace(emptyIds, [t]);
                tx.Commit();
            }
            var dbWriteMs = sw.Elapsed.TotalMilliseconds;

            // Verify FileStatesWithIds & AllSongTags & Languages equivalence
            var (states, idsByFile) = db.FileStatesWithIds(folderId);
            Assert.Equal(2000, states.Count);
            Assert.Equal(2000, idsByFile.Count);

            db.SetTags([
                ("perf|0", "MOOD", "SPORT", "MANUAL"),
                ("perf|0", "VOICE", "VOCAL", "PERSONAL"),
                ("perf|0", "GENRE", "CLASSICAL", "AUTO"),
                ("perf|0", "CALMNESS", "NON_CALM", "AUTO"),
            ]);
            var songTags = db.AllSongTags();
            Assert.True(songTags.TryGetValue("perf|0", out var t0Tags));
            Assert.Equal("SPORT", t0Tags.Mood);
            Assert.Equal("MANUAL", t0Tags.Source("MOOD"));
            Assert.Equal("PERSONAL", t0Tags.Source("VOICE"));
            Assert.Equal("AUTO", t0Tags.Source("GENRE"));
            Assert.Equal("NON_CALM", t0Tags.Calmness);
            Assert.True(t0Tags.HasManual);

            sw.Restart();
            var allTracks = db.AllTracks();
            var allTags = db.AllSongTags();
            var langs = db.Languages(allTracks);
            var dbReadMs = sw.Elapsed.TotalMilliseconds;
            Assert.Equal(2000, allTracks.Count);
            Assert.Single(allTags);
            Assert.Empty(langs);

            output.WriteLine($"LanFiles.Directories (20 dirs): {dirMs:F1} ms");
            output.WriteLine($"LanFiles.Manifest (2,000 files): {manifestMs:F1} ms");
            output.WriteLine($"LanFileSyncStore.Delta (2,000 files): {deltaMs:F1} ms");
            output.WriteLine($"LibraryDb.TrackBatchWriter (2,000 tracks): {dbWriteMs:F1} ms");
            output.WriteLine($"LibraryDb read 2,000 tracks (AllTracks+AllSongTags+Languages): {dbReadMs:F1} ms");
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch (IOException) { }
        }
    }
}
