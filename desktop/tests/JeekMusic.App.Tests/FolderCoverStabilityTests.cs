using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekMusic.Covers;
using JeekMusic.Library;
using JeekMusic.Playback;
using JeekMusic.Settings;
using JeekMusic.UI;
using JeekMusic.UI.ViewModels;
using SkiaSharp;

namespace JeekMusic.App.Tests;

[Collection("Avalonia UI")]
public sealed class FolderCoverStabilityTests
{
    static async Task Run(Action test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ShortcutTestApplication));
        await session.Dispatch(test, CancellationToken.None);
    }

    static byte[] SolidJpeg(byte r, byte g, byte b)
    {
        using var bmp = new SKBitmap(32, 32);
        using (var canvas = new SKCanvas(bmp)) canvas.Clear(new SKColor(r, g, b));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    static void Pump() => Dispatcher.UIThread.RunJobs();

    static void WaitUntil(Func<bool> predicate, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
        {
            Pump();
            Thread.Sleep(15);
        }
        Pump();
        Assert.True(predicate());
    }

    sealed class Harness : IDisposable
    {
        readonly string _tempDir = Path.Combine(Path.GetTempPath(), "jeek-folder-cover-" + Guid.NewGuid().ToString("N"));
        readonly OutputModeSwitchTests.FakeEndpointVolume _endpoint = new();
        readonly List<OutputModeSwitchTests.FakeEngine> _engines = [];
        public AppServices App { get; }
        public MainWindow Window { get; }
        public MainViewModel Vm => Window.ViewModel;
        public TreeView Tree => Window.FindControl<TreeView>("NavTree")!;
        public Image HeaderImage => Window.FindControl<Image>("FolderHeaderImage")!;
        public long RootAId { get; }
        public long RootBId { get; }
        public Track Sub1Track1 { get; }
        public Track Sub1Track2 { get; }
        public Track Sub2Track { get; }
        public Track RootBTrack { get; }

        public Harness()
        {
            Directory.CreateDirectory(_tempDir);
            var rootA = Path.Combine(_tempDir, "RootA");
            var rootB = Path.Combine(_tempDir, "RootB");
            Directory.CreateDirectory(rootA);
            Directory.CreateDirectory(rootB);

            App = new AppServices(
                new SettingsStore(Path.Combine(_tempDir, "settings.json")),
                new LibraryDb(Path.Combine(_tempDir, "library.db")),
                source => new PlayerService(source, options =>
                {
                    var engine = new OutputModeSwitchTests.FakeEngine(options);
                    _engines.Add(engine);
                    return engine;
                }, _endpoint));

            RootAId = App.Db.AddFolder("vol-a", "\\RootA\\", rootA + "\\", "RootA");
            RootBId = App.Db.AddFolder("vol-b", "\\RootB\\", rootB + "\\", "RootB");

            Sub1Track1 = AddTrack(RootAId, rootA, "Sub1\\", "01-alpha.mp3", "Alpha", "Artist A", "Album A1", SolidJpeg(220, 40, 40));
            Sub1Track2 = AddTrack(RootAId, rootA, "Sub1\\", "02-beta.mp3", "Beta", "Artist A", "Album A2", SolidJpeg(40, 180, 60));
            Sub2Track = AddTrack(RootAId, rootA, "Sub2\\", "01-gamma.mp3", "Gamma", "Artist B", "Album B1", SolidJpeg(40, 80, 220));
            RootBTrack = AddTrack(RootBId, rootB, "", "01-delta.mp3", "Delta", "Artist C", "Album C1", SolidJpeg(220, 180, 30));

            Window = new MainWindow(App) { ExitRequested = true, Width = 1100, Height = 760 };
            Window.Styles.Add(new StyleInclude(new Uri("avares://JeekMusic/")) { Source = new Uri("avares://JeekMusic/UI/Styles.axaml") });
            Vm.InitialTarget = new NavTarget.Folder(RootAId, "Sub1\\");
            App.Library.RebuildSnapshot();
            Pump();
            Window.Show();
            Window.UpdateLayout();
            Pump();
        }

        Track AddTrack(long folderId, string root, string dir, string fileName, string title, string artist, string album, byte[] cover)
        {
            var fullDir = Path.Combine(root, dir.TrimEnd('\\'));
            Directory.CreateDirectory(fullDir);
            var audioPath = Path.Combine(fullDir, fileName);
            File.WriteAllBytes(audioPath, [0x01, 0x02, 0x03]);
            File.WriteAllBytes(Path.Combine(fullDir, Path.GetFileNameWithoutExtension(fileName) + ".jpg"), cover);
            var info = new FileInfo(audioPath);
            var key = $"{folderId}:{dir}{fileName}".ToLowerInvariant();
            using var tx = App.Db.Begin();
            App.Db.ReplaceFile(tx, folderId, dir, fileName, [new Track
            {
                FolderId = folderId,
                TrackKey = key,
                Dir = dir,
                FileName = fileName,
                TitleTag = title,
                Title = title,
                Album = album,
                AlbumKey = $"a:{album.ToLowerInvariant()}",
                ArtistRaw = artist,
                ArtistDisplay = artist,
                Artists = [artist],
                DurationMs = 180_000,
                Mtime = info.LastWriteTimeUtc.Ticks,
                Size = info.Length,
                SortTitle = title,
                SortFile = fileName,
                SortArtist = artist,
            }]);
            tx.Commit();
            App.Library.RebuildSnapshot();
            Pump();
            return App.Library.Snapshot.ByKey[key];
        }

        public TreeViewItem ContainerFor(string key) =>
            Tree.GetVisualDescendants().OfType<TreeViewItem>().Single(t => t.DataContext is NavNode n && n.Key == key);

        public Image NavImageFor(string key) =>
            ContainerFor(key).GetVisualDescendants().OfType<Image>()
                .Single(i => i.Name == "NavCoverImage" && i.DataContext is NavNode n && n.Key == key);

        public void Dispose()
        {
            Window.Close();
            App.Dispose();
            try { Directory.Delete(_tempDir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public Task FolderListAndCoversStayStableAcrossSnapshotsPlaylistsAndRefreshes() => Run(() =>
    {
        using var h = new Harness();
        var keys = new[]
        {
            $"folder:{h.RootAId}:",
            $"folder:{h.RootAId}:Sub1\\",
            $"folder:{h.RootAId}:Sub2\\",
            $"folder:{h.RootBId}:",
        };

        // MainWindow binds App.CoverArt immediately without waiting for OnlineFeature.Start.
        WaitUntil(() => h.HeaderImage.Source is not null && keys.All(k => h.NavImageFor(k).Source is not null));

        var containers = keys.ToDictionary(k => k, h.ContainerFor);
        var nodes = keys.ToDictionary(k => k, k => Assert.IsType<NavNode>(containers[k].DataContext));
        var navImages = keys.ToDictionary(k => k, h.NavImageFor);
        var initialSources = keys.ToDictionary(k => k, k => navImages[k].Source!);
        var initialHeaderSource = h.HeaderImage.Source!;

        var sourceChanges = new List<(string Target, IImage? NewSource)>();
        void Track(string target, Image image)
        {
            image.PropertyChanged += (_, e) =>
            {
                if (e.Property == Image.SourceProperty)
                    sourceChanges.Add((target, image.Source));
            };
        }
        Track("header", h.HeaderImage);
        foreach (var key in keys) Track(key, navImages[key]);

        // Re-attaching the same CoverService (as OnlineFeature or tests may do) is a no-op.
        h.Window.SetCoverService(h.App.CoverArt);
        Pump();
        Assert.Empty(sourceChanges);

        // Multiple library snapshot rebuilds must reconcile Nav in place without recreating TreeViewItems or blanking covers.
        for (var i = 0; i < 3; i++)
        {
            h.App.Library.RebuildSnapshot();
            Pump();
            Thread.Sleep(50);
            Pump();
        }
        foreach (var key in keys)
        {
            Assert.Same(containers[key], h.ContainerFor(key));
            Assert.Same(nodes[key], h.ContainerFor(key).DataContext);
            Assert.Same(navImages[key], h.NavImageFor(key));
            Assert.Same(initialSources[key], navImages[key].Source);
        }
        Assert.Same(initialHeaderSource, h.HeaderImage.Source);
        Assert.Empty(sourceChanges);

        // Playlist mutations must not rebuild folder nodes or flash folder covers.
        h.App.Playlists.Create("Evening");
        h.App.Playlists.Invalidate();
        Pump();
        foreach (var key in keys)
        {
            Assert.Same(containers[key], h.ContainerFor(key));
            Assert.Same(initialSources[key], navImages[key].Source);
        }
        Assert.Empty(sourceChanges);

        // Global folder refresh (e.g. mesh sync) must never clear unchanged covers back to placeholder.
        h.App.CoverArt.RefreshFolderCovers();
        Pump();
        Thread.Sleep(80);
        Pump();
        Assert.DoesNotContain(sourceChanges, c => c.NewSource is null);
        foreach (var key in keys) Assert.Same(initialSources[key], navImages[key].Source);
        Assert.Same(initialHeaderSource, h.HeaderImage.Source);

        // Invalidating a track in RootB must not touch RootA / Sub1 / Sub2 or blank RootB.
        sourceChanges.Clear();
        h.App.CoverArt.Invalidate(h.RootBTrack);
        WaitUntil(() => !ReferenceEquals(navImages[$"folder:{h.RootBId}:"].Source, initialSources[$"folder:{h.RootBId}:"]));
        Assert.DoesNotContain(sourceChanges, c => c.NewSource is null);
        Assert.DoesNotContain(sourceChanges, c => c.Target != $"folder:{h.RootBId}:");

        // Changing Sub1's cover explicitly must transition directly from old bitmap to new bitmap without null placeholder.
        sourceChanges.Clear();
        var sub1Key = $"folder:{h.RootAId}:Sub1\\";
        var sub1Node = h.App.Library.Snapshot.Node(h.RootAId, "Sub1\\")!;
        var setTask = h.App.CoverArt.SetFolderCoverAsync(sub1Node, h.Sub1Track2.Id);
        WaitUntil(() => setTask.IsCompleted);
        setTask.GetAwaiter().GetResult();
        WaitUntil(() => !ReferenceEquals(navImages[sub1Key].Source, initialSources[sub1Key]) &&
                        !ReferenceEquals(h.HeaderImage.Source, initialHeaderSource));
        Assert.DoesNotContain(sourceChanges, c => c.NewSource is null);

        // Navigating between cached folders updates FolderHeaderImage synchronously without blanking to null.
        sourceChanges.Clear();
        h.Vm.Navigate(new NavTarget.Folder(h.RootAId, "Sub2\\"));
        Pump();
        Assert.Same(initialSources[$"folder:{h.RootAId}:Sub2\\"], h.HeaderImage.Source);
        h.Vm.Navigate(new NavTarget.Folder(h.RootAId, "Sub1\\"));
        Pump();
        Assert.Same(navImages[sub1Key].Source, h.HeaderImage.Source);
        Assert.DoesNotContain(sourceChanges, c => c.NewSource is null);
    });

    [Fact]
    public Task PreserveSharedSaveSkipsRedundantHiddenRewriteAndInvalidation() => Run(() =>
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "jeek-cover-save-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var db = new LibraryDb(Path.Combine(tempDir, "library.db"));
            var settings = new SettingsStore(Path.Combine(tempDir, "settings.json"));
            var folderId = db.AddFolder("vol-1", "\\Singles\\", tempDir + "\\", "Singles");
            var library = new LibraryService(db, settings);
            var covers = new CoverService(library, settings);

            // Minimal invalid audio bytes so TagWriter.Write fails on Embed while a hidden cover already exists.
            var audioPath = Path.Combine(tempDir, "Singer - Song.mp3");
            File.WriteAllBytes(audioPath, [0x01, 0x02, 0x03]);
            var info = new FileInfo(audioPath);
            using (var tx = db.Begin())
            {
                db.ReplaceFile(tx, folderId, "", "Singer - Song.mp3", [new Track
                {
                    FolderId = folderId,
                    TrackKey = "vol-1|\\singles\\singer - song.mp3",
                    Dir = "",
                    FileName = "Singer - Song.mp3",
                    TitleTag = "Song",
                    Title = "Song",
                    Album = "Single",
                    AlbumKey = "a:single",
                    ArtistRaw = "Singer",
                    ArtistDisplay = "Singer",
                    Artists = ["Singer"],
                    DurationMs = 120_000,
                    Mtime = info.LastWriteTimeUtc.Ticks,
                    Size = info.Length,
                }]);
                tx.Commit();
            }
            library.RebuildSnapshot();
            Pump();

            var track = Assert.Single(library.Snapshot.Tracks);
            var jpeg = SolidJpeg(100, 150, 200);
            Assert.NotNull(covers.Save([track], jpeg, CoverSaveMode.HiddenFolder));
            Pump();

            var changedCount = 0;
            var invalidatedCount = 0;
            covers.Changed += _ => changedCount++;
            covers.TrackCoverInvalidated += _ => invalidatedCount++;

            var result = covers.Save([track], jpeg, CoverSaveMode.Embed, preserveShared: true);
            Pump();
            Assert.Null(result);
            Assert.Equal(0, changedCount);
            Assert.Equal(0, invalidatedCount);
            db.Dispose();
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    });
}
