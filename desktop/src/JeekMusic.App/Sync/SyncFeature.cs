using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using JeekMusic.Analysis;
using JeekMusic.Core.Library;
using JeekMusic.Core.Sync;
using JeekMusic.Infrastructure;
using JeekMusic.Library;
using JeekMusic.UI;
using static JeekMusic.Core.Sync.SyncMerge;
using static JeekMusic.UI.SettingsWindow;

namespace JeekMusic.Sync;

/// <summary>每台设备仅写自己的文件；文件变化后合并，写入采用临时文件和上一版备份。</summary>
public sealed partial class SyncFeature : IFeature
{
    AppServices _app = null!;
    Shell _shell = null!;
    JsonObject _device = null!;
    DispatcherTimer _timer = null!;
    DispatcherTimer? _folderPlaybackTimer;
    readonly SemaphoreSlim _mergeGate = new(1,1);
    bool _running, _again, _stopped, _restoreDeclined;
    volatile bool _applying;
    readonly Dictionary<string, string> _lastWritten = new(StringComparer.OrdinalIgnoreCase);
    readonly Lock _fileGate = new();
    readonly Lock _refGate = new();
    readonly Dictionary<string, string> _lastFeatures = new(StringComparer.OrdinalIgnoreCase);
    int _referenceVersion = -1;
    int _referenceRootsVersion = -1;
    // Reuse between changes in a burst, but do not pin every path for the lifetime of the app.
    WeakReference<Dictionary<string, string>>? _references;
    IReadOnlyList<JsonObject> _devices = [];
    public string Status { get; private set; } = L.T("等待曲库");
    public event Action? Changed;
    public event Action? ActivityChanged;
    int _activeSyncOps;
    public bool IsSyncActive => Volatile.Read(ref _activeSyncOps) > 0;
    void BeginSyncActivity()
    {
        if (Interlocked.Increment(ref _activeSyncOps) == 1) ActivityChanged?.Invoke();
    }
    void EndSyncActivity()
    {
        if (Interlocked.Decrement(ref _activeSyncOps) == 0) ActivityChanged?.Invoke();
    }
    internal string DeviceId => Str(_device?["id"]);
    internal string DeviceName => Str(_device?["name"]) is { Length: > 0 } n ? n : Environment.MachineName;

    public void Start(AppServices app, Shell shell)
    {
        _app = app; _shell = shell;
        app.AttachSyncFeature(this);
        if(app.Db.GetValue("legacy_directory_sync") is null) app.Db.SetValue("legacy_directory_sync",app.Db.GetValue("sync_initialized") is null?"0":"1");
        app.LanSync.Merge = this;
        try { _device = JsonNode.Parse(File.ReadAllText(AppPaths.Device))!.AsObject(); }
        catch (Exception e) when (e is IOException or JsonException) { _device = new JsonObject(); }
        if (string.IsNullOrEmpty(Str(_device["id"]))) _device["id"] = Guid.NewGuid().ToString("N");
        if (string.IsNullOrEmpty(Str(_device["name"]))) _device["name"] = Environment.MachineName;
        _device["platform"] = "windows";
        _device["app_version"] = typeof(SyncFeature).Assembly.GetName().Version?.ToString();
        File.WriteAllText(AppPaths.Device, _device.ToJsonString());
        _timer = UiTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, () => { _timer.Stop(); _ = SynchronizeScheduled(); });
        _folderPlaybackTimer = UiTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, () => { _folderPlaybackTimer?.Stop(); Schedule(); });
        app.GroupSync.Bind(this);
        app.Library.SnapshotChanged += Schedule;
        app.Library.SyncFolderChanged += _ => Dispatcher.UIThread.Post(Schedule);
        app.Playlists.Changed += _ => Schedule();
        shell.Main.NavOrderChanged += Schedule;
        app.Lyrics.OffsetChanged += Schedule;
        app.CoverArt.ArtistCoverEdited += Schedule;
        app.CoverArt.FolderCoverEdited += Schedule;
        app.QueuePersistence.FolderPlaybackChanged += ScheduleFolderPlaybackSync;
        app.Settings.Changed += c => { if (c == "rules") Schedule(); };
        AnalysisFeature.Current.ResultsChanged += Schedule;
        app.SingingLanguages.Changed += Schedule;
        app.OnExit += Stop;
        SettingsWindow.Register(L.T("同步"), 80, BuildSettings);
        Schedule();
    }

    async Task SynchronizeScheduled()
    {
        try { await Synchronize(); }
        catch (GroupSyncException e)
        {
            Log.Warn("sync", "同步失败：" + e.Code);
            Status = L.T("同步失败：") + e.Code;
            Changed?.Invoke();
        }
    }

    void Schedule()
    {
        if (_stopped || _applying) return;
        _timer.Stop(); _timer.Start();
    }

    void ScheduleFolderPlaybackSync()
    {
        if (_stopped || _applying || _folderPlaybackTimer is null) return;
        _folderPlaybackTimer.Stop();
        _folderPlaybackTimer.Start();
    }

    void Stop()
    {
        _timer.Stop();
        _folderPlaybackTimer?.Stop();
        lock (_fileGate)
        {
            _stopped = true;
            if (_app.GroupSync.Active || _app.Db.GetValue("sync_initialized") is null || !DirectoryEnabled) return;
            try
            {
                var state = Capture(References());
                state["format"] = 2; state["device"] = _device.DeepClone();
                state["written_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                foreach (var folder in _app.Library.Snapshot.Folders.Where(f => f.Available))
                    try { AtomicWrite(Path.Combine(folder.Root, ".jeekmusic", "sync", Str(_device["id"]) + ".json"), ForWire(state).ToJsonString()); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("sync", "退出时写入同步文件失败", e); }
            }
            catch (Exception e) { Log.Warn("sync", "退出时保存同步数据失败", e); }
        }
    }

    internal static void AtomicWrite(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new System.Text.UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(tmp, path, path + ".prev");
        else File.Move(tmp, path);
    }

    Dictionary<string, string> References()
    {
        lock (_refGate)
        {
            if (_referenceVersion == _app.Library.Snapshot.Version && _referenceRootsVersion == _app.LanSync.RootRevision && _references is not null && _references.TryGetTarget(out var cached)) return cached;
            var refs = new Dictionary<string, string>();
            if (_app.Db.GetValue("sync_references") is { } text)
                foreach (var p in JsonNode.Parse(text)!.AsObject()) refs[p.Key] = Str(p.Value);
            var snapshot = _app.Library.Snapshot;
            var candidates = snapshot.ByKey.Values.Select(t => (t, reference: t.RelativePath.Replace('\\', '/') + (t.CueTrackNo is { } n ? $"#{n:00}" : ""))).ToList();
            var duplicates = candidates.GroupBy(x => x.reference, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (t, reference) in candidates)
                refs[t.TrackKey] = _app.LanSync.Reference(t.FolderId, reference) ?? (duplicates.Contains(reference) ? snapshot.Folder(t.FolderId)!.DisplayName + "/" + reference : reference);
            _referenceVersion = snapshot.Version; _referenceRootsVersion = _app.LanSync.RootRevision; _references = new(refs);
            return refs;
        }
    }

    JsonObject Capture(Dictionary<string, string> refs, HashSet<string>? excludeTrackKeys = null)
    {
        string Reference(string key) => key.StartsWith("foreign:", StringComparison.Ordinal) ? key[8..] : refs.GetValueOrDefault(key, key);
        var state = new JsonObject();
        var s = _app.Settings.Current;
        state["rules"] = new JsonObject { ["updated_at"] = s.RulesUpdatedAt, ["value"] = new JsonObject
        {
            ["artist_separators"] = Strings(s.ArtistSeparators), ["artist_exceptions"] = Strings(s.ArtistExceptions),
            ["infer_from_file_name"] = s.InferFromFileName, ["file_name_format"] = s.FileNameFormat, ["legacy_charset"] = s.LegacyCharset,
        } };
        state["nav"] = new JsonObject { ["updated_at"] = _app.Db.NavUpdatedAt,
            ["items"] = NormalizeNavigation(new JsonArray(_app.Db.NavItems().Select(n => (JsonNode)new JsonObject { ["type"] = n.Type, ["ref"] = n.Ref }).ToArray())) };
        state["playlists"] = new JsonArray(_app.Db.Playlists().Select(p => (JsonNode)new JsonObject
        {
            ["uid"] = p.Uid, ["name"] = p.Name, ["updated_at"] = p.UpdatedAt,
            ["items"] = Strings(_app.Db.PlaylistItems(p.Id)
                .Where(i => i.ForeignRef is not null || excludeTrackKeys is null || !excludeTrackKeys.Contains(i.TrackKey))
                .Select(i => i.ForeignRef ?? Reference(i.TrackKey))),
        }).ToArray());
        state["deleted_playlists"] = new JsonArray(_app.Db.Tombstones("PLAYLIST").Select(d => (JsonNode)new JsonObject { ["uid"] = d.Key, ["deleted_at"] = d.Value }).ToArray());
        var overrides = new JsonObject();
        foreach (var o in _app.Db.TagOverrides().OrderBy(o=>o.TrackKey.StartsWith("foreign:",StringComparison.Ordinal)?0:1))
        {
            if (!o.TrackKey.StartsWith("foreign:", StringComparison.Ordinal) && excludeTrackKeys?.Contains(o.TrackKey) == true) continue;
            var reference = Reference(o.TrackKey);
            if (overrides[reference] is null) overrides[reference] = new JsonObject();
            if(overrides[reference]![o.Dimension] is not { } previous || Number(previous["updated_at"])<=o.UpdatedAt)
                overrides[reference]![o.Dimension] = new JsonObject { ["value"] = o.Value, ["updated_at"] = o.UpdatedAt };
        }
        state["tag_overrides"] = overrides;
        var offsets = new JsonObject();
        foreach (var o in _app.Db.LyricsOffsets().OrderBy(o=>o.TrackKey.StartsWith("foreign:",StringComparison.Ordinal)?0:1))
        {
            if (!o.TrackKey.StartsWith("foreign:", StringComparison.Ordinal) && excludeTrackKeys?.Contains(o.TrackKey) == true) continue;
            var reference=Reference(o.TrackKey);
            if(offsets[reference] is not { } previous || Number(previous["updated_at"])<=o.UpdatedAt)offsets[reference]=new JsonObject { ["offset_ms"]=o.OffsetMs,["updated_at"]=o.UpdatedAt };
        }
        state["lyrics_offsets"] = offsets;
        // Keep references for user data when songs later disappear; the entire library need not be duplicated in SQLite JSON.
        var retained = new JsonObject();
        var keys = _app.Db.AllPlaylistItems().Values.SelectMany(items => items.Select(i => i.TrackKey))
            .Concat(_app.Db.TagOverrides().Select(o => o.TrackKey)).Concat(_app.Db.LyricsOffsets().Select(o => o.TrackKey)).Distinct();
        foreach (var key in keys) if (!key.StartsWith("foreign:", StringComparison.Ordinal) && refs.TryGetValue(key, out var reference)) retained[key] = reference;
        var savedRefs = retained.ToJsonString();
        if (_app.Db.GetValue("sync_references") != savedRefs) _app.Db.SetValue("sync_references", savedRefs);
        return state;
    }

    static JsonArray Strings(IEnumerable<string> values) => new(values.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
    static List<string> ReadStrings(JsonNode? node) => node is JsonArray a ? a.Select(Str).ToList() : [];

    static List<JsonObject> ReadFiles(IEnumerable<LibraryFolder> folders, bool features)
    {
        var result = new List<JsonObject>();
        foreach (var folder in folders.Where(f => f.Available))
        {
            var dir = Path.Combine(folder.Root, ".jeekmusic", "sync");
            try
            {
                var files = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json") : [];
                foreach (var path in files.Where(p => p.EndsWith(".features.json", StringComparison.OrdinalIgnoreCase) == features))
                {
                    try
                    {
                        if (new FileInfo(path).Length > 32_000_000) continue;
                        var text = File.ReadAllText(path);
                        var file = features ? JsonNode.Parse(text) as JsonObject : ParseFile(text);
                        if (file is not null && Number(file["format"]) == 2) result.Add(file);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { Log.Warn("sync", "跳过无法读取的同步文件", e); }
                }
                if (!features && files.All(p => p.EndsWith(".features.json", StringComparison.OrdinalIgnoreCase)))
                {
                    var legacy = Path.Combine(folder.Root, ".jeekmusic", "backup.json");
                    if (File.Exists(legacy) && ParseLegacy(File.ReadAllText(legacy)) is { } old) result.Add(old);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { Log.Warn("sync", "读取同步目录失败", e); }
        }
        return result;
    }

    public async Task Synchronize(bool directory = true, JsonObject? incoming = null, JsonObject? incomingFeatures = null, CancellationToken cancel = default, Action<Action>? authorizedCommit = null)
    {
        if (_stopped) return;
        if (_app.GroupSync.Active)
        {
            if(incoming is not null)throw new GroupSyncException("upgrade_required");
            await Task.Run(_app.GroupSync.CaptureLocal, cancel);
            if (!_stopped)
            {
                Status = L.F($"上次同步 {DateTime.Now:HH:mm:ss}");
                Changed?.Invoke();
            }
            return;
        }
        if (_running && incoming is null) { _again = true; return; }
        await _mergeGate.WaitAsync(cancel);
        BeginSyncActivity();
        _running = true;
        directory &= DirectoryEnabled;
        try
        {
            var folders = _app.Library.Snapshot.Folders.ToList();
            if (folders.Count == 0 && directory) return;
            var files = await Task.Run(() => (directory ? ReadFiles(folders, false).Concat(_app.LanSync.Incoming(false)) : incoming is null ? [] : new[] { incoming }).ToList());
            cancel.ThrowIfCancellationRequested();
            if (_stopped) return;
            if(_app.GroupSync.Active)
            {
                if(incoming is not null)throw new GroupSyncException("upgrade_required");
                await Task.Run(_app.GroupSync.CaptureLocal, cancel);
                if (!_stopped)
                {
                    Status = L.F($"上次同步 {DateTime.Now:HH:mm:ss}");
                    Changed?.Invoke();
                }
                return;
            }
            _devices = LatestPerDevice(files, Str(_device["id"]));
            var refs = References();
            var reverse = refs.Where(p => _app.Library.Snapshot.ByKey.ContainsKey(p.Key)).GroupBy(p => p.Value.ToLowerInvariant()).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First().Key);
            var matcher = new BackupRefs.Matcher(reverse);
            var lanRefs = _app.Library.Snapshot.ByKey.Values.Select(t => (t.TrackKey, Ref: _app.LanSync.Reference(t.FolderId, t.RelativePath + (t.CueTrackNo is { } no ? $"#{no:00}" : ""))))
                .Where(p => p.Ref != null).ToDictionary(p => p.Ref!.ToLowerInvariant(), p => p.TrackKey);
            var legacyRefs = _app.Library.Snapshot.ByKey.Values.SelectMany(t =>
            {
                var relative = (t.RelativePath.Replace('\\', '/') + (t.CueTrackNo is { } n ? $"#{n:00}" : "")).ToLowerInvariant();
                return new[] { (Ref: relative, t.TrackKey), (Ref: (_app.Library.Snapshot.Folder(t.FolderId)!.DisplayName + "/" + relative).ToLowerInvariant(), t.TrackKey) };
            }).GroupBy(p => p.Ref).Where(g => g.Select(p => p.TrackKey).Distinct().Count() == 1).ToDictionary(g => g.Key, g => g.First().TrackKey);
            string? Match(string reference) => reference.StartsWith("root:", StringComparison.OrdinalIgnoreCase)
                ? lanRefs.GetValueOrDefault(reference.ToLowerInvariant()) : legacyRefs.GetValueOrDefault(reference.Replace('\\', '/').ToLowerInvariant()) ?? matcher.Match(reference.Replace('\\', '/').ToLowerInvariant());
            string Canonical(string r) => Match(r) is { } key ? refs[key] : r;
            files = files.Select(f => NormalizeReferences(f, Canonical)).ToList();
            var local = NormalizeReferences(Capture(refs), Canonical);
            if (_app.Db.GetValue("sync_initialized") is null &&
                !_app.Db.Playlists().Any() && !_app.Db.NavItems().Any(n => n.Type == "ARTIST") &&
                !_app.Db.TagOverrides().Any() && !_app.Db.LyricsOffsets().Any() &&
                _devices.Count > 0)
            {
                if (_restoreDeclined || _app.Args.Contains("--background")) return;
                if (!await Dialogs.Confirm(_shell.Main, L.T("发现同步数据"), L.T("音乐文件夹中发现其他设备的用户数据。现在合并播放列表、固定艺术家、标签修正和歌词偏移？"), L.T("合并"))) { _restoreDeclined = true; return; }
                if (_stopped) return;
                local = NormalizeReferences(Capture(References()), Canonical); // 对话框打开期间本机仍可能有改动。
            }
            _app.Db.SetValue("sync_initialized", "1");
            var merged = Merge(local, files, Str(_device["id"]), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            _applying = true;
            try { if (authorizedCommit is null) Apply(merged, Match); else authorizedCommit(() => Apply(merged, Match)); }
            finally { _applying = false; }
            var state = Capture(refs);
            var content = state.ToJsonString();
            state["format"] = 2; state["device"] = _device.DeepClone(); state["written_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            int written = 0;
            foreach (var folder in (directory ? folders : []).Where(f => f.Available))
            {
                var path = Path.Combine(folder.Root, ".jeekmusic", "sync", Str(_device["id"]) + ".json");
                if (_lastWritten.GetValueOrDefault(path) == content && File.Exists(path)) continue;
                try
                {
                    var json = ForWire(state).ToJsonString();
                    await Task.Run(() => { lock (_fileGate) { if (!_stopped && !_app.GroupSync.Active) AtomicWrite(path, json); } });
                    if (_stopped) return;
                    _lastWritten[path] = content; written++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("sync", "写入同步文件失败", e); }
            }
            await ShareFeatures(directory ? folders : [], refs, Match, incomingFeatures, cancel, authorizedCommit);
            if(incoming?["vocal_languages"] is JsonObject languages) {
                var languageChanged=false;
                void ImportLanguages() { languageChanged=_app.Db.ImportLanguages(languages,Match); }
                if(authorizedCommit is null) ImportLanguages(); else authorizedCommit(ImportLanguages);
                if(languageChanged) await _app.Library.RefreshAsync();
            }
            if (_stopped) return;
            Status = L.F($"上次同步 {DateTime.Now:HH:mm:ss}；发现 {_devices.Count} 台设备");
            Changed?.Invoke();
            if (merged.Changes.Count > 0)
            {
                _app.Playlists.Invalidate();
                if (merged.Changes.Any(c => c.Kind == "rules")) await _app.Library.ApplyRulesAsync();
                AnalysisFeature.Current.Invalidate();
                foreach (var group in merged.Changes.GroupBy(c => c.DeviceName)) _shell.Main.ViewModel.ShowToast(L.F($"已同步来自「{group.Key}」的 {group.Count()} 项改动"));
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            if (incoming is not null) { Log.Warn("sync", "Remote data exchange refused"); Status = L.T("同步失败"); Changed?.Invoke(); throw; }
            Log.Error("sync", "同步失败", e); Status = L.T("同步失败：") + e.Message; Changed?.Invoke();
        }
        finally { _running = false; _mergeGate.Release(); EndSyncActivity(); if (_again) { _again = false; Schedule(); } }
    }

    void Apply(MergeResult result, Func<string, string?> match, bool prune = true, HashSet<string>? preserveLocalPlaylistTracks = null)
    {
        var state = result.State; var db = _app.Db;
        db.InTransaction(() =>
        {
            foreach (var old in result.Replaced) db.AddSyncHistory("PLAYLIST", Str(old.Old["uid"]), old.Old.ToJsonString(), old.DeviceName);
            var existing = db.Playlists().ToDictionary(p => p.Uid);
            foreach (var p in Objects(state["playlists"]))
            {
                var uid = Str(p["uid"]); var stamp = Number(p["updated_at"]);
                var id = existing.TryGetValue(uid, out var mine) ? mine.Id : db.CreatePlaylist(Str(p["name"]), uid, stamp);
                var currentItems = db.PlaylistItems(id);
                var items = ReadStrings(p["items"]).Select(r => match(r) is { } key ? (key, (string?)null) : ("foreign:" + r, (string?)r)).ToList();
                if (preserveLocalPlaylistTracks is { Count: > 0 })
                {
                    foreach (var localItem in currentItems)
                    {
                        if (localItem.ForeignRef is null && preserveLocalPlaylistTracks.Contains(localItem.TrackKey) && !items.Any(x => x.Item1 == localItem.TrackKey && x.Item2 is null))
                            items.Add((localItem.TrackKey, null));
                    }
                }
                if (mine is null || mine.UpdatedAt != stamp || !currentItems.Select(i => (i.TrackKey, i.ForeignRef)).SequenceEqual(items))
                    db.SetPlaylistItems(id, items, stamp, Str(p["name"]));
            }
            foreach (var tombstone in Objects(state["deleted_playlists"]))
            {
                var uid = Str(tombstone["uid"]); var at = Number(tombstone["deleted_at"]);
                if (existing.TryGetValue(uid, out var p) && p.UpdatedAt <= at) db.DeletePlaylist(p.Id, at);
                db.AddTombstone("PLAYLIST", uid, at);
            }
            var oldTags = db.TagOverrides().ToDictionary(o => (o.TrackKey, o.Dimension));
            if (state["tag_overrides"] is JsonObject tags)
                foreach (var item in tags)
                    foreach (var dim in item.Value!.AsObject())
                    {
                        var key = match(item.Key) ?? "foreign:" + item.Key;
                        var row = new TagOverride(key, dim.Key, dim.Value?["value"]?.GetValue<string>(), Number(dim.Value?["updated_at"]));
                        if (oldTags.GetValueOrDefault((key, dim.Key)) != row) db.SetTagOverride(key, dim.Key, row.Value, row.UpdatedAt);
                    }
            var oldOffsets = db.LyricsOffsets().ToDictionary(o => o.TrackKey);
            if (state["lyrics_offsets"] is JsonObject offsets)
                foreach (var item in offsets)
                {
                    var key = match(item.Key) ?? "foreign:" + item.Key;
                    var value = Number(item.Value?["offset_ms"]);
                    if (value is < int.MinValue or > int.MaxValue) continue;
                    var row = new LyricsOffset(key, (int)value, Number(item.Value?["updated_at"]));
                    var previous = oldOffsets.GetValueOrDefault(key);
                    if (previous != row) db.SetLyricsOffset(key, row.OffsetMs, row.UpdatedAt);
                    if (previous?.OffsetMs != value && _app.Library.ByKey(key) is { } t) _app.Lyrics.Invalidate(t);
                }
            foreach (var key in oldTags.Keys.Select(k => k.TrackKey).Concat(oldOffsets.Keys).Distinct()
                .Where(k => k.StartsWith("foreign:", StringComparison.Ordinal) && match(k[8..]) is not null))
            {
                db.Exec("DELETE FROM tag_override WHERE track_key = $k", null, ("$k", key));
                db.Exec("DELETE FROM lyrics_offset WHERE track_key = $k", null, ("$k", key));
            }
            if (state["nav"] is { } nav && Number(nav["updated_at"]) > db.NavUpdatedAt)
                db.SetNavItems(Objects(NormalizeNavigation(nav["items"])).Select(n => new NavItem(Str(n["type"]), n["ref"]?.GetValue<string>())).ToList(), Number(nav["updated_at"]));
            if (state["rules"] is { } rules && Number(rules["updated_at"]) > _app.Settings.Current.RulesUpdatedAt)
            {
                var s = _app.Settings.Current; var r = rules["value"]!;
                s.ArtistSeparators = ReadStrings(r["artist_separators"]); s.ArtistExceptions = ReadStrings(r["artist_exceptions"]);
                s.InferFromFileName = r["infer_from_file_name"]?.GetValue<bool>() ?? true;
                s.FileNameFormat = Str(r["file_name_format"]); s.LegacyCharset = r["legacy_charset"]?.GetValue<string>();
                s.RulesUpdatedAt = Number(rules["updated_at"]); _app.Settings.Save("sync-rules");
            }
            if(prune)db.PruneSyncData();
        });
    }

    async Task ShareFeatures(List<LibraryFolder> folders, Dictionary<string, string> refs, Func<string, string?> match, JsonObject? incoming = null, CancellationToken cancel = default, Action<Action>? authorizedCommit = null)
    {
        if(folders.Count==0 && incoming is null) return;
        var files = await Task.Run(() => ReadFiles(folders, true).Concat(incoming is null ? _app.LanSync.Incoming(true) : new[] { incoming }).ToList());
        cancel.ThrowIfCancellationRequested();
        if (_stopped) return;
        bool imported = false;
        foreach (var file in files)
        {
            if (Number(file["analyzer_version"]) != AnalysisFeature.AnalyzerVersion || file["items"] is not JsonObject items) continue;
            foreach (var item in items)
            {
                if (match(item.Key) is not { } key || _app.Library.ByKey(key) is not { } t || item.Value is not JsonObject data) continue;
                if (!CacheTrackMatches(t, Number(data["size"]), Number(data["duration_ms"]), t.StartMs ?? 0L)) continue;
                if (_app.Db.Features(key) is { Failed: false } old && old.AnalyzerVersion == AnalysisFeature.AnalyzerVersion && old.Signature == AnalysisFeature.Signature(t) && FeaturesData.Parse(old.Data)?.CurrentComplete == true) continue;
                if (data["features"] is not { } features || FeaturesData.Parse(features.ToJsonString())?.CurrentComplete != true) continue;
                void SaveFeature() => _app.Db.SaveFeatures(new FeaturesRow(key, AnalysisFeature.Signature(t), AnalysisFeature.AnalyzerVersion, features.ToJsonString(), false));
                if (authorizedCommit is null) SaveFeature(); else authorizedCommit(SaveFeature);
                imported = true;
            }
        }
        if (imported) AnalysisFeature.Current.Invalidate();
        if(folders.Count==0) return;
        var output = new JsonObject();
        foreach (var row in _app.Db.AllFeatures().Where(r => !r.Failed && r.AnalyzerVersion == AnalysisFeature.AnalyzerVersion))
            if (refs.TryGetValue(row.TrackKey, out var reference) && _app.Library.ByKey(row.TrackKey) is { } t && row.Signature == AnalysisFeature.Signature(t) && row.Data is not null && FeaturesData.Parse(row.Data)?.CurrentComplete == true)
                output[reference] = new JsonObject { ["size"] = t.Size, ["duration_ms"] = t.DurationMs, ["features"] = JsonNode.Parse(row.Data) };
        var text = new JsonObject { ["format"] = 2, ["analyzer_version"] = AnalysisFeature.AnalyzerVersion, ["items"] = output }.ToJsonString();
        foreach (var folder in folders.Where(f => f.Available))
        {
            var path = Path.Combine(folder.Root, ".jeekmusic", "sync", Str(_device["id"]) + ".features.json");
            if (_lastFeatures.GetValueOrDefault(path) == text && File.Exists(path)) continue;
            try
            {
                await Task.Run(() => { lock (_fileGate) { if (!_stopped) AtomicWrite(path, text); } });
                if (_stopped) return;
                _lastFeatures[path] = text;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("sync", "写入分析结果失败", e); }
        }
    }

    internal async Task<JsonObject> LanExchange(JsonObject incoming, JsonObject? features, bool includeFeatures = true, CancellationToken cancel = default, Action<Action>? authorizedCommit = null)
    {
        _app.Db.SetValue("sync_initialized", "1");
        await Synchronize(false, incoming, features, cancel, authorizedCommit);
        cancel.ThrowIfCancellationRequested();
        var refs = References();
        var lan = _app.Library.Snapshot.ByKey.Values.ToDictionary(t => t.TrackKey,
            t => _app.LanSync.Reference(t.FolderId, t.RelativePath + (t.CueTrackNo is { } n ? $"#{n:00}" : "")) ?? refs.GetValueOrDefault(t.TrackKey, t.TrackKey));
        var state = Capture(lan);
        state["format"] = 2; state["device"] = _device.DeepClone(); state["written_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var items = new JsonObject();
        foreach (var f in (includeFeatures ? _app.Db.AllFeatures() : []).Where(f => !f.Failed && f.AnalyzerVersion == AnalysisFeature.AnalyzerVersion))
            if (_app.Library.ByKey(f.TrackKey) is { } t && f.Signature == AnalysisFeature.Signature(t) && f.Data is not null)
                items[lan[t.TrackKey]] = new JsonObject { ["size"] = t.Size, ["duration_ms"] = t.DurationMs, ["features"] = JsonNode.Parse(f.Data) };
        _app.Db.SetValue("sync_initialized", "1"); // Pairing explicitly authorizes the normal merge.
        var wire=ForWire(state);
        wire["vocal_languages"]=_app.Db.ExportLanguages(lan);
        return new JsonObject { ["state"] = wire, ["features"] = includeFeatures ? new JsonObject { ["format"] = 2, ["analyzer_version"] = AnalysisFeature.AnalyzerVersion, ["items"] = items } : null };
    }

    bool DirectoryEnabled => _app.Db.GetValue("legacy_directory_sync") != "0";
    Control BuildSettings(SettingsContext c)
    {
        var panel = Page();
        var groupView = GroupSyncSettings.CreateView(c, panel);
        var lanView = LanSyncSettings.CreateView(c, panel);

        // ── 1. 同步总览与本机 ──
        var name = new TextBox { Text = Str(_device["name"]), Width = 240 };
        name.LostFocus += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(name.Text))
            {
                _device["name"] = name.Text.Trim();
                File.WriteAllText(AppPaths.Device, _device.ToJsonString());
                _app.GroupSync.UpdateSelfDirectoryEntry();
                _lastWritten.Clear();
                Schedule();
            }
        };
        var status = Note(Status);
        void Update() => Dispatcher.UIThread.Post(() => status.Text = Status);
        Changed += Update;
        panel.DetachedFromVisualTree += (_, _) => Changed -= Update;

        var overviewCard = Card(
            L.T("同步总览与本机"),
            L.T("接入同一 Mesh 后，全网设备共享设备与同步目录列表；文件夹按名称匹配、各设备自选本地路径，指定路径即自动互相同步，同时自动同步歌单、标签、歌词偏移、封面与学习数据。"),
            SubCard(
                lanView.ServiceStatusHeader,
                groupView.StatusText,
                status,
                lanView.ServiceProblemText,
                groupView.ErrorText),
            lanView.EnabledSwitch,
            FieldRow(L.T("本机名称"), name),
            ActionRow(
                groupView.SyncAllButton,
                !_app.GroupSync.Active ? SettingsWindow.Action(L.T("立即同步"), () => _ = Synchronize()) : null,
                SettingsWindow.Action(L.T("同步冲突"), () => new SyncConflictsWindow(c.App).Show(c.Window))));
        panel.Children.Add(overviewCard);

        // ── 2. 设备配对 ──
        var pairingCard = Card(
            L.T("设备配对"),
            L.T("配对任意一台设备即可加入同一 Mesh 网络，自动同步设备与目录列表；凭证长期有效，可随时在下方设备列表彻底移除并吊销。"),
            lanView.PairingSubCard,
            groupView.PairSubCard);
        panel.Children.Add(pairingCard);

        // ── 3. Mesh 网络设备 ──
        var devicesChildren = new List<Control?>();
        if (groupView.BulkCleanupButton is not null)
            devicesChildren.Add(ActionRow(groupView.BulkCleanupButton));
        foreach (var card in groupView.PeerCards) devicesChildren.Add(card);
        panel.Children.Add(Card(
            L.T("Mesh 网络设备"),
            L.T("展示全网所有设备（含本机、Windows 电脑与 Android 手机）及各设备已绑定的同步目录；同名设备通过设备 ID 与最近活跃时间区分。移除并吊销会向全网同步吊销记录，防止旧设备复活。"),
            devicesChildren.ToArray()));

        // ── 4. 同步目录列表 ──
        var collectionContent = CollectionSyncSettings.BuildContent(c, panel);
        panel.Children.Add(Card(
            L.T("同步目录列表"),
            L.T("全网按目录名共享同步目录，每台设备可独立指定、更改或清除本机路径，指定后自动互相同步；当全网无设备绑定某目录名时自动隐藏。本地路径绝不跨设备泄露。"),
            collectionContent));

        // ── 5. 30 天内被覆盖的播放列表（按需显示） ──
        var playlistHistory = c.App.Db.SyncHistory().Where(h => h.kind == "PLAYLIST").ToList();
        if (playlistHistory.Count > 0)
        {
            var historyList = new StackPanel { Spacing = 6 };
            foreach (var history in playlistHistory)
            {
                var old = JsonNode.Parse(history.content)!.AsObject();
                historyList.Children.Add(SettingsWindow.Action(L.F($"恢复「{Str(old["name"])}」 ({DateTimeOffset.FromUnixTimeMilliseconds(history.replacedAt):g})"), () =>
                {
                    var refs = References();
                    var matcher = new BackupRefs.Matcher(refs.GroupBy(x => x.Value.ToLowerInvariant()).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First().Key));
                    var uid = Str(old["uid"]); var p = c.App.Db.Playlists().FirstOrDefault(x => x.Uid == uid);
                    var id = p?.Id ?? c.App.Db.CreatePlaylist(Str(old["name"]), uid);
                    c.App.Db.SetPlaylistItems(id, ReadStrings(old["items"]).Select(r => matcher.Match(r.ToLowerInvariant()) is { } key ? (key, (string?)null) : ("foreign:" + r, (string?)r)).ToList(), name: Str(old["name"]));
                    c.App.Playlists.Invalidate();
                }));
            }
            panel.Children.Add(Card(L.T("30 天内被覆盖的播放列表"), null, historyList));
        }

        // ── 6. 高级网络与维护（默认折叠，减少视觉干扰） ──
        panel.Children.Add(new TextBlock { Text = L.T("高级与维护"), Classes = { "settings-section-label" } });
        panel.Children.Add(lanView.ExternalAddressExpander);
        panel.Children.Add(lanView.NetworkDiagnosticsExpander);
        panel.Children.Add(lanView.FileBackupsExpander);

        if (!_app.GroupSync.Active)
        {
            var legacyContent = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    Note(L.T("主动 LAN 直接合并数据库用户数据，不经过每设备 inbox。目录同步是独立兼容适配器；关闭不删除旧文件，也不影响 LAN。布局、播放位置、输出设备、路径与凭证始终留在本机。")),
                    Toggle(L.T("目录同步兼容（Syncthing / format 2）"), DirectoryEnabled, enabled => { _app.Db.SetValue("legacy_directory_sync", enabled ? "1" : "0"); Schedule(); }),
                },
            };
            foreach (var file in _devices)
                legacyContent.Children.Add(Note(Str(file["device"]?["name"]) + " — " + DateTimeOffset.FromUnixTimeMilliseconds(Number(file["written_at"])).ToLocalTime().ToString("g")));
            panel.Children.Add(CollapsibleCard(
                L.T("目录同步兼容（旧版）"),
                L.T("用于与 Syncthing / format 2 目录同步兼容"),
                legacyContent));
        }

        return panel;
    }
}
