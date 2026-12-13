using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Avalonia.Markup.Xaml.MarkupExtensions;
using JeekMusic.Library;

namespace JeekMusic.UI;

/// <summary>
/// 播放队列（需求 P-6、P-15）：当前歌曲后面分"手动添加的"和"来自「列表名」"两段；点一首播放，× 移除，拖动右边的手柄调整顺序。
/// 打开与开始播放时将当前行一次性滚入视口，已完整可见则保持位置。采用虚拟化 ListBox 以支持大队列。
/// </summary>
public static class QueueFlyout
{
    sealed record QueueRowItem(string? SectionTitle, int Index, Track? Track, bool IsCurrent, bool IsPlayed);

    public static Flyout Show(Control anchor, AppServices app, Control target)
    {
        var flyout = new Flyout { Placement = PlacementMode.TopEdgeAlignedRight, ShowMode = FlyoutShowMode.Standard };
        var itemStyle = new Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(TemplatedControl.PaddingProperty, new Thickness(0)),
                new Setter(Layoutable.MarginProperty, new Thickness(0)),
                new Setter(Layoutable.MinHeightProperty, 0.0),
                new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
                new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
            },
        };
        var listBox = new ListBox
        {
            Width = 420,
            MaxHeight = 560,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Focusable = false,
            Styles = { itemStyle },
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(listBox, ScrollBarVisibility.Disabled);
        var header = new TextBlock { FontSize = 16, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var clear = new Button { Content = L.T("清空队列"), Classes = { "pill-subtle" }, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(12, 4), FontSize = 12 };
        clear.Click += (_, _) => { app.Player.Queue.Clear(); app.Player.Pause(); };
        var topBar = new Border
        {
            Padding = new Thickness(10, 6, 10, 10), BorderThickness = new Thickness(0, 0, 0, 1), Margin = new Thickness(0, 0, 0, 4),
            Child = new Grid { Children = { header, clear } },
        };
        topBar[!Border.BorderBrushProperty] = new DynamicResourceExtension("SurfaceBorderSubtleBrush");
        flyout.Content = new StackPanel { Children = { topBar, listBox } };

        int currentListIndex = -1;
        var generation = 0;
        PlayingRowVisibility? visibility = null;
        int dragFrom = -1;
        ScrollViewer? FindScroll() => listBox.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        Grid? FindCurrentGrid()
        {
            if (currentListIndex < 0) return null;
            var container = listBox.ContainerFromIndex(currentListIndex);
            return container?.GetVisualDescendants().OfType<Grid>().FirstOrDefault(g => g.Tag is int i && i == app.Player.Queue.CurrentIndex);
        }

        Control Section(string text)
        {
            var tb = new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, FontSize = 11.5, Margin = new Thickness(10, 12, 10, 4) };
            tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("ArtistAccentBrush");
            return tb;
        }

        Control Row(int index, Track? track, bool current, bool played)
        {
            var title = new TextBlock
            {
                Name = "QueueRowTitle",
                Text = track?.Title ?? L.T("（不可用）"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontWeight = current ? FontWeight.SemiBold : FontWeight.Normal,
                FontSize = 13.5,
            };
            ToolTip.SetTip(title, title.Text);
            if (current) AutomationProperties.SetHelpText(title, Text.PlaybackStatus(app.Player.IsPlaying));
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
                var y = e.GetPosition(listBox).Y;
                var to = listBox.GetVisualDescendants().OfType<Grid>()
                    .Where(g => g.Tag is int)
                    .Select(g => (Index: (int)g.Tag!, Top: g.TranslatePoint(default, listBox)?.Y ?? double.MaxValue))
                    .OrderBy(x => x.Top)
                    .LastOrDefault(x => x.Top <= y).Index;
                var from = dragFrom;
                dragFrom = -1;
                e.Pointer.Capture(null);
                if (to != from && to >= 0 && to < app.Player.Queue.Items.Count) app.Player.Queue.Move(from, to);
            };
            return grid;
        }

        listBox.ItemTemplate = new FuncDataTemplate<QueueRowItem>((item, _) =>
            item is null ? null
            : item.SectionTitle is not null ? Section(item.SectionTitle)
            : Row(item.Index, item.Track, item.IsCurrent, item.IsPlayed));

        void Fill()
        {
            dragFrom = -1;
            generation++;
            visibility?.Cancel("queue-changed");
            currentListIndex = -1;
            var q = app.Player.Queue;
            var snapshot = app.Library.Snapshot;
            header.Text = L.F($"播放队列（{q.Items.Count} 首）");
            var manualEnd = q.CurrentIndex + 1;
            while (manualEnd < q.Items.Count && q.Items[manualEnd].Manual) manualEnd++;
            var items = new List<QueueRowItem>(q.Items.Count + 2);
            for (var i = 0; i < q.Items.Count; i++)
            {
                if (i == q.CurrentIndex + 1 && i < manualEnd) items.Add(new(L.T("手动添加的"), -1, null, false, false));
                if (i == manualEnd && i > q.CurrentIndex && q.Context is { } ctx) items.Add(new(L.F($"来自「{ctx.Title}」"), -1, null, false, false));
                var track = snapshot.ById.GetValueOrDefault(q.Items[i].TrackId);
                if (i == q.CurrentIndex) currentListIndex = items.Count;
                items.Add(new(null, i, track, i == q.CurrentIndex, i < q.CurrentIndex));
            }
            listBox.ItemsSource = items;
        }

        visibility = new PlayingRowVisibility(listBox,
            () => FindScroll()?.GetVisualDescendants().OfType<ScrollContentPresenter>().FirstOrDefault(),
            id => app.Player.Queue.Current?.TrackId == id && currentListIndex >= 0,
            id => app.Player.Queue.Current?.TrackId == id ? FindCurrentGrid() : null,
            _ =>
            {
                if (currentListIndex < 0) return;
                listBox.ScrollIntoView(currentListIndex);
                var scroll = FindScroll();
                var viewport = scroll?.GetVisualDescendants().OfType<ScrollContentPresenter>().FirstOrDefault();
                var currentRow = FindCurrentGrid();
                if (currentRow is null || scroll is null || viewport is null || currentRow.TranslatePoint(default, viewport) is not { } p) return;
                var dy = p.Y < 0 ? p.Y : Math.Max(0, p.Y + currentRow.Bounds.Height - viewport.Bounds.Height);
                if (Math.Abs(dy) > .5) scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, scroll.Offset.Y + dy));
            }, delta =>
            {
                var scroll = FindScroll();
                if (scroll is null) return false;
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
            var title = FindCurrentGrid()?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Name == "QueueRowTitle");
            if (title is not null) AutomationProperties.SetHelpText(title, Text.PlaybackStatus(app.Player.IsPlaying));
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
            currentListIndex = -1;
            if (ReferenceEquals(app.QueueVisibility, visibility)) app.QueueVisibility = null;
        };
        Fill();
        flyout.ShowAt(target);
        if (app.Player.CurrentTrack is { } current) visibility.Request(current.Id);
        return flyout;
    }
}
