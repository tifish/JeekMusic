using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekMusic.Automation;
using JeekMusic.Library;
using JeekMusic.Playback;
using JeekMusic.Settings;
using JeekMusic.UI;
using JeekMusic.UI.ViewModels;

namespace JeekMusic.App.Tests;

// Headless windows only; no Shell/Program/pipe bridge, native engine, device or audio file.
[Collection("Avalonia UI")]
public sealed class ArtistListTests
{
    [Fact]
    public Task HeaderShowsTheSameArtistForOrdinaryAndPinnedViewsOnly() => Run(() =>
    {
        using var h = new Harness(["Amber", "Beryl"]);
        var vm = h.Window.ViewModel;
        var image = h.Window.FindControl<Image>("ArtistHeaderImage")!;
        Assert.Null(vm.HeaderArtist);
        vm.Navigate(new NavTarget.Artists(h.Artists[0].NameKey)); h.Pump();
        Assert.Same(h.Artists[0], image.DataContext);
        vm.Navigate(new NavTarget.PinnedArtist(h.Artists[1].NameKey)); h.Pump();
        Assert.Same(h.Artists[1], image.DataContext);
        vm.Navigate(new NavTarget.Artists(null)); h.Pump();
        Assert.Null(image.DataContext);
    });

    [Fact]
    public Task PinnedArtistRebindsAfterLibraryChanges() => Run(() =>
    {
        using var h = new Harness(["Amber", "Beryl"]);
        var vm = h.Window.ViewModel;
        var key = h.Artists[0].NameKey;
        h.Window.TogglePin(key); h.Pump();
        NavNode Pin() => Assert.Single(vm.Nav, n => n.Kind == NavKind.PinnedArtist);
        var pin = Pin();
        Assert.Same(h.Artists[0], pin.Artist);
        h.Replace(["Beryl"]);
        Assert.Null(Pin().Artist);
        Assert.Equal("A", Pin().ArtistAvatarText);
        h.Replace(["Amber"]);
        Assert.Same(h.Artists[0], Pin().Artist);
        h.Window.TogglePin(key); h.Pump();
        Assert.DoesNotContain(vm.Nav, n => n.Kind == NavKind.PinnedArtist);
    });

    [Fact]
    public Task FolderHeaderUsesTheSameDirectoryAsTheTreeAndClearsOnNavigation() => Run(() =>
    {
        using var h = new Harness(["Amber", "Beryl"]);
        var vm = h.Window.ViewModel;
        var image = h.Window.FindControl<Image>("FolderHeaderImage")!;
        vm.Navigate(new NavTarget.Folder(h.FolderId, "")); h.Pump();
        var node = Assert.Single(vm.Nav.Single(n => n.Kind == NavKind.Folders).Children).Folder!;
        Assert.Same(node, image.DataContext);
        Assert.Equal(node.Tracks.OrderBy(t => t.FileName), h.App.CoverArt.FolderOptions(node).Songs);
        vm.Navigate(new NavTarget.Artists(h.Artists[0].NameKey)); h.Pump();
        Assert.Null(image.DataContext);
    });

    [Fact]
    public Task ArtistCoverPrefersChosenSongAndFallsBackWhenItLeavesTheArtist() => Run(() =>
    {
        using var h = new Harness(["Amber", "Amber", "Beryl"]);
        var covers = h.App.CoverArt;
        var artist = h.Artists[0];
        var songs = artist.Tracks;
        var choices = h.App.Library.ArtistCovers;
        Assert.Equal(songs, covers.ArtistCandidates(artist));
        h.App.Db.InTransaction(() => choices.Set(artist.NameKey, songs[1].TrackKey));
        Assert.Equal(songs[1], covers.ArtistCandidates(artist).First());
        Assert.Equal(h.Artists[1].Tracks, covers.ArtistCandidates(h.Artists[1]));
        h.Replace(["Amber", "Beryl"]);
        Assert.Equal(songs[0].TrackKey, Assert.Single(covers.ArtistCandidates(h.Artists[0])).TrackKey);
        Assert.Equal(songs[1].TrackKey, covers.ArtistChoice(h.Artists[0]));
    });

    [Fact]
    public Task SongCoverMenuOffersArtistChoicesOnlyForCollaborations() => Run(() =>
    {
        using var h = new Harness(["Amber", "Amber;Beryl", ""]);
        var tracks = h.App.Library.Snapshot.Tracks.OrderBy(t => t.FileName).ToArray();
        Assert.Empty(h.Window.ArtistCoverItem(tracks[0])!.Items);
        Assert.Equal(new[] { "Amber", "Beryl" },
            h.Window.ArtistCoverItem(tracks[1])!.Items.Cast<MenuItem>().Select(i => i.Header?.ToString()));
        Assert.True(Assert.Single(h.App.CoverArt.ArtistsForTrack(tracks[2])).IsUnknown);
        Assert.Empty(h.Window.ArtistCoverItem(tracks[2])!.Items);
    });

    [Fact]
    public Task ClickingCoversMatchesTitleBehaviorAndNeverOpensCoverDialog() => Run(() =>
    {
        using var h = new Harness(["Amber", "Beryl"], allowPlayback: true);
        h.Window.SetCoverService(h.App.CoverArt);
        var vm = h.Window.ViewModel;

        // 艺术家列表项头像：不再包装为按钮，点击直接选中并进入艺术家，与点击标题一致。
        var berylContainer = h.List.ContainerFromIndex(1)!;
        var avatar = berylContainer.GetVisualDescendants().OfType<Image>().Single(i => i.Name == "ArtistAvatarImage");
        Assert.Null(avatar.FindAncestorOfType<Button>());
        Assert.DoesNotContain(avatar.GetSelfAndVisualAncestors().TakeWhile(v => !ReferenceEquals(v, berylContainer)),
            v => v is InputElement { Cursor: { } c } && c.ToString() == "Hand");
        Assert.DoesNotContain(avatar.GetSelfAndVisualAncestors().TakeWhile(v => !ReferenceEquals(v, berylContainer)),
            v => v is Control c && ToolTip.GetTip(c)?.ToString() == L.T("选择艺术家封面"));
        h.ClickControl(avatar);
        Assert.Same(h.Artists[1], h.List.SelectedItem);
        Assert.Equal(new NavTarget.Artists(h.Artists[1].NameKey), vm.Current);
        Assert.Empty(h.Window.OwnedWindows);

        // 艺术家头部大头像：无按钮、无手型光标、无更换提示，点击不弹封面弹窗。
        var artistHeader = h.Window.FindControl<Border>("ArtistHeaderCover")!;
        Assert.Empty(artistHeader.GetVisualDescendants().OfType<Button>());
        h.ClickControl(artistHeader);
        Assert.Empty(h.Window.OwnedWindows);

        // 导航栏固定艺术家头像：点击进入对应固定艺术家视图，不弹封面弹窗。
        h.Window.TogglePin(h.Artists[0].NameKey); h.Pump();
        var navTree = h.Window.FindControl<TreeView>("NavTree")!;
        var pinnedContainer = navTree.GetVisualDescendants().OfType<TreeViewItem>()
            .Single(t => t.DataContext is NavNode { Kind: NavKind.PinnedArtist });
        var pinnedCover = pinnedContainer.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("nav-cover"));
        h.ClickControl(pinnedCover);
        Assert.Equal(new NavTarget.PinnedArtist(h.Artists[0].NameKey), vm.Current);
        Assert.Empty(h.Window.OwnedWindows);

        // 导航栏文件夹封面：点击进入文件夹视图，不弹封面弹窗。
        var foldersRoot = navTree.GetVisualDescendants().OfType<TreeViewItem>()
            .Single(t => t.DataContext is NavNode { Kind: NavKind.Folders });
        foldersRoot.IsExpanded = true; h.Pump();
        var folderContainer = navTree.GetVisualDescendants().OfType<TreeViewItem>()
            .Single(t => t.DataContext is NavNode { Kind: NavKind.Folder });
        var folderNavCover = folderContainer.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("nav-cover"));
        h.ClickControl(folderNavCover);
        Assert.Equal(new NavTarget.Folder(h.FolderId, ""), vm.Current);
        Assert.Empty(h.Window.OwnedWindows);

        // 文件夹头部大封面：无按钮、无手型光标、无更换提示，点击不弹封面弹窗。
        var folderHeader = h.Window.FindControl<Border>("FolderHeaderCover")!;
        Assert.Empty(folderHeader.GetVisualDescendants().OfType<Button>());
        h.ClickControl(folderHeader);
        Assert.Empty(h.Window.OwnedWindows);

        // 歌曲表格行封面：单击选中、双击播放，与点击歌曲标题一致，不弹封面弹窗。
        var table = h.Window.FindControl<DataGrid>("Table")!;
        var deadline = Environment.TickCount64 + 5000;
        Image? firstCover = null;
        while (Environment.TickCount64 < deadline)
        {
            h.Pump();
            if (!vm.ComputingRows)
            {
                firstCover = table.GetVisualDescendants().OfType<Image>().FirstOrDefault(i => i.Name == "SongCoverImage");
                if (firstCover is not null) break;
            }
            Thread.Sleep(10);
        }
        Assert.NotNull(firstCover);
        var firstRow = Assert.IsType<SongRow>(firstCover.DataContext);
        h.ClickControl(firstCover);
        Assert.Same(firstRow, table.SelectedItem);
        Assert.Empty(h.Window.OwnedWindows);
        h.DoubleClickControl(firstCover);
        Assert.Equal(firstRow.Track!.Id, h.App.Player.CurrentTrack?.Id);
        Assert.Empty(h.Window.OwnedWindows);
    });

    [Fact]
    public Task ContextAndHeaderMenusOpenCoverPickerForFoldersAndArtists() => Run(() =>
    {
        using var h = new Harness(["Amber", "Beryl", ""]);
        h.Window.SetCoverService(h.App.CoverArt);
        var vm = h.Window.ViewModel;

        void AssertDialogOpens(MenuItem item, string expectedTitle)
        {
            item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            var deadline = Environment.TickCount64 + 2000;
            while (h.Window.OwnedWindows.Count == 0 && Environment.TickCount64 < deadline)
            {
                h.Pump();
                if (h.Window.OwnedWindows.Count == 0) Thread.Sleep(10);
            }
            var dialog = Assert.Single(h.Window.OwnedWindows);
            Assert.Equal(expectedTitle, dialog.Title);
            dialog.Close();
            h.Pump();
            Assert.Empty(h.Window.OwnedWindows);
        }

        // 1. 艺术家列表项头像右键 -> 上下文菜单包含“选择艺术家封面”并能打开选择弹窗。
        ContextMenu? opened = null;
        using var sub = ContextMenu.OpenedEvent.AddClassHandler<ContextMenu>((menu, _) => opened = menu);
        var avatar = h.List.ContainerFromIndex(0)!.GetVisualDescendants().OfType<Image>().Single(i => i.Name == "ArtistAvatarImage");
        avatar.RaiseEvent(new ContextRequestedEventArgs());
        h.Pump();
        var artistMenu = Assert.IsType<ContextMenu>(opened);
        var chooseArtist = artistMenu.Items.OfType<MenuItem>().Single(i => i.Header?.ToString() == L.T("选择艺术家封面"));
        artistMenu.Close();
        AssertDialogOpens(chooseArtist, L.T("选择艺术家封面"));

        // 2. 导航栏固定艺术家右键 -> 包含“选择艺术家封面”并能打开选择弹窗。
        h.Window.TogglePin(h.Artists[0].NameKey); h.Pump();
        var navTree = h.Window.FindControl<TreeView>("NavTree")!;
        var pinnedItem = navTree.GetVisualDescendants().OfType<TreeViewItem>()
            .Single(t => t.DataContext is NavNode { Kind: NavKind.PinnedArtist });
        opened = null;
        pinnedItem.RaiseEvent(new ContextRequestedEventArgs());
        h.Pump();
        var pinnedMenu = Assert.IsType<ContextMenu>(opened);
        var choosePinned = pinnedMenu.Items.OfType<MenuItem>().Single(i => i.Header?.ToString() == L.T("选择艺术家封面"));
        pinnedMenu.Close();
        AssertDialogOpens(choosePinned, L.T("选择艺术家封面"));

        // 3. 导航栏文件夹右键 -> 包含“选择文件夹封面”并能打开选择弹窗。
        var foldersRoot = navTree.GetVisualDescendants().OfType<TreeViewItem>()
            .Single(t => t.DataContext is NavNode { Kind: NavKind.Folders });
        foldersRoot.IsExpanded = true; h.Pump();
        var folderItem = navTree.GetVisualDescendants().OfType<TreeViewItem>()
            .Single(t => t.DataContext is NavNode { Kind: NavKind.Folder });
        opened = null;
        folderItem.RaiseEvent(new ContextRequestedEventArgs());
        h.Pump();
        var folderMenu = Assert.IsType<ContextMenu>(opened);
        var chooseFolderNav = folderMenu.Items.OfType<MenuItem>().Single(i => i.Header?.ToString() == L.T("选择文件夹封面"));
        folderMenu.Close();
        AssertDialogOpens(chooseFolderNav, L.T("选择文件夹封面"));

        // 4. 文件夹头部右键（在大封面上触发）& 更多菜单 -> 包含“选择文件夹封面”并能打开选择弹窗。
        vm.Navigate(new NavTarget.Folder(h.FolderId, "")); h.Pump();
        var folderHeader = h.Window.FindControl<Border>("FolderHeaderCover")!;
        folderHeader.RaiseEvent(new ContextRequestedEventArgs());
        h.Pump();
        var folderHeaderMenu = Assert.IsType<MenuFlyout>(h.Window.ActiveListMenu);
        var chooseFolderHeader = folderHeaderMenu.Items.OfType<MenuItem>().Single(i => i.Header?.ToString() == L.T("选择文件夹封面"));
        folderHeaderMenu.Hide();
        AssertDialogOpens(chooseFolderHeader, L.T("选择文件夹封面"));

        // 5. 艺术家头部右键（含普通艺术家、固定艺术家、未知艺术家）& 更多菜单 -> 包含“选择艺术家封面”并能打开选择弹窗。
        foreach (var target in new NavTarget[]
        {
            new NavTarget.Artists(h.Artists[0].NameKey),
            new NavTarget.PinnedArtist(h.Artists[0].NameKey),
            new NavTarget.Artists(""),
        })
        {
            vm.Navigate(target); h.Pump();
            var artistHeader = h.Window.FindControl<Border>("ArtistHeaderCover")!;
            artistHeader.RaiseEvent(new ContextRequestedEventArgs());
            h.Pump();
            var artistHeaderMenu = Assert.IsType<MenuFlyout>(h.Window.ActiveListMenu);
            var chooseArtistHeader = artistHeaderMenu.Items.OfType<MenuItem>().Single(i => i.Header?.ToString() == L.T("选择艺术家封面"));
            artistHeaderMenu.Hide();
            AssertDialogOpens(chooseArtistHeader, L.T("选择艺术家封面"));
        }
    });

    [Fact]
    public Task ArtistCoverDialogRecyclesRowsWhenScrollingBothWays() => Run(() =>
    {
        using var h = new Harness(Enumerable.Repeat("Amber", 40));
        _ = CoverChoiceDialog.Show(h.Window, h.Artists[0], h.App.CoverArt);
        var dialog = Assert.Single(h.Window.OwnedWindows);
        h.Pump();
        var list = dialog.GetVisualDescendants().OfType<ListBox>().Single();
        Assert.Equal(40, list.ItemCount);
        foreach (var index in new[] { 0, 39, 0 })
        {
            list.ScrollIntoView(index);
            dialog.UpdateLayout();
            h.Pump();
            Assert.Null(list.ContainerFromIndex(39 - index));
            var row = list.ContainerFromIndex(index)!;
            var track = Assert.IsType<JeekMusic.Library.Track>(list.Items[index]);
            Assert.Contains(row.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == track.Title);
        }
        dialog.Close();
    });

    [Fact]
    public Task ExistingClassificationIsGroupedWithUnknownAndSymbolsTogetherAndHeadersAreNotItems() => Run(() =>
    {
        using var h = new Harness(["123", "!symbol", "Alice", "Bob", "周杰伦", ""]);
        Assert.Equal(new[] { "A", "B", "Z", "#" }, h.List.Groups.Select(g => g.Letter));
        Assert.Equal(3, h.List.Groups[^1].Count);
        Assert.True(h.Artists[^1].IsUnknown);
        Assert.Equal(h.App.Library.Snapshot.Artists.Where(a => a.IndexLetter == "#"), h.Artists.Where(a => a.IndexLetter == "#"));
        Assert.Equal(h.Artists.Count, h.List.ItemCount);
        Assert.All(h.List.Items, a => Assert.IsType<ArtistInfo>(a));
        foreach (var group in h.List.Groups)
        {
            h.List.ScrollIntoView(group.FirstIndex); h.Pump();
            var container = h.List.ContainerFromIndex(group.FirstIndex)!;
            Assert.Equal(group.Letter, ArtistListBox.GetGroupHeader(container));
        }
        h.List.SelectedIndex = 0; h.Pump(); Assert.True(h.List.ContainerFromIndex(0)!.Focus());
        h.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null); h.Window.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null); h.Pump();
        Assert.Equal(1, h.List.SelectedIndex); // Header contributes no keyboard selection stop.
    });

    [Fact]
    public Task IndexClicksNavigateToGroupsAndBottomClampsToActualVisibleGroup() => Run(() =>
    {
        using var h = new Harness(Uneven());
        h.List.SelectedIndex = 0; h.Pump();
        var selected = h.List.SelectedItem;
        foreach (var letter in new[] { "M", "B", "A" })
        {
            h.ClickLetter(letter);
            var group = h.List.Groups.Single(g => g.Letter == letter);
            Assert.Equal(group.FirstIndex, h.List.Diagnostics()["firstVisibleIndex"]!.GetValue<int>());
            Assert.Equal(letter, h.List.CurrentLetter);
            Assert.Same(selected, h.List.SelectedItem);
            h.AssertVisible();
        }
        h.ClickLetter("#");
        h.AssertVisible();
        Assert.Equal("M", h.List.CurrentLetter); // Tiny Z/# tail cannot fill the viewport.
        Assert.False(h.List.Groups.Single(g => g.Letter == "#").IsCurrent);
        Assert.InRange(h.List.GetRealizedContainers().Count(), 1, 30);
    });

    [Fact]
    public Task WheelScrollbarAndSelectionUseVisibleTopRatherThanProportionsOrSelectedArtist() => Run(() =>
    {
        using var h = new Harness(Uneven());
        h.List.SelectedIndex = 0; h.Pump();
        var selected = h.List.SelectedItem;
        h.Scroll.Offset = new Vector(0, 6200); h.Pump();
        Assert.Equal("A", h.List.CurrentLetter); // Many rows into a very large A group; selection remains at row zero.
        h.AssertVisible();
        h.Window.MouseWheel(h.Scroll.TranslatePoint(new Point(40, 80), h.Window)!.Value, new Vector(0, -5)); h.Pump();
        h.AssertVisible(); Assert.Same(selected, h.List.SelectedItem);
        var bar = h.Scroll.GetVisualDescendants().OfType<ScrollBar>().Single(b => b.Orientation == Avalonia.Layout.Orientation.Vertical);
        bar.Value = bar.Maximum; h.Pump(); h.AssertVisible();
        Assert.Equal("M", h.List.CurrentLetter); Assert.Same(selected, h.List.SelectedItem);
        h.List.SelectedIndex = h.Artists.Count - 1; h.Pump();
        h.AssertVisible(); // Selection may reveal the row; it cannot force the # highlight.
        Assert.Equal("M", h.List.CurrentLetter);
        Assert.Equal(h.Artists[^1].NameKey, Assert.IsType<NavTarget.Artists>(h.Window.ViewModel.Current).ArtistKey);
        Assert.Null(h.App.Player.CurrentTrack); Assert.False(h.App.Player.IsPlaying);
    });

    [Fact]
    public Task ScrollingAcrossGroupBoundaryUpdatesCurrentLetter() => Run(() =>
    {
        using var h = new Harness(Uneven());
        h.ClickLetter("B");
        h.Scroll.Offset -= new Vector(0, 1); h.Pump();
        Assert.Equal("A", h.List.CurrentLetter); h.AssertVisible();
        h.Scroll.Offset += new Vector(0, 1); h.Pump();
        Assert.Equal("B", h.List.CurrentLetter); h.AssertVisible();
        h.Scroll.Offset += new Vector(0, 20); h.Pump(); // Header partially scrolled away.
        Assert.Equal("B", h.List.CurrentLetter); h.AssertVisible();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TouchAndThumbDragUpdatePromptWithoutChangingSelectionOrReturningToIt(bool touch) => Run(() =>
    {
        using var h = new Harness(Uneven());
        h.List.SelectedIndex = 0; h.Pump(); h.ClickLetter("B");
        var selected = h.List.SelectedItem;
        h.Scroll.IsScrollInertiaEnabled = false;
        var thumb = h.Scroll.GetVisualDescendants().OfType<ScrollBar>()
            .Single(b => b.Orientation == Avalonia.Layout.Orientation.Vertical).GetVisualDescendants().OfType<Thumb>().Single();
        var source = touch ? (Control)h.Scroll : thumb;
        var point = source.TranslatePoint(new Point(source.Bounds.Width / 2, source.Bounds.Height / 2), h.Window)!.Value;
        var before = h.Scroll.Offset.Y;
        using var contact = touch ? h.Window.TouchBegin(point) : null;
        if (!touch) h.Window.MouseDown(point, MouseButton.Left);
        var moved = point + new Vector(0, touch ? -120 : 25);
        if (touch) h.Window.TouchMove(contact!, moved); else h.Window.MouseMove(moved);
        h.Pump(); h.AssertVisible(); Assert.NotEqual(before, h.Scroll.Offset.Y);
        if (touch) h.Window.TouchEnd(contact!, moved); else h.Window.MouseUp(moved, MouseButton.Left);
        h.Pump(); h.AssertVisible(); Assert.Same(selected, h.List.SelectedItem);
        var after = h.Scroll.Offset;
        for (var i = 0; i < 30; i++) h.Pump();
        Assert.Equal(after, h.Scroll.Offset);
    });

    [Fact]
    public Task NewInputAndRefreshCancelQueuedIndexAlignmentAndLatestClickWins() => Run(() =>
    {
        using var h = new Harness(Uneven());
        h.List.NavigateToLetter("M"); h.List.NavigateToLetter("B"); h.Pump();
        Assert.Equal("B", h.List.CurrentLetter); h.AssertVisible();
        h.List.NavigateToLetter("M");
        h.Window.MouseWheel(h.Scroll.TranslatePoint(new Point(40, 80), h.Window)!.Value, new Vector(0, -2));
        Assert.False(h.List.Diagnostics()["positionPending"]!.GetValue<bool>());
        h.Pump(); h.AssertVisible();
        h.List.NavigateToLetter("B"); h.Replace(["Charlie"]);
        Assert.Equal("C", h.List.CurrentLetter);
        Assert.False(h.List.Diagnostics()["positionPending"]!.GetValue<bool>());
        h.Window.ViewModel.Navigate(new NavTarget.Search("Charlie")); h.Pump();
        Assert.False(h.List.Diagnostics()["visible"]!.GetValue<bool>());
        h.Window.ViewModel.Navigate(new NavTarget.Artists(null)); h.Pump();
        Assert.Equal("C", h.List.CurrentLetter); h.AssertVisible();
    });

    [Fact]
    public Task FilterRefreshEmptyAndHiddenReopenNeverKeepAnOldLetterOrPendingTarget() => Run(() =>
    {
        using var h = new Harness(Uneven());
        h.ClickLetter("M");
        h.App.Db.SetTags([(h.Artists.First(a => a.IndexLetter == "B").Tracks[0].TrackKey, "MOOD", "SPORT", "MANUAL")]);
        h.App.Library.RebuildSnapshot(); h.Pump();
        h.Window.ViewModel.ToggleTag("SPORT"); h.Pump();
        Assert.Single(h.Artists); Assert.Equal("B", h.List.CurrentLetter); h.AssertVisible();
        h.App.Db.ClearFolder(h.FolderId); h.App.Library.RebuildSnapshot(); h.Pump();
        Assert.Empty(h.Artists); Assert.Empty(h.List.Groups); Assert.Null(h.List.CurrentLetter);
        Assert.Equal(-1, h.List.Diagnostics()["firstVisibleIndex"]!.GetValue<int>());
        h.Window.ViewModel.ClearFilterCommand.Execute(null);
        h.Replace(["Charlie", "Celine"]);
        Assert.Equal("C", h.List.CurrentLetter); Assert.Single(h.List.Groups);
        h.Window.Hide(); h.Pump();
        var offset = h.Scroll.Offset;
        h.Replace(["Zed", "Zoe"]);
        Assert.Null(h.List.CurrentLetter); Assert.Equal(offset, h.Scroll.Offset);
        h.Window.Show(); h.Pump();
        Assert.Equal("Z", h.List.CurrentLetter); h.AssertVisible();
        Assert.False(h.List.Diagnostics()["positionPending"]!.GetValue<bool>());
    });

    [Fact]
    public Task DiagnosticsReadTheSameUiStateWithoutAddingToolsOrChangingSchema() => Run(() =>
    {
        using var h = new Harness(Uneven());
        var tools = new McpTools(h.App);
        h.ClickLetter("B");
        var d = tools.Call("get_diagnostics", new())["artistList"]!;
        Assert.True(d["created"]!.GetValue<bool>()); Assert.True(d["visible"]!.GetValue<bool>());
        Assert.Equal("B", d["currentLetter"]!.GetValue<string>());
        Assert.Equal(h.List.Groups.Count, d["groups"]!.AsArray().Count);
        Assert.Equal(h.List.Groups.Single(g => g.Letter == "B").FirstIndex, d["firstVisibleIndex"]!.GetValue<int>());
        h.Window.Close(); h.Pump();
        Assert.False(tools.Call("get_diagnostics", new())["artistList"]!["created"]!.GetValue<bool>());
    });

    static IEnumerable<string> Uneven() => Enumerable.Range(0, 240).Select(i => $"Alice {i:000}")
        .Concat(["Bob 1", "Bob 2"]).Concat(Enumerable.Range(0, 75).Select(i => $"Mike {i:000}"))
        .Concat(["Zoe", "123", ""]);

    static async Task Run(Action test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ShortcutTestApplication));
        await session.Dispatch(test, CancellationToken.None);
    }

    sealed class Harness : IDisposable
    {
        readonly string _settingsPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        readonly OutputModeSwitchTests.FakeEndpointVolume _endpoint = new();
        readonly List<OutputModeSwitchTests.FakeEngine> _engines = [];
        public AppServices App { get; }
        public MainWindow Window { get; }
        public ArtistListBox List => Window.FindControl<ArtistListBox>("ArtistList")!;
        public ItemsControl Index => Window.FindControl<ItemsControl>("LetterIndex")!;
        public ScrollViewer Scroll => List.GetVisualDescendants().OfType<ScrollViewer>().First();
        public ScrollContentPresenter Viewport => Scroll.GetVisualDescendants().OfType<ScrollContentPresenter>().First();
        public IReadOnlyList<ArtistInfo> Artists => Window.ViewModel.Artists;
        readonly bool _allowPlayback;
        public long FolderId { get; }
        public Harness(IEnumerable<string> names, bool allowPlayback = false)
        {
            _allowPlayback = allowPlayback;
            App = new AppServices(new SettingsStore(_settingsPath), new LibraryDb(":memory:"), source =>
                new PlayerService(source, options => { var e = new OutputModeSwitchTests.FakeEngine(options); _engines.Add(e); return e; }, _endpoint));
            FolderId = App.Db.AddFolder("fake-volume", "\\music\\", "C:\\mock-music\\", "Memory only");
            Window = new MainWindow(App) { ExitRequested = true };
            Window.Styles.Add(new StyleInclude(new Uri("avares://JeekMusic/")) { Source = new Uri("avares://JeekMusic/UI/Styles.axaml") });
            Replace(names);
            Window.ViewModel.Navigate(new NavTarget.Artists(null));
            Window.Show(); Pump();
        }
        public void Replace(IEnumerable<string> names)
        {
            App.Db.ClearFolder(FolderId);
            using var tx = App.Db.Begin();
            var i = 0;
            foreach (var name in names)
            {
                var file = $"{++i}.flac";
                App.Db.ReplaceFile(tx, FolderId, "", file, [new JeekMusic.Library.Track { FolderId = FolderId, TrackKey = file, Dir = "", FileName = file,
                    Title = file, ArtistDisplay = name, Artists = name.Length == 0 ? [] : name.Split(';') }]);
            }
            tx.Commit();
            App.Library.RebuildSnapshot(); Pump();
        }
        public void ClickControl(Control control)
        {
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
            Window.MouseDown(point, MouseButton.Left); Window.MouseUp(point, MouseButton.Left); Pump();
        }
        public void DoubleClickControl(Control control)
        {
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
            for (var i = 0; i < 2; i++) { Window.MouseDown(point, MouseButton.Left); Window.MouseUp(point, MouseButton.Left); }
            Pump();
        }
        public void ClickLetter(string letter)
        {
            var text = Index.GetVisualDescendants().OfType<TextBlock>().Single(t => t.DataContext is ArtistLetter g && g.Letter == letter);
            ClickControl(text);
        }
        public void Pump()
        {
            for (var i = 0; i < 8; i++) { Window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
        }
        public void AssertVisible()
        {
            var visible = List.GetRealizedContainers().Select(c => (c, y: c.TranslatePoint(default, Viewport)!.Value.Y))
                .Where(p => p.y + p.c.Bounds.Height > .5 && p.y < Viewport.Bounds.Height - .5).OrderBy(p => p.y).ToArray();
            Assert.NotEmpty(visible);
            var first = List.IndexFromContainer(visible[0].c);
            Assert.Equal(Artists[first].IndexLetter, List.CurrentLetter);
            Assert.Equal(first, List.Diagnostics()["firstVisibleIndex"]!.GetValue<int>());
            Assert.Single(List.Groups, g => g.IsCurrent);
            Assert.Equal(List.CurrentLetter, List.Groups.Single(g => g.IsCurrent).Letter);
        }
        public void Dispose()
        {
            Window.ViewModel.Player.ProgressVisible = false; Window.Close(); App.Dispose();
            Assert.Empty(_endpoint.Writes);
            if (!_allowPlayback) Assert.Empty(_engines); // Never cold-start even a simulated decoder.
            File.Delete(_settingsPath);
        }
    }
}
