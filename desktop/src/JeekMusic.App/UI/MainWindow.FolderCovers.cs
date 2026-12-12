using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using JeekMusic.Infrastructure;
using JeekMusic.Library;
using JeekMusic.UI.ViewModels;

namespace JeekMusic.UI;

public partial class MainWindow
{
    // TreeView 会保留滚出视口的行，只让视口内的缩略图参与读取、刷新和持有位图。
    readonly HashSet<Image> _visibleFolderImages = [];

    void OnFolderViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        if (sender is not Image image) return;
        if (image.IsEffectivelyVisible && e.EffectiveViewport.Intersects(new Avalonia.Rect(image.Bounds.Size)))
        {
            if (_visibleFolderImages.Add(image)) LoadCoverImage(image);
        }
        else if (_visibleFolderImages.Remove(image)) CancelCoverImage(image);
    }

    void RefreshFolderCovers(DirNode? changed = null)
    {
        bool Matches(DirNode? node) => changed is null || ReferenceEquals(node, changed);
        if (Matches(_vm.HeaderFolder)) LoadCoverImage(FolderHeaderImage);
        foreach (var image in _visibleFolderImages)
            if (image.DataContext is NavNode { Folder: { } folder } && Matches(folder)) LoadCoverImage(image);
    }

    async void OnChooseFolderCover(object? sender, RoutedEventArgs e)
    {
        if (_vm.HeaderFolder is { } node) await ChooseFolderCover(node);
    }

    async Task ChooseFolderCover(DirNode node)
    {
        if (_covers is not { } covers) return;
        var (choice, songs) = await Task.Run(() => covers.FolderOptions(node));
        if (!IsVisible) return;
        var selection = await CoverChoiceDialog.Show(this, L.T("选择文件夹封面"), node.Name, covers,
            choice, songs, allowImage: true);
        if (selection is not null) await SaveFolderCover(node, selection.TrackId, selection.ImagePath);
    }

    async Task SaveFolderCover(DirNode node, long? trackId, string? imagePath = null)
    {
        try
        {
            await _app.CoverArt.SetFolderCoverAsync(node, trackId, imagePath);
            _vm.ShowToast(L.F($"已更新「{node.Name}」的封面"));
        }
        catch (Exception ex)
        {
            Log.Warn("cover", "选择文件夹封面失败", ex);
            _vm.ShowToast(imagePath is null ? L.T("所选歌曲或封面已不可用") : L.T("请选择有效的本地图片（不超过 20 MB）"));
        }
    }
}
