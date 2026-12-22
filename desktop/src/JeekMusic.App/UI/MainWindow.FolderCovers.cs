using JeekMusic.Infrastructure;
using JeekMusic.Library;
using JeekMusic.UI.ViewModels;

namespace JeekMusic.UI;

public partial class MainWindow
{
    void RefreshFolderCovers(DirNode? changed = null)
    {
        var changedKey = changed is null ? null : Covers.CoverService.FolderKey(changed);
        RefreshFolderCoversByKey(changedKey is null ? null : key => string.Equals(key, changedKey, StringComparison.Ordinal));
    }

    void RefreshFolderCoversByKey(Func<string, bool>? matches)
    {
        bool Matches(DirNode? node) => node is not null && (matches is null || matches(Covers.CoverService.FolderKey(node)));
        if (Matches(_vm.HeaderFolder)) LoadCoverImage(FolderHeaderImage, force: true);
        foreach (var image in _visibleNavImages)
            if (image.DataContext is NavNode { Folder: { } folder } && Matches(folder)) LoadCoverImage(image, force: true);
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
