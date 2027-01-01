using JeekMusic.Infrastructure;
using JeekTools.Update;

namespace JeekMusic.Update;

public enum AutoUpdatePhase
{
    Idle,
    Checking,
    Available,
    Downloading,
    ReadyPendingIdle,
    ReadyManualOnly,
    Applying,
    UpToDate,
    Failed,
}

public enum ManualUpdateOutcome
{
    UpToDate,
    Applied,
    AlreadyApplying,
    NotWritable,
    Failed,
}

public sealed record ManualUpdateResult(
    ManualUpdateOutcome Outcome,
    UpdateInfo? Update = null,
    string? ErrorMessage = null);

public sealed record AutoUpdateSnapshot(
    AutoUpdatePhase Phase,
    UpdateInfo? Update,
    int? ReadyVersion,
    string? ReadyVersionName,
    string? ReadySourceName,
    UpdateDownloadProgress? Progress,
    bool WaitingForPlayback,
    bool WaitingForSync,
    string? ErrorMessage,
    bool IsManual,
    bool AutoDownloadEnabled);

/// <summary>
/// 桌面端自动更新与手动一步到位更新协调器：
/// - 默认后台自动下载新版本（支持缓存复用、防重复下载、失败指数退避重试）；
/// - 下载完成后在未播放且未同步（带防抖）时自动应用更新；
/// - 设置关闭自动下载后，停止后台自动下载与自动重启，但保留缓存供手动更新复用；
/// - 手动检查更新时一步完成检查、下载/复用与应用重启，无需二次确认。
/// </summary>
public sealed class AutoUpdateCoordinator : IDisposable
{
    sealed record StagedUpdate(UpdateInfo Info, string ExePath, string SourceName);

    static readonly TimeSpan DefaultIdleDebounce = TimeSpan.FromSeconds(5);
    static readonly TimeSpan DefaultIdlePollInterval = TimeSpan.FromSeconds(5);
    static readonly TimeSpan[] DefaultRetryBackoff =
    [
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(60),
    ];

    readonly Func<bool> _isAutoDownloadEnabled;
    readonly Func<bool> _isAppDirWritable;
    readonly Func<bool> _isPlaying;
    readonly Func<bool> _isSyncing;
    readonly Func<bool, CancellationToken, Task<UpdateInfo?>> _checkAsync;
    readonly Func<UpdateInfo, IProgress<UpdateDownloadProgress>?, CancellationToken, Task<(string ExePath, string SourceName, UpdateInfo EffectiveInfo)>> _downloadAsync;
    readonly Func<UpdateInfo, (string ExePath, string SourceName)?> _tryGetStaged;
    readonly Action<string> _applyUpdate;
    readonly Func<string, bool> _fileExists;
    readonly TimeSpan _idleDebounce;
    readonly TimeSpan _idlePollInterval;
    readonly IReadOnlyList<TimeSpan> _retryBackoff;

    readonly object _gate = new();
    readonly SemaphoreSlim _checkGate = new(1, 1);
    readonly Timer _idleDebounceTimer;
    readonly Timer _idlePollTimer;
    readonly Timer _retryTimer;

    AutoUpdateSnapshot _snapshot;
    UpdateInfo? _pendingUpdate;
    StagedUpdate? _staged;
    Task<StagedUpdate>? _activeDownloadTask;
    CancellationTokenSource? _activeDownloadCts;
    int _activeDownloadVersion;
    bool _activeDownloadIsManual;
    int _retryAttempt;
    bool _idleDebounceScheduled;
    bool _applying;
    bool _disposed;

    public event Action<AutoUpdateSnapshot>? StateChanged;

    public AutoUpdateSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    public AutoUpdateCoordinator(
        Func<bool> isAutoDownloadEnabled,
        Func<bool> isAppDirWritable,
        Func<bool> isPlaying,
        Func<bool> isSyncing,
        Func<bool, CancellationToken, Task<UpdateInfo?>> checkAsync,
        Func<UpdateInfo, IProgress<UpdateDownloadProgress>?, CancellationToken, Task<(string ExePath, string SourceName, UpdateInfo EffectiveInfo)>> downloadAsync,
        Func<UpdateInfo, (string ExePath, string SourceName)?> tryGetStaged,
        Action<string> applyUpdate,
        TimeSpan? idleDebounce = null,
        TimeSpan? idlePollInterval = null,
        IReadOnlyList<TimeSpan>? retryBackoff = null,
        Func<string, bool>? fileExists = null)
    {
        _isAutoDownloadEnabled = isAutoDownloadEnabled;
        _isAppDirWritable = isAppDirWritable;
        _isPlaying = isPlaying;
        _isSyncing = isSyncing;
        _checkAsync = checkAsync;
        _downloadAsync = downloadAsync;
        _tryGetStaged = tryGetStaged;
        _applyUpdate = applyUpdate;
        _idleDebounce = idleDebounce ?? DefaultIdleDebounce;
        _idlePollInterval = idlePollInterval ?? DefaultIdlePollInterval;
        _retryBackoff = retryBackoff ?? DefaultRetryBackoff;
        _fileExists = fileExists ?? File.Exists;

        _snapshot = new AutoUpdateSnapshot(
            Phase: AutoUpdatePhase.Idle,
            Update: null,
            ReadyVersion: null,
            ReadyVersionName: null,
            ReadySourceName: null,
            Progress: null,
            WaitingForPlayback: false,
            WaitingForSync: false,
            ErrorMessage: null,
            IsManual: false,
            AutoDownloadEnabled: _isAutoDownloadEnabled());

        _idleDebounceTimer = new Timer(_ => OnIdleDebounceElapsed(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _idlePollTimer = new Timer(_ => NotifyActivityChanged(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _retryTimer = new Timer(_ => OnRetryElapsed(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>后台自动检查更新：开启自动下载时自动下载并在空闲时自动应用；关闭时不下载也不重启。</summary>
    public async Task RunAutoCheckAsync(CancellationToken ct = default)
    {
        if (IsDisposedOrApplying()) return;

        // 已有正在进行的检查或下载时不叠加后台检查。
        if (!await _checkGate.WaitAsync(0, ct).ConfigureAwait(false))
            return;

        UpdateInfo? info;
        try
        {
            if (IsDisposedOrApplying()) return;
            lock (_gate)
            {
                if (_activeDownloadTask is { IsCompleted: false })
                    return;
            }

            SetSnapshot(phase: AutoUpdatePhase.Checking, isManual: false, progress: null, errorMessage: null);
            try
            {
                info = await _checkAsync(false, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                RestorePassiveSnapshot();
                return;
            }
            catch (Exception e) when (IsRecoverableUpdateError(e))
            {
                Log.Warn("update", "后台检查更新失败", e);
                RestorePassiveSnapshot();
                return;
            }
        }
        finally
        {
            _checkGate.Release();
        }

        if (IsDisposedOrApplying()) return;

        if (info is null)
        {
            lock (_gate)
            {
                _pendingUpdate = null;
                _retryAttempt = 0;
                CancelRetryTimerLocked();
            }
            SetSnapshot(phase: AutoUpdatePhase.Idle, update: null, isManual: false, progress: null, errorMessage: null);
            return;
        }

        await HandleDiscoveredAutoUpdateAsync(info, ct).ConfigureAwait(false);
    }

    /// <summary>手动检查更新：发现新版本后一步到位完成下载（或复用已就绪包）并立即应用更新，无需二次确认。</summary>
    public async Task<ManualUpdateResult> RunManualUpdateAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_disposed || _applying)
                return new ManualUpdateResult(ManualUpdateOutcome.AlreadyApplying, _staged?.Info ?? _pendingUpdate);
            CancelRetryTimerLocked();
            CancelIdleDebounceLocked();
        }

        await _checkGate.WaitAsync(ct).ConfigureAwait(false);
        UpdateInfo? info;
        try
        {
            if (IsDisposedOrApplying())
                return new ManualUpdateResult(ManualUpdateOutcome.AlreadyApplying, _staged?.Info ?? _pendingUpdate);

            SetSnapshot(phase: AutoUpdatePhase.Checking, isManual: true, progress: null, errorMessage: null);
            try
            {
                info = await _checkAsync(true, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                RestorePassiveSnapshot();
                return new ManualUpdateResult(ManualUpdateOutcome.Failed, ErrorMessage: "Cancelled");
            }
            catch (Exception e) when (IsRecoverableUpdateError(e))
            {
                Log.Warn("update", "手动检查更新失败", e);
                SetSnapshot(phase: AutoUpdatePhase.Failed, isManual: true, progress: null, errorMessage: e.Message);
                return new ManualUpdateResult(ManualUpdateOutcome.Failed, ErrorMessage: e.Message);
            }
        }
        finally
        {
            _checkGate.Release();
        }

        if (IsDisposedOrApplying())
            return new ManualUpdateResult(ManualUpdateOutcome.AlreadyApplying, _staged?.Info ?? _pendingUpdate);

        if (info is null)
        {
            lock (_gate)
            {
                _pendingUpdate = null;
                _retryAttempt = 0;
            }
            SetSnapshot(phase: AutoUpdatePhase.UpToDate, update: null, isManual: true, progress: null, errorMessage: null);
            return new ManualUpdateResult(ManualUpdateOutcome.UpToDate);
        }

        lock (_gate)
        {
            _pendingUpdate = info;
        }

        if (!_isAppDirWritable())
        {
            SetSnapshot(phase: AutoUpdatePhase.Failed, update: info, isManual: true, progress: null, errorMessage: "app_dir_not_writable");
            return new ManualUpdateResult(ManualUpdateOutcome.NotWritable, info, "app_dir_not_writable");
        }

        StagedUpdate staged;
        try
        {
            staged = await EnsureDownloadedAsync(info, manual: true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RestorePassiveSnapshot();
            return new ManualUpdateResult(ManualUpdateOutcome.Failed, info, "Cancelled");
        }
        catch (Exception e) when (IsRecoverableUpdateError(e))
        {
            Log.Warn("update", "手动下载更新失败", e);
            SetSnapshot(phase: AutoUpdatePhase.Failed, update: info, isManual: true, progress: null, errorMessage: e.Message);
            return new ManualUpdateResult(ManualUpdateOutcome.Failed, info, e.Message);
        }

        if (TryCommitApply(staged, isManual: true, out var applyError))
            return new ManualUpdateResult(ManualUpdateOutcome.Applied, staged.Info);

        if (applyError is not null)
        {
            SetSnapshot(phase: AutoUpdatePhase.Failed, update: staged.Info, isManual: true, progress: null, errorMessage: applyError);
            return new ManualUpdateResult(ManualUpdateOutcome.Failed, staged.Info, applyError);
        }

        return new ManualUpdateResult(ManualUpdateOutcome.AlreadyApplying, staged.Info);
    }

    /// <summary>播放状态或同步状态变化时调用；重新评估空闲自动应用与防抖计时器。</summary>
    public void NotifyActivityChanged()
    {
        StagedUpdate? immediateApply = null;
        AutoUpdateSnapshot? updated = null;
        lock (_gate)
        {
            if (_disposed || _applying || _staged is null)
                return;

            (immediateApply, updated) = EvaluateIdleApplyLocked();
        }

        if (updated is not null)
            Publish(updated);

        if (immediateApply is not null)
            TryCommitApply(immediateApply, isManual: false, out _);
    }

    /// <summary>更新设置变更（如切换自动下载开关）时调用。</summary>
    public void NotifySettingsChanged()
    {
        var enabled = _isAutoDownloadEnabled();
        StagedUpdate? immediateApply = null;
        AutoUpdateSnapshot? updated = null;
        UpdateInfo? triggerAutoDownload = null;
        CancellationTokenSource? backgroundCtsToCancel = null;

        lock (_gate)
        {
            if (_disposed || _applying)
                return;

            if (!enabled)
            {
                CancelRetryTimerLocked();
                CancelIdleDebounceLocked();
                StopIdlePollLocked();

                if (_activeDownloadTask is { IsCompleted: false } && !_activeDownloadIsManual)
                    backgroundCtsToCancel = _activeDownloadCts;

                if (_staged is not null)
                {
                    updated = BuildSnapshotLocked(
                        AutoUpdatePhase.ReadyManualOnly,
                        _staged.Info,
                        isManual: false,
                        progress: null,
                        waitingForPlayback: false,
                        waitingForSync: false,
                        errorMessage: null,
                        autoDownloadEnabled: false);
                }
                else if (_pendingUpdate is not null)
                {
                    updated = BuildSnapshotLocked(
                        AutoUpdatePhase.Available,
                        _pendingUpdate,
                        isManual: false,
                        progress: null,
                        waitingForPlayback: false,
                        waitingForSync: false,
                        errorMessage: null,
                        autoDownloadEnabled: false);
                }
                else
                {
                    updated = _snapshot with { AutoDownloadEnabled = false };
                    _snapshot = updated;
                }
            }
            else
            {
                if (_staged is not null)
                {
                    (immediateApply, updated) = EvaluateIdleApplyLocked();
                }
                else if (_pendingUpdate is not null && _activeDownloadTask is not { IsCompleted: false })
                {
                    triggerAutoDownload = _pendingUpdate;
                    updated = _snapshot with { AutoDownloadEnabled = true };
                    _snapshot = updated;
                }
                else
                {
                    updated = _snapshot with { AutoDownloadEnabled = true };
                    _snapshot = updated;
                }
            }
        }

        if (backgroundCtsToCancel is not null)
        {
            try { backgroundCtsToCancel.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        if (updated is not null)
            Publish(updated);

        if (immediateApply is not null)
            TryCommitApply(immediateApply, isManual: false, out _);
        else if (triggerAutoDownload is not null)
            _ = HandleDiscoveredAutoUpdateAsync(triggerAutoDownload, CancellationToken.None);
    }

    async Task HandleDiscoveredAutoUpdateAsync(UpdateInfo info, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_disposed || _applying) return;
            _pendingUpdate = info;
        }

        // 先看看磁盘/内存是否已有同版本已下载就绪包。
        var existingStaged = TryResolveExistingStaged(info);
        if (existingStaged is not null)
        {
            lock (_gate) _staged = existingStaged;
            if (!_isAutoDownloadEnabled())
            {
                SetSnapshot(phase: AutoUpdatePhase.ReadyManualOnly, update: existingStaged.Info, isManual: false, progress: null, errorMessage: null);
                return;
            }
            EvaluateAndPublishOrApply();
            return;
        }

        if (!_isAutoDownloadEnabled())
        {
            SetSnapshot(phase: AutoUpdatePhase.Available, update: info, isManual: false, progress: null, errorMessage: null);
            return;
        }

        if (!_isAppDirWritable())
        {
            Log.Info("update", "程序目录不可写，跳过后台自动下载与自动更新");
            SetSnapshot(phase: AutoUpdatePhase.Available, update: info, isManual: false, progress: null, errorMessage: null);
            return;
        }

        try
        {
            await EnsureDownloadedAsync(info, manual: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 用户中途关闭自动下载或程序退出，不触发重试。
            RestorePassiveSnapshot();
            return;
        }
        catch (Exception e) when (IsRecoverableUpdateError(e))
        {
            Log.Warn("update", "后台自动下载更新失败", e);
            ScheduleRetryIfAllowed(info, e.Message);
            return;
        }

        if (IsDisposedOrApplying()) return;
        EvaluateAndPublishOrApply();
    }

    async Task<StagedUpdate> EnsureDownloadedAsync(UpdateInfo info, bool manual, CancellationToken ct)
    {
        var cached = TryResolveExistingStaged(info);
        if (cached is not null)
        {
            lock (_gate)
            {
                _staged = cached;
                _retryAttempt = 0;
                CancelRetryTimerLocked();
            }
            return cached;
        }

        Task<StagedUpdate> downloadTask;
        CancellationTokenSource? previousCtsToCancel = null;
        AutoUpdateSnapshot? startSnapshot = null;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_activeDownloadTask is { IsCompleted: false } running)
            {
                if (_activeDownloadVersion == info.Version)
                {
                    if (manual && !_activeDownloadIsManual)
                    {
                        _activeDownloadIsManual = true;
                        startSnapshot = _snapshot with { IsManual = true };
                        _snapshot = startSnapshot;
                    }
                    downloadTask = running;
                }
                else
                {
                    previousCtsToCancel = _activeDownloadCts;
                    (downloadTask, startSnapshot) = StartDownloadLocked(info, manual);
                }
            }
            else
            {
                (downloadTask, startSnapshot) = StartDownloadLocked(info, manual);
            }
        }

        if (previousCtsToCancel is not null)
        {
            try { previousCtsToCancel.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        if (startSnapshot is not null)
            Publish(startSnapshot);

        return await downloadTask.WaitAsync(ct).ConfigureAwait(false);
    }

    (Task<StagedUpdate> Task, AutoUpdateSnapshot Snapshot) StartDownloadLocked(UpdateInfo info, bool manual)
    {
        var cts = new CancellationTokenSource();
        _activeDownloadCts = cts;
        _activeDownloadVersion = info.Version;
        _activeDownloadIsManual = manual;

        var snapshot = BuildSnapshotLocked(
            AutoUpdatePhase.Downloading,
            info,
            isManual: manual,
            progress: null,
            waitingForPlayback: false,
            waitingForSync: false,
            errorMessage: null,
            autoDownloadEnabled: _isAutoDownloadEnabled());

        var progress = new SyncProgress<UpdateDownloadProgress>(p =>
        {
            AutoUpdateSnapshot? progressSnapshot = null;
            lock (_gate)
            {
                if (_disposed || _applying || !ReferenceEquals(_activeDownloadCts, cts))
                    return;
                progressSnapshot = BuildSnapshotLocked(
                    AutoUpdatePhase.Downloading,
                    info,
                    isManual: _activeDownloadIsManual,
                    progress: p,
                    waitingForPlayback: false,
                    waitingForSync: false,
                    errorMessage: null,
                    autoDownloadEnabled: _isAutoDownloadEnabled());
            }
            if (progressSnapshot is not null)
                Publish(progressSnapshot);
        });

        var task = RunDownloadCoreAsync(info, progress, cts);
        _activeDownloadTask = task;
        return (task, snapshot);
    }

    async Task<StagedUpdate> RunDownloadCoreAsync(
        UpdateInfo info,
        IProgress<UpdateDownloadProgress> progress,
        CancellationTokenSource cts)
    {
        try
        {
            var (exePath, sourceName, effectiveInfo) = await _downloadAsync(info, progress, cts.Token).ConfigureAwait(false);
            var staged = new StagedUpdate(effectiveInfo, exePath, sourceName);
            lock (_gate)
            {
                if (ReferenceEquals(_activeDownloadCts, cts))
                {
                    _staged = staged;
                    _pendingUpdate = effectiveInfo;
                    _retryAttempt = 0;
                    CancelRetryTimerLocked();
                }
            }
            return staged;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeDownloadCts, cts))
                {
                    _activeDownloadCts = null;
                    _activeDownloadTask = null;
                    _activeDownloadVersion = 0;
                    _activeDownloadIsManual = false;
                }
            }
            cts.Dispose();
        }
    }

    StagedUpdate? TryResolveExistingStaged(UpdateInfo info)
    {
        lock (_gate)
        {
            if (_staged is { } current
                && current.Info.Version == info.Version
                && _fileExists(current.ExePath))
            {
                return current;
            }
        }

        if (_tryGetStaged(info) is { } diskStaged && _fileExists(diskStaged.ExePath))
            return new StagedUpdate(info, diskStaged.ExePath, diskStaged.SourceName);

        return null;
    }

    void EvaluateAndPublishOrApply()
    {
        StagedUpdate? immediateApply = null;
        AutoUpdateSnapshot? updated = null;
        lock (_gate)
        {
            if (_disposed || _applying || _staged is null)
                return;
            (immediateApply, updated) = EvaluateIdleApplyLocked();
        }

        if (updated is not null)
            Publish(updated);

        if (immediateApply is not null)
            TryCommitApply(immediateApply, isManual: false, out _);
    }

    (StagedUpdate? ImmediateApply, AutoUpdateSnapshot Snapshot) EvaluateIdleApplyLocked()
    {
        var staged = _staged!;
        var autoDownloadEnabled = _isAutoDownloadEnabled();
        if (!autoDownloadEnabled || !_isAppDirWritable())
        {
            CancelIdleDebounceLocked();
            StopIdlePollLocked();
            return (null, BuildSnapshotLocked(
                AutoUpdatePhase.ReadyManualOnly,
                staged.Info,
                isManual: false,
                progress: null,
                waitingForPlayback: false,
                waitingForSync: false,
                errorMessage: null,
                autoDownloadEnabled: autoDownloadEnabled));
        }

        var playing = _isPlaying();
        var syncing = _isSyncing();
        if (playing || syncing)
        {
            CancelIdleDebounceLocked();
            StartIdlePollLocked();
            return (null, BuildSnapshotLocked(
                AutoUpdatePhase.ReadyPendingIdle,
                staged.Info,
                isManual: false,
                progress: null,
                waitingForPlayback: playing,
                waitingForSync: syncing,
                errorMessage: null,
                autoDownloadEnabled: true));
        }

        StopIdlePollLocked();
        if (_idleDebounce <= TimeSpan.Zero)
        {
            CancelIdleDebounceLocked();
            return (staged, _snapshot);
        }

        if (!_idleDebounceScheduled)
        {
            _idleDebounceScheduled = true;
            _idleDebounceTimer.Change(_idleDebounce, Timeout.InfiniteTimeSpan);
        }

        return (null, BuildSnapshotLocked(
            AutoUpdatePhase.ReadyPendingIdle,
            staged.Info,
            isManual: false,
            progress: null,
            waitingForPlayback: false,
            waitingForSync: false,
            errorMessage: null,
            autoDownloadEnabled: true));
    }

    void OnIdleDebounceElapsed()
    {
        StagedUpdate? toApply = null;
        AutoUpdateSnapshot? updated = null;
        lock (_gate)
        {
            _idleDebounceScheduled = false;
            if (_disposed || _applying || _staged is null)
                return;

            if (!_fileExists(_staged.ExePath))
            {
                _staged = null;
                updated = BuildSnapshotLocked(
                    AutoUpdatePhase.Idle,
                    _pendingUpdate,
                    isManual: false,
                    progress: null,
                    waitingForPlayback: false,
                    waitingForSync: false,
                    errorMessage: null,
                    autoDownloadEnabled: _isAutoDownloadEnabled());
            }
            else if (!_isAutoDownloadEnabled() || !_isAppDirWritable() || _isPlaying() || _isSyncing())
            {
                (toApply, updated) = EvaluateIdleApplyLocked();
            }
            else
            {
                toApply = _staged;
            }
        }

        if (updated is not null)
            Publish(updated);

        if (toApply is not null)
            TryCommitApply(toApply, isManual: false, out _);
    }

    bool TryCommitApply(StagedUpdate staged, bool isManual, out string? errorMessage)
    {
        errorMessage = null;
        AutoUpdateSnapshot applyingSnapshot;
        lock (_gate)
        {
            if (_disposed || _applying)
                return false;

            if (!_fileExists(staged.ExePath))
            {
                errorMessage = "staged_executable_missing";
                _staged = null;
                return false;
            }

            _applying = true;
            CancelIdleDebounceLocked();
            StopIdlePollLocked();
            CancelRetryTimerLocked();
            applyingSnapshot = BuildSnapshotLocked(
                AutoUpdatePhase.Applying,
                staged.Info,
                isManual: isManual,
                progress: null,
                waitingForPlayback: false,
                waitingForSync: false,
                errorMessage: null,
                autoDownloadEnabled: _isAutoDownloadEnabled());
        }

        Publish(applyingSnapshot);

        try
        {
            _applyUpdate(staged.ExePath);
            return true;
        }
        catch (Exception e)
        {
            Log.Error("update", "触发重启应用更新失败", e);
            lock (_gate)
            {
                _applying = false;
            }
            errorMessage = e.Message;
            return false;
        }
    }

    void ScheduleRetryIfAllowed(UpdateInfo info, string errorMessage)
    {
        AutoUpdateSnapshot updated;
        lock (_gate)
        {
            if (_disposed || _applying)
                return;

            if (_isAutoDownloadEnabled() && _retryAttempt < _retryBackoff.Count)
            {
                var delay = _retryBackoff[_retryAttempt++];
                _retryTimer.Change(delay, Timeout.InfiniteTimeSpan);
                Log.Info("update", $"计划在 {delay.TotalSeconds:0.#}s 后重试后台下载更新 {info.VersionName}（第 {_retryAttempt} 次）");
            }

            updated = BuildSnapshotLocked(
                AutoUpdatePhase.Failed,
                info,
                isManual: false,
                progress: null,
                waitingForPlayback: false,
                waitingForSync: false,
                errorMessage: errorMessage,
                autoDownloadEnabled: _isAutoDownloadEnabled());
        }

        Publish(updated);
    }

    void OnRetryElapsed()
    {
        UpdateInfo? info;
        lock (_gate)
        {
            if (_disposed || _applying || !_isAutoDownloadEnabled() || _staged is not null || _activeDownloadTask is { IsCompleted: false })
                return;
            info = _pendingUpdate;
        }

        if (info is not null)
            _ = HandleDiscoveredAutoUpdateAsync(info, CancellationToken.None);
    }

    void RestorePassiveSnapshot()
    {
        AutoUpdateSnapshot? updated = null;
        StagedUpdate? immediateApply = null;
        lock (_gate)
        {
            if (_disposed || _applying)
                return;

            if (_staged is not null)
            {
                (immediateApply, updated) = EvaluateIdleApplyLocked();
            }
            else if (_pendingUpdate is not null && !_isAutoDownloadEnabled())
            {
                updated = BuildSnapshotLocked(
                    AutoUpdatePhase.Available,
                    _pendingUpdate,
                    isManual: false,
                    progress: null,
                    waitingForPlayback: false,
                    waitingForSync: false,
                    errorMessage: null,
                    autoDownloadEnabled: false);
            }
            else
            {
                updated = BuildSnapshotLocked(
                    AutoUpdatePhase.Idle,
                    _pendingUpdate,
                    isManual: false,
                    progress: null,
                    waitingForPlayback: false,
                    waitingForSync: false,
                    errorMessage: null,
                    autoDownloadEnabled: _isAutoDownloadEnabled());
            }
        }

        if (updated is not null)
            Publish(updated);

        if (immediateApply is not null)
            TryCommitApply(immediateApply, isManual: false, out _);
    }

    void SetSnapshot(
        AutoUpdatePhase phase,
        bool isManual,
        UpdateDownloadProgress? progress,
        string? errorMessage,
        UpdateInfo? update = null)
    {
        AutoUpdateSnapshot updated;
        lock (_gate)
        {
            if (_disposed) return;
            var effectiveUpdate = update ?? (phase is AutoUpdatePhase.UpToDate or AutoUpdatePhase.Idle ? null : _pendingUpdate);
            updated = BuildSnapshotLocked(
                phase,
                effectiveUpdate,
                isManual: isManual,
                progress: progress,
                waitingForPlayback: false,
                waitingForSync: false,
                errorMessage: errorMessage,
                autoDownloadEnabled: _isAutoDownloadEnabled());
        }
        Publish(updated);
    }

    AutoUpdateSnapshot BuildSnapshotLocked(
        AutoUpdatePhase phase,
        UpdateInfo? update,
        bool isManual,
        UpdateDownloadProgress? progress,
        bool waitingForPlayback,
        bool waitingForSync,
        string? errorMessage,
        bool autoDownloadEnabled)
    {
        var snapshot = new AutoUpdateSnapshot(
            Phase: phase,
            Update: update,
            ReadyVersion: _staged?.Info.Version,
            ReadyVersionName: _staged?.Info.VersionName,
            ReadySourceName: _staged?.SourceName,
            Progress: progress,
            WaitingForPlayback: waitingForPlayback,
            WaitingForSync: waitingForSync,
            ErrorMessage: errorMessage,
            IsManual: isManual,
            AutoDownloadEnabled: autoDownloadEnabled);
        _snapshot = snapshot;
        return snapshot;
    }

    void Publish(AutoUpdateSnapshot snapshot) => StateChanged?.Invoke(snapshot);

    bool IsDisposedOrApplying()
    {
        lock (_gate) return _disposed || _applying;
    }

    void CancelIdleDebounceLocked()
    {
        _idleDebounceScheduled = false;
        if (!_disposed)
            _idleDebounceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    void StartIdlePollLocked()
    {
        if (!_disposed && _idlePollInterval > TimeSpan.Zero)
            _idlePollTimer.Change(_idlePollInterval, _idlePollInterval);
    }

    void StopIdlePollLocked()
    {
        if (!_disposed)
            _idlePollTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    void CancelRetryTimerLocked()
    {
        if (!_disposed)
            _retryTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    static bool IsRecoverableUpdateError(Exception e) =>
        e is HttpRequestException
            or TaskCanceledException
            or IOException
            or InvalidDataException
            or UnauthorizedAccessException
            or System.Text.Json.JsonException
            or PackageDownloadFailedException;

    public void Dispose()
    {
        CancellationTokenSource? ctsToCancel;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _idleDebounceScheduled = false;
            ctsToCancel = _activeDownloadCts;
        }

        if (ctsToCancel is not null)
        {
            try { ctsToCancel.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        _idleDebounceTimer.Dispose();
        _idlePollTimer.Dispose();
        _retryTimer.Dispose();
        _checkGate.Dispose();
    }

    sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
