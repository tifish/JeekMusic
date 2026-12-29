using Avalonia;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using JeekMusic.Analysis;
using JeekMusic.Core.Analysis;
using JeekMusic.Covers;
using JeekMusic.Infrastructure;
using JeekMusic.Library;
using JeekMusic.Lyrics;
using JeekMusic.Online;
using JeekMusic.Playback;
using JeekMusic.Settings;
using JeekMusic.Sync;
using JeekMusic.UI;
using JeekMusic.UI.ViewModels;

namespace JeekMusic.App.Tests;

public sealed class MemoryOptimizationTests
{
    static Track MakeTrack(long id, string dir, string album, string albumArtist, string artist, string genre, string codec) => new()
    {
        Id = id,
        TrackKey = $"vol|\\{dir}{id}.flac".ToLowerInvariant(),
        FolderId = 1,
        Dir = dir,
        FileName = $"{id}.flac",
        Title = $"Song {id}",
        Album = album,
        AlbumArtist = albumArtist,
        ArtistDisplay = artist,
        Artists = [artist],
        Genre = genre,
        Codec = codec,
        DurationMs = 185_000,
        Mtime = new DateTime(2025, 5, 1, 12, 0, 0, DateTimeKind.Utc).Ticks,
        Size = 1024,
    };

    [Fact]
    public void MpvBaseOptionsCapDemuxerAndCacheBuffers()
    {
        var options = Mpv.BaseOptions().ToDictionary(o => o.Item1, o => o.Item2);
        Assert.Equal("16MiB", options["demuxer-max-bytes"]);
        Assert.Equal("4MiB", options["demuxer-max-back-bytes"]);
        Assert.Equal("10", options["cache-secs"]);
    }

    [Fact]
    public async Task MemoryMaintenanceTriggersByManagedThresholdWindowHideAndSyncBatch()
    {
        var collections = 0;
        var idleRuns = 0;
        long fakeMemory = 32L * 1024 * 1024;
        var collected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idleDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var m = new MemoryMaintenance(
            debounce: TimeSpan.FromMilliseconds(40),
            thresholdBytes: 64L * 1024 * 1024,
            onIdleMaintenance: () => { Interlocked.Increment(ref idleRuns); idleDone.TrySetResult(); },
            getTotalMemory: () => Volatile.Read(ref fakeMemory),
            collect: () => { Interlocked.Increment(ref collections); collected.TrySetResult(); });

        // Small library below threshold: runs idle maintenance, skips GC.
        m.AfterLibraryWork(tracks: 50);
        await idleDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(30);
        Assert.Equal(0, Volatile.Read(ref collections));
        Assert.Equal(1, Volatile.Read(ref idleRuns));

        // Above threshold: triggers even for small track count (no 10,000 gate) and debounces burst.
        Volatile.Write(ref fakeMemory, 80L * 1024 * 1024);
        m.AfterLibraryWork(tracks: 10);
        m.AfterLanSyncBatch();
        await collected.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, Volatile.Read(ref collections));

        // Window hidden below threshold still triggers compacting GC even if library work arrives during debounce.
        Volatile.Write(ref fakeMemory, 32L * 1024 * 1024);
        var hiddenCollected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var m2 = new MemoryMaintenance(
            debounce: TimeSpan.FromMilliseconds(40),
            thresholdBytes: 64L * 1024 * 1024,
            getTotalMemory: () => Volatile.Read(ref fakeMemory),
            collect: () => hiddenCollected.TrySetResult());
        m2.OnWindowHidden();
        m2.AfterLibraryWork(tracks: 1);
        await hiddenCollected.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void GradientBackdropUsesQuarterResolutionCappedAt512()
    {
        Assert.Equal(new PixelSize(400, 225), GradientBackdrop.TargetPixelSize(new Size(1600, 900)));
        Assert.Equal(new PixelSize(512, 288), GradientBackdrop.TargetPixelSize(new Size(3840, 2160)));
        Assert.Equal(new PixelSize(1, 1), GradientBackdrop.TargetPixelSize(new Size(2, 2)));
        Assert.Equal(default, GradientBackdrop.TargetPixelSize(new Size(0, 100)));

        var backdrop = new GradientBackdrop();
        backdrop.ReleaseBitmap();
        Assert.False(backdrop.HasBitmap);
    }

    [Fact]
    public void LruCacheEvictsLeastRecentlyUsedAndSupportsRemoveWhere()
    {
        var cache = new LruCache<string, int>(3, StringComparer.Ordinal);
        cache.Set("a", 1);
        cache.Set("b", 2);
        cache.Set("c", 3);
        Assert.True(cache.TryGet("a", out var a) && a == 1); // "a" becomes MRU; "b" is LRU
        cache.Set("d", 4);
        Assert.Equal(3, cache.Count);
        Assert.False(cache.TryGet("b", out _));
        Assert.True(cache.TryGet("a", out _));

        var removed = new List<string>();
        cache.RemoveWhere((k, v) => v >= 3, removed.Add);
        Assert.Equal(2, removed.Count);
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void LyricsServiceCacheIsBoundedAndEmbeddedResetsOnSnapshot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jeek-lyrics-mem-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var db = new LibraryDb(Path.Combine(dir, "library.sqlite"));
            var settings = new SettingsStore(Path.Combine(dir, "settings.json"));
            using var library = new LibraryService(db, settings);
            var lyrics = new LyricsService(library);

            for (var i = 0; i < LyricsService.MemoryCacheLimit + 30; i++)
            {
                var t = MakeTrack(i + 1, "Album\\", "A", "AA", "Art", "Pop", "flac");
                lyrics.Load(t);
                lyrics.NoteEmbedded(t);
            }
            Assert.Equal(LyricsService.MemoryCacheLimit, lyrics.CacheCount);
            Assert.Equal(LyricsService.MemoryCacheLimit + 30, lyrics.EmbeddedCount);

            // Clearing via SnapshotChanged path (direct event dispatch in headless test).
            var evt = typeof(LibraryService).GetField("SnapshotChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            ((Action?)evt?.GetValue(library))?.Invoke();
            Assert.Equal(0, lyrics.EmbeddedCount);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void OnlineFeaturePendingAndStagedCachesAreBounded()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jeek-online-mem-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var db = new LibraryDb(Path.Combine(dir, "library.sqlite"));
            var settings = new SettingsStore(Path.Combine(dir, "settings.json"));
            using var app = new AppServices(settings, db, lib => new PlayerService(lib, _ => throw new InvalidOperationException()));
            var online = new OnlineFeature(app);

            for (var i = 0; i < OnlineFeature.MaxPendingCovers + 50; i++)
                online.AddPendingCover($"cover-{i}");
            Assert.Equal(OnlineFeature.MaxPendingCovers, online.PendingCoversCount);

            for (var i = 0; i < OnlineFeature.MaxPendingLyrics + 50; i++)
            {
                var t = MakeTrack(i + 1, "", "A", "AA", "Art", "Pop", "flac");
                online.SetPendingLyrics(t.TrackKey, (t, "[00:01.00]hello", false));
                online.SetStagedSidecar(t.TrackKey, "[00:01.00]sidecar");
            }
            Assert.Equal(OnlineFeature.MaxPendingLyrics, online.PendingLyricsCount);
            Assert.Equal(OnlineFeature.MaxStagedSidecar, online.StagedSidecarCount);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void LanCachesUseTightenedBudgetsAndLifetimes()
    {
        Assert.Equal(300_000, LanManifestCache.LifetimeMs);
        Assert.InRange(LanManifestCache.MaximumBytes, 16L * 1024 * 1024, 32L * 1024 * 1024);
        Assert.Equal(32L * 1024 * 1024, LanSyncService.PlansMaximumBytes);
        Assert.InRange(LanSyncService.PlanLifetime, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30));
    }

    [Fact]
    public void SongRowLazilyCachesImmutableFormattedStrings()
    {
        var track = MakeTrack(1, "Dir\\", "Album", "AlbumArtist", "Artist", "Rock", "flac");
        var tags = new SongTags("SPORT", "VOCAL", "CLASSICAL", true, false, false, "CALM", false);
        var row = new SongRow(track, 0, tags);

        Assert.Same(row.Duration, row.Duration);
        Assert.Same(row.Modified, row.Modified);
        Assert.Same(row.TagText, row.TagText);
        Assert.Same(row.MoodText, row.MoodText);
        Assert.Same(row.VoiceText, row.VoiceText);
        Assert.Same(row.GenreText, row.GenreText);
        Assert.Same(row.CalmnessText, row.CalmnessText);
        Assert.Same(row.MoodSource, row.MoodSource);
        Assert.Same(row.MoodActionName, row.MoodActionName);
    }

    [Fact]
    public void LibrarySnapshotInternsRepeatedTrackStrings()
    {
        var folder = new LibraryFolder
        {
            Id = 1,
            VolumeId = "vol",
            PathInVolume = "\\",
            Root = "C:\\Music\\",
            DisplayName = "Music",
            Available = true,
        };
        var t1 = MakeTrack(1, new string("Rock\\".ToCharArray()), new string("Greatest".ToCharArray()), new string("Queen".ToCharArray()), new string("Queen".ToCharArray()), new string("Rock".ToCharArray()), new string("flac".ToCharArray()));
        var t2 = MakeTrack(2, new string("Rock\\".ToCharArray()), new string("Greatest".ToCharArray()), new string("Queen".ToCharArray()), new string("Queen".ToCharArray()), new string("Rock".ToCharArray()), new string("flac".ToCharArray()));
        Assert.NotSame(t1.Dir, t2.Dir);
        Assert.NotSame(t1.Album, t2.Album);
        Assert.NotSame(t1.Codec, t2.Codec);

        var snapshot = new LibrarySnapshot([folder], [t1, t2], new Dictionary<string, SongTags>());
        Assert.Same(t1.Dir, t2.Dir);
        Assert.Same(t1.Album, t2.Album);
        Assert.Same(t1.AlbumArtist, t2.AlbumArtist);
        Assert.Same(t1.ArtistDisplay, t2.ArtistDisplay);
        Assert.Same(t1.Genre, t2.Genre);
        Assert.Same(t1.Codec, t2.Codec);
        Assert.Same(t1.Dir, snapshot.Node(1, "Rock\\")!.Dir);
    }

    [Fact]
    public async Task PcmDecoderSessionReusesSingleMpvInstanceAcrossWindows()
    {
        var path = Path.Combine(Path.GetTempPath(), "jeek-pcm-reuse-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            const int rate = 16000;
            const int seconds = 6;
            var count = rate * seconds;
            using (var stream = File.Create(path))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write("RIFF"u8); writer.Write(36 + count * 2); writer.Write("WAVEfmt "u8);
                writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(rate);
                writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
                writer.Write("data"u8); writer.Write(count * 2);
                for (var i = 0; i < count; i++)
                    writer.Write((short)(Math.Sin(i * Math.PI * 2 * 440 / rate) * 8192));
            }

            using var session = PcmDecoder.CreateSession();
            var w1 = await session.WindowAsync(path, 0, 1500, CancellationToken.None, 16000);
            var w2 = await session.WindowAsync(path, 2000, 3500, CancellationToken.None, 16000);
            var w3 = await session.WindowAsync(path, 4000, 5500, CancellationToken.None, 16000);

            Assert.Equal(1, session.MpvCreationCount);
            Assert.InRange(w1.Length, 23900, 24000);
            Assert.InRange(w2.Length, 23900, 24000);
            Assert.InRange(w3.Length, 23900, 24000);
            Assert.InRange(w2.Select(x => (double)x * x).Average(), .030, .032);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LibraryDbCapsPageCacheBatchesFeatureQueriesAndSupportsIdleCheckpoint()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jeek-db-mem-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var db = new LibraryDb(Path.Combine(dir, "library.sqlite"));
            long cacheSize;
            lock (db.Gate) cacheSize = Convert.ToInt64(db.Scalar("PRAGMA cache_size"));
            Assert.Equal(-8000, cacheSize);

            var rows = Enumerable.Range(0, 650)
                .Select(i => new FeaturesRow($"k-{i:D4}", "sig", 7, "{\"v\":1}", false))
                .ToList();
            db.SaveFeatures(rows);

            // Request >500 keys (spanning 2 batches) including duplicates and missing keys.
            var requested = Enumerable.Range(0, 550).Select(i => $"k-{i:D4}")
                .Concat(Enumerable.Range(0, 20).Select(i => $"k-{i:D4}"))
                .Concat(Enumerable.Range(0, 30).Select(i => $"missing-{i:D4}"))
                .ToList();
            var found = db.FeaturesForTracks(requested);
            Assert.Equal(550, found.Count);
            Assert.Equal(550, found.Select(r => r.TrackKey).Distinct(StringComparer.Ordinal).Count());

            // Idle checkpoint succeeds when uncontended and skips cleanly during an active transaction.
            Assert.True(db.TryCheckpointIdle());
            db.InTransaction(() => Assert.False(db.TryCheckpointIdle()));
        }
        finally { Directory.Delete(dir, true); }
    }
}

[Collection("Avalonia UI")]
public sealed class MemoryOptimizationUiTests
{
    [Fact]
    public async Task CoverServiceSafelyDisposesEvictedBitmapsOnlyAfterUnpinAndGrace()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ShortcutTestApplication));
        await session.Dispatch(() =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "jeek-cover-mem-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                using var db = new LibraryDb(Path.Combine(dir, "library.sqlite"));
                var settings = new SettingsStore(Path.Combine(dir, "settings.json"));
                using var library = new LibraryService(db, settings);
                var covers = new CoverService(library, settings) { DisposeGraceMs = 100 };

                Assert.InRange(CoverService.LargeLruSize, 4, 8);
                Assert.InRange(CoverService.SmallLruSize, 64, 96);

                static WriteableBitmap MakeBitmap() =>
                    new(new PixelSize(4, 4), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);

                var pinned = MakeBitmap();
                covers.GetOrPutCachedBitmap("k0L", large: true, pinned);
                covers.SwapActiveBitmap(null, pinned);

                // Fill past LargeLruSize to evict k0L (pinned) and k1L (unpinned).
                var others = new List<Bitmap>();
                for (var i = 1; i <= CoverService.LargeLruSize + 1; i++)
                {
                    var bmp = MakeBitmap();
                    others.Add(bmp);
                    covers.GetOrPutCachedBitmap($"k{i}L", large: true, bmp);
                }

                // k0L was evicted from LRU, but is pinned by UI so drain must NOT dispose it.
                Assert.Null(covers.GetCachedBitmap("k0L", large: true));
                var disposedWhilePinned = covers.DrainRetiredBitmaps(Environment.TickCount64 + 10_000);
                Assert.Equal(1, disposedWhilePinned);
                Assert.Equal(1, covers.PendingRetiredCount);
                using (var fb = pinned.Lock()) Assert.Equal(4, fb.Size.Width);

                // Once UI releases the pin, drain after grace period disposes it cleanly.
                covers.SwapActiveBitmap(pinned, null);
                var disposedAfterUnpin = covers.DrainRetiredBitmaps(Environment.TickCount64 + 10_000);
                Assert.Equal(1, disposedAfterUnpin);
                Assert.Equal(0, covers.PendingRetiredCount);
                Assert.Throws<ObjectDisposedException>(() => pinned.Lock());

                foreach (var bmp in others) { try { bmp.Dispose(); } catch (ObjectDisposedException) { } }
            }
            finally { Directory.Delete(dir, true); }
        }, CancellationToken.None);
    }
}
