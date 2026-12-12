using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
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
    public Task ProgressSliderSeeksOnlyForClicksInsideTheTrack() => Run(() =>
    {
        using var h = new Harness();
        var progress = h.Control<Slider>("Progress");
        var origin = progress.TranslatePoint(default, h.Window)!.Value;

        progress.Maximum = 200;
        var rightX = origin.X + progress.Bounds.Width * 0.75;
        var leftX = origin.X + progress.Bounds.Width * 0.25;

        foreach (var localY in new[] { 1, progress.Bounds.Height / 2, progress.Bounds.Height - 1 })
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

        // Points outside the slider must not hit Progress or trigger seeking.
        foreach (var localY in new[] { -3.0, progress.Bounds.Height + 3 })
        {
            progress.Value = 20;
            h.Pump();
            var pt = new Point(rightX, origin.Y + localY);
            Assert.False(IsInside(h.Window.InputHitTest(pt), progress), $"localY={localY} should not hit Progress");
            h.ClickPoint(pt);
            Assert.Equal(20, progress.Value, 1);
        }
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
        // Press near the top edge of the track at 75% and drag to 30%.
        var start = new Point(origin.X + progress.Bounds.Width * 0.75, origin.Y + 2);
        var end = new Point(origin.X + progress.Bounds.Width * 0.30, origin.Y + progress.Bounds.Height / 2);
        h.Window.MouseDown(start, MouseButton.Left);
        h.Pump();
        Assert.InRange(progress.Value, 145, 158);
        h.Window.MouseMove(end);
        h.Pump();
        h.Window.MouseUp(end, MouseButton.Left);
        h.Pump();
        Assert.InRange(progress.Value, 52, 66);

        // Drag from both edges of the thumb.
        var thumb = progress.GetVisualDescendants().OfType<Thumb>().Single();
        foreach (var localY in new[] { 1, thumb.Bounds.Height - 1 })
        {
            progress.Value = 40;
            h.Pump();
            var thumbCenter = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, localY), h.Window)!.Value;
            h.Window.MouseMove(thumbCenter);
            h.Pump();
            Assert.Equal(40, progress.Value, 1);
            Assert.True(IsInside(h.Window.InputHitTest(thumbCenter), thumb), $"localY={localY} at thumb X should hit Thumb");
            var dragTarget = new Point(origin.X + progress.Bounds.Width * 0.70, origin.Y + progress.Bounds.Height / 2);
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
        var rightClickPt = new Point(origin.X + progress.Bounds.Width * 0.80, origin.Y + progress.Bounds.Height / 2);
        h.Window.MouseDown(rightClickPt, MouseButton.Right);
        h.Window.MouseUp(rightClickPt, MouseButton.Right);
        h.Pump();
        Assert.Equal(40, progress.Value, 1);
    });

    [Fact]
    public Task VolumeSliderChangesVolumeOnlyForClicksInsideTheTrack() => Run(() =>
    {
        using var h = new Harness();
        var volume = h.Control<Slider>("VolumeSlider");

        foreach (var localY in new[] { 1, volume.Bounds.Height / 2, volume.Bounds.Height - 1 })
        {
            volume.Value = 15;
            h.Pump();
            var origin = volume.TranslatePoint(default, h.Window)!.Value;
            var pt = new Point(origin.X + volume.Bounds.Width * 0.75, origin.Y + localY);
            Assert.True(IsInside(h.Window.InputHitTest(pt), volume), $"Volume localY={localY} should hit VolumeSlider");
            h.ClickPoint(pt);
            Assert.InRange(volume.Value, 68, 86);
        }

        foreach (var localY in new[] { -3.0, volume.Bounds.Height + 3 })
        {
            volume.Value = 15;
            h.Pump();
            var origin = volume.TranslatePoint(default, h.Window)!.Value;
            var pt = new Point(origin.X + volume.Bounds.Width * 0.75, origin.Y + localY);
            Assert.False(IsInside(h.Window.InputHitTest(pt), volume), $"Volume localY={localY} should not hit VolumeSlider");
            h.ClickPoint(pt);
            Assert.Equal(15, volume.Value, 1);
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
