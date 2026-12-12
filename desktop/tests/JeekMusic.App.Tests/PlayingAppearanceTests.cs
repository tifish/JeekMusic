using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using ToggleButton = Avalonia.Controls.Primitives.ToggleButton;
using Rectangle = Avalonia.Controls.Shapes.Rectangle;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using JeekMusic.Settings;
using JeekMusic.UI;
using JeekMusic.UI.ViewModels;

namespace JeekMusic.App.Tests;

[Collection("Avalonia UI")]
public sealed class PlayingAppearanceTests
{
    const string LongTitle = "远方的灯火 — 夜航与归途（管弦乐现场录音 / The Long Journey Home, Live）";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SongSelectionAndQuickTagTextRemainReadableAcrossPalettes(bool dark)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(() =>
        {
            var app = Application.Current!;
            app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var fluent = app.Styles.OfType<FluentTheme>().Single();
            fluent.Palettes[ThemeVariant.Light] = new ColorPaletteResources();
            fluent.Palettes[ThemeVariant.Dark] = new ColorPaletteResources();
            using var h = new PlayingVisibilityTests.Harness();
            h.Table.SelectedItem = h.Rows[2];
            var row = Row(h, 2);
            var cells = row.GetVisualDescendants().OfType<DataGridCell>().ToArray();
            Assert.True(cells[0].Focus(NavigationMethod.Tab));
            var title = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("song-title"));
            // Also sample the strongest part of the library glow behind a selected row.
            var lower = h.Realized.Where(r => r.TranslatePoint(new Point(0, r.Bounds.Height), h.Viewport)!.Value.Y <= h.Viewport.Bounds.Height)
                .MaxBy(r => r.TranslatePoint(default, h.Viewport)!.Value.Y)!;
            h.Table.SelectedItems.Add(lower.DataContext!);
            var corner = lower.TranslatePoint(new Point(h.Viewport.Bounds.Width * .9, lower.Bounds.Height - 5), h.Window)!.Value;
            foreach (var color in Enum.GetValues<ThemeColor>())
            {
                ThemePalette.Apply(app, color);
                foreach (var hover in new[] { false, true })
                {
                    ((IPseudoClasses)row.Classes).Set(":pointerover", hover);
                    ((IPseudoClasses)lower.Classes).Set(":pointerover", hover);
                    h.Pump();
                    Assert.True(lower.IsSelected);
                    var palette = ThemePalette.For(color);
                    Assert.Equal(dark ? palette.Dark : palette.Light, BrushColor(Background(row).Fill));
                    using var frame = h.Window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    var point = cells[1].TranslatePoint(new Point(4, row.Bounds.Height - 5), h.Window)!.Value;
                    var fill = Pixel(frame, h.Window, point);
                    var ratio = Contrast(fill, BrushColor(title.Foreground));
                    Assert.True(ratio >= 4.5, $"{color}, dark={dark}, hover={hover}, fill={fill}, contrast={ratio:F2}");
                    var cornerFill = Pixel(frame, h.Window, corner);
                    Assert.NotEqual(fill, cornerFill);
                    var cornerRatio = Contrast(cornerFill, BrushColor(title.Foreground));
                    Assert.True(cornerRatio >= 4.5, $"{color}, dark={dark}, hover={hover}, corner={cornerFill}, contrast={cornerRatio:F2}");
                }
            }

            var menu = new ContextMenu();
            var item = h.Window.QuickTagCorrectionItem([h.Track(2)]);
            menu.Items.Add(item);
            menu.Open(h.Table);
            h.Pump();
            var buttons = item.GetVisualDescendants().OfType<ToggleButton>().ToArray();
            Assert.Equal(12, buttons.Length);
            Assert.Equal(4, buttons.Count(b => b.IsChecked == true));
            foreach (var button in buttons) button.IsChecked = true;
            foreach (var color in Enum.GetValues<ThemeColor>())
            {
                ThemePalette.Apply(app, color);
                foreach (var state in new[] { "normal", "hover", "pressed" })
                {
                    foreach (var button in buttons)
                    {
                        ((IPseudoClasses)button.Classes).Set(":pointerover", state != "normal");
                        ((IPseudoClasses)button.Classes).Set(":pressed", state == "pressed");
                    }
                    h.Pump();
                    foreach (var button in buttons)
                    {
                        var presenter = button.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.TemplatedParent == button);
                        var text = presenter.GetVisualDescendants().OfType<TextBlock>().Single();
                        var ratio = Contrast(BrushColor(presenter.Background), BrushColor(text.Foreground));
                        Assert.True(ratio >= 4.5, $"{button.Name}, {color}, dark={dark}, {state}, contrast={ratio:F2}");
                    }
                }
            }
            menu.Close();
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentPlayingPausedAndSelectedStatesRemainDistinctWithStableLayout(bool dark)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(() =>
        {
            using var h = new PlayingVisibilityTests.Harness(LongTitle);
            h.Window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            // Headless has no native Mica surface; give transparent window areas a theme backdrop.
            h.Window.Background = dark ? new SolidColorBrush(Color.Parse("#202020")) : Brushes.White;
            h.Table.Columns[0].Width = new DataGridLength(300); h.Pump();
            h.Table.SelectedItems.Add(h.Rows[2]); h.Table.SelectedItems.Add(h.Rows[4]);
            h.Window.PlayFrom(h.Track(5)); h.Ready();
            var current = Row(h, 5); var selected = Row(h, 4); var ordinary = Row(h, 3);
            var title = current.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("song-title"));
            var columnState = h.Table.Columns.Select(c => (c.Tag, c.IsVisible, c.ActualWidth, c.DisplayIndex)).ToArray();
            var rowHeight = current.Bounds.Height; var titleBounds = title.Bounds;
            Assert.Equal(ordinary.Bounds.Height, rowHeight);
            Assert.InRange(rowHeight, 32, 42);
            Assert.Equal(LongTitle, title.Text);
            Assert.Null(ToolTip.GetTip(title));
            Assert.InRange(Math.Abs(title.TranslatePoint(new Point(0, title.Bounds.Height / 2), current)!.Value.Y - rowHeight / 2), 0, 1);
            AssertNoDecoration(h.Table);
            var nowTitle = h.Window.FindControl<TextBlock>("NowTitle")!;
            Assert.Same(nowTitle, Assert.IsType<StackPanel>(nowTitle.Parent).Children[0]);
            Assert.Equal(3, ((StackPanel)nowTitle.Parent!).Children.Count);
            Assert.Equal(16, nowTitle.FontSize);
            Assert.Equal(FontWeight.SemiBold, title.FontWeight);
            Assert.NotEqual(FontWeight.SemiBold, ordinary.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("song-title")).FontWeight);

            foreach (var playing in new[] { true, false })
            foreach (var selectedCurrent in new[] { false, true })
            {
                if (selectedCurrent) h.Table.SelectedItems.Add(h.Rows[5]); else h.Table.SelectedItems.Remove(h.Rows[5]);
                if (playing) h.Player.Resume(); else h.Player.Pause();
                h.Pump();
                // Real keyboard focus and hover can coexist with current and extended selection.
                var cell = current.GetVisualDescendants().OfType<DataGridCell>().First();
                Assert.True(cell.Focus(NavigationMethod.Tab));
                // Exercise the actual hover style independently of other tests' shared headless mouse capture.
                ((IPseudoClasses)selected.Classes).Set(":pointerover", true); h.Pump();
                Assert.Contains(":pointerover", selected.Classes);
                Assert.True(h.Rows[5].IsCurrent); Assert.Equal(playing, h.Rows[5].IsPlaying);
                Assert.Equal(LongTitle, nowTitle.Text);
                Assert.Equal(Text.PlaybackStatus(playing), AutomationProperties.GetHelpText(nowTitle));
                Assert.Equal(Text.PlaybackStatus(playing), AutomationProperties.GetHelpText(current));
                Assert.True(string.IsNullOrEmpty(AutomationProperties.GetHelpText(ordinary)));
                Assert.True(string.IsNullOrEmpty(AutomationProperties.GetHelpText(selected)));
                var playButton = Assert.Single(h.Window.GetVisualDescendants().OfType<Button>(), b => ReferenceEquals(b.Command, h.Vm.Player.PlayPauseCommand));
                Assert.Equal(playing ? Icons.Pause : Icons.Play, playButton.Content);
                Assert.Equal(h.Vm.Player.PlayTip, AutomationProperties.GetName(playButton));
                AssertNoDecoration(h.Table);
                Assert.Contains("current", current.Classes); Assert.Equal(playing, current.Classes.Contains("playing"));
                Assert.Equal(selectedCurrent, current.IsSelected); Assert.True(selected.IsSelected);
                Assert.Equal(selectedCurrent ? 3 : 2, h.Table.SelectedItems.Count);
                // The full-row theme layer spans every column. Selection still owns its fill;
                // current identity adds an outline, independent of the focused title cell.
                var background = Background(current);
                Assert.InRange(Math.Abs(background.Bounds.Width - current.Bounds.Width), 0, .5);
                Assert.NotNull(background.Stroke);
                AssertWarm(BrushColor(background.Stroke));
                Assert.Null(Background(ordinary).Stroke);
                Assert.Null(Background(selected).Stroke);
                if (selectedCurrent)
                {
                    Assert.Equal(3, background.StrokeThickness);
                    Assert.Equal(BrushColor(Background(selected).Fill), BrushColor(background.Fill));
                }
                else
                {
                    Assert.Equal(1, background.StrokeThickness);
                    Assert.NotEqual(BrushColor(Background(ordinary).Fill), BrushColor(background.Fill));
                    var color = BrushColor(background.Fill);
                    AssertWarm(color);
                    var selectedColor = BrushColor(Background(selected).Fill);
                    Assert.True(selectedColor.B > selectedColor.R); // Actual default selection is cool blue.
                    Assert.True(Contrast(color, dark ? Colors.White : Colors.Black) >= 4.5);
                    var normalFill = background.Fill;
                    ((IPseudoClasses)current.Classes).Set(":pointerover", true); h.Pump();
                    Assert.NotEqual(BrushColor(normalFill), BrushColor(background.Fill));
                    AssertWarm(BrushColor(background.Fill));
                    ((IPseudoClasses)current.Classes).Set(":pointerover", false); h.Pump();
                    Assert.Equal(normalFill, background.Fill);
                    AssertFullRowPixels(h.Window, current, ordinary);
                }
                Assert.Equal(ordinary.Foreground, current.Foreground);
                Assert.Equal(titleBounds, title.Bounds); Assert.Equal(rowHeight, current.Bounds.Height);
                Assert.Equal(columnState, h.Table.Columns.Select(c => (c.Tag, c.IsVisible, c.ActualWidth, c.DisplayIndex)));
                SaveFrame(h.Window, $"{(dark ? "dark" : "light")}-{(playing ? "playing" : "paused")}-{(selectedCurrent ? "selected" : "unselected")}");
            }
            ((IPseudoClasses)selected.Classes).Set(":pointerover", false);
            var selection = h.Table.SelectedItems.Cast<SongRow>().ToArray();
            h.Window.PlayFrom(h.Track(220)); h.Ready(); h.AssertCentered(220);
            Assert.Equal(selection, h.Table.SelectedItems.Cast<SongRow>());
            Assert.False(h.Rows[5].IsCurrent); Assert.True(h.Rows[220].IsCurrent);
            Assert.Equal(Text.PlaybackStatus(true), AutomationProperties.GetHelpText(Row(h, 220)));
            Assert.Equal(h.Track(220).Title, h.Window.FindControl<TextBlock>("NowTitle")!.Text);
            Assert.NotNull(Background(Row(h, 220)).Stroke);
            SaveFrame(h.Window, $"{(dark ? "dark" : "light")}-offscreen-centered");
            h.Table.Columns[0].IsVisible = false; h.Pump();
            Assert.NotNull(Background(Row(h, 220)).Stroke);
            AssertFullRowPixels(h.Window, Row(h, 220), Row(h, 219));
            SaveFrame(h.Window, $"{(dark ? "dark" : "light")}-title-hidden");
            // Revisit recycled containers: the previous track retains only its normal selection.
            h.ScrollTo(5);
            Assert.Null(Background(Row(h, 5)).Stroke);
            Assert.DoesNotContain("current", Row(h, 5).Classes);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueHasNoStatusDecorationAndAccessibleStateUpdatesWithoutRebuildingRows(bool dark)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(() =>
        {
            using var h = new PlayingVisibilityTests.Harness(LongTitle);
            h.Window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            h.Window.Background = dark ? new SolidColorBrush(Color.Parse("#202020")) : Brushes.White;
            h.Window.PlayFrom(h.Track(5)); h.Ready();
            var flyout = QueueFlyout.Show(h.Window, h.App, h.Window.FindControl<Button>("QueueButton")!); h.Pump();
            var content = (Control)flyout.Content!;
            var queueRow = QueueRow(content, 5);
            var title = Assert.Single(queueRow.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == LongTitle);
            Assert.Equal(Text.PlaybackStatus(true), AutomationProperties.GetHelpText(title));
            Assert.Equal(LongTitle, ToolTip.GetTip(title));
            var text = Assert.IsType<StackPanel>(title.Parent);
            Assert.Equal(2, text.Children.Count);
            Assert.IsType<TextBlock>(text.Children[1]);
            AssertNoDecoration(content);
            Assert.NotEqual(Brushes.Transparent, queueRow.Background);
            Assert.Equal(BrushColor(Background(Row(h, 5)).Fill), BrushColor(queueRow.Background));
            AssertWarm(BrushColor(queueRow.Background));
            SaveQueue(content, $"{(dark ? "dark" : "light")}-queue-playing");
            h.Player.Pause(); h.Pump();
            Assert.Same(queueRow, QueueRow(content, 5));
            Assert.Equal(Text.PlaybackStatus(false), AutomationProperties.GetHelpText(title));
            SaveQueue(content, $"{(dark ? "dark" : "light")}-queue-paused");
            var current = Row(h, 5); Assert.True(h.Rows[5].IsCurrent); Assert.False(h.Rows[5].IsPlaying);
            Assert.Equal(Text.PlaybackStatus(false), AutomationProperties.GetHelpText(current));
            h.Player.Next(); h.Ready();
            var nextTitle = Assert.Single(QueueRow(content, 6).GetVisualDescendants().OfType<TextBlock>(), t => t.Text == h.Track(6).Title);
            Assert.Equal(Text.PlaybackStatus(true), AutomationProperties.GetHelpText(nextTitle));
            AssertNoDecoration(content);
            Assert.Equal(h.Track(6).Title, h.Window.FindControl<TextBlock>("NowTitle")!.Text);
            Assert.Null(Background(Row(h, 5)).Stroke);
            Assert.NotNull(Background(Row(h, 6)).Stroke);
            Assert.All(content.GetVisualDescendants().OfType<Grid>().Where(g => g.Tag is int index && index != 6),
                row => Assert.Equal(Brushes.Transparent, row.Background));
            flyout.Hide(); h.Pump();
            h.Player.Queue.Clear(); h.Pump();
            Assert.All(h.Rows, row => { Assert.False(row.IsCurrent); Assert.False(row.IsPlaying); });
            Assert.True(string.IsNullOrEmpty(AutomationProperties.GetHelpText(h.Window.FindControl<TextBlock>("NowTitle")!)));
            Assert.All(h.Realized, row => Assert.Null(Background(row).Stroke));
        }, CancellationToken.None);
    }

    static DataGridRow Row(PlayingVisibilityTests.Harness h, int index) => h.Realized.Single(r => ReferenceEquals(r.DataContext, h.Rows[index]));
    static Grid QueueRow(Control content, int index) => content.GetVisualDescendants().OfType<Grid>().Single(g => g.Tag is int i && i == index);
    static Rectangle Background(DataGridRow row) => row.GetVisualDescendants().OfType<Rectangle>()
        .Single(r => r.Name == "BackgroundRectangle" && ReferenceEquals(r.TemplatedParent, row));
    static Color BrushColor(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
    static void AssertWarm(Color color) => Assert.True(color.R > color.G && color.G > color.B + 10, $"Expected warm playback palette: {color}");

    static void AssertFullRowPixels(Window window, DataGridRow current, DataGridRow ordinary)
    {
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        // Sample blank space below the text in several non-title columns, away from
        // the outline. This catches a title-only mark or a fill hidden by the template.
        var cells = current.GetVisualDescendants().OfType<DataGridCell>().Where(c => c.IsVisible).Skip(1).Take(3).ToArray();
        Assert.Equal(3, cells.Length);
        var colors = cells.Select(cell => Pixel(frame, window, cell.TranslatePoint(new Point(4, cell.Bounds.Height - 4), window)!.Value)).ToArray();
        Assert.All(colors, color => Assert.Equal(colors[0], color));
        var ordinaryPoint = ordinary.TranslatePoint(new Point(4, ordinary.Bounds.Height - 4), window)!.Value;
        Assert.NotEqual(Pixel(frame, window, new Point(cells[0].TranslatePoint(new Point(4, 0), window)!.Value.X, ordinaryPoint.Y)), colors[0]);
    }

    static Color Pixel(Bitmap frame, Window window, Point point)
    {
        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(4);
        try
        {
            frame.CopyPixels(new PixelRect((int)(point.X * window.RenderScaling), (int)(point.Y * window.RenderScaling), 1, 1), buffer, 4, 4);
            var color = Color.FromUInt32((uint)System.Runtime.InteropServices.Marshal.ReadInt32(buffer));
            return frame.Format == Avalonia.Platform.PixelFormat.Rgba8888
                ? Color.FromArgb(color.A, color.B, color.G, color.R) : color;
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer); }
    }

    static void AssertNoDecoration(Control content)
    {
        var text = content.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
        Assert.DoesNotContain(L.T("正在播放"), text);
        Assert.DoesNotContain("已暂停", text);
        Assert.DoesNotContain(Icons.Play, text);
        Assert.DoesNotContain(Icons.Pause, text);
    }

    static void SaveFrame(Window window, string name)
    {
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame); Assert.True(frame.PixelSize.Width >= 1000);
        if (Environment.GetEnvironmentVariable("JEEKMUSIC_VISUAL_OUTPUT") is { Length: > 0 } path)
        {
            Directory.CreateDirectory(path);
            frame.Save(Path.Combine(path, name + ".png"), PngBitmapEncoderOptions.Default);
        }
    }

    static void SaveQueue(Control content, string name)
    {
        if (Environment.GetEnvironmentVariable("JEEKMUSIC_VISUAL_OUTPUT") is not { Length: > 0 } path) return;
        var root = TopLevel.GetTopLevel(content) ?? content;
        using var bitmap = new RenderTargetBitmap(PixelSize.FromSize(root.Bounds.Size, 1));
        bitmap.Render(root);
        Directory.CreateDirectory(path);
        bitmap.Save(Path.Combine(path, name + ".png"), PngBitmapEncoderOptions.Default);
    }

    static double Contrast(Color a, Color b)
    {
        static double L(Color c)
        {
            static double Linear(byte channel) { var n = channel / 255.0; return n <= .04045 ? n / 12.92 : Math.Pow((n + .055) / 1.055, 2.4); }
            return .2126 * Linear(c.R) + .7152 * Linear(c.G) + .0722 * Linear(c.B);
        }
        var x = L(a); var y = L(b); return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05);
    }
}
