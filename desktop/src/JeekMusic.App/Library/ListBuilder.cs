using JeekMusic.Core.Queue;
using JeekMusic.Settings;

namespace JeekMusic.Library;

/// <summary>列表来自哪里（决定排序的特殊规则）。</summary>
public enum ListKind { Folder, FolderRecursive, Artist, Album, Playlist, Search }

/// <summary>
/// 歌曲列表的计算管线（设计 §6.2）：来源 → 智能标签筛选 → 排序。界面上的列表和播放队列的"来自列表的部分"用同一条管线，
/// 保证队列和看到的顺序一样（需求 P-15）。全部在内存里算。
/// </summary>
public static class ListBuilder
{
    /// <summary>智能标签筛选（需求 M-6）：每个维度选中的标签都要符合；未标注包含没有分析结果的歌曲。</summary>
    public static Func<Track, bool>? FilterOf(LibrarySnapshot snapshot, IReadOnlyCollection<string> filter)
    {
        if (filter.Count == 0) return null;
        string? wantMood = null, wantVoice = null, wantGenre = null, wantCalmness = null;
        string? wantChinese = null, wantEnglish = null;
        var hasManual = false;
        var hasUnannotated = false;
        var impossible = false;
        foreach (var tag in filter)
        {
            if (tag == "MANUAL") { hasManual = true; continue; }
            if (tag == "UNANNOTATED") { hasUnannotated = true; continue; }
            switch (DimensionOf(tag))
            {
                case "MOOD": if (wantMood is not null && wantMood != tag) impossible = true; else wantMood = tag; break;
                case "VOICE": if (wantVoice is not null && wantVoice != tag) impossible = true; else wantVoice = tag; break;
                case "GENRE": if (wantGenre is not null && wantGenre != tag) impossible = true; else wantGenre = tag; break;
                case "CALMNESS": if (wantCalmness is not null && wantCalmness != tag) impossible = true; else wantCalmness = tag; break;
                case "SINGING_CHINESE": if (wantChinese is not null && wantChinese != tag) impossible = true; else wantChinese = tag; break;
                case "SINGING_ENGLISH": if (wantEnglish is not null && wantEnglish != tag) impossible = true; else wantEnglish = tag; break;
            }
        }
        var annotation = hasManual ? 1 : hasUnannotated ? 2 : 0; // 0=all, 1=manual, 2=unannotated
        var needTags = wantMood is not null || wantVoice is not null || wantGenre is not null || wantCalmness is not null || annotation != 0;
        var needLanguages = wantChinese is not null || wantEnglish is not null;
        if (!needTags && !needLanguages) return null;
        if (impossible) return static _ => false;
        var tagMap = snapshot.Tags;
        var langMap = snapshot.Languages;
        return t =>
        {
            if (needTags)
            {
                tagMap.TryGetValue(t.TrackKey, out var tags);
                if (wantMood is not null && tags?.Mood != wantMood) return false;
                if (wantVoice is not null && tags?.Voice != wantVoice) return false;
                if (wantGenre is not null && tags?.Genre != wantGenre) return false;
                if (wantCalmness is not null && tags?.Calmness != wantCalmness) return false;
                if (annotation != 0)
                {
                    var manual = tags?.HasManual == true;
                    if (annotation == 1 ? !manual : manual) return false;
                }
            }
            if (needLanguages)
            {
                if (!langMap.TryGetValue(t.TrackKey, out var lang)) return false;
                if (wantChinese is not null && !lang.Matches(wantChinese)) return false;
                if (wantEnglish is not null && !lang.Matches(wantEnglish)) return false;
            }
            return true;
        };
    }

    public static string AnnotationOf(IEnumerable<string> filter) => filter.Contains("MANUAL") ? "manual" : filter.Contains("UNANNOTATED") ? "unannotated" : "all";

    // Historical MANUAL settings remain valid; malformed dual states resolve to MANUAL.
    public static List<string> NormalizeFilter(IEnumerable<string> filter)
    {
        var list = filter.Distinct().ToList();
        if (list.Contains("MANUAL")) list.Remove("UNANNOTATED");
        if (list.Contains("CHINESE")) list.Remove("NON_CHINESE");
        if (list.Contains("ENGLISH")) list.Remove("NON_ENGLISH");
        if (list.Contains("SPORT")) list.Remove("CALM");
        return list;
    }

    public static string? DimensionOf(string tag) => tag switch
    {
        "SPORT" or "NON_SPORT" => "MOOD",
        "VOCAL" or "INSTRUMENTAL" => "VOICE",
        "CLASSICAL" or "NON_CLASSICAL" => "GENRE",
        "CALM" or "NON_CALM" => "CALMNESS",
        "CHINESE" or "NON_CHINESE" => "SINGING_CHINESE",
        "ENGLISH" or "NON_ENGLISH" => "SINGING_ENGLISH",
        _ => null,
    };

    /// <summary>某个来源的歌（已筛选、已排序）。播放列表的不可用条目不在这里（它们不能播放）。</summary>
    public static List<Track> Tracks(LibrarySnapshot snapshot, QueueSource source, AppSettings settings, PlaylistService? playlists)
        => Capture(snapshot, source, settings, source is QueueSource.Playlist p ? playlists?.Entries(p.PlaylistId) : null)();

    /// <summary>Capture immutable source/settings input once. The returned computation uses memory only,
    /// so an immediate Next/EOF can resolve the same list without waiting on the Rows worker or querying storage.</summary>
    internal static Func<List<Track>> Capture(LibrarySnapshot snapshot, QueueSource source, AppSettings settings, IReadOnlyList<PlaylistEntry>? playlistEntries, IReadOnlyList<Track>? temporaryTracks = null)
    {
        var filter = FilterOf(snapshot, settings.TagFilter.ToArray());
        Func<IEnumerable<Track>> items;
        ListKind kind;
        switch (source)
        {
            case QueueSource.TemporaryFolder:
                var temporary = temporaryTracks?.ToArray() ?? [];
                items = () => temporary;
                kind = ListKind.Folder;
                break;
            case QueueSource.Folder f:
                var node = snapshot.Node(f.FolderId, f.Dir);
                items = () => node is null ? [] : f.Recursive ? node.AllTracks() : node.Tracks;
                kind = f.Recursive ? ListKind.FolderRecursive : ListKind.Folder;
                break;
            case QueueSource.Artist a:
                items = () => snapshot.ArtistByKey.TryGetValue(a.NameKey, out var artist) ? artist.Tracks : [];
                kind = ListKind.Artist;
                break;
            case QueueSource.Album al:
                items = () => snapshot.Albums.TryGetValue(al.AlbumKey, out var album) ? album : [];
                kind = ListKind.Album;
                break;
            case QueueSource.Playlist p:
                var entries = playlistEntries?.ToArray() ?? [];
                items = () => entries.Where(e => e.Track is not null).Select(e => e.Track!);
                kind = ListKind.Playlist;
                break;
            case QueueSource.Search s:
                items = () => Search(snapshot, s.Query);
                kind = ListKind.Search;
                break;
            default:
                return () => [];
        }
        var sort = settings.SortFor(kind is ListKind.Playlist or ListKind.Album);
        var descending = settings.SortDescending;
        return () => Sort((filter is null ? items() : items().Where(filter)).ToList(), kind, sort, descending);
    }

    /// <summary>
    /// 排序（需求 U-8、G-2；规则同移动端设计 §5.8）。播放列表按文件名时保持手动顺序；专辑页按碟号、音轨号（需求 AL-3）。
    /// </summary>
    public static List<Track> Sort(List<Track> list, ListKind kind, SongSort sort, bool descending)
    {
        if (kind == ListKind.Playlist && sort == SongSort.FileName) return descending ? Enumerable.Reverse(list).ToList() : list;
        if (list.Count <= 1) return list;
        if (kind == ListKind.Album && sort == SongSort.FileName)
        {
            list.Sort((a, b) => (a.DiscNo ?? 1).CompareTo(b.DiscNo ?? 1) is var d && d != 0 ? d
                : (a.TrackNo ?? int.MaxValue).CompareTo(b.TrackNo ?? int.MaxValue) is var n && n != 0 ? n
                : SongOrder.CompareFile(a, b, kind));
            return list;
        }
        // "含子文件夹"按文件名排序时，先按目录分桶并排目录顺序，再桶内按文件名排序：
        // 避免 O(N log N) 比较中重复查目录排序键和做长路径自然排序。
        if (kind == ListKind.FolderRecursive && sort == SongSort.FileName)
            return SortFolderRecursiveByFile(list, descending);
        if (sort == SongSort.Album)
            return SortByAlbum(list, kind, descending);
        Comparison<Track> cmp = sort switch
        {
            SongSort.Modified => (a, b) => FileModified.Compare(a.Mtime, b.Mtime, descending) is var c && c != 0 ? c : SongOrder.CompareFile(a, b, kind),
            SongSort.Title => (a, b) => SongOrder.CompareKey(a.SortTitle, a.Title, b.SortTitle, b.Title) is var c && c != 0 ? c : SongOrder.CompareFile(a, b, kind),
            SongSort.Artist => (a, b) => SongOrder.CompareArtist(a, b) is var c && c != 0 ? c : SongOrder.CompareFile(a, b, kind),
            SongSort.Duration => (a, b) => a.DurationMs.CompareTo(b.DurationMs) is var c && c != 0 ? c : SongOrder.CompareFile(a, b, kind),
            SongSort.Format => (a, b) => string.CompareOrdinal(a.FormatLabel, b.FormatLabel) is var c && c != 0 ? c : SongOrder.CompareFile(a, b, kind),
            _ => (a, b) => SongOrder.CompareFile(a, b, kind),
        };
        // Modified handles direction itself: unknown dates stay last and CUE ties stay in track order.
        list.Sort(descending && sort != SongSort.Modified ? (a, b) => cmp(b, a) : cmp);
        return list;
    }

    sealed class DirBucketComparer : IEqualityComparer<(long FolderId, string Dir)>
    {
        public static readonly DirBucketComparer Instance = new();
        public bool Equals((long FolderId, string Dir) x, (long FolderId, string Dir) y) =>
            x.FolderId == y.FolderId && (ReferenceEquals(x.Dir, y.Dir) || string.Equals(x.Dir, y.Dir, StringComparison.OrdinalIgnoreCase));
        public int GetHashCode((long FolderId, string Dir) obj) =>
            HashCode.Combine(obj.FolderId, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Dir));
    }

    static List<Track> SortFolderRecursiveByFile(List<Track> list, bool descending)
    {
        var buckets = new Dictionary<(long FolderId, string Dir), List<Track>>(DirBucketComparer.Instance);
        for (var i = 0; i < list.Count; i++)
        {
            var t = list[i];
            var key = (t.FolderId, t.Dir);
            if (!buckets.TryGetValue(key, out var group)) buckets[key] = group = new List<Track>();
            group.Add(t);
        }
        var orderedDirs = new List<((long FolderId, string Dir) Key, List<Track> Tracks)>(buckets.Count);
        foreach (var kv in buckets) orderedDirs.Add((kv.Key, kv.Value));
        orderedDirs.Sort(descending
            ? static (a, b) => SongOrder.CompareDirPair(b.Key, a.Key)
            : static (a, b) => SongOrder.CompareDirPair(a.Key, b.Key));
        Comparison<Track> inDir = descending
            ? static (a, b) => SongOrder.CompareFileInDir(b, a, cueAfterOrdinary: true)
            : static (a, b) => SongOrder.CompareFileInDir(a, b, cueAfterOrdinary: true);
        list.Clear();
        for (var i = 0; i < orderedDirs.Count; i++)
        {
            var group = orderedDirs[i].Tracks;
            if (group.Count > 1) group.Sort(inDir);
            list.AddRange(group);
        }
        return list;
    }

    static List<Track> SortByAlbum(List<Track> list, ListKind kind, bool descending)
    {
        var items = new (Track Track, string AlbumKey, string AlbumRaw)[list.Count];
        var cache = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < list.Count; i++)
        {
            var t = list[i];
            if (t.Album is { } album)
            {
                if (!cache.TryGetValue(album, out var key)) cache[album] = key = Core.Text.SortKeys.SortKeyCached(album);
                items[i] = (t, key, album);
            }
            else
            {
                items[i] = (t, "\uFFFF", "");
            }
        }
        int Compare((Track Track, string AlbumKey, string AlbumRaw) a, (Track Track, string AlbumKey, string AlbumRaw) b)
        {
            var c = SongOrder.CompareKey(a.AlbumKey, a.AlbumRaw, b.AlbumKey, b.AlbumRaw);
            if (c != 0) return c;
            var d = (a.Track.DiscNo ?? 1).CompareTo(b.Track.DiscNo ?? 1);
            if (d != 0) return d;
            var n = (a.Track.TrackNo ?? int.MaxValue).CompareTo(b.Track.TrackNo ?? int.MaxValue);
            return n != 0 ? n : SongOrder.CompareFile(a.Track, b.Track, kind);
        }
        Array.Sort(items, descending ? (a, b) => Compare(b, a) : Compare);
        for (var i = 0; i < items.Length; i++) list[i] = items[i].Track;
        return list;
    }

    /// <summary>
    /// 全局搜索（需求 S-1、S-2）：标题、艺术家、专辑、文件名，支持拼音首字母（"zjl" → 周杰伦）。
    /// 按全局排序后取前 200 首（排序在调用方做，这里多取一些再截断由调用方决定）。
    /// </summary>
    public static IEnumerable<Track> Search(LibrarySnapshot snapshot, string query)
    {
        var q = query.Trim().ToLowerInvariant();
        if (q.Length == 0) return [];
        var index = SearchIndex.For(snapshot);
        var isAscii = SearchIndex.IsAsciiAlphaNum(q);
        return snapshot.Tracks.Where(t => index.Matches(t, q, isAscii));
    }
}
