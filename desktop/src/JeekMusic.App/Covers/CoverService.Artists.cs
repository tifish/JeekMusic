using Avalonia.Media.Imaging;
using JeekMusic.Library;

namespace JeekMusic.Covers;

public sealed partial class CoverService
{
    internal event Action? ArtistCoverChanged;
    internal event Action? ArtistCoverEdited;

    internal void RefreshArtistCovers() => ArtistCoverChanged?.Invoke();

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
        return (preferred is null ? songs : songs.Prepend(preferred)).DistinctBy(t => t.AlbumKey ?? t.TrackKey);
    }

    internal async Task<(Track? Track, Bitmap? Bitmap)> ArtistCoverAsync(ArtistInfo artist, CancellationToken ct = default)
    {
        // 缓存命中（包括无封面标记）也会检查文件，避免在 UI 线程遍历大曲库。
        var candidates = ArtistCandidates(artist);
        return await Task.Run<(Track?, Bitmap?)>(async () =>
        {
            foreach (var track in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (await BitmapAsync(track, large: false, ct) is { } bitmap) return (track, bitmap);
            }
            return (null, null);
        }, ct);
    }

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
