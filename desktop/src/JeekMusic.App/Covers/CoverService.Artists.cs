using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using JeekMusic.Library;

namespace JeekMusic.Covers;

public sealed partial class CoverService
{
    readonly ConcurrentDictionary<string, (int SnapshotVersion, Track? Track)> _artistCoverCache = new(StringComparer.Ordinal);
    internal event Action? ArtistCoverChanged;
    internal event Action? ArtistCoverEdited;

    internal void RefreshArtistCovers()
    {
        _artistCoverCache.Clear();
        ArtistCoverChanged?.Invoke();
    }

    internal IReadOnlyList<ArtistInfo> ArtistsForTrack(Track track)
    {
        var snapshot = _library.Snapshot;
        if (!snapshot.ById.TryGetValue(track.Id, out var current) || current.TrackKey != track.TrackKey) return [];
        return current.Artists.Select(Core.Library.ArtistSplitter.NameKey).DefaultIfEmpty("").Distinct()
            .Select(key => snapshot.ArtistByKey.GetValueOrDefault(key)).OfType<ArtistInfo>().ToList();
    }

    internal string? ArtistChoice(ArtistInfo artist)
    {
        lock (_library.Db.Gate) return _library.ArtistCovers.Read(artist.NameKey);
    }

    // 与歌曲列表共用专辑封面。同一专辑只展示一次，并让用户选过的歌曲排在首位。
    internal IEnumerable<Track> ArtistCandidates(ArtistInfo artist)
    {
        var choice = ArtistChoice(artist);
        var preferred = choice is null ? null : artist.Tracks.FirstOrDefault(t => t.TrackKey == choice);
        var songs = artist.Tracks.Where(t => t.HasEmbeddedCover).Concat(artist.Tracks);
        return (preferred is null ? songs : songs.Prepend(preferred)).DistinctBy(CoverKey);
    }

    internal bool TryGetCachedArtistCover(ArtistInfo artist, out Bitmap? bitmap)
    {
        bitmap = null;
        var snapshotVersion = _library.Snapshot.Version;
        if (!_artistCoverCache.TryGetValue(artist.NameKey, out var cached) || cached.SnapshotVersion != snapshotVersion)
            return false;
        if (cached.Track is null) return true;
        bitmap = GetCachedBitmap(CacheKey(cached.Track) + "S", large: false);
        return bitmap is not null;
    }

    internal Task<(Track? Track, Bitmap? Bitmap)> ArtistCoverAsync(ArtistInfo artist, CancellationToken ct = default) => Task.Run<(Track?, Bitmap?)>(async () =>
    {
        var snapshotVersion = _library.Snapshot.Version;
        if (_artistCoverCache.TryGetValue(artist.NameKey, out var cached) && cached.SnapshotVersion == snapshotVersion)
        {
            if (cached.Track is null) return (null, null);
            var cachedBitmap = await BitmapAsync(cached.Track, large: false, ct).ConfigureAwait(false);
            if (cachedBitmap is not null) return (cached.Track, cachedBitmap);
        }
        // 在后台线程查询偏好和遍历候选，避免在 UI 线程争抢 Db.Gate 或扫描大曲库。
        foreach (var track in ArtistCandidates(artist))
        {
            ct.ThrowIfCancellationRequested();
            if (await BitmapAsync(track, large: false, ct).ConfigureAwait(false) is { } bitmap)
            {
                if (_artistCoverCache.Count >= 4096) _artistCoverCache.Clear();
                _artistCoverCache[artist.NameKey] = (snapshotVersion, track);
                return (track, bitmap);
            }
        }
        if (_artistCoverCache.Count >= 4096) _artistCoverCache.Clear();
        _artistCoverCache[artist.NameKey] = (snapshotVersion, null);
        return (null, null);
    }, ct);

    internal async Task SetArtistCoverAsync(string artistKey, long? trackId)
    {
        string? choice = null;
        if (trackId is not null)
        {
            if (!_library.Snapshot.ArtistByKey.TryGetValue(artistKey, out var artist) ||
                artist.Tracks.FirstOrDefault(t => t.Id == trackId) is not { } track)
                throw new ArgumentException("Track does not belong to artist");
            if (await BitmapAsync(track, large: false) is null)
                throw new ArgumentException("Track has no cover");
            if (!_library.Snapshot.ArtistByKey.TryGetValue(artistKey, out artist) ||
                !artist.Tracks.Any(t => t.TrackKey == track.TrackKey))
                throw new ArgumentException("Track is no longer available");
            choice = track.TrackKey;
        }
        _library.Db.InTransaction(() => _library.ArtistCovers.Set(artistKey, choice));
        ArtistCoverEdited?.Invoke();
        RefreshArtistCovers();
    }
}
