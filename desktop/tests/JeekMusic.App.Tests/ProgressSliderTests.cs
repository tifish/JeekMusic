using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekMusic.Library;
using JeekMusic.Playback;
using JeekMusic.Settings;
using JeekMusic.UI;

namespace JeekMusic.App.Tests;

[Collection("Avalonia UI")]
public sealed class ProgressSliderTests
{
    [Fact]
    public Task ProgressSliderHitAreaMatchesSeekAreaAndDoesNotOverlapControls() => Run(() =>
    {
        using var h = new Harness();
        var progress = h.Control<Slider>("Progress");
        var playButton = h.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("play-primary"));

        Assert.Equal(32, progress.Bounds.Height, 1);
        var playBottom = playButton.TranslatePoint(new Point(0, playButton.Bounds.Height), h.Window)!.Value.Y;
        var origin = progress.TranslatePoint(default, h.Window)!.Value;
        Assert.True(origin.Y >= playBottom + 1, $"Progress top {origin.Y:F1} overlaps Play button bottom {playBottom:F1}");

        progress.Maximum = 200;
        var rightX = origin.X + progress.Bounds.Width * 0.75;
        var leftX = origin.X + progress.Bounds.Width * 0.25;

        // Every vertical point across the 32 DIP clickable box (including 8.5 DIP above/below the 15 DIP hovered thumb)
        // must both hit the slider and seek to the clicked X.
        foreach (var localY in new[] { 1.0, 6.0, 16.0, 26.0, 31.0 })
        {
            progress.Value = 20;
            h.Pump();
            var ptRight = new Point(rightX, origin.Y + localY);
            Assert.True(IsInside(h.Window.InputHitTest(ptRight), progress), $"localY={localY} should hit Progress");
            h.ClickPoint(ptRight);
            Assert.InRange(progress.Value, 145, 158);

            var ptLeft = new Point(leftX, origin.Y + localY);
            Assert.True(IsInside(h.Window.InputHitTest(ptLeft), progress), $"localY={localY} should hit Progress");
            h.ClickPoint(ptLeft);
            Assert.InRange(progress.Value, 42, 55);
        }

        // Points outside the 32 DIP box must not hit Progress or trigger seeking.
        foreach (var localY in new[] { -3.0, 35.0 })
        {
            progress.Value = 20;
            h.Pump();
            var pt = new Point(rightX, origin.Y + localY);
            Assert.False(IsInside(h.Window.InputHitTest(pt), progress), $"localY={localY} should not hit Progress");
            h.ClickPoint(pt);
            Assert.Equal(20, progress.Value, 1);
        }

        // Hovering enlarges the visual thumb without shifting the slider layout or bounds.
        h.Window.MouseMove(new Point(origin.X + progress.Bounds.Width / 2, origin.Y + 16));
        h.Pump();
        Assert.Equal(32, progress.Bounds.Height, 1);
        Assert.Equal(origin.Y, progress.TranslatePoint(default, h.Window)!.Value.Y, 1);
        var thumbVisual = progress.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ThumbVisual");
        Assert.Equal(15, thumbVisual.Bounds.Height, 1);

        // Track visual bars remain 4 DIPs tall inside the full-height repeat buttons.
        var tracks = progress.GetVisualDescendants().OfType<Border>().Where(b => b.Name == "TrackBackground").ToList();
        Assert.Equal(2, tracks.Count);
        Assert.All(tracks, b => Assert.Equal(4, b.Bounds.Height, 1));
    });

    [Fact]
    public Task ProgressSliderDragFromTrackThumbPaddingAndRightClickBehaveCleanly() => Run(() =>
    {
        using var h = new Harness();
        var progress = h.Control<Slider>("Progress");
        progress.Maximum = 200;
        progress.Value = 40;
        h.Pump();

        var origin = progress.TranslatePoint(default, h.Window)!.Value;
        // Press near the top edge of the 32 DIP track at 75% and drag to 30%.
        var start = new Point(origin.X + progress.Bounds.Width * 0.75, origin.Y + 2);
        var end = new Point(origin.X + progress.Bounds.Width * 0.30, origin.Y + 16);
        h.Window.MouseDown(start, MouseButton.Left);
        h.Pump();
        Assert.InRange(progress.Value, 145, 158);
        h.Window.MouseMove(end);
        h.Pump();
        h.Window.MouseUp(end, MouseButton.Left);
        h.Pump();
        Assert.InRange(progress.Value, 52, 66);

        // Press well above and below the 15px visual circle at the thumb X to ensure zero dead zone.
        var thumb = progress.GetVisualDescendants().OfType<Thumb>().Single();
        foreach (var localY in new[] { 1.0, 31.0 })
        {
            progress.Value = 40;
            h.Pump();
            var thumbCenter = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, localY), h.Window)!.Value;
            // Approach the thumb after the previous drag, including the hover render
            // before checking that the edges remain interactive.
            h.Window.MouseMove(thumbCenter);
            h.Pump();
            Assert.Equal(40, progress.Value, 1);
            Assert.True(IsInside(h.Window.InputHitTest(thumbCenter), thumb), $"localY={localY} at thumb X should hit Thumb");
            var dragTarget = new Point(origin.X + progress.Bounds.Width * 0.70, origin.Y + 16);
            h.Window.MouseDown(thumbCenter, MouseButton.Left);
            h.Window.MouseMove(dragTarget);
            h.Pump();
            h.Window.MouseUp(dragTarget, MouseButton.Left);
            h.Pump();
            Assert.InRange(progress.Value, 134, 148);
        }

        // Right-clicking does not move the slider.
        progress.Value = 40;
        h.Pump();
        var rightClickPt = new Point(origin.X + progress.Bounds.Width * 0.80, origin.Y + 16);
        h.Window.MouseDown(rightClickPt, MouseButton.Right);
        h.Window.MouseUp(rightClickPt, MouseButton.Right);
        h.Pump();
        Assert.Equal(40, progress.Value, 1);
    });

    [Fact]
    public Task VolumeSliderAlsoUsesUnifiedCompactHitAndPositionArea() => Run(() =>
    {
        using var h = new Harness();
        var volume = h.Control<Slider>("VolumeSlider");
        Assert.Equal(32, volume.Bounds.Height, 1);

        foreach (var localY in new[] { 1.0, 16.0, 31.0 })
        {
            volume.Value = 15;
            h.Pump();
            var origin = volume.TranslatePoint(default, h.Window)!.Value;
            var pt = new Point(origin.X + volume.Bounds.Width * 0.75, origin.Y + localY);
            Assert.True(IsInside(h.Window.InputHitTest(pt), volume), $"Volume localY={localY} should hit VolumeSlider");
            h.ClickPoint(pt);
            Assert.InRange(volume.Value, 68, 86);
        }

        foreach (var localY in new[] { -3.0, 35.0 })
        {
            volume.Value = 15;
            h.Pump();
            var origin = volume.TranslatePoint(default, h.Window)!.Value;
            var pt = new Point(origin.X + volume.Bounds.Width * 0.75, origin.Y + localY);
            Assert.False(IsInside(h.Window.InputHitTest(pt), volume), $"Volume localY={localY} should not hit VolumeSlider");
            h.ClickPoint(pt);
            Assert.Equal(15, volume.Value, 1);
        }

        foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            h.Window.RequestedThemeVariant = variant;
            h.Pump();
            Assert.Equal(32, volume.Bounds.Height, 1);
        }
    });

    static bool IsInside(IInputElement? hit, Visual ancestor) =>
        hit is Visual v && v.GetSelfAndVisualAncestors().Any(a => ReferenceEquals(a, ancestor));

    static async Task Run(Action action)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(action, CancellationToken.None);
    }

    sealed class Harness : IDisposable
    {
        readonly string _settings = Path.Combine(Path.GetTempPath(), "jeek-slider-" + Guid.NewGuid() + ".json");
        readonly OutputModeSwitchTests.FakeEndpointVolume _endpoint = new();
        public AppServices App { get; }
        public MainWindow Window { get; }

        public Harness()
        {
            var settings = new SettingsStore(_settings);
            App = new AppServices(settings, new LibraryDb(":memory:"), source => new PlayerService(source,
                options => new OutputModeSwitchTests.FakeEngine(options), _endpoint));
            Window = new MainWindow(App) { Width = 1200, Height = 760, ExitRequested = true };
            Window.Show();
            Pump();
        }

        public T Control<T>(string name) where T : Control => Window.FindControl<T>(name)!;
        public void Pump() { for (var i = 0; i < 6; i++) { Window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
        public void ClickPoint(Point p) { Window.MouseMove(p); Window.MouseDown(p, MouseButton.Left); Window.MouseUp(p, MouseButton.Left); Pump(); }

        public void Dispose()
        {
            Window.ViewModel.Player.ProgressVisible = false;
            Window.Close();
            Pump();
            App.Dispose();
            File.Delete(_settings);
        }
    }
}
