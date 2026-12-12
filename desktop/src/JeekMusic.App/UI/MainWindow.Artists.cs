using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using JeekMusic.Covers;
using JeekMusic.Infrastructure;
using JeekMusic.Library;

namespace JeekMusic.UI;

public partial class MainWindow
{
    // 艺术家可能需要尝试多张专辑，不占用歌曲表格的加载名额。
    readonly SemaphoreSlim _artistCoverSlots = new(4);
    readonly Dictionary<Image, CancellationTokenSource> _artistAvatarRequests = new();

    void OnArtistAvatarLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Image image) LoadArtistAvatar(image);
    }

    void OnArtistAvatarUnloaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Image image) CancelArtistAvatar(image);
    }

    void OnArtistAvatarDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is Image image) LoadArtistAvatar(image);
    }

    async void OnChooseArtistCover(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ArtistInfo artist }) await ChooseArtistCover(artist);
    }

    async Task ChooseArtistCover(ArtistInfo artist)
    {
        if (_covers is not { } covers) return;
        var selection = await ArtistCoverDialog.Show(this, artist, covers);
        if (selection is null) return;
        try { await covers.SetArtistCoverAsync(artist.NameKey, selection.TrackId); }
        catch (Exception ex)
        {
            Log.Warn("cover", "选择艺术家封面失败", ex);
            _vm.ShowToast(L.T("所选歌曲或封面已不可用"));
        }
    }

    void RefreshArtistAvatars()
    {
        LoadArtistAvatar(ArtistHeaderImage);
        foreach (var image in ArtistList.GetVisualDescendants().OfType<Image>().Where(i => i.Name == "ArtistAvatarImage"))
            LoadArtistAvatar(image);
    }

    void CancelArtistAvatar(Image image)
    {
        if (_artistAvatarRequests.Remove(image, out var request))
        {
            request.Cancel();
            request.Dispose();
        }
        image.Source = null;
    }

    async void LoadArtistAvatar(Image image)
    {
        CancelArtistAvatar(image);
        if (!image.IsLoaded || _covers is not { } covers || image.DataContext is not ArtistInfo artist) return;
        var request = new CancellationTokenSource();
        var ct = request.Token;
        _artistAvatarRequests[image] = request;
        try
        {
            await _artistCoverSlots.WaitAsync(ct);
            try
            {
                var result = await covers.ArtistCoverAsync(artist, ct);
                if (!ct.IsCancellationRequested && ReferenceEquals(image.DataContext, artist))
                    image.Source = result.Bitmap;
            }
            finally { _artistCoverSlots.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Warn("cover", "加载艺术家头像失败", e); }
        finally
        {
            if (_artistAvatarRequests.TryGetValue(image, out var active) && ReferenceEquals(active, request))
            {
                _artistAvatarRequests.Remove(image);
                request.Dispose();
            }
        }
    }
}
