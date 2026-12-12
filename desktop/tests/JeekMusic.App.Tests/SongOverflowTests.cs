using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace JeekMusic.App.Tests;

[Collection("Avalonia UI")]
public sealed class SongOverflowTests
{
    const string LongTitle = "远方的灯火 — 夜航与归途（管弦乐现场录音 / The Long Journey Home, Live）";

    [Fact]
    public Task EverySongColumnRevealsOnlyClippedText() => Run(() =>
    {
        using var h = new PlayingVisibilityTests.Harness(LongTitle);
        // Exercise text columns and the four button/template columns through the
        // actual cell hit targets, not by calling the reveal implementation.
        foreach (var column in h.Table.Columns) { column.IsVisible = true; column.Width = new DataGridLength(100); }
        h.Pump();
        foreach (var column in h.Table.Columns)
        {
            h.Window.MouseMove(new Point(700, 80)); h.Pump();
            h.Table.ScrollIntoView(h.Rows[5], column); h.Pump();
            var row = h.Realized.Single(r => ReferenceEquals(r.DataContext, h.Rows[5]));
            var cell = row.GetVisualDescendants().OfType<DataGridCell>().Single(c => DataGridColumn.GetColumnContainingElement(c) == column);
            var text = cell.GetVisualDescendants().OfType<TextBlock>().First(t => !t.Classes.Contains("glyph"));
            text.Text = LongTitle; h.Pump();
            var point = cell.TranslatePoint(new Point(cell.Bounds.Width / 2, cell.Bounds.Height / 2), h.Window)!.Value;
            h.Window.MouseMove(point); h.Pump();
            var d = D(h);
            Assert.True(d["visible"]!.GetValue<bool>(), $"{column.Tag}: {d}");
            Assert.Equal(column.Tag, d["column"]!.GetValue<string>());
            var surface = Surface(h);
            var clone = surface.GetVisualDescendants().OfType<TextBlock>().Single();
            Assert.Equal(LongTitle, clone.Text);
            Assert.False(surface.IsHitTestVisible);
            text.Text = "A"; h.Pump();
            Assert.False(D(h)["visible"]!.GetValue<bool>());
            h.Window.MouseMove(point + new Vector(1, 0)); h.Pump();
            Assert.False(D(h)["visible"]!.GetValue<bool>(), column.Tag?.ToString());
        }
    });

    [Fact]
    public Task HoverPreservesMultiselectionAndKeyboardFocus() => Run(() =>
    {
        using var h = new PlayingVisibilityTests.Harness(LongTitle);
        h.Table.Columns[0].Width = new DataGridLength(230); h.Pump();
        var row = h.Realized.Single(r => ReferenceEquals(r.DataContext, h.Rows[5]));
        var title = Title(row);
        var point = title.TranslatePoint(new Point(3, title.Bounds.Height / 2), h.Window)!.Value;
        for (var current = 0; current < 2; current++)
        {
            if (current == 1) { h.Window.PlayFrom(h.Track(5)); h.Ready(); h.Player.Pause(); h.Pump(); }
            foreach (var selected in new[] { false, true })
            {
                h.Window.MouseMove(new Point(700, 80)); h.Pump();
                if (selected) h.Table.SelectedItems.Add(h.Rows[5]); else h.Table.SelectedItems.Remove(h.Rows[5]);
                // Keep ordinary multiselection and cell keyboard focus intact.
                h.Table.SelectedItems.Add(h.Rows[2]);
                row.GetVisualDescendants().OfType<DataGridCell>().First().Focus(NavigationMethod.Tab);
                h.Pump();
                var selection = h.Table.SelectedItems.Cast<object>().ToArray();
                var focus = h.Window.FocusManager!.GetFocusedElement();
                h.Window.MouseMove(point); h.Pump();
                var d = D(h);
                Assert.True(d["visible"]!.GetValue<bool>(), d.ToJsonString());
                var surface = Surface(h);
                Assert.False(surface.IsHitTestVisible); Assert.False(surface.Focusable);
                Assert.Equal(selection, h.Table.SelectedItems.Cast<object>()); Assert.Same(focus, h.Window.FocusManager.GetFocusedElement());
                var existing = surface;
                h.Window.MouseMove(point + new Vector(5, 0)); h.Pump(); Assert.Same(existing, Surface(h));
                h.Window.MouseMove(new Point(700, 80)); h.Pump(); Assert.False(D(h)["visible"]!.GetValue<bool>());
            }
        }
        // A title which fits after a column resize no longer opens a redundant hint.
        h.Table.Columns[0].Width = new DataGridLength(900); h.Pump();
        h.Window.MouseMove(point); h.Pump(); Assert.False(D(h)["visible"]!.GetValue<bool>());
        h.Window.MouseMove(new Point(700, 80)); h.Pump();
        h.Table.Columns[0].Width = new DataGridLength(230); h.Pump();
        var shortTitle = Title(h.Realized.Single(r => ReferenceEquals(r.DataContext, h.Rows[3])));
        h.Window.MouseMove(shortTitle.TranslatePoint(new Point(3, 3), h.Window)!.Value); h.Pump();
        Assert.False(D(h)["visible"]!.GetValue<bool>());
    });

    [Fact]
    public Task ResizeVirtualizationClickMultiselectAndKeyboardCannotLeaveAStaleSurface() => Run(() =>
    {
        using var h = new PlayingVisibilityTests.Harness(LongTitle);
        h.Table.Columns[0].Width = new DataGridLength(230); h.Pump();
        var title = Title(h.Realized.Single(r => ReferenceEquals(r.DataContext, h.Rows[5])));
        var point = title.TranslatePoint(new Point(3, 3), h.Window)!.Value;
        void Hover() { title = Title(h.Realized.Single(r => ReferenceEquals(r.DataContext, h.Rows[5]))); point = title.TranslatePoint(new Point(3, 3), h.Window)!.Value; h.Window.MouseMove(point); h.Pump(); Assert.True(D(h)["visible"]!.GetValue<bool>(), D(h).ToJsonString()); }
        Hover(); h.Window.MouseDown(point, MouseButton.Left); h.Window.MouseUp(point, MouseButton.Left); h.Pump();
        Assert.Same(h.Rows[5], h.Table.SelectedItem); Assert.False(D(h)["visible"]!.GetValue<bool>());
        Hover(); h.Table.Columns[0].Width = new DataGridLength(250); h.Pump(); Assert.False(D(h)["visible"]!.GetValue<bool>());
        Hover(); h.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.None, null); h.Window.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.None, null); h.Pump(); Assert.False(D(h)["visible"]!.GetValue<bool>());
        Hover(); h.ScrollTo(220); Assert.False(D(h)["visible"]!.GetValue<bool>());
        h.ScrollTo(5); Hover(); h.Window.MouseWheel(point, new Vector(0, -1)); h.Pump(); Assert.False(D(h)["visible"]!.GetValue<bool>());
    });

    [Fact]
    public Task RightmostTitleRestartsAutomaticReadingWhenTextChanges() => Run(() =>
    {
        using var h = new PlayingVisibilityTests.Harness(LongTitle);
        h.Table.Columns[0].Width = new DataGridLength(180);
        h.Table.Columns[0].DisplayIndex = h.Table.Columns.Count - 1; h.Pump();
        h.Table.ScrollIntoView(h.Rows[5], h.Table.Columns[0]); h.Pump();
        var row = h.Realized.Single(r => ReferenceEquals(r.DataContext, h.Rows[5]));
        var title = Title(row);
        var point = title.TranslatePoint(new Point(3, title.Bounds.Height / 2), h.Window)!.Value;
        h.Window.MouseMove(point); h.Pump(); Assert.True(D(h)["visible"]!.GetValue<bool>(), D(h).ToJsonString());
        title.Text = string.Concat(Enumerable.Repeat("漫长的旅程 Long journey ", 100)); h.Pump();
        Assert.False(D(h)["visible"]!.GetValue<bool>());
        h.Window.MouseMove(point); h.Pump(); Assert.True(D(h)["automaticReading"]!.GetValue<bool>());
        Assert.False(Surface(h).IsHitTestVisible);
        Assert.Contains("songOverflow", h.Tools.Catalog.Single(t => t!["name"]!.GetValue<string>() == "get_diagnostics")!["description"]!.GetValue<string>());
    });

    static TextBlock Title(DataGridRow row) => row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("song-title"));
    static JsonNode D(PlayingVisibilityTests.Harness h) => h.Tools.Call("get_diagnostics", new())["mainLayout"]!["songOverflow"]!;
    static Border Surface(PlayingVisibilityTests.Harness h) => OverlayLayer.GetOverlayLayer(h.Table)!.Children.OfType<Border>().Single(b => b.Name == "SongOverflowReveal");
    static async Task Run(Action test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(test, CancellationToken.None);
    }
}
