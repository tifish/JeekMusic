using System.Globalization;
using Avalonia.Threading;
using JeekMusic.Core.Queue;
using JeekMusic.Library;

namespace JeekMusic.Playback;

/// <summary>
/// 断点续播（需求 P-7，设计 §7.6）：队列存 queue_item 表，当前位置、进度、循环、随机、来源存 kv 表。
/// 队列变化时防抖 1 秒写入；播放中每 10 秒写一次进度；暂停、退出时也写。
/// </summary>
public sealed class QueuePersistence : IDisposable
{
    readonly LibraryDb _db;
    readonly PlayerService _player;
    readonly DispatcherTimer _debounce;
    readonly DispatcherTimer _progress;
    readonly Action _onQueueChanged;
    readonly Action _onStateChanged;
    readonly Action _onModeChanged;
    readonly Action<Track?> _onTrackChanged;
    readonly Action _onSeeked;
    readonly Action _onBeforePlaybackChange;
    bool _restoring;
    bool _disposed;

    /// <summary>某个文件夹的播放曲目或位置在离散节点发生变化（切歌、seek、暂停、切源），供 Mesh 同步节流捕获。</summary>
    public event Action? FolderPlaybackChanged;

    public QueuePersistence(LibraryDb db, PlayerService player)
    {
        _db = db;
        _player = player;
        _debounce = UiTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, () => { _debounce!.Stop(); if (!_disposed) SaveQueue(); });
        _progress = UiTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Background, () => { if (!_disposed) SavePosition(notifySync: false); });
        _onQueueChanged = () => { if (_disposed) return; _debounce.Stop(); _debounce.Start(); };
        _onStateChanged = () =>
        {
            if (_disposed) return;
            if (player.IsPlaying) { if (!_progress.IsEnabled) _progress.Start(); }
            else { _progress.Stop(); SavePosition(notifySync: true); }
        };
        _onModeChanged = () => { if (!_disposed) SaveModes(); };
        _onTrackChanged = _ => { if (!_disposed && !_restoring) SaveFolderPlayback(notifySync: true); };
        _onSeeked = () => { if (!_disposed && !_restoring) SavePosition(notifySync: true); };
        _onBeforePlaybackChange = () => { if (!_disposed && !_restoring) SaveFolderPlayback(notifySync: true); };
        player.Queue.Changed += _onQueueChanged;
        player.StateChanged += _onStateChanged;
        player.ModeChanged += _onModeChanged;
        player.TrackChanged += _onTrackChanged;
        player.Seeked += _onSeeked;
        player.BeforePlaybackChange += _onBeforePlaybackChange;
        RestoreModes();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _player.Queue.Changed -= _onQueueChanged;
        _player.StateChanged -= _onStateChanged;
        _player.ModeChanged -= _onModeChanged;
        _player.TrackChanged -= _onTrackChanged;
        _player.Seeked -= _onSeeked;
        _player.BeforePlaybackChange -= _onBeforePlaybackChange;
        _debounce.Stop();
        _progress.Stop();
    }

    public void SaveQueue()
    {
        var q = _player.Queue;
        var rows = q.Items.Select(e => _player.TrackKeyOf(e.TrackId) is { } key ? new QueueItemRow(key, e.Manual) : null).ToList();
        // 找不到 key 的条目（不应该发生）跳过，当前位置相应调整
        var index = q.CurrentIndex - rows.Take(Math.Max(0, q.CurrentIndex)).Count(r => r is null);
        _db.SetQueueItems(rows.Where(r => r is not null).ToList()!);
        _db.SetValue("queue_index", index.ToString(CultureInfo.InvariantCulture));
        var anchor = q.SourceAnchorIndex;
        if (anchor >= 0) anchor = rows[anchor] is null ? -1 : anchor - rows.Take(anchor).Count(r => r is null);
        _db.SetValue("queue_source_anchor", anchor.ToString(CultureInfo.InvariantCulture));
        _db.SetValue("queue_shuffle", q.Shuffle ? "1" : "0");
        _db.SetValue("queue_repeat", q.Repeat.ToString());
        _db.SetValue("queue_context", q.Context?.Source.Encode());
        _db.SetValue("queue_context_title", q.Context?.Title);
        SavePosition(notifySync: false);
    }

    public void SaveModes()
    {
        var q = _player.Queue;
        _db.SetValue("queue_shuffle", q.Shuffle ? "1" : "0");
        _db.SetValue("queue_repeat", q.Repeat.ToString());
    }

    public void SavePosition() => SavePosition(notifySync: false);

    void SavePosition(bool notifySync)
    {
        _db.SetValue("queue_position_ms", ((long)_player.Position.TotalMilliseconds).ToString(CultureInfo.InvariantCulture));
        SaveFolderPlayback(notifySync);
    }

    public void SaveFolderPlayback(bool notifySync = false)
    {
        if (_restoring) return;
        if (_player.Queue.Context?.Source is not QueueSource.Folder folder) return;
        if (_player.Queue.Current is not { Manual: false } entry) return;
        if (_player.CurrentTrack is not { } track || track.Id != entry.TrackId) return;
        if (track.FolderId != folder.FolderId) return;
        var normFolderDir = LibraryDb.NormalizeFolderDir(folder.Dir);
        var normTrackDir = LibraryDb.NormalizeFolderDir(track.Dir);
        if (normFolderDir.Length > 0 && !normTrackDir.StartsWith(normFolderDir, StringComparison.OrdinalIgnoreCase)) return;

        var posMs = Math.Max(0L, (long)_player.Position.TotalMilliseconds);
        var existing = _db.GetFolderPlayback(folder.FolderId, normFolderDir);
        if (existing is not null && existing.TrackKey == track.TrackKey && existing.PositionMs == posMs) return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var updatedAt = existing is null ? now : Math.Max(now, existing.UpdatedAt + 1);
        _db.SetFolderPlayback(folder.FolderId, normFolderDir, track.TrackKey, posMs, updatedAt);
        if (notifySync) FolderPlaybackChanged?.Invoke();
    }

    /// <summary>解析文件夹上次播放的曲目索引与位置；若无记录或曲目已删/不在当前列表中则返回 null 以平滑回退。</summary>
    public (int Index, TimeSpan Position)? ResolveFolderResume(QueueSource.Folder folder, IReadOnlyList<Track> tracks)
    {
        if (tracks.Count == 0) return null;
        var saved = _db.GetFolderPlayback(folder.FolderId, folder.Dir);
        if (saved is null || string.IsNullOrEmpty(saved.TrackKey)) return null;
        var index = -1;
        for (var i = 0; i < tracks.Count; i++)
        {
            if (tracks[i].TrackKey == saved.TrackKey) { index = i; break; }
        }
        if (index < 0) return null;
        var durationMs = tracks[index].DurationMs;
        var maxMs = durationMs > 1000 ? durationMs - 1000 : 0;
        var clampedMs = Math.Clamp(saved.PositionMs, 0, maxMs);
        return (index, TimeSpan.FromMilliseconds(clampedMs));
    }

    public void RestoreModes()
    {
        var shuffleValue = _db.GetValue("queue_shuffle");
        var repeatValue = _db.GetValue("queue_repeat");
        if (shuffleValue is null && repeatValue is null) return;
        _player.RestoreModes(shuffleValue == "1", Enum.TryParse<RepeatMode>(repeatValue, out var r) ? r : RepeatMode.Off);
    }

    /// <summary>启动时恢复（曲库快照已经有了之后）。保存的条目在曲库里找不到的跳过。</summary>
    public void Restore(LibrarySnapshot snapshot)
    {
        var shuffle = _db.GetValue("queue_shuffle") == "1";
        var repeat = Enum.TryParse<RepeatMode>(_db.GetValue("queue_repeat"), out var r) ? r : RepeatMode.Off;
        var rows = _db.QueueItems();
        if (rows.Count == 0) { RestoreModes(); return; }
        var index = int.TryParse(_db.GetValue("queue_index"), out var i) ? i : 0;
        var entries = new List<QueueEntry>();
        var newIndex = 0;
        var anchor = int.TryParse(_db.GetValue("queue_source_anchor"), out var a) ? a : -1;
        var newAnchor = -1;
        for (var k = 0; k < rows.Count; k++)
        {
            if (k == index) newIndex = entries.Count;
            if (k == anchor && snapshot.ByKey.ContainsKey(rows[k].TrackKey)) newAnchor = entries.Count;
            if (snapshot.ByKey.TryGetValue(rows[k].TrackKey, out var t)) entries.Add(new QueueEntry(t.Id, rows[k].Manual));
        }
        if (entries.Count == 0) { RestoreModes(); return; }
        var context = QueueSource.Decode(_db.GetValue("queue_context")) is { } source ? new QueueContext(source, _db.GetValue("queue_context_title") ?? "") : null;
        var position = long.TryParse(_db.GetValue("queue_position_ms"), out var ms) ? TimeSpan.FromMilliseconds(ms) : TimeSpan.Zero;
        _restoring = true;
        try { _player.Restore(entries, Math.Min(newIndex, entries.Count - 1), shuffle, repeat, context, position, newAnchor); }
        finally { _restoring = false; }
    }
}
