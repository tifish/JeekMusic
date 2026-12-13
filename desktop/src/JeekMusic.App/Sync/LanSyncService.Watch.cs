using System.Text.Json.Nodes;

namespace JeekMusic.Sync;

public sealed partial class LanSyncService
{
    string _watchEpoch = "";
    readonly Dictionary<long, long> _folderChanges = new();
    string _watchReason = "startup";
    long _watchEvents;
    bool _watchStateLoaded;
    long _watchPersistGen;
    readonly Lock _watchFileGate = new();
    LanManifestCache _manifestCache => _app.Library.FileIndex;

    string WatchStatePath => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_configPath))!, "lan-watch-state.json");

    void EnsureWatchStateLoadedLocked()
    {
        if (_watchStateLoaded) return;
        _watchStateLoaded = true;
        try
        {
            if (File.Exists(WatchStatePath) && JsonNode.Parse(File.ReadAllText(WatchStatePath)) is JsonObject saved)
            {
                var savedEpoch = saved["epoch"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(savedEpoch) && savedEpoch.Length <= 64)
                    _watchEpoch = savedEpoch;
                if (saved["folders"] is JsonObject folders)
                {
                    foreach (var (k, v) in folders)
                    {
                        if (long.TryParse(k, out var folderId) && v is JsonValue val && val.TryGetValue<long>(out var rev))
                            _folderChanges[folderId] = rev;
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // Fall back to fresh persistent epoch.
        }

        if (string.IsNullOrWhiteSpace(_watchEpoch))
        {
            _watchEpoch = Guid.NewGuid().ToString("N");
            PersistWatchStateLocked();
        }
    }

    void PersistWatchStateLocked()
    {
        var folders = new JsonObject();
        foreach (var (folderId, rev) in _folderChanges)
            folders[folderId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = rev;
        var obj = new JsonObject
        {
            ["epoch"] = _watchEpoch,
            ["folders"] = folders,
        };
        var json = obj.ToJsonString();
        var gen = Interlocked.Increment(ref _watchPersistGen);
        var target = WatchStatePath;
        _ = Task.Run(() =>
        {
            lock (_watchFileGate)
            {
                if (Volatile.Read(ref _watchPersistGen) != gen) return;
                try { SyncFeature.AtomicWrite(target, json); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Best-effort persistence; in-memory counter remains monotonic.
                }
            }
        });
    }

    void OnFileMetadataChanged(long folder)
    {
        lock (_gate)
        {
            EnsureWatchStateLoadedLocked();
            _folderChanges[folder] = _folderChanges.GetValueOrDefault(folder) + 1;
            PersistWatchStateLocked();
        }
    }

    void OnFileDirectoriesChanged(long folder, IReadOnlyCollection<string> directories) =>
        FilesChanged(folder, "directory_change_or_overflow");

    void OnFileWatcherFailed(long folder) => FilesChanged(folder, "watch_unavailable");

    void FilesChanged(long folder, string reason)
    {
        lock (_gate)
        {
            EnsureWatchStateLoadedLocked();
            _folderChanges[folder] = _folderChanges.GetValueOrDefault(folder) + 1;
            _watchReason = reason;
            _watchEvents++;
            PersistWatchStateLocked();
        }
    }

    string WatchRevision(string root)
    {
        lock (_gate)
        {
            EnsureWatchStateLoadedLocked();
            var folder = Roots[root]?["folderId"]?.GetValue<long>() ?? 0;
            return _watchEpoch + ":" + _folderChanges.GetValueOrDefault(folder) + ":" + RootRevision;
        }
    }

    JsonObject WatchDiagnostics()
    {
        lock (_gate)
        {
            EnsureWatchStateLoadedLocked();
            return new()
            {
                ["source"] = "library_folder_watcher",
                ["epoch"] = _watchEpoch,
                ["persistent"] = true,
                ["events"] = _watchEvents,
                ["lastTrigger"] = _watchReason,
                ["debounceMs"] = 2000,
                ["remotePollSeconds"] = 30,
                ["fallbackSeconds"] = 900,
                ["connectionMode"] = "bounded_authenticated_poll",
            };
        }
    }
}
