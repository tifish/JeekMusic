using System.Runtime;

namespace JeekMusic.Infrastructure;

/// <summary>Release large, short-lived scan/snapshot/sync allocations after work settles; never poll while idle.</summary>
public sealed class MemoryMaintenance : IDisposable
{
    internal const long DefaultThresholdBytes = 64L * 1024 * 1024;
    internal static readonly TimeSpan DefaultDebounce = TimeSpan.FromSeconds(8);

    readonly Lock _gate = new();
    readonly TimeSpan _debounce;
    readonly long _thresholdBytes;
    readonly Action? _onIdleMaintenance;
    readonly Func<long> _getTotalMemory;
    readonly Action _collect;
    CancellationTokenSource? _pending;
    bool _pendingForce;
    bool _stopped;

    public MemoryMaintenance(
        TimeSpan? debounce = null,
        long thresholdBytes = DefaultThresholdBytes,
        Action? onIdleMaintenance = null,
        Func<long>? getTotalMemory = null,
        Action? collect = null)
    {
        _debounce = debounce ?? DefaultDebounce;
        _thresholdBytes = thresholdBytes;
        _onIdleMaintenance = onIdleMaintenance;
        _getTotalMemory = getTotalMemory ?? (() => GC.GetTotalMemory(false));
        _collect = collect ?? CollectCompacting;
    }

    static void CollectCompacting()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    public void AfterLibraryWork(int tracks = 0) => Schedule(forceBelowThreshold: false);

    public void AfterLanSyncBatch() => Schedule(forceBelowThreshold: false);

    public void OnWindowHidden() => Schedule(forceBelowThreshold: true);

    void Schedule(bool forceBelowThreshold)
    {
        lock (_gate)
        {
            if (_stopped) return;
            _pending?.Cancel();
            _pendingForce |= forceBelowThreshold;
            var request = _pending = new CancellationTokenSource();
            _ = Reclaim(request);
        }
    }

    async Task Reclaim(CancellationTokenSource request)
    {
        try
        {
            await Task.Delay(_debounce, request.Token).ConfigureAwait(false);
            bool runCollect;
            lock (_gate)
            {
                if (_stopped || request.IsCancellationRequested) return;
                runCollect = _pendingForce || _getTotalMemory() > _thresholdBytes;
                _pendingForce = false;
            }
            try { _onIdleMaintenance?.Invoke(); }
            catch (Exception e) { Log.Warn("memory", "后台空闲维护失败", e); }
            if (runCollect)
            {
                lock (_gate)
                {
                    if (_stopped || request.IsCancellationRequested) return;
                    _collect();
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            lock (_gate) if (ReferenceEquals(_pending, request)) _pending = null;
            request.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate) { _stopped = true; _pending?.Cancel(); }
    }
}
