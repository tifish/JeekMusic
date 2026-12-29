using System.Globalization;
using System.Runtime.InteropServices;
using JeekMusic.Core.Library;
using JeekMusic.Core.Text;

namespace JeekMusic.Library;

/// <summary>一个艺术家（需求 A-1 ~ A-7）。<see cref="NameKey"/> 为空串的是"未知艺术家"。</summary>
public sealed class ArtistInfo
{
    public required string Name { get; init; }
    public required string NameKey { get; init; }
    public required string SortKey { get; init; }
    /// <summary>A–Z 或 "#"。</summary>
    public required string IndexLetter { get; init; }
    public required IReadOnlyList<Track> Tracks { get; init; }
    public bool IsUnknown => NameKey.Length == 0;
    public string DisplayName => IsUnknown ? L.T("未知艺术家") : Name;
    public string AvatarText => IsUnknown ? "?" : Initial(Name);
    internal static string Initial(string name) => string.IsNullOrWhiteSpace(name) ? "?" : StringInfo.GetNextTextElement(name.Trim()).ToUpperInvariant();
    public string TrackCountText => L.F($"{Tracks.Count:N0} 首歌");
}

/// <summary>文件夹树的一个节点（需求 W-3）：一个音乐文件夹的根，或其中的一个子目录。</summary>
public sealed class DirNode
{
    public required LibraryFolder Folder { get; init; }
    /// <summary>相对于音乐文件夹的目录，"\" 结尾；根目录为空串。</summary>
    public required string Dir { get; init; }
    public required string Name { get; init; }
    public List<DirNode> Children { get; } = new();
    /// <summary>直接在这个目录里的歌（不含子目录）。</summary>
    public List<Track> Tracks { get; } = new();
    /// <summary>这个目录和所有子目录里的歌曲总数（不含筛选），建快照时自底向上算好。</summary>
    public int TotalTrackCount { get; internal set; }

    /// <summary>这个目录和所有子目录里的歌。</summary>
    public IEnumerable<Track> AllTracks()
    {
        foreach (var t in Tracks) yield return t;
        foreach (var c in Children)
            foreach (var t in c.AllTracks()) yield return t;
    }
}

/// <summary>一首歌四个维度的智能标签（需求 M-1）；没有分析过的维度是 null。</summary>
public sealed record SongTags(string? Mood, string? Voice, string? Genre, bool MoodManual, bool VoiceManual, bool GenreManual, string? Calmness = null, bool CalmnessManual = false)
{
    public string? this[string dimension] => dimension switch { "MOOD" => Mood, "VOICE" => Voice, "GENRE" => Genre, "CALMNESS" => Calmness, _ => null };
    public bool HasManual => Source("MOOD") == "MANUAL" || Source("VOICE") == "MANUAL" || Source("GENRE") == "MANUAL" || Source("CALMNESS") == "MANUAL";
    public string? MoodSource { get; init; }
    public string? VoiceSource { get; init; }
    public string? GenreSource { get; init; }
    public string? CalmnessSource { get; init; }
    public IReadOnlyDictionary<string,string>? Origins { get; init; }
    public string? Source(string dimension)
    {
        if (this[dimension] is null) return null;
        var direct = dimension switch
        {
            "MOOD" => MoodSource,
            "VOICE" => VoiceSource,
            "GENRE" => GenreSource,
            "CALMNESS" => CalmnessSource,
            _ => null,
        };
        if (direct is not null) return direct;
        if (Origins is not null && Origins.TryGetValue(dimension, out var origin)) return origin;
        return (dimension switch { "MOOD" => MoodManual, "VOICE" => VoiceManual, "GENRE" => GenreManual, "CALMNESS" => CalmnessManual, _ => false }) ? "MANUAL" : "AUTO";
    }
}

/// <summary>
/// 内存里的整个曲库（设计 §2、§6.2），不可变：扫描、同步改了数据库后生成新的一份替换旧的。
/// 界面上所有的列表（文件夹、艺术家、专辑、搜索、筛选、排序）都从这里算，不查数据库。
/// </summary>
public sealed class LibrarySnapshot
{
    public IReadOnlyList<LibraryFolder> Folders { get; }
    public IReadOnlyList<Track> Tracks { get; }
    public IReadOnlyDictionary<long, Track> ById { get; }
    public IReadOnlyDictionary<string, Track> ByKey { get; }
    public IReadOnlyList<ArtistInfo> Artists { get; }
    public IReadOnlyDictionary<string, ArtistInfo> ArtistByKey { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<Track>> Albums { get; }
    /// <summary>每个音乐文件夹的目录树根节点。</summary>
    public IReadOnlyList<DirNode> Roots { get; }
    public IReadOnlyDictionary<string, SongTags> Tags { get; }
    /// <summary>扫描时跳过的不支持的文件数（设置的曲库页显示）。</summary>
    public IReadOnlyDictionary<string,SingingLanguage> Languages { get; }
    public int Version { get; }

    readonly Dictionary<long, LibraryFolder> _folderById;
    readonly Dictionary<long, Dictionary<string, DirNode>> _nodesByFolder;

    static int _version;

    public static readonly LibrarySnapshot Empty = new([], [], new Dictionary<string, SongTags>());

    public LibrarySnapshot(IReadOnlyList<LibraryFolder> folders, IReadOnlyList<Track> tracks, IReadOnlyDictionary<string, SongTags> tags, IReadOnlyDictionary<string,SingingLanguage>? languages = null)
    {
        Version = Interlocked.Increment(ref _version);
        Folders = folders;
        _folderById = new Dictionary<long, LibraryFolder>(folders.Count);
        var available = new HashSet<long>();
        foreach (var f in folders)
        {
            _folderById[f.Id] = f;
            if (f.Available) available.Add(f.Id);
        }
        // 所在的盘不可用的音乐文件夹：歌曲行保留在数据库里，但不出现在浏览视图中（需求 L-8）
        var stringPool = new Dictionary<string, string>(StringComparer.Ordinal);
        string Intern(string value)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(stringPool, value, out var exists);
            if (exists) return slot!;
            slot = value;
            return value;
        }
        var visibleTracks = new List<Track>(tracks.Count);
        var byId = new Dictionary<long, Track>(tracks.Count);
        var byKey = new Dictionary<string, Track>(tracks.Count, StringComparer.Ordinal);
        foreach (var t in tracks)
        {
            t.InternStrings(stringPool);
            byId[t.Id] = t;
            byKey[t.TrackKey] = t;
            if (available.Contains(t.FolderId)) visibleTracks.Add(t);
        }
        Tracks = visibleTracks;
        ById = byId;
        ByKey = byKey;
        Tags = tags;
        Languages = languages ?? new Dictionary<string,SingingLanguage>();

        // 艺术家（需求 A-2：多艺术家拆分后，一首歌出现在每个艺术家下面；A-5：名称合并忽略大小写和空白）
        var groups = new Dictionary<string, (string name, List<Track> tracks)>();
        var albums = new Dictionary<string, List<Track>>();
        var tracksByFolder = new Dictionary<long, List<Track>>(available.Count);
        foreach (var t in visibleTracks)
        {
            if (t.Artists.Count == 0)
            {
                Add("", "", t);
            }
            else
            {
                foreach (var a in t.Artists) Add(ArtistSplitter.NameKey(a), a, t);
            }
            if (t.AlbumKey is { } albumKey)
            {
                if (!albums.TryGetValue(albumKey, out var albumList)) albums[albumKey] = albumList = new List<Track>();
                albumList.Add(t);
            }
            if (!tracksByFolder.TryGetValue(t.FolderId, out var folderTracks)) tracksByFolder[t.FolderId] = folderTracks = new List<Track>();
            folderTracks.Add(t);
        }
        void Add(string key, string name, Track t)
        {
            if (!groups.TryGetValue(key, out var g)) groups[key] = g = (name, new List<Track>());
            g.tracks.Add(t);
        }
        var artists = groups.Select(kv =>
        {
            var sortKey = kv.Key.Length == 0 ? "￿" : SortKeys.SortKeyCached(kv.Value.name);
            return new ArtistInfo
            {
                Name = Intern(kv.Value.name),
                NameKey = Intern(kv.Key),
                SortKey = sortKey,
                IndexLetter = kv.Key.Length == 0 ? "#" : SortKeys.IndexLetter(sortKey),
                Tracks = kv.Value.tracks,
            };
        }).ToList();
        // "未知艺术家"排在最后（同移动端）
        artists.Sort((a, b) => a.IsUnknown != b.IsUnknown ? (a.IsUnknown ? 1 : -1) : NaturalOrderComparer.Instance.Compare(a.SortKey, b.SortKey) is var c && c != 0 ? c : NaturalOrderComparer.Instance.Compare(a.Name, b.Name));
        Artists = artists;
        var artistByKey = new Dictionary<string, ArtistInfo>(artists.Count);
        foreach (var a in artists) artistByKey[a.NameKey] = a;
        ArtistByKey = artistByKey;

        var albumReadOnly = new Dictionary<string, IReadOnlyList<Track>>(albums.Count);
        foreach (var kv in albums) albumReadOnly[kv.Key] = kv.Value;
        Albums = albumReadOnly;

        // 目录树
        var roots = new List<DirNode>(available.Count);
        _nodesByFolder = new Dictionary<long, Dictionary<string, DirNode>>(available.Count);
        foreach (var folder in folders)
        {
            if (!folder.Available) continue;
            var root = new DirNode { Folder = folder, Dir = "", Name = folder.DisplayName };
            var nodes = new Dictionary<string, DirNode>(StringComparer.OrdinalIgnoreCase) { [""] = root };
            if (tracksByFolder.TryGetValue(folder.Id, out var folderTracks))
            {
                foreach (var t in folderTracks) NodeOf(t.Dir).Tracks.Add(t);
            }
            DirNode NodeOf(string dir)
            {
                if (nodes.TryGetValue(dir, out var n)) return n;
                var trimmed = dir.TrimEnd('\\');
                var slash = trimmed.LastIndexOf('\\');
                var parent = NodeOf(slash < 0 ? "" : trimmed[..(slash + 1)]);
                var internedDir = Intern(dir);
                n = new DirNode { Folder = folder, Dir = internedDir, Name = trimmed[(slash + 1)..] };
                parent.Children.Add(n);
                nodes[internedDir] = n;
                return n;
            }
            // 子文件夹按名称排序（中文按拼音，需求 F-4）
            foreach (var n in nodes.Values)
            {
                if (n.Children.Count <= 1) continue;
                var keys = new Dictionary<DirNode, string>(n.Children.Count);
                foreach (var child in n.Children) keys[child] = SortKeys.SortKeyCached(child.Name);
                n.Children.Sort((a, b) => NaturalOrderComparer.Instance.Compare(keys[a], keys[b]) is var c && c != 0 ? c : NaturalOrderComparer.Instance.Compare(a.Name, b.Name));
            }
            ComputeTotals(root);
            _nodesByFolder[folder.Id] = nodes;
            roots.Add(root);
        }
        Roots = roots;
    }

    static int ComputeTotals(DirNode node)
    {
        var total = node.Tracks.Count;
        foreach (var c in node.Children) total += ComputeTotals(c);
        node.TotalTrackCount = total;
        return total;
    }

    public LibraryFolder? Folder(long id) => _folderById.GetValueOrDefault(id);

    /// <summary>找目录节点；目录不存在（被删了、被筛掉了）时返回 null。</summary>
    public DirNode? Node(long folderId, string dir)
    {
        if (!_nodesByFolder.TryGetValue(folderId, out var nodes)) return null;
        if (dir.Length == 0) return nodes.GetValueOrDefault("");
        if (nodes.TryGetValue(dir, out var exact)) return exact;
        var normalized = dir[^1] == '\\' ? dir : dir + "\\";
        return nodes.GetValueOrDefault(normalized);
    }

    /// <summary>完整路径；所在的盘不可用时返回 null。</summary>
    public string? PathOf(Track t) => _folderById.TryGetValue(t.FolderId, out var f) && f.Available ? f.Root + t.Dir + t.FileName : null;
}
