using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using JeekMusic.Core.Text;

namespace JeekMusic.Library;

/// <summary>
/// 歌曲的比较规则（同移动端设计 §5.8）：排序键（中文转拼音）用自然排序比较，相同时再比原文；
/// 按文件名时，文件夹里 CUE 虚拟歌曲排在普通歌曲后面，"含子文件夹"时先按所在目录。"未知艺术家"排在最后。
/// </summary>
public static class SongOrder
{
    static readonly NaturalOrderComparer Natural = NaturalOrderComparer.Instance;

    public static int CompareKey(string keyA, string rawA, string keyB, string rawB)
    {
        var c = Natural.Compare(keyA, keyB);
        return c != 0 ? c : Natural.Compare(rawA, rawB);
    }

    public static int CompareFile(Track a, Track b, ListKind kind)
    {
        if (kind == ListKind.FolderRecursive)
        {
            var d = CompareDir(a, b);
            if (d != 0) return d;
        }
        return CompareFileInDir(a, b, kind is ListKind.Folder or ListKind.FolderRecursive);
    }

    internal static int CompareFileInDir(Track a, Track b, bool cueAfterOrdinary)
    {
        if (cueAfterOrdinary && a.IsCue != b.IsCue) return a.IsCue ? 1 : -1;
        var c = CompareKey(a.SortFile, a.FileName, b.SortFile, b.FileName);
        if (c != 0) return c;
        c = (a.CueTrackNo ?? 0).CompareTo(b.CueTrackNo ?? 0);
        return c != 0 ? c : a.Id.CompareTo(b.Id);
    }

    internal static int CompareDirPair((long FolderId, string Dir) a, (long FolderId, string Dir) b)
    {
        if (a.FolderId != b.FolderId) return a.FolderId.CompareTo(b.FolderId);
        if (ReferenceEquals(a.Dir, b.Dir) || string.Equals(a.Dir, b.Dir, StringComparison.OrdinalIgnoreCase)) return 0;
        return CompareKey(DirKey(a.Dir), a.Dir, DirKey(b.Dir), b.Dir);
    }

    public static int CompareArtist(Track a, Track b)
    {
        var ua = a.ArtistDisplay.Length == 0;
        var ub = b.ArtistDisplay.Length == 0;
        if (ua != ub) return ua ? 1 : -1;
        return CompareKey(a.SortArtist, a.ArtistDisplay, b.SortArtist, b.ArtistDisplay);
    }

    static int CompareDir(Track a, Track b)
    {
        if (a.FolderId != b.FolderId) return a.FolderId.CompareTo(b.FolderId);
        if (ReferenceEquals(a.Dir, b.Dir) || string.Equals(a.Dir, b.Dir, StringComparison.OrdinalIgnoreCase)) return 0;
        return CompareKey(DirKey(a.Dir), a.Dir, DirKey(b.Dir), b.Dir);
    }

    const int DirKeyCacheLimit = 65_536;
    static readonly ConcurrentDictionary<string, string> DirKeys = new(StringComparer.Ordinal);

    static string DirKey(string dir)
    {
        if (dir.Length == 0) return "";
        if (DirKeys.TryGetValue(dir, out var cached)) return cached;
        var key = SortKeys.SortKeyCached(dir.Replace('\\', '/'));
        if (DirKeys.Count >= DirKeyCacheLimit) DirKeys.Clear();
        DirKeys[dir] = key;
        return key;
    }
}

/// <summary>
/// 搜索索引（需求 S-1、S-2）：每首歌预先算好"标题 / 艺术家 / 专辑 / 文件名"的小写和拼音首字母（设计 §6.5）。
/// 按快照缓存，快照替换后第一次搜索时重建（启动后也会在后台预先建好）。
/// </summary>
public sealed class SearchIndex
{
    static readonly ConditionalWeakTable<LibrarySnapshot, SearchIndex> Cache = new();

    readonly Dictionary<long, string> _initials;
    readonly string[] _artistInitials;

    SearchIndex(LibrarySnapshot snapshot)
    {
        _initials = new Dictionary<long, string>(snapshot.Tracks.Count);
        foreach (var t in snapshot.Tracks)
        {
            var title = Initials(t.Title); var artist = Initials(t.ArtistDisplay); var album = t.Album is { Length: > 0 } a ? Initials(a) : "";
            if (title.Length + artist.Length + album.Length > 0) _initials[t.Id] = title + "\n" + artist + "\n" + album;
        }
        _artistInitials = new string[snapshot.Artists.Count];
        for (var i = 0; i < snapshot.Artists.Count; i++)
            _artistInitials[i] = snapshot.Artists[i].IsUnknown ? "" : Initials(snapshot.Artists[i].Name);
    }

    public static SearchIndex For(LibrarySnapshot snapshot) => Cache.GetValue(snapshot, s => new SearchIndex(s));

    internal static bool IsAsciiAlphaNum(string query)
    {
        for (var i = 0; i < query.Length; i++)
            if (!char.IsAsciiLetterOrDigit(query[i])) return false;
        return true;
    }

    public bool Matches(Track t, string lowerQuery) => Matches(t, lowerQuery, IsAsciiAlphaNum(lowerQuery));

    internal bool Matches(Track t, string lowerQuery, bool isAsciiAlphaNum) =>
        t.Title.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase) ||
        t.ArtistDisplay.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase) ||
        (t.Album?.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase) ?? false) ||
        t.FileName.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase) ||
        isAsciiAlphaNum && _initials.TryGetValue(t.Id, out var initials) && initials.Contains(lowerQuery, StringComparison.Ordinal);

    /// <summary>拼音首字母：只取汉字的（"周杰伦 Jay" → "zjl"），英文单词不参与，避免误匹配。</summary>
    static string Initials(string text)
    {
        var hasCjk = false;
        for (var i = 0; i < text.Length; i++)
            if (text[i] >= 0x3400) { hasCjk = true; break; }
        if (!hasCjk) return "";
        var sb = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c < 0x3400) continue;
            var initial = Pinyin.InitialLetter(c);
            if (initial != '\0') sb.Append(initial);
        }
        return sb.ToString();
    }

    /// <summary>"艺术家"搜索结果：名字或拼音首字母匹配的艺术家。</summary>
    public static IEnumerable<ArtistInfo> Artists(LibrarySnapshot snapshot, string query)
    {
        var q = query.Trim().ToLowerInvariant();
        if (q.Length == 0) return [];
        var isAscii = IsAsciiAlphaNum(q);
        var index = For(snapshot);
        var result = new List<ArtistInfo>();
        for (var i = 0; i < snapshot.Artists.Count; i++)
        {
            var a = snapshot.Artists[i];
            if (a.IsUnknown) continue;
            if (a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                isAscii && index._artistInitials[i].Contains(q, StringComparison.Ordinal))
                result.Add(a);
        }
        return result;
    }
}
