using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Avalonia.Markup.Xaml.MarkupExtensions;
using JeekMusic.Library;

namespace JeekMusic.UI;

/// <summary>
/// 播放队列（需求 P-6、P-15）：当前歌曲后面分"手动添加的"和"来自「列表名」"两段；点一首播放，× 移除，拖动右边的手柄调整顺序。
/// 打开与开始播放时将当前行一次性滚入视口，已完整可见则保持位置。
/// </summary>
public static class QueueFlyout
{
    public static Flyout Show(Control anchor, AppServices app, Control target)
    {
        var flyout = new Flyout { Placement = PlacementMode.TopEdgeAlignedRight, ShowMode = FlyoutShowMode.Standard };
        var list = new StackPanel { Spacing = 0 };
        var scroll = new ScrollViewer { Content = list, Width = 420, MaxHeight = 560 };
        var header = new TextBlock { FontSize = 16, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var clear = new Button { Content = L.T("清空队列"), Classes = { "pill-subtle" }, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(12, 4), FontSize = 12 };
        clear.Click += (_, _) => { app.Player.Queue.Clear(); app.Player.Pause(); };
        var topBar = new Border
        {
            Padding = new Thickness(10, 6, 10, 10), BorderThickness = new Thickness(0, 0, 0, 1), Margin = new Thickness(0, 0, 0, 4),
            Child = new Grid { Children = { header, clear } },
        };
        topBar[!Border.BorderBrushProperty] = new DynamicResourceExtension("SurfaceBorderSubtleBrush");
        flyout.Content = new StackPanel { Children = { topBar, scroll } };

        Control? currentRow = null;
        TextBlock? currentTitle = null;
        var generation = 0;
        PlayingRowVisibility? visibility = null;
        int dragFrom = -1;
        void Fill()
        {
            dragFrom = -1;
            generation++;
            visibility?.Cancel("queue-changed");
            currentRow = null;
            currentTitle = null;
            list.Children.Clear();
            var q = app.Player.Queue;
            var snapshot = app.Library.Snapshot;
            header.Text = L.F($"播放队列（{q.Items.Count} 首）");
            var manualEnd = q.CurrentIndex + 1;
            while (manualEnd < q.Items.Count && q.Items[manualEnd].Manual) manualEnd++;
            for (var i = 0; i < q.Items.Count; i++)
            {
                if (i == q.CurrentIndex + 1 && i < manualEnd) list.Children.Add(Section(L.T("手动添加的")));
                if (i == manualEnd && i > q.CurrentIndex && q.Context is { } ctx) list.Children.Add(Section(L.F($"来自「{ctx.Title}」")));
                var track = snapshot.ById.GetValueOrDefault(q.Items[i].TrackId);
                var row = Row(i, track, i == q.CurrentIndex, i < q.CurrentIndex);
                if (i == q.CurrentIndex) currentRow = row;
                list.Children.Add(row);
            }
        }

        Control Section(string text)
        {
            var tb = new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, FontSize = 11.5, Margin = new Thickness(10, 12, 10, 4) };
            tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("ArtistAccentBrush");
            return tb;
        }

        Control Row(int index, Track? track, bool current, bool played)
        {
            var title = new TextBlock { Text = track?.Title ?? L.T("（不可用）"), TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = current ? FontWeight.SemiBold : FontWeight.Normal, FontSize = 13.5 };
            ToolTip.SetTip(title, title.Text);
            if (current)
            {
                currentTitle = title;
                AutomationProperties.SetHelpText(title, Text.PlaybackStatus(app.Player.IsPlaying));
            }
            var artist = new TextBlock { Text = track is null ? "" : Text.Artist(track), Opacity = 0.62, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis };
            var remove = new Button { Content = Icons.Close, Classes = { "icon" }, FontSize = 10, Padding = new Thickness(6), Opacity = 0.7 };
            remove.Click += (_, _) => app.Player.Queue.RemoveAt(index);
            var handle = new TextBlock { Text = "", Classes = { "glyph" }, Opacity = 0.45, Margin = new Thickness(6, 0, 8, 0), Cursor = new Cursor(StandardCursorType.SizeNorthSouth) };
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("3,*,Auto,Auto"), Background = Brushes.Transparent,
                Opacity = played ? 0.52 : 1, Tag = index,
            };
            var text = new StackPanel { Margin = new Thickness(10, 6), Spacing = 1, Cursor = new Cursor(StandardCursorType.Hand), Children = { title, artist } };
            if (current)
            {
                grid[!Panel.BackgroundProperty] = new DynamicResourceExtension("CurrentTrackBackgroundBrush");
                var rail = new Border { Margin = new Thickness(0, 5), CornerRadius = new CornerRadius(2) };
                rail[!Border.BackgroundProperty] = new DynamicResourceExtension("CurrentTrackBorderBrush");
                grid.Children.Add(rail);
            }
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            Grid.SetColumn(remove, 2);
            grid.Children.Add(remove);
            Grid.SetColumn(handle, 3);
            grid.Children.Add(handle);
            text.PointerReleased += (_, e) => { if (dragFrom < 0 && e.InitialPressMouseButton == MouseButton.Left) app.Player.JumpTo(index); };
            // 拖动手柄调整顺序
            handle.PointerPressed += (_, e) => { if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return; dragFrom = index; e.Pointer.Capture(handle); e.Handled = true; };
            handle.PointerCaptureLost += (_, _) => { dragFrom = -1; };
            handle.PointerReleased += (_, e) =>
            {
                if (dragFrom < 0) return;
                var y = e.GetPosition(list).Y;
                var to = list.Children.OfType<Grid>().Where(g => g.Tag is int).LastOrDefault(g => g.Bounds.Top <= y)?.Tag as int? ?? 0;
                var from = dragFrom;
                dragFrom = -1;
                e.Pointer.Capture(null);
                if (to != from) app.Player.Queue.Move(from, to);
            };
            return grid;
        }

        visibility = new PlayingRowVisibility(scroll,
            () => scroll.GetVisualDescendants().OfType<ScrollContentPresenter>().FirstOrDefault(),
            id => app.Player.Queue.Current?.TrackId == id && currentRow is not null,
            id => app.Player.Queue.Current?.TrackId == id ? currentRow : null,
            _ =>
            {
                var viewport = scroll.GetVisualDescendants().OfType<ScrollContentPresenter>().FirstOrDefault();
                if (currentRow is null || viewport is null || currentRow.TranslatePoint(default, viewport) is not { } p) return;
                var dy = p.Y < 0 ? p.Y : Math.Max(0, p.Y + currentRow.Bounds.Height - viewport.Bounds.Height);
                scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, scroll.Offset.Y + dy));
            }, delta =>
            {
                var next = Math.Clamp(scroll.Offset.Y + delta, 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
                if (Math.Abs(next - scroll.Offset.Y) <= .5) return false;
                scroll.Offset = new Vector(scroll.Offset.X, next);
                return true;
            }, () => true, () => generation, () => app.Player.CurrentTrack?.Id);
        app.QueueVisibility = visibility;
        void OnStarted(Track track) => visibility.Request(track.Id);
        void OnChanged() => Fill();
        void OnPlaybackState()
        {
            if (currentTitle is not null) AutomationProperties.SetHelpText(currentTitle, Text.PlaybackStatus(app.Player.IsPlaying));
        }
        app.Player.Queue.Changed += OnChanged;
        app.Player.PlaybackStarted += OnStarted;
        app.Player.StateChanged += OnPlaybackState;
        flyout.Closed += (_, _) =>
        {
            app.Player.Queue.Changed -= OnChanged;
            app.Player.PlaybackStarted -= OnStarted;
            app.Player.StateChanged -= OnPlaybackState;
            visibility.Dispose();
            currentRow = null;
            currentTitle = null;
            if (ReferenceEquals(app.QueueVisibility, visibility)) app.QueueVisibility = null;
        };
        Fill();
        flyout.ShowAt(target);
        if (app.Player.CurrentTrack is { } current) visibility.Request(current.Id);
        return flyout;
    }
}
