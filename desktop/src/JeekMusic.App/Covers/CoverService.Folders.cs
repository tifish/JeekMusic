using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;
using Avalonia.Media.Imaging;
using JeekMusic.Infrastructure;
using JeekMusic.Library;

namespace JeekMusic.Covers;

public sealed partial class CoverService
{
    sealed record CachedFolderResolution(int SnapshotVersion, string Mode, Track? Selected, Track? Effective, string? ImageBase64);
    readonly ConcurrentDictionary<string, CachedFolderResolution> _folderCoverCache = new(StringComparer.Ordinal);

    internal event Action? FolderCoverEdited;
    internal event Action<DirNode?>? FolderCoverChanged;
    internal void RefreshFolderCovers()
    {
        _folderCoverCache.Clear();
        FolderCoverChanged?.Invoke(null);
    }

    internal sealed record FolderArt(string Mode, Track? Selected, Track? Effective, Bitmap? Bitmap);
    const string ImagePrefix = "image:";

    // 与文件夹展开偏好使用同一目录身份。同步时单独映射到集合相对路径。
    internal static string FolderKey(LibraryFolder folder, string dir) => "folder-cover:" + folder.DirectoryKey(dir);
    internal static string FolderKey(DirNode node) => FolderKey(node.Folder, node.Dir);

    internal bool TryGetCachedFolderCover(DirNode node, out Bitmap? bitmap)
    {
        bitmap = null;
        var snapshotVersion = _library.Snapshot.Version;
        if (!_folderCoverCache.TryGetValue(FolderKey(node), out var cached) || cached.SnapshotVersion != snapshotVersion)
            return false;
        if (cached.Effective is not null)
        {
            bitmap = GetCachedBitmap(CacheKey(cached.Effective) + "S", large: false);
            return bitmap is not null;
        }
        if (cached.ImageBase64 is not null)
        {
            bitmap = GetCachedBitmap("folder-img:" + Sha1(cached.ImageBase64), large: false);
            return bitmap is not null;
        }
        return true;
    }

    static bool Contains(DirNode node, Track track) => track.FolderId == node.Folder.Id &&
        track.Dir.StartsWith(node.Dir, StringComparison.OrdinalIgnoreCase);

    // 按目录逐层尝试，当前目录优先。子目录已经按名称排好；不受列表排序或标签筛选影响。
    static IEnumerable<Track> Songs(DirNode node)
    {
        if (node.Tracks.Count == 1)
        {
            yield return node.Tracks[0];
        }
        else if (node.Tracks.Count > 1)
        {
            foreach (var track in node.Tracks.OrderByDescending(t => t.HasEmbeddedCover)
                .ThenBy(t => t.FileName, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.CueTrackNo))
                yield return track;
        }
        foreach (var child in node.Children)
            foreach (var track in Songs(child)) yield return track;
    }

    static IEnumerable<Track> Candidates(DirNode node, Track? selected)
    {
        var songs = Songs(node);
        return (selected is null ? songs : songs.Prepend(selected)).DistinctBy(t => t.AlbumKey ?? t.TrackKey);
    }

    internal static string RelativeSong(DirNode node, Track track) =>
        track.RelativePath[node.Dir.Length..].Replace('\\', '/') + (track.CueTrackNo is { } n ? $"#{n:00}" : "");

    internal async Task<string?> FolderThumbnailAsync(DirNode node, Track? selection = null)
    {
        foreach (var track in selection is null ? Candidates(node, null) : [selection])
        {
            if (await CachedFileAsync(track, false).ConfigureAwait(false) is not { } file) continue;
            try { return Convert.ToBase64String(await File.ReadAllBytesAsync(file).ConfigureAwait(false)); }
            catch (IOException) { }
        }
        return null;
    }

    internal static string FolderPayload(string track, string image) =>
        GroupUserData.Canonical(new JsonObject { ["track"] = track, ["image"] = image });

    (string? Choice, Track? Selected, string? Fallback) FolderChoice(DirNode node)
    {
        var choice = _library.Db.GetValue(FolderKey(node));
        if (choice == "") return (null, null, null); // Explicit automatic choice.
        if (choice?.StartsWith("mesh:", StringComparison.Ordinal) == true)
        {
            try
            {
                var wire = JsonNode.Parse(choice[5..])!;
                var relative = wire["track"]!.GetValue<string>();
                var image = wire["image"]!.GetValue<string>();
                if (relative.Length == 0) return (ImagePrefix + image, null, null);
                var selected = node.AllTracks().FirstOrDefault(t => RelativeSong(node, t) == relative);
                return (selected?.TrackKey ?? "pending", selected, image);
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or NullReferenceException)
            {
                Log.Warn("cover", "文件夹封面记录格式无效，回退自动选择", e);
                return (null, null, null);
            }
        }
        var track = choice is null || choice.StartsWith(ImagePrefix, StringComparison.Ordinal) ? null :
            _library.Snapshot.ByKey.GetValueOrDefault(choice);
        return (choice, track is not null && Contains(node, track) ? track : null, null);
    }

    internal (string? Choice, List<Track> Songs) FolderOptions(DirNode node)
    {
        var (choice, selected, _) = FolderChoice(node);
        return (choice, Candidates(node, selected).ToList());
    }

    Bitmap? DecodeCachedFolderThumbnail(string base64)
    {
        var memKey = "folder-img:" + Sha1(base64);
        if (GetCachedBitmap(memKey, large: false) is { } cached) return cached;
        var bytes = Convert.FromBase64String(base64);
        if (!CoverImages.IsFolderThumbnail(bytes)) throw new ArgumentException("Invalid folder thumbnail");
        using var data = new MemoryStream(bytes);
        var bitmap = new Bitmap(data);
        return GetOrPutCachedBitmap(memKey, large: false, bitmap);
    }

    internal Task<FolderArt> FolderCoverAsync(DirNode node, CancellationToken ct = default) => Task.Run(async () =>
    {
        var snapshotVersion = _library.Snapshot.Version;
        var cacheKey = FolderKey(node);
        if (_folderCoverCache.TryGetValue(cacheKey, out var cached) && cached.SnapshotVersion == snapshotVersion)
        {
            if (cached.Effective is not null)
            {
                if (await BitmapAsync(cached.Effective, large: false, ct).ConfigureAwait(false) is { } effectiveBitmap)
                    return new FolderArt(cached.Mode, cached.Selected, cached.Effective, effectiveBitmap);
            }
            else if (cached.ImageBase64 is not null)
            {
                try { return new FolderArt(cached.Mode, cached.Selected, null, DecodeCachedFolderThumbnail(cached.ImageBase64)); }
                catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException or IOException) { }
            }
            else
            {
                return new FolderArt(cached.Mode, cached.Selected, null, null);
            }
        }

        void CacheResolution(string m, Track? sel, Track? eff, string? img)
        {
            if (_folderCoverCache.Count >= 4096) _folderCoverCache.Clear();
            _folderCoverCache[cacheKey] = new CachedFolderResolution(snapshotVersion, m, sel, eff, img);
        }

        var (choice, selected, fallback) = FolderChoice(node);
        var mode = choice is null ? "auto" : "track";
        if (fallback is not null && selected is not null && await BitmapAsync(selected, false, ct).ConfigureAwait(false) is { } actual)
        {
            CacheResolution(mode, selected, selected, null);
            return new FolderArt(mode, selected, selected, actual);
        }
        if (fallback is not null || choice?.StartsWith(ImagePrefix, StringComparison.Ordinal) == true)
        {
            if (fallback is null) mode = "image";
            var rawBase64 = fallback ?? choice![ImagePrefix.Length..];
            try
            {
                var bitmap = DecodeCachedFolderThumbnail(rawBase64);
                CacheResolution(mode, selected, null, rawBase64);
                return new FolderArt(mode, selected, null, bitmap);
            }
            catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException or IOException)
            {
                Log.Warn("cover", "读取文件夹图片失败，改用歌曲封面", e);
            }
        }
        foreach (var track in Candidates(node, selected))
        {
            ct.ThrowIfCancellationRequested();
            if (await BitmapAsync(track, large: false, ct).ConfigureAwait(false) is { } bitmap)
            {
                CacheResolution(mode, selected, track, null);
                return new FolderArt(mode, selected, track, bitmap);
            }
        }
        CacheResolution(mode, selected, null, null);
        return new FolderArt(mode, selected, null, null);
    }, ct);

    internal async Task SetFolderCoverAsync(DirNode node, long? trackId, string? imagePath = null)
    {
        string? choice = null;
        if (imagePath is not null)
        {
            if (trackId is not null) throw new ArgumentException("Specify only one cover source");
            choice = await Task.Run(() => ImportFolderImage(imagePath));
        }
        else if (trackId is { } id)
        {
            if (!_library.Snapshot.ById.TryGetValue(id, out var track) || !Contains(node, track))
                throw new ArgumentException("Track does not belong to folder");
            if (await BitmapAsync(track, large: false) is null)
                throw new ArgumentException("Track has no cover");
            choice = track.TrackKey;
        }
        var snapshot = _library.Snapshot;
        if (snapshot.Node(node.Folder.Id, node.Dir) is not { } current || FolderKey(current) != FolderKey(node) ||
            (trackId is { } selected && snapshot.ById.GetValueOrDefault(selected)?.TrackKey != choice))
            throw new ArgumentException("Folder or track is no longer available");
        if (trackId is { } song)
        {
            var track = snapshot.ById[song];
            var relative = RelativeSong(current, track);
            if (GroupUserData.IsCoverReference("collection:local/" + current.Dir.Replace('\\', '/') + relative) &&
                await FolderThumbnailAsync(current, track) is { } image)
                choice = "mesh:" + FolderPayload(relative, image);
        }
        _library.Db.SetValue(FolderKey(current), choice ?? "");
        _folderCoverCache.TryRemove(FolderKey(current), out _);
        FolderCoverEdited?.Invoke();
        FolderCoverChanged?.Invoke(current);
    }

    static string ImportFolderImage(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetPathRoot(path) is not { Length: 3 } ||
            !ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Expected an absolute local JPEG, PNG or WebP path");
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > 20 * 1024 * 1024) throw new ArgumentException("Expected a non-empty image up to 20 MiB");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        var thumbnail = CoverImages.FolderThumbnail(bytes) ?? throw new ArgumentException("Invalid or oversized image");
        return ImagePrefix + Convert.ToBase64String(thumbnail);
    }
}
