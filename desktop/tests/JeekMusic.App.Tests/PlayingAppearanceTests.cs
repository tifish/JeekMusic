using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using JeekMusic.UI;
using JeekMusic.UI.ViewModels;

namespace JeekMusic.App.Tests;

[Collection("Avalonia UI")]
public sealed class PlayingAppearanceTests
{
    const string LongTitle = "远方的灯火 — 夜航与归途（管弦乐现场录音 / The Long Journey Home, Live）";

    [Fact]
    public async Task PlaybackUpdatesAccessibleStateAndPreservesSelection()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(() =>
        {
            using var h = new PlayingVisibilityTests.Harness(LongTitle);
            h.Table.SelectedItems.Add(h.Rows[2]); h.Table.SelectedItems.Add(h.Rows[4]);
            h.Window.PlayFrom(h.Track(5)); h.Ready();
            var current = Row(h, 5); var selected = Row(h, 4); var ordinary = Row(h, 3);
            var nowTitle = h.Window.FindControl<TextBlock>("NowTitle")!;
            Assert.Equal(LongTitle, nowTitle.Text);
            foreach (var playing in new[] { true, false })
            foreach (var selectedCurrent in new[] { false, true })
            {
                if (selectedCurrent) h.Table.SelectedItems.Add(h.Rows[5]); else h.Table.SelectedItems.Remove(h.Rows[5]);
                if (playing) h.Player.Resume(); else h.Player.Pause();
                h.Pump();
                var cell = current.GetVisualDescendants().OfType<DataGridCell>().First();
                Assert.True(cell.Focus(NavigationMethod.Tab));
                Assert.True(h.Rows[5].IsCurrent); Assert.Equal(playing, h.Rows[5].IsPlaying);
                Assert.Equal(Text.PlaybackStatus(playing), AutomationProperties.GetHelpText(nowTitle));
                Assert.Equal(Text.PlaybackStatus(playing), AutomationProperties.GetHelpText(current));
                Assert.True(string.IsNullOrEmpty(AutomationProperties.GetHelpText(ordinary)));
                Assert.True(string.IsNullOrEmpty(AutomationProperties.GetHelpText(selected)));
                var playButton = Assert.Single(h.Window.GetVisualDescendants().OfType<Button>(), b => ReferenceEquals(b.Command, h.Vm.Player.PlayPauseCommand));
                Assert.Equal(h.Vm.Player.PlayTip, AutomationProperties.GetName(playButton));
                Assert.Equal(selectedCurrent, current.IsSelected); Assert.True(selected.IsSelected);
                Assert.Equal(selectedCurrent ? 3 : 2, h.Table.SelectedItems.Count);
            }
            var selection = h.Table.SelectedItems.Cast<SongRow>().ToArray();
            h.Window.PlayFrom(h.Track(220)); h.Ready(); h.AssertVisible(220);
            Assert.Equal(selection, h.Table.SelectedItems.Cast<SongRow>());
            Assert.False(h.Rows[5].IsCurrent); Assert.True(h.Rows[220].IsCurrent);
            Assert.Equal(Text.PlaybackStatus(true), AutomationProperties.GetHelpText(Row(h, 220)));
            // Revisit recycled containers: the previous track retains only its normal selection.
            h.ScrollTo(5);
            Assert.True(string.IsNullOrEmpty(AutomationProperties.GetHelpText(Row(h, 5))));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task QueueAccessibleStateUpdatesWithoutRebuildingRows()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(() =>
        {
            using var h = new PlayingVisibilityTests.Harness(LongTitle);
            h.Window.PlayFrom(h.Track(5)); h.Ready();
            var flyout = QueueFlyout.Show(h.Window, h.App, h.Window.FindControl<Button>("QueueButton")!); h.Pump();
            var content = (Control)flyout.Content!;
            var queueRow = QueueRow(content, 5);
            var title = Assert.Single(queueRow.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == LongTitle);
            Assert.Equal(Text.PlaybackStatus(true), AutomationProperties.GetHelpText(title));
            h.Player.Pause(); h.Pump();
            Assert.Same(queueRow, QueueRow(content, 5));
            Assert.Equal(Text.PlaybackStatus(false), AutomationProperties.GetHelpText(title));
            var current = Row(h, 5); Assert.True(h.Rows[5].IsCurrent); Assert.False(h.Rows[5].IsPlaying);
            Assert.Equal(Text.PlaybackStatus(false), AutomationProperties.GetHelpText(current));
            h.Player.Next(); h.Ready();
            var nextTitle = Assert.Single(QueueRow(content, 6).GetVisualDescendants().OfType<TextBlock>(), t => t.Text == h.Track(6).Title);
            Assert.Equal(Text.PlaybackStatus(true), AutomationProperties.GetHelpText(nextTitle));
            flyout.Hide(); h.Pump();
            h.Player.Queue.Clear(); h.Pump();
            Assert.All(h.Rows, row => { Assert.False(row.IsCurrent); Assert.False(row.IsPlaying); });
            Assert.True(string.IsNullOrEmpty(AutomationProperties.GetHelpText(h.Window.FindControl<TextBlock>("NowTitle")!)));
        }, CancellationToken.None);
    }

    static DataGridRow Row(PlayingVisibilityTests.Harness h, int index) => h.Realized.Single(r => ReferenceEquals(r.DataContext, h.Rows[index]));
    static Grid QueueRow(Control content, int index) => content.GetVisualDescendants().OfType<Grid>().Single(g => g.Tag is int i && i == index);
}
