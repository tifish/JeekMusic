using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JeekMusic.Core.Library;
using JeekMusic.Core.Queue;
using JeekMusic.Library;
using JeekMusic.Settings;

namespace JeekMusic.UI.ViewModels;

/// <summary>内容区显示的东西（导航历史里的一项）。</summary>
public abstract record NavTarget
{
    public sealed record Folder(long FolderId, string Dir) : NavTarget;
    public sealed record Artists(string? ArtistKey) : NavTarget;
    public sealed record PinnedArtist(string ArtistKey) : NavTarget;
    public sealed record Playlist(long PlaylistId) : NavTarget;
    public sealed record Album(string AlbumKey) : NavTarget;
    public sealed record Search(string Query) : NavTarget;
    public sealed record TemporaryFolder(string Path) : NavTarget;
}

public enum ContentKind { Welcome, Songs, Hint }

/// <summary>
/// 主窗口（需求 §3.2 ~ §3.4，设计 §6）：导航栏、艺术家栏、歌曲表格、搜索、筛选、排序、导航历史。
/// 列表的计算在后台线程上（设计 §6.2），新的计算开始时取消上一次。
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    readonly AppServices _app;
    readonly LibraryService _library;
    readonly SettingsStore _settings;
    readonly PlaylistService _playlists;
    CancellationTokenSource? _computeCts;
    readonly Stack<NavTarget> _back = new();
    readonly Stack<NavTarget> _forward = new();
    readonly Dictionary<string, IReadOnlyList<Track>> _temporaryFolders = new(StringComparer.OrdinalIgnoreCase);
    HashSet<string>? _pinnedArtistKeys;
    readonly List<SongRow> _markedRows = new();
    readonly List<SongRow> _rememberedRows = new();
    long? _markedTrackId;
    long? _rememberedTrackId;
    readonly Action<int, int> _onScanProgress;
    readonly Action<Track?> _onTrackChanged;
    readonly Action _onSingingLanguagesChanged;
    readonly Action _onFolderPlaybackChanged;
    bool _detached;
    bool _navigating;
    bool _firstContentLogged;
    long? _pendingSourceRevision;

    public PlayerViewModel Player { get; }
    [ObservableProperty] private Avalonia.Media.Imaging.Bitmap? _albumCover;

    public MainViewModel(AppServices app)
    {
        _app = app;
        _library = app.Library;
        _settings = app.Settings;
        _playlists = app.Playlists;
        Player = new PlayerViewModel(app.Player, app.SleepTimer, app.Settings);
        _onScanProgress = (done, total) => ScanText = total == 0 ? "" : L.F($"正在扫描 {done:N0} / {total:N0}");
        _onTrackChanged = _ => MarkPlaying();
        _onSingingLanguagesChanged = () => OnPropertyChanged(nameof(FilterText));
        _library.SnapshotChanged += OnSnapshotChanged;
        _library.ScanProgress += _onScanProgress;
        _playlists.Changed += OnPlaylistsChanged;
        app.Player.TrackChanged += _onTrackChanged;
        app.Player.StateChanged += OnPlaybackStateChanged;
        app.Player.Error += ShowToast;
        app.SingingLanguages.Changed += _onSingingLanguagesChanged;
        _onFolderPlaybackChanged = OnFolderPlaybackChanged;
        app.Db.FolderPlaybackChanged += _onFolderPlaybackChanged;
        app.GroupSync.Changed += _onFolderPlaybackChanged;
    }

    internal void Detach()
    {
        if (_detached) return;
        _detached = true;
        if (_computeCts is { } cts) { cts.Cancel(); cts.Dispose(); _computeCts = null; }
        _searchDebounce.Stop();
        _toastTimer.Stop();
        _library.SnapshotChanged -= OnSnapshotChanged;
        _library.ScanProgress -= _onScanProgress;
        _playlists.Changed -= OnPlaylistsChanged;
        _app.Player.TrackChanged -= _onTrackChanged;
        _app.Player.StateChanged -= OnPlaybackStateChanged;
        _app.Player.Error -= ShowToast;
        _app.SingingLanguages.Changed -= _onSingingLanguagesChanged;
        _app.Db.FolderPlaybackChanged -= _onFolderPlaybackChanged;
        _app.GroupSync.Changed -= _onFolderPlaybackChanged;
    }

    LibrarySnapshot Snapshot => _library.Snapshot;
    AppSettings S => _settings.Current;

    // ── 导航栏 ──

    public ObservableCollection<NavNode> Nav { get; } = new();

    [ObservableProperty] private NavNode? _selectedNav;

    partial void OnSelectedNavChanged(NavNode? value)
    {
        if (value is null || _navigating) return;
        switch (value.Kind)
        {
            case NavKind.Folders:
                if (value.Children.FirstOrDefault() is { } first) SelectedNav = first;
                break;
            case NavKind.Folder: Navigate(new NavTarget.Folder(value.FolderId, value.Dir)); break;
            case NavKind.TemporaryFolder: Navigate(new NavTarget.TemporaryFolder(value.Dir)); break;
            case NavKind.Artists: Navigate(new NavTarget.Artists(SelectedArtist?.NameKey)); break;
            case NavKind.Playlists:
                value.IsExpanded = true;
                if (value.Children.FirstOrDefault() is { } p) SelectedNav = p;
                else Show(ContentKind.Hint, L.T("播放列表"), L.T("还没有播放列表。在歌曲上点右键，选择\"添加到播放列表\" → \"新建播放列表\"。"));
                break;
            case NavKind.Playlist: Navigate(new NavTarget.Playlist(value.PlaylistId)); break;
            case NavKind.PinnedArtist: Navigate(new NavTarget.PinnedArtist(value.ArtistKey)); break;
        }
    }

    /// <summary>导航顺序：nav_item 表；没有时用默认值（文件夹、艺术家、播放列表；同移动端 T-2、T-3）。</summary>
    public List<NavItem> NavOrder()
    {
        var items = _library.Db.NavItems();
        if (items.Count == 0) items = [new("FOLDERS", null), new("ARTISTS", null), new("PLAYLISTS", null)];
        foreach (var builtin in new[] { "FOLDERS", "ARTISTS", "PLAYLISTS" })
            if (items.All(i => i.Type != builtin)) items.Add(new(builtin, null));
        return items;
    }

    void RebuildNav()
    {
        var selectedKey = SelectedNav?.Key;
        var temporaryGroupExpanded = Current is NavTarget.TemporaryFolder ? Nav.FirstOrDefault(n => n.Kind == NavKind.Folders)?.IsExpanded : null;
        var expanded = Nav.SelectMany(Flatten).Where(n => n.Kind is not (NavKind.Folders or NavKind.Folder) && n.IsExpanded).Select(n => n.Key).ToHashSet();
        var filter = ListBuilder.FilterOf(Snapshot, S.TagFilter);
        _navigating = true;
        try
        {
            var navOrder = NavOrder();
            var pinned = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in navOrder)
                if (item.Type == "ARTIST" && item.Ref is { } artistKey) pinned.Add(artistKey);
            _pinnedArtistKeys = pinned;
            var desired = new List<NavNode>(navOrder.Count);
            foreach (var item in navOrder)
            {
                switch (item.Type)
                {
                    case "FOLDERS":
                        var folders = new NavNode { Kind = NavKind.Folders, Title = L.T("文件夹"), Icon = Icons.Folder, Item = item };
                        foreach (var root in Snapshot.Roots)
                            if (FolderNode(root, filter) is { } n) folders.Children.Add(n);
                        foreach (var (path, tracks) in _temporaryFolders)
                            folders.Children.Add(new NavNode
                            {
                                Kind = NavKind.TemporaryFolder, Dir = path, Icon = Icons.Folder,
                                Title = L.F($"{(Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } directoryName ? directoryName : path)}（临时）"),
                                CountText = tracks.Count(t => filter is null || filter(t)).ToString("N0"),
                            });
                        desired.Add(folders);
                        break;
                    case "ARTISTS":
                        desired.Add(new NavNode { Kind = NavKind.Artists, Title = L.T("艺术家"), Icon = Icons.Artist, Item = item });
                        break;
                    case "PLAYLISTS":
                        var lists = new NavNode { Kind = NavKind.Playlists, Title = L.T("播放列表"), Icon = Icons.Playlist, Item = item };
                        foreach (var p in _playlists.All)
                            lists.Children.Add(new NavNode { Kind = NavKind.Playlist, Title = p.Name, Icon = Icons.Playlist, PlaylistId = p.Id });
                        desired.Add(lists);
                        break;
                    case "ARTIST" when item.Ref is { } key:
                        var name = Snapshot.ArtistByKey.TryGetValue(key, out var a) ? a.Name : key;
                        desired.Add(new NavNode { Kind = NavKind.PinnedArtist, Title = name, Icon = Icons.Pin, Artist = a, ArtistKey = key, Item = item });
                        break;
                }
            }
            ReconcileNavNodes(Nav, desired, expanded, temporaryGroupExpanded);
            SelectedNav = selectedKey is null ? null : Nav.SelectMany(Flatten).FirstOrDefault(n => n.Key == selectedKey);
        }
        finally { _navigating = false; }
        RefreshArtistPin();
    }

    void ReconcileNavNodes(ObservableCollection<NavNode> target, IList<NavNode> desired, HashSet<string> expanded, bool? temporaryGroupExpanded)
    {
        var existingByKey = new Dictionary<string, NavNode>(target.Count, StringComparer.Ordinal);
        foreach (var node in target) existingByKey[node.Key] = node;

        var resolved = new List<NavNode>(desired.Count);
        var keptKeys = new HashSet<string>(desired.Count, StringComparer.Ordinal);
        foreach (var want in desired)
        {
            keptKeys.Add(want.Key);
            if (existingByKey.TryGetValue(want.Key, out var existing))
            {
                existing.Title = want.Title;
                existing.Icon = want.Icon;
                existing.CountText = want.CountText;
                existing.Folder = want.Folder;
                existing.FolderExpansionKey = want.FolderExpansionKey;
                existing.Artist = want.Artist;
                existing.Item = want.Item;
                ReconcileNavNodes(existing.Children, want.Children, expanded, temporaryGroupExpanded);
                ApplyNavExpansion(existing, expanded, temporaryGroupExpanded);
                resolved.Add(existing);
            }
            else
            {
                foreach (var n in Flatten(want)) ApplyNavExpansion(n, expanded, temporaryGroupExpanded);
                resolved.Add(want);
            }
        }

        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!keptKeys.Contains(target[i].Key)) target.RemoveAt(i);
        }

        for (var i = 0; i < resolved.Count; i++)
        {
            var node = resolved[i];
            if (i < target.Count && ReferenceEquals(target[i], node)) continue;
            var currentIndex = target.IndexOf(node);
            if (currentIndex >= 0) target.Move(currentIndex, i);
            else target.Insert(i, node);
        }
    }

    void ApplyNavExpansion(NavNode node, HashSet<string> expanded, bool? temporaryGroupExpanded)
    {
        _app.FolderExpansion.Apply(node);
        if (node.Kind == NavKind.Folders && temporaryGroupExpanded is { } temporaryExpanded) node.IsExpanded = temporaryExpanded;
        if (expanded.Contains(node.Key)) node.IsExpanded = true;
    }

    static IEnumerable<NavNode> Flatten(NavNode n) => n.Children.SelectMany(Flatten).Prepend(n);

    /// <summary>文件夹树：保留含有音乐的目录分支（需求 F-3）；歌曲数只算当前层直接包含的歌（筛选时只算符合的）。</summary>
    NavNode? FolderNode(DirNode dir, Func<Track, bool>? filter) => FolderNodeCore(dir, filter).Node;

    (NavNode? Node, int TotalCount) FolderNodeCore(DirNode dir, Func<Track, bool>? filter)
    {
        if (filter is null)
        {
            var total = dir.TotalTrackCount;
            if (total == 0 && dir.Dir.Length > 0) return (null, 0);
            var node = new NavNode
            {
                Kind = NavKind.Folder, Title = dir.Name, Icon = dir.Dir.Length == 0 ? Icons.Music : Icons.Folder,
                Folder = dir, FolderId = dir.Folder.Id, Dir = dir.Dir, CountText = dir.Tracks.Count.ToString("N0"),
                FolderExpansionKey = FolderExpansionState.DirectoryKey(dir.Folder, dir.Dir),
            };
            foreach (var c in dir.Children)
                if (FolderNodeCore(c, null).Node is { } child) node.Children.Add(child);
            return (node, total);
        }

        // 自底向上统计：子树总数决定目录分支是否保留，当前层数量用于显示。
        var directCount = 0;
        for (var i = 0; i < dir.Tracks.Count; i++)
            if (filter(dir.Tracks[i])) directCount++;
        var totalCount = directCount;
        List<NavNode>? children = null;
        for (var i = 0; i < dir.Children.Count; i++)
        {
            var (childNode, childTotal) = FolderNodeCore(dir.Children[i], filter);
            totalCount += childTotal;
            if (childNode is not null) (children ??= new List<NavNode>()).Add(childNode);
        }
        if (totalCount == 0 && dir.Dir.Length > 0) return (null, 0);
        var filteredNode = new NavNode
        {
            Kind = NavKind.Folder, Title = dir.Name, Icon = dir.Dir.Length == 0 ? Icons.Music : Icons.Folder,
            Folder = dir, FolderId = dir.Folder.Id, Dir = dir.Dir, CountText = directCount.ToString("N0"),
            FolderExpansionKey = FolderExpansionState.DirectoryKey(dir.Folder, dir.Dir),
        };
        if (children is not null)
            foreach (var child in children) filteredNode.Children.Add(child);
        return (filteredNode, totalCount);
    }

    /// <summary>选中导航栏里对应的项（导航历史、"查看艺术家"等跳转时）。</summary>
    void SelectNavFor(NavTarget target, bool revealFolderPath = false)
    {
        var key = target switch
        {
            NavTarget.Folder f => $"folder:{f.FolderId}:{f.Dir}",
            NavTarget.TemporaryFolder f => $"temporary-folder:{f.Path}",
            NavTarget.Playlist p => $"playlist:{p.PlaylistId}",
            NavTarget.PinnedArtist a => $"artist:{a.ArtistKey}",
            NavTarget.Artists => nameof(NavKind.Artists),
            _ => null,
        };
        if (key is null) return;
        var node = Nav.SelectMany(Flatten).FirstOrDefault(n => n.Key == key);
        if (node is null) return;
        // 普通选中/恢复保留文件夹收起偏好；显式定位只临时显示路径。
        foreach (var root in Nav) ExpandPath(root, node, revealFolderPath);
        _navigating = true;
        try { SelectedNav = node; } finally { _navigating = false; }
    }

    static bool ExpandPath(NavNode current, NavNode target, bool revealFolderPath)
    {
        if (current == target) return true;
        foreach (var c in current.Children)
            if (ExpandPath(c, target, revealFolderPath))
            {
                if (revealFolderPath || current.Kind is not (NavKind.Folders or NavKind.Folder)) current.IsExpanded = true;
                return true;
            }
        return false;
    }

    internal void ApplyFolderExpansion()
    {
        foreach (var node in Nav.SelectMany(Flatten)) _app.FolderExpansion.Apply(node);
    }

    internal void RevealCurrentFolderPath()
    {
        if (Current is NavTarget.Folder or NavTarget.TemporaryFolder) SelectNavFor(Current, revealFolderPath: true);
    }

    internal NavTarget? FolderTarget(Track track)
    {
        if (Snapshot.Node(track.FolderId, track.Dir) is not null) return new NavTarget.Folder(track.FolderId, track.Dir);
        var directory = _library.PathOf(track) is { } path ? Path.GetDirectoryName(path) : null;
        return directory is not null && _temporaryFolders.ContainsKey(directory) ? new NavTarget.TemporaryFolder(directory) : null;
    }

    // ── 艺术家栏（需求 W-4）──

    [ObservableProperty] private bool _showArtistPane;
    [ObservableProperty] private IReadOnlyList<ArtistInfo> _artists = [];
    [ObservableProperty] private ArtistInfo? _selectedArtist;

    partial void OnSelectedArtistChanged(ArtistInfo? value)
    {
        if (value is not null && !_navigating && Current is NavTarget.Artists) Navigate(new NavTarget.Artists(value.NameKey));
    }

    void RefreshArtists()
    {
        var filter = ListBuilder.FilterOf(Snapshot, S.TagFilter);
        // 筛选时没有这类歌的艺术家不显示（需求 M-6）
        // Keep snapshot SortKey order within each group; symbols/digits and unknown share one final # group.
        var buckets = new List<ArtistInfo>?[27];
        var total = 0;
        foreach (var a in Snapshot.Artists)
        {
            if (filter is not null)
            {
                var matched = false;
                for (var i = 0; i < a.Tracks.Count; i++)
                    if (filter(a.Tracks[i])) { matched = true; break; }
                if (!matched) continue;
            }
            var idx = a.IndexLetter.Length == 1 && a.IndexLetter[0] is >= 'A' and <= 'Z' ? a.IndexLetter[0] - 'A' : 26;
            (buckets[idx] ??= new List<ArtistInfo>()).Add(a);
            total++;
        }
        var result = new List<ArtistInfo>(total);
        for (var i = 0; i < buckets.Length; i++)
            if (buckets[i] is { } bucket) result.AddRange(bucket);
        Artists = result;
    }

    // ── 内容区 ──

    [ObservableProperty] private ContentKind _contentKind = ContentKind.Welcome;

    public bool IsWelcome => ContentKind == ContentKind.Welcome;
    public bool IsSongs => ContentKind == ContentKind.Songs;
    public bool IsHint => ContentKind == ContentKind.Hint;

    partial void OnContentKindChanged(ContentKind value)
    {
        OnPropertyChanged(nameof(IsWelcome));
        OnPropertyChanged(nameof(IsSongs));
        OnPropertyChanged(nameof(IsHint));
    }
    [ObservableProperty] private string _contentTitle = "";
    [ObservableProperty] private string _contentSubtitle = "";
    [ObservableProperty] private string _hintText = "";
    [ObservableProperty] private IReadOnlyList<SongRow> _rows = [];
    public bool HasPlayableRows => Rows.Any(r => r.Available);
    partial void OnRowsChanged(IReadOnlyList<SongRow> value) => OnPropertyChanged(nameof(HasPlayableRows));
    [ObservableProperty] private bool _isPlaylistView;
    [ObservableProperty] private bool _isAlbumView;
    [ObservableProperty] private ArtistInfo? _headerArtist;
    [ObservableProperty] private DirNode? _headerFolder;
    [ObservableProperty] private string _albumInfo = "";
    [ObservableProperty] private IReadOnlyList<ArtistInfo> _searchArtists = [];
    [ObservableProperty] private string _scanText = "";

    public NavTarget? Current { get; private set; }
    public QueueSource? CurrentSource { get; private set; }
    internal int RowsGeneration { get; private set; }
    internal bool ComputingRows { get; private set; }
    internal long ViewRevision { get; private set; }
    internal int RowsSnapshotVersion { get; private set; }
    internal int TagCorrectionDepth { get; set; }
    internal event Action? RowsReplacing;
    // Rows is the complete displayed result, including virtualized rows and the search page's existing 200-song cap.
    internal Track[] CaptureResourceTracks() => ContentKind == ContentKind.Songs && !ComputingRows
        ? Rows.Select(r => r.Track).OfType<Track>().ToArray() : [];
    internal event Action? RowsInvalidated;

    public string? CurrentArtistKey => Current switch
    {
        NavTarget.Artists { ArtistKey: { Length: > 0 } key } => key,
        NavTarget.PinnedArtist { ArtistKey: { Length: > 0 } key } => key,
        _ => null,
    };
    public bool CanPinArtist => CurrentArtistKey is not null;
    public bool IsArtistPinned => CurrentArtistKey is { } key && (_pinnedArtistKeys?.Contains(key) ?? NavOrder().Any(i => i.Type == "ARTIST" && i.Ref == key));
    public string ArtistPinIcon => IsArtistPinned ? Icons.Unpin : Icons.Pin;
    public string ArtistPinText => IsArtistPinned ? L.T("取消固定") : L.T("固定到导航栏");

    void RefreshArtistPin()
    {
        OnPropertyChanged(nameof(CurrentArtistKey));
        OnPropertyChanged(nameof(CanPinArtist));
        OnPropertyChanged(nameof(IsArtistPinned));
        OnPropertyChanged(nameof(ArtistPinIcon));
        OnPropertyChanged(nameof(ArtistPinText));
    }

    public bool CanGoBack => _back.Count > 0;
    public bool CanGoForward => _forward.Count > 0;

    /// <summary>切换内容区；<paramref name="history"/> 为 false 时不记入历史（后退、前进、刷新）。</summary>
    public void Navigate(NavTarget target, bool history = true, bool preservePlayback = false)
    {
        ViewRevision++;
        var playbackIntent = !preservePlayback && Current is not null && Current != target;
        if (history && Current is not null && Current != target)
        {
            _back.Push(Current);
            _forward.Clear();
        }
        Current = target;
        RefreshArtistPin();
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        ShowArtistPane = target is NavTarget.Artists;
        if (target is NavTarget.Artists { ArtistKey: { } key } && SelectedArtist?.NameKey != key)
        {
            _navigating = true;
            try { SelectedArtist = Artists.FirstOrDefault(a => a.NameKey == key); } finally { _navigating = false; }
        }
        if (target is not NavTarget.Search && SearchText.Length > 0)
        {
            _navigating = true;
            try { SearchText = ""; } finally { _navigating = false; }
        }
        SelectNavFor(target);
        Recompute(playbackIntent);
        Navigated?.Invoke();
    }

    /// <summary>换了内容（表格要回到顶部或恢复位置）。</summary>
    public event Action? Navigated;

    internal void ShowTemporaryFolder(string path, IReadOnlyList<Track> tracks, bool navigate)
    {
        _temporaryFolders[path] = tracks;
        RebuildNav();
        if (navigate)
        {
            Navigate(new NavTarget.TemporaryFolder(path), preservePlayback: true);
            SelectNavFor(Current!, revealFolderPath: true);
        }
        else if (Current is NavTarget.TemporaryFolder f && string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)) Recompute();
    }

    [RelayCommand]
    void GoBack()
    {
        if (_back.Count == 0) return;
        if (Current is not null) _forward.Push(Current);
        Navigate(_back.Pop(), history: false);
    }

    [RelayCommand]
    void GoForward()
    {
        if (_forward.Count == 0) return;
        if (Current is not null) _back.Push(Current);
        Navigate(_forward.Pop(), history: false);
    }

    void Show(ContentKind kind, string title, string hint)
    {
        if (_pendingSourceRevision == _app.Player.SourceSwitchRevision) _app.Player.CancelSourceSwitch();
        _pendingSourceRevision = null;
        ContentKind = kind;
        ContentTitle = title;
        HintText = hint;
        ContentSubtitle = "";
        _markedRows.Clear();
        _markedTrackId = null;
        ClearRemembered();
        Rows = [];
        CurrentSource = null;
    }

    /// <summary>重算当前列表（来源、筛选、排序、曲库变了）。</summary>
    public void Recompute(bool playbackIntent = false)
    {
        if (_detached) return;
        if (_computeCts is { } oldCts) { oldCts.Cancel(); oldCts.Dispose(); _computeCts = null; }
        RowsGeneration++;
        ComputingRows = false;
        RowsInvalidated?.Invoke();
        HeaderFolder = Current is NavTarget.Folder folder ? Snapshot.Node(folder.FolderId, folder.Dir) : null;
        if (Snapshot.Folders.Count == 0 && Current is not NavTarget.TemporaryFolder) { Show(ContentKind.Welcome, "", ""); return; }
        var target = Current;
        if (target is null) return;
        IsPlaylistView = target is NavTarget.Playlist;
        IsAlbumView = target is NavTarget.Album;
        HeaderArtist = target switch
        {
            NavTarget.Artists { ArtistKey: { } key } => Snapshot.ArtistByKey.GetValueOrDefault(key),
            NavTarget.PinnedArtist pinned => Snapshot.ArtistByKey.GetValueOrDefault(pinned.ArtistKey),
            _ => null,
        };
        QueueSource? source;
        string title;
        switch (target)
        {
            case NavTarget.TemporaryFolder f:
                title = L.F($"{f.Path}（临时）");
                source = new QueueSource.TemporaryFolder(f.Path);
                break;
            case NavTarget.Folder f:
                var node = HeaderFolder;
                title = node is null ? L.T("文件夹") : (f.Dir.Length == 0 ? node.Name : node.Folder.DisplayName + "\\" + f.Dir.TrimEnd('\\'));
                source = new QueueSource.Folder(f.FolderId, f.Dir);
                break;
            case NavTarget.Artists a when a.ArtistKey is { } key:
                title = Snapshot.ArtistByKey.TryGetValue(key, out var artist) ? (artist.IsUnknown ? Text.UnknownArtist : artist.Name) : key;
                source = new QueueSource.Artist(key);
                break;
            case NavTarget.Artists:
                Show(ContentKind.Hint, L.T("艺术家"), L.T("选择一个艺术家"));
                return;
            case NavTarget.PinnedArtist pa:
                title = Snapshot.ArtistByKey.TryGetValue(pa.ArtistKey, out var pinned) ? pinned.Name : pa.ArtistKey;
                source = new QueueSource.Artist(pa.ArtistKey);
                break;
            case NavTarget.Playlist p:
                title = _playlists.Get(p.PlaylistId)?.Name ?? L.T("播放列表");
                source = new QueueSource.Playlist(p.PlaylistId);
                break;
            case NavTarget.Album al:
                var tracks = Snapshot.Albums.GetValueOrDefault(al.AlbumKey);
                var first = tracks?.FirstOrDefault();
                title = first?.Album ?? L.T("专辑");
                AlbumInfo = AlbumHeader(tracks);
                source = new QueueSource.Album(al.AlbumKey);
                break;
            case NavTarget.Search s:
                title = L.F($"搜索：{s.Query}");
                SearchArtists = SearchIndex.Artists(Snapshot, s.Query).Take(20).ToList();
                source = new QueueSource.Search(s.Query);
                break;
            default:
                return;
        }
        if (target is not NavTarget.Search) SearchArtists = [];
        ContentKind = ContentKind.Songs;
        ContentTitle = title;
        CurrentSource = source;
        var cts = _computeCts = new CancellationTokenSource();
        var token = cts.Token;
        ComputingRows = true;
        var snapshot = Snapshot;
        var settings = S;
        var preserveQueue = TagCorrectionDepth > 0;
        var playlistId = (target as NavTarget.Playlist)?.PlaylistId;
        var isSearch = target is NavTarget.Search;
        // Playlist membership is captured once through the existing repository before either computation.
        // Neither the Next/EOF fallback nor the worker re-queries it; all other sources use the library snapshot.
        var entries = playlistId is { } pid ? _playlists.Entries(pid) : null;
        var compute = ListBuilder.Capture(snapshot, source, settings, entries,
            target is NavTarget.TemporaryFolder temporary ? _temporaryFolders.GetValueOrDefault(temporary.Path) : null);
        var ordered = settings.SortFor(orderedView: true) == SongSort.FileName && !settings.SortDescending;
        var unfiltered = settings.TagFilter.Count == 0;
        List<Track> ComputeTracks()
        {
            var result = compute();
            return isSearch && result.Count > 200 ? result.Take(200).ToList() : result;
        }
        long? revision = null;
        var continuingIntent = _pendingSourceRevision == _app.Player.SourceSwitchRevision && _app.Player.PendingSourceContext is not null;
        if ((playbackIntent || continuingIntent) && _app.Player.Queue.Current is not null)
            revision = _pendingSourceRevision = _app.Player.BeginSourceSwitch(new QueueContext(source, title), () => ComputeTracks().Select(t => t.Id).ToArray());
        _ = Task.Run(() =>
        {
            var list = ComputeTracks();
            if (_detached || token.IsCancellationRequested) return;
            var rows = BuildRows(snapshot, list, entries, ordered, unfiltered);
            Dispatcher.UIThread.Post(() =>
            {
                if (_detached || token.IsCancellationRequested || _app.Db.IsDisposed) return;
                RowsSnapshotVersion = snapshot.Version;
                RowsReplacing?.Invoke();
                _markedRows.Clear();
                _markedTrackId = null;
                ClearRemembered();
                Rows = rows;
                ComputingRows = false;
                if (!_firstContentLogged && rows.Count > 0)
                {
                    _firstContentLogged = true;
                    Infrastructure.LifecycleTimings.Mark("startup.rowsReady");
                    Infrastructure.Log.Info("startup", $"{rows.Count} rows ready after {(DateTime.UtcNow - System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalMilliseconds:F0} ms");
                }
                var available = rows.Count(r => r.Available);
                ContentSubtitle = Text.Count(available) + (rows.Count > available ? L.F($"（另有 {rows.Count - available} 首不可用）") : "")
                                  + (isSearch && list.Count >= 200 ? L.T("，只显示前 200 首") : "");
                MarkPlaying();
                MarkRemembered();
                // 播放队列跟着来源列表走（需求 P-15）
                if (revision is { } r)
                {
                    _app.Player.CompleteSourceSwitch(r, list.Select(t => t.Id).ToArray());
                    if (_pendingSourceRevision == r) _pendingSourceRevision = null;
                }
                else if (!preserveQueue && _app.Player.Queue.Context?.Source == source) _app.Player.Queue.SourceChanged(list.Select(t => t.Id).ToList());
                RowsChanged?.Invoke();
            });
        }, cts.Token);
    }

    /// <summary>表格内容换了。</summary>
    public event Action? RowsChanged;

    List<SongRow> BuildRows(LibrarySnapshot snapshot, List<Track> list, IReadOnlyList<PlaylistEntry>? entries, bool ordered, bool unfiltered)
    {
        var rows = new List<SongRow>(list.Count);
        if (entries is not null)
        {
            // 播放列表：按条目顺序（含不可用的），排序方式不是"文件名"时按排序后的顺序、不可用的排最后
            if (ordered)
            {
                var allowed = list.Select(t => t.Id).ToHashSet();
                foreach (var e in entries)
                {
                    if (e.Track is { } t) { if (allowed.Contains(t.Id)) rows.Add(new SongRow(t, e.Item.Position, snapshot.Tags.GetValueOrDefault(t.TrackKey))); }
                    else if (unfiltered) rows.Add(new SongRow(null, e.Item.Position, null, e.Item.ForeignRef ?? e.Item.TrackKey, e.Item.TrackKey));
                }
                return rows;
            }
            var positions = new Dictionary<long, Queue<int>>();
            foreach (var e in entries.Where(e => e.Track is not null))
            {
                if (!positions.TryGetValue(e.Track!.Id, out var q)) positions[e.Track.Id] = q = new();
                q.Enqueue(e.Item.Position);
            }
            foreach (var t in list) rows.Add(new SongRow(t, positions.TryGetValue(t.Id, out var q) && q.Count > 0 ? q.Dequeue() : -1, snapshot.Tags.GetValueOrDefault(t.TrackKey)));
            if (unfiltered)
                foreach (var e in entries.Where(e => e.Track is null))
                    rows.Add(new SongRow(null, e.Item.Position, null, e.Item.ForeignRef ?? e.Item.TrackKey, e.Item.TrackKey));
            return rows;
        }
        for (var i = 0; i < list.Count; i++) rows.Add(new SongRow(list[i], i, snapshot.Tags.GetValueOrDefault(list[i].TrackKey)));
        return rows;
    }

    static string AlbumHeader(IReadOnlyList<Track>? tracks)
    {
        if (tracks is null || tracks.Count == 0) return "";
        var first = tracks[0];
        var artist = first.AlbumArtist ?? string.Join(" / ", tracks.SelectMany(t => t.Artists).Distinct(StringComparer.OrdinalIgnoreCase).Take(4));
        var year = tracks.Select(t => t.Year).FirstOrDefault(y => y is not null);
        return string.Join(" · ", new[] { artist, year?.ToString(), Text.Count(tracks.Count) }.Where(s => !string.IsNullOrEmpty(s)));
    }

    bool _markedPlaying;
    void OnPlaybackStateChanged()
    {
        if (_markedPlaying != _app.Player.IsPlaying) MarkPlaying();
    }

    /// <summary>当前曲标记独立于选择；播放/暂停图标跟随真实播放状态。</summary>
    void MarkPlaying()
    {
        var id = _app.Player.CurrentTrack?.Id;
        var playing = _app.Player.IsPlaying;
        _markedPlaying = playing;
        if (_markedTrackId == id && _markedRows.Count > 0)
        {
            for (var i = 0; i < _markedRows.Count; i++)
                _markedRows[i].IsPlaying = playing;
            PlayingChanged?.Invoke();
            return;
        }
        for (var i = 0; i < _markedRows.Count; i++)
        {
            _markedRows[i].IsCurrent = false;
            _markedRows[i].IsPlaying = false;
        }
        _markedRows.Clear();
        _markedTrackId = id;
        if (id.HasValue)
        {
            var rows = Rows;
            for (var i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.Track?.Id == id.Value)
                {
                    r.IsCurrent = true;
                    r.IsPlaying = playing;
                    _markedRows.Add(r);
                }
            }
        }
        PlayingChanged?.Invoke();
    }

    public event Action? PlayingChanged;

    public long? RememberedTrackId => _rememberedTrackId;
    public event Action? RememberedChanged;

    void ClearRemembered()
    {
        for (var i = 0; i < _rememberedRows.Count; i++)
        {
            _rememberedRows[i].IsRemembered = false;
            _rememberedRows[i].RememberedPositionMs = 0;
        }
        _rememberedRows.Clear();
        _rememberedTrackId = null;
    }

    void OnFolderPlaybackChanged()
    {
        if (_detached || _app.Db.IsDisposed) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            if (Current is NavTarget.Folder && !ComputingRows) MarkRemembered();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_detached && !_app.Db.IsDisposed && Current is NavTarget.Folder && !ComputingRows) MarkRemembered();
            });
        }
    }

    /// <summary>标记当前文件夹视图里上次播放的曲目（独立于当前播放与选择）。</summary>
    void MarkRemembered()
    {
        ClearRemembered();
        if (_detached || _app.Db.IsDisposed) return;
        if (Current is NavTarget.Folder folder &&
            _app.Db.GetFolderPlayback(folder.FolderId, folder.Dir) is { } pb &&
            !string.IsNullOrEmpty(pb.TrackKey))
        {
            var rows = Rows;
            for (var i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.Track is { } t && t.TrackKey == pb.TrackKey)
                {
                    var maxMs = t.DurationMs > 1000 ? t.DurationMs - 1000 : 0;
                    r.IsRemembered = true;
                    r.RememberedPositionMs = Math.Clamp(pb.PositionMs, 0, maxMs);
                    _rememberedRows.Add(r);
                    _rememberedTrackId ??= t.Id;
                }
            }
        }
        RememberedChanged?.Invoke();
    }

    // ── 搜索（需求 S-1、S-2）──

    [ObservableProperty] private string _searchText = "";
    public bool HasSearchText => !string.IsNullOrEmpty(SearchText);
    readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(150) };
    NavTarget? _beforeSearch;

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchText));
        if (_navigating) return;
        ViewRevision++;
        _searchDebounce.Stop();
        _searchDebounce.Tick -= OnSearchTick;
        _searchDebounce.Tick += OnSearchTick;
        _searchDebounce.Start();
    }

    void OnSearchTick(object? sender, EventArgs e)
    {
        _searchDebounce.Stop();
        var q = SearchText.Trim();
        if (q.Length == 0)
        {
            if (Current is NavTarget.Search && _beforeSearch is { } back) Navigate(back, history: false);
            return;
        }
        if (Current is not NavTarget.Search) _beforeSearch = Current;
        Navigate(new NavTarget.Search(q), history: Current is not NavTarget.Search);
    }

    // ── 智能标签筛选（需求 M-6）──

    public IReadOnlyList<string> TagFilter => S.TagFilter;
    public bool FilterActive => S.TagFilter.Count > 0;
    public string FilterText => (FilterActive ? string.Join("·", S.TagFilter.Select(Text.TagName)) : L.T("筛选"))
        + (_app.SingingLanguages.Busy ? " · " + L.T("语种识别中") : "");

    /// <summary>点一下选中，再点一下取消；同一维度只能选一个，安静和运动冲突。</summary>
    public void ToggleTag(string tag)
    {
        var adding = !S.TagFilter.Contains(tag);
        var dim = ListBuilder.DimensionOf(tag);
        var conflict = adding ? tag switch { "SPORT" => "CALM", "CALM" => "SPORT", _ => null } : null;
        var list = S.TagFilter.Where(t => tag is "MANUAL" or "UNANNOTATED"
            ? t is not ("MANUAL" or "UNANNOTATED")
            : ListBuilder.DimensionOf(t) != dim && t != conflict).ToList();
        if (adding) list.Add(tag);
        SetTagFilter(list);
    }

    public void SetTagFilter(IEnumerable<string> filter)
    {
        S.TagFilter = ListBuilder.NormalizeFilter(filter).OrderBy(t => ListBuilder.DimensionOf(t) switch {
            "MOOD" => 0, "VOICE" => 1, "GENRE" => 2, "CALMNESS" => 3,
            "SINGING_CHINESE" => 4, "SINGING_ENGLISH" => 5, _ => 6 }).ToList();
        _settings.Save("filter");
        FilterChanged();
    }

    [RelayCommand]
    void ClearFilter()
    {
        S.TagFilter = [];
        _settings.Save("filter");
        FilterChanged();
    }

    void FilterChanged()
    {
        ViewRevision++;
        OnPropertyChanged(nameof(TagFilter));
        OnPropertyChanged(nameof(FilterActive));
        OnPropertyChanged(nameof(FilterText));
        RebuildNav();
        RefreshArtists();
        Recompute(playbackIntent: true);
    }

    // ── 排序（需求 G-2）──

    public SongSort Sort => S.SortFor(Current is NavTarget.Playlist or NavTarget.Album);
    public bool SortDescending => S.SortDescending;

    /// <summary>点表头：换成这一列排序；再点同一列反向。</summary>
    public void SetSort(SongSort sort)
    {
        ViewRevision++;
        S.SortDescending = Sort == sort && !S.SortDescending;
        S.SongSort = sort;
        _settings.Save("sort");
        OnPropertyChanged(nameof(Sort));
        OnPropertyChanged(nameof(SortDescending));
        Recompute(playbackIntent: true);
    }

    // ── 曲库变化 ──

    void OnSnapshotChanged()
    {
        RefreshArtists();
        RebuildNav();
        if (Current is null && Snapshot.Folders.Count > 0) RestoreInitialView();
        else Recompute();
        // 预先建好搜索索引，第一次搜索不卡
        var snapshot = Snapshot;
        _ = Task.Run(() => SearchIndex.For(snapshot));
        if (_app.Player.Queue.Items.Count > 0) _app.Player.Queue.RemoveMissing(id => _app.Library.ById(id) is not null);
        SnapshotApplied?.Invoke();
    }

    public event Action? SnapshotApplied;

    void OnPlaylistsChanged(long? id)
    {
        RebuildNav();
        if (Current is NavTarget.Playlist p && (id is null || id == p.PlaylistId))
        {
            if (_playlists.Get(p.PlaylistId) is null) SelectedNav = Nav.FirstOrDefault();
            else Recompute();
        }
    }

    /// <summary>启动时恢复上次的视图（来自快照文件，需求 T-6、F-8），没有时选第一个音乐文件夹。</summary>
    public NavTarget? InitialTarget { get; set; }

    void RestoreInitialView()
    {
        var target = InitialTarget;
        InitialTarget = null;
        if (target is NavTarget.Folder f && Snapshot.Node(f.FolderId, f.Dir) is null) target = null;
        if (target is NavTarget.Playlist p && _playlists.Get(p.PlaylistId) is null) target = null;
        if (target is NavTarget.Search) target = null;
        target ??= Snapshot.Roots.FirstOrDefault() is { } r ? new NavTarget.Folder(r.Folder.Id, "") : null;
        if (target is not null) Navigate(target, history: false);
    }

    // ── 提示 ──

    [ObservableProperty] private string _toast = "";
    readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4) };

    public void ShowToast(string message)
    {
        Toast = message;
        _toastTimer.Stop();
        _toastTimer.Tick -= HideToast;
        _toastTimer.Tick += HideToast;
        _toastTimer.Start();
    }

    void HideToast(object? sender, EventArgs e)
    {
        _toastTimer.Stop();
        Toast = "";
    }

    public void Refresh()
    {
        RebuildNav();
        RefreshArtists();
        Recompute();
    }
}
