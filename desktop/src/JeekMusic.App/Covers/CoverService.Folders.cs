using Avalonia.Media.Imaging;
using JeekMusic.Infrastructure;
using JeekMusic.Library;

namespace JeekMusic.Covers;

public sealed partial class CoverService
{
    internal event Action<DirNode>? FolderCoverChanged;

    internal sealed record FolderArt(string Mode, Track? Selected, Track? Effective, Bitmap? Bitmap);
    const string ImagePrefix = "image:";

    // 与文件夹展开偏好使用同一目录身份。只在本机保存 track_key 或缩略图，不写入音乐目录。
    static string FolderKey(DirNode node) => "folder-cover:" + node.Folder.DirectoryKey(node.Dir);

    static bool Contains(DirNode node, Track track) => track.FolderId == node.Folder.Id &&
        track.Dir.StartsWith(node.Dir, StringComparison.OrdinalIgnoreCase);

    // 按目录逐层尝试，当前目录优先。子目录已经按名称排好；不受列表排序或标签筛选影响。
    static IEnumerable<Track> Songs(DirNode node)
    {
        foreach (var track in node.Tracks.OrderByDescending(t => t.HasEmbeddedCover)
            .ThenBy(t => t.FileName, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.CueTrackNo))
            yield return track;
        foreach (var child in node.Children)
            foreach (var track in Songs(child)) yield return track;
    }

    static IEnumerable<Track> Candidates(DirNode node, Track? selected)
    {
        var songs = Songs(node);
        return (selected is null ? songs : songs.Prepend(selected)).DistinctBy(t => t.AlbumKey ?? t.TrackKey);
    }

    (string? Choice, Track? Selected) FolderChoice(DirNode node)
    {
        var choice = _library.Db.GetValue(FolderKey(node));
        var track = choice is null || choice.StartsWith(ImagePrefix, StringComparison.Ordinal) ? null :
            _library.Snapshot.ByKey.GetValueOrDefault(choice);
        return (choice, track is not null && Contains(node, track) ? track : null);
    }

    internal (string? Choice, List<Track> Songs) FolderOptions(DirNode node)
    {
        var (choice, selected) = FolderChoice(node);
        return (choice, Candidates(node, selected).ToList());
    }

    internal Task<FolderArt> FolderCoverAsync(DirNode node, CancellationToken ct = default) => Task.Run(async () =>
    {
        var (choice, selected) = FolderChoice(node);
        var mode = choice is null ? "auto" : "track";
        if (choice?.StartsWith(ImagePrefix, StringComparison.Ordinal) == true)
        {
            mode = "image";
            try
            {
                using var data = new MemoryStream(Convert.FromBase64String(choice[ImagePrefix.Length..]));
                return new FolderArt(mode, null, null, new Bitmap(data));
            }
            catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException or IOException)
            {
                Log.Warn("cover", "读取文件夹图片失败，改用歌曲封面", e);
            }
        }
        foreach (var track in Candidates(node, selected))
        {
            ct.ThrowIfCancellationRequested();
            if (await BitmapAsync(track, large: false, ct) is { } bitmap)
                return new FolderArt(mode, selected, track, bitmap);
        }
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
        _library.Db.SetValue(FolderKey(current), choice);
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
