using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Avalonia.Interactivity;
using JeekMusic.Library;
using JeekMusic.Covers;
using JeekMusic.Infrastructure;
using JeekMusic.UI.ViewModels;

namespace JeekMusic.UI;

public partial class MainWindow
{
    CoverService? _covers;
    readonly SemaphoreSlim _rowCoverSlots = new(4);

    /// <summary>只给表格已实现的行加载封面，滚出屏幕时取消并释放行持有的图片。</summary>
    public void SetCoverService(CoverService covers)
    {
        void Detach()
        {
            if (_covers is null) return;
            _covers.Changed -= RefreshCovers;
            _covers.ArtistCoverChanged -= RefreshArtistAvatars;
            _covers.FolderCoverChanged -= RefreshFolderCovers;
        }
        if (_covers is not null) Detach();
        else Closed += (_, _) =>
        {
            Detach();
            foreach (var image in _coverRequests.Keys.ToList()) CancelCoverImage(image);
        };
        _covers = covers;
        _covers.Changed += RefreshCovers;
        _covers.ArtistCoverChanged += RefreshArtistAvatars;
        _covers.FolderCoverChanged += RefreshFolderCovers;
        RefreshCovers(null);
    }

    void RefreshCovers(string? key)
    {
        RefreshArtistAvatars();
        RefreshFolderCovers();
        foreach (var image in Table.GetVisualDescendants().OfType<Image>())
            if (image.DataContext is SongRow { Track: { } track } && (key is null || CoverService.CacheKey(track) == key))
                LoadCoverImage(image, force: true);
    }

    // 艺术家和文件夹可能需要尝试多张专辑，不占用歌曲表格的加载名额。
    readonly SemaphoreSlim _avatarSlots = new(4);
    readonly Dictionary<Image, CancellationTokenSource> _coverRequests = new();
    readonly Dictionary<Image, object?> _coverContexts = new();

    // TreeView 会保留滚出视口的行，只让视口内的缩略图参与读取、刷新和持有位图。
    readonly HashSet<Image> _visibleNavImages = [];

    void OnNavViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        if (sender is not Image image) return;
        if (image.IsEffectivelyVisible && e.EffectiveViewport.Intersects(new Avalonia.Rect(image.Bounds.Size)))
        {
            if (_visibleNavImages.Add(image)) LoadCoverImage(image);
        }
        else if (_visibleNavImages.Remove(image)) CancelCoverImage(image);
    }

    void OnCoverImageLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Image image) LoadCoverImage(image);
    }

    void OnCoverImageUnloaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Image image) return;
        _visibleNavImages.Remove(image);
        CancelCoverImage(image);
    }

    void OnCoverImageDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is Image image) LoadCoverImage(image);
    }

    void CancelCoverImage(Image image)
    {
        if (_coverRequests.Remove(image, out var request))
        {
            request.Cancel();
            request.Dispose();
        }
        _coverContexts.Remove(image);
        image.Source = null;
    }

    // DataGrid 的测量行和显示行可绑定同一个 SongRow。图片归实际控件持有，
    // 以免测量行卸载时把已显示的封面一同清空。
    async void LoadCoverImage(Image image, bool force = false)
    {
        if (!image.IsLoaded || _covers is not { } covers) { CancelCoverImage(image); return; }
        var context = image.DataContext;
        var nav = _visibleNavImages.Contains(image) ? context as NavNode : null;
        var folder = nav?.Folder ?? context as DirNode;
        var artist = nav?.Artist ?? context as ArtistInfo;
        var song = (context as SongRow)?.Track;
        if (folder is null && artist is null && song is null) { CancelCoverImage(image); return; }
        if (!force && _coverContexts.TryGetValue(image, out var loadedContext) && ReferenceEquals(loadedContext, context))
            return;
        CancelCoverImage(image);
        _coverContexts[image] = context;
        var slots = song is null ? _avatarSlots : _rowCoverSlots;
        var request = new CancellationTokenSource();
        var ct = request.Token;
        _coverRequests[image] = request;
        try
        {
            await slots.WaitAsync(ct);
            try
            {
                var bitmap = (artist, song) switch
                {
                    ({ } a, _) => (await covers.ArtistCoverAsync(a, ct)).Bitmap,
                    (_, { } track) => await covers.BitmapAsync(track, large: false, ct),
                    _ => (await covers.FolderCoverAsync(folder!, ct)).Bitmap,
                };
                if (!ct.IsCancellationRequested && ReferenceEquals(image.DataContext, context))
                    image.Source = bitmap;
            }
            finally { slots.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Warn("cover", "加载封面失败", e); }
        finally
        {
            if (_coverRequests.TryGetValue(image, out var active) && ReferenceEquals(active, request))
            {
                _coverRequests.Remove(image);
                request.Dispose();
            }
        }
    }
}
