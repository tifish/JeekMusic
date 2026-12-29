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
    bool _coverLifecycleAttached;
    readonly SemaphoreSlim _rowCoverSlots = new(4);

    /// <summary>只给表格已实现的行加载封面，滚出屏幕时取消并释放行持有的图片。</summary>
    public void SetCoverService(CoverService covers)
    {
        if (ReferenceEquals(_covers, covers)) return;
        void Detach()
        {
            if (_covers is null) return;
            _covers.TrackCoverInvalidated -= OnTrackCoverInvalidated;
            _covers.ArtistCoverChanged -= RefreshArtistAvatars;
            _covers.FolderCoverChanged -= RefreshFolderCovers;
        }
        if (_covers is not null) Detach();
        if (!_coverLifecycleAttached)
        {
            _coverLifecycleAttached = true;
            _vm.SnapshotApplied += RefreshSnapshotCovers;
            Closed += (_, _) =>
            {
                _vm.SnapshotApplied -= RefreshSnapshotCovers;
                foreach (var image in _coverRequests.Keys.Concat(_coverBindings.Keys).Distinct().ToList()) CancelCoverImage(image);
                Detach();
            };
        }
        _covers = covers;
        _covers.TrackCoverInvalidated += OnTrackCoverInvalidated;
        _covers.ArtistCoverChanged += RefreshArtistAvatars;
        _covers.FolderCoverChanged += RefreshFolderCovers;
        RefreshCovers(null);
    }

    void OnTrackCoverInvalidated(CoverService.CoverInvalidation change) =>
        RefreshCovers(change.Key, change.FolderKeys, change.ArtistKeys);

    void RefreshSnapshotCovers()
    {
        foreach (var image in _visibleNavImages)
            if (image.DataContext is NavNode { Folder: not null } or NavNode { Artist: not null })
                LoadCoverImage(image);
    }

    void RefreshCovers(string? key, IReadOnlySet<string>? folderKeys = null, IReadOnlySet<string>? artistKeys = null)
    {
        RefreshArtistAvatars(artistKeys is null ? null : artistKeys.Contains);
        RefreshFolderCoversByKey(folderKeys is null ? null : folderKeys.Contains);
        foreach (var image in Table.GetVisualDescendants().OfType<Image>())
            if (image.DataContext is SongRow { Track: { } track } && (key is null || CoverService.CacheKey(track) == key))
                LoadCoverImage(image, force: true);
    }

    // 艺术家和文件夹可能需要尝试多张专辑，不占用歌曲表格的加载名额。
    readonly SemaphoreSlim _avatarSlots = new(4);
    readonly Dictionary<Image, CancellationTokenSource> _coverRequests = new();
    readonly record struct CoverBinding(string Key, object SourceRef, DirNode? Folder, ArtistInfo? Artist, Track? Song);
    readonly Dictionary<Image, CoverBinding> _coverBindings = new();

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

    void CancelCoverRequest(Image image)
    {
        if (_coverRequests.Remove(image, out var request))
        {
            request.Cancel();
            request.Dispose();
        }
    }

    void SetCoverImageSource(Image image, Avalonia.Media.Imaging.Bitmap? bitmap)
    {
        var previous = image.Source as Avalonia.Media.Imaging.Bitmap;
        if (ReferenceEquals(previous, bitmap)) return;
        _covers?.SwapActiveBitmap(previous, bitmap);
        image.Source = bitmap;
    }

    void CancelCoverImage(Image image)
    {
        CancelCoverRequest(image);
        _coverBindings.Remove(image);
        SetCoverImageSource(image, null);
    }

    bool TryResolveCoverBinding(Image image, out CoverBinding binding)
    {
        var context = image.DataContext;
        var nav = _visibleNavImages.Contains(image) ? context as NavNode : null;
        var folder = nav?.Folder ?? context as DirNode;
        var artist = nav?.Artist ?? context as ArtistInfo;
        var song = (context as SongRow)?.Track;
        if (folder is not null)
        {
            binding = new(CoverService.FolderKey(folder), folder, folder, null, null);
            return true;
        }
        if (artist is not null)
        {
            binding = new("artist:" + artist.NameKey, artist, null, artist, null);
            return true;
        }
        if (song is not null)
        {
            binding = new("track:" + CoverService.CacheKey(song), song, null, null, song);
            return true;
        }
        binding = default;
        return false;
    }

    static bool TryGetCachedCover(CoverService covers, CoverBinding binding, out Avalonia.Media.Imaging.Bitmap? bitmap)
    {
        if (binding.Artist is { } artist) return covers.TryGetCachedArtistCover(artist, out bitmap);
        if (binding.Song is { } song) return covers.TryGetCachedBitmap(song, large: false, out bitmap);
        return covers.TryGetCachedFolderCover(binding.Folder!, out bitmap);
    }

    // DataGrid 的测量行和显示行可绑定同一个 SongRow。图片归实际控件持有，
    // 以免测量行卸载时把已显示的封面一同清空。
    async void LoadCoverImage(Image image, bool force = false)
    {
        if (!image.IsLoaded || _covers is not { } covers || !TryResolveCoverBinding(image, out var binding))
        {
            CancelCoverImage(image);
            return;
        }
        var hasPrevious = _coverBindings.TryGetValue(image, out var previous);
        var sameTarget = hasPrevious && string.Equals(previous.Key, binding.Key, StringComparison.Ordinal);
        if (!force && sameTarget && ReferenceEquals(previous.SourceRef, binding.SourceRef))
            return;

        CancelCoverRequest(image);
        _coverBindings[image] = binding;

        if (!force && TryGetCachedCover(covers, binding, out var cachedBitmap))
        {
            SetCoverImageSource(image, cachedBitmap);
            return;
        }

        // 切换到不同对象且未命中内存缓存时清空旧图，避免短暂显示上一个对象的封面；
        // 刷新同一逻辑对象时保留当前封面直到新位图就绪，避免反复闪烁回占位图。
        if (!sameTarget)
            SetCoverImageSource(image, null);

        var slots = binding.Song is null ? _avatarSlots : _rowCoverSlots;
        var request = new CancellationTokenSource();
        var ct = request.Token;
        _coverRequests[image] = request;
        try
        {
            await slots.WaitAsync(ct);
            try
            {
                var bitmap = (binding.Artist, binding.Song) switch
                {
                    ({ } a, _) => (await covers.ArtistCoverAsync(a, ct)).Bitmap,
                    (_, { } track) => await covers.BitmapAsync(track, large: false, ct),
                    _ => (await covers.FolderCoverAsync(binding.Folder!, ct)).Bitmap,
                };
                if (!ct.IsCancellationRequested &&
                    TryResolveCoverBinding(image, out var current) &&
                    string.Equals(current.Key, binding.Key, StringComparison.Ordinal) &&
                    ReferenceEquals(current.SourceRef, binding.SourceRef))
                {
                    SetCoverImageSource(image, bitmap);
                }
            }
            finally { slots.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (image.Source is null) _coverBindings.Remove(image);
            Log.Warn("cover", "加载封面失败", e);
        }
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
