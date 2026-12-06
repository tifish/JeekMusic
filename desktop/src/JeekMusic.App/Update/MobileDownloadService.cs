using System.Diagnostics;
using System.Net.Http;
using JeekTools.Update;
using Net.Codecrete.QrCodeGenerator;

namespace JeekMusic.Update;

public sealed record MobileSourceProbeStatus(
    string SourceName,
    string State,
    bool Ok,
    double BytesPerSecond,
    long Bytes,
    bool TimedOut,
    string? Error = null);

public sealed record MobileDownloadProbeProgress(
    string Phase,
    int CompletedSources,
    int TotalSources,
    IReadOnlyList<MobileSourceProbeStatus> Sources,
    ReleaseManifest? Manifest);

public sealed record MobileDownloadResolution(
    UpdateSource Recommended,
    IReadOnlyList<UpdateSource> Sources,
    IReadOnlyList<MobileSourceProbeStatus> Probes,
    ReleaseManifest? Manifest,
    bool AnyReachable);

/// <summary>
/// Resolves the fastest Android APK download mirror (Tencent CNB vs GitHub) with real-time
/// progress updates and encodes the resulting fixed download URL as a QR code.
/// </summary>
public sealed class MobileDownloadService
{
    public const string ManifestFileName = "android-latest.json";
    public const string ApkFileName = "JeekMusic-android.apk";

    public static readonly IReadOnlyList<UpdateSource> DefaultSources =
        UpdateSources.ForGitHubAndCnb(
            UpdateService.GitHubRepo,
            UpdateService.CnbRepo,
            UpdateService.ReleaseTag,
            ManifestFileName,
            ApkFileName);

    readonly IReadOnlyList<UpdateSource> _sources;
    readonly Func<HttpClient> _createClient;
    readonly string _userAgent;
    readonly TimeSpan _probeTimeout;
    readonly int _probeBytes;
    readonly int _minUsefulBytes;

    public MobileDownloadService()
        : this(
            DefaultSources,
            () => new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
            "JeekMusic-Desktop/" + UpdateService.CurrentVersionName,
            TimeSpan.FromMilliseconds(3500),
            512 * 1024,
            32 * 1024)
    {
    }

    internal MobileDownloadService(
        IReadOnlyList<UpdateSource> sources,
        Func<HttpClient> createClient,
        string userAgent = "JeekMusic-Desktop/test",
        TimeSpan? probeTimeout = null,
        int probeBytes = 512 * 1024,
        int minUsefulBytes = 32 * 1024)
    {
        _sources = sources;
        _createClient = createClient;
        _userAgent = userAgent;
        _probeTimeout = probeTimeout ?? TimeSpan.FromMilliseconds(3500);
        _probeBytes = Math.Max(probeBytes, 32 * 1024);
        _minUsefulBytes = Math.Clamp(minUsefulBytes, 1024, _probeBytes);
    }

    public IReadOnlyList<UpdateSource> Sources => _sources;

    public static byte[] EncodeQrPng(string url) =>
        QrCode.EncodeText(url, QrCode.Ecc.Medium).ToPngBitmap(6, 4);

    public static string SourceDisplayName(string sourceName) => sourceName switch
    {
        UpdateSources.CnbName => "腾讯 CNB",
        UpdateSources.GitHubName => "GitHub",
        _ => sourceName,
    };

    public async Task<MobileDownloadResolution> ResolveAsync(
        IProgress<MobileDownloadProbeProgress>? progress = null,
        bool probe = true,
        CancellationToken ct = default)
    {
        if (!probe)
        {
            var idle = _sources.Select(s => new MobileSourceProbeStatus(s.Name, "skipped", false, 0, 0, false)).ToArray();
            return new MobileDownloadResolution(_sources[0], _sources, idle, Manifest: null, AnyReachable: false);
        }

        var gate = new object();
        var statuses = _sources.Select(s => new MobileSourceProbeStatus(s.Name, "probing", false, 0, 0, false)).ToArray();
        ReleaseManifest? manifest = null;
        var completed = 0;

        void Report(string phase)
        {
            if (progress is null) return;
            MobileSourceProbeStatus[] snapshot;
            ReleaseManifest? currentManifest;
            int doneCount;
            lock (gate)
            {
                snapshot = statuses.ToArray();
                currentManifest = manifest;
                doneCount = completed;
            }
            progress.Report(new MobileDownloadProbeProgress(phase, doneCount, _sources.Count, snapshot, currentManifest));
        }

        Report("probing");

        var manifestTask = Task.Run(async () =>
        {
            try
            {
                var (fetched, _) = await ManifestClient.FetchLatestAsync(
                    _sources,
                    _createClient,
                    _userAgent,
                    TimeSpan.FromSeconds(4),
                    TimeSpan.FromMilliseconds(300),
                    ct).ConfigureAwait(false);
                lock (gate) { manifest = fetched; }
                Report("probing");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Manifest metadata is optional for fixed APK download URLs.
            }
        }, ct);

        var probeTasks = _sources.Select((source, index) => Task.Run(async () =>
        {
            var result = await ProbeSourceAsync(source, ct).ConfigureAwait(false);
            lock (gate)
            {
                statuses[index] = result;
                completed++;
            }
            Report(completed < _sources.Count ? "probing" : "selecting");
        }, ct)).ToArray();

        await Task.WhenAll(probeTasks).ConfigureAwait(false);
        try { await manifestTask.WaitAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false); }
        catch (TimeoutException) { }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

        MobileSourceProbeStatus[] finalStatuses;
        ReleaseManifest? finalManifest;
        lock (gate)
        {
            finalStatuses = statuses.ToArray();
            finalManifest = manifest;
        }

        var winnerIndex = SelectWinnerIndex(finalStatuses);
        var anyReachable = finalStatuses.Any(s => s.Ok || s.Bytes > 0);
        Report("ready");

        return new MobileDownloadResolution(
            Recommended: _sources[winnerIndex],
            Sources: _sources,
            Probes: finalStatuses,
            Manifest: finalManifest,
            AnyReachable: anyReachable);
    }

    static int SelectWinnerIndex(IReadOnlyList<MobileSourceProbeStatus> statuses)
    {
        var bestOk = statuses
            .Select((s, index) => (Status: s, Index: index))
            .Where(x => x.Status.Ok)
            .OrderByDescending(x => x.Status.BytesPerSecond)
            .ThenBy(x => x.Index)
            .FirstOrDefault();
        if (bestOk.Status is not null)
            return bestOk.Index;

        var bestPartial = statuses
            .Select((s, index) => (Status: s, Index: index))
            .Where(x => x.Status.Bytes > 0)
            .OrderByDescending(x => x.Status.Bytes)
            .ThenBy(x => x.Index)
            .FirstOrDefault();
        if (bestPartial.Status is not null)
            return bestPartial.Index;

        return 0;
    }

    async Task<MobileSourceProbeStatus> ProbeSourceAsync(UpdateSource source, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        long total = 0;
        var timedOut = false;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_probeTimeout);

        try
        {
            using var client = _createClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd(_userAgent);

            using var response = await client
                .GetAsync(source.PackageUrl, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new MobileSourceProbeStatus(
                    source.Name,
                    "failed",
                    Ok: false,
                    BytesPerSecond: 0,
                    Bytes: 0,
                    TimedOut: false,
                    Error: $"HTTP {(int)response.StatusCode}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            var buffer = new byte[Math.Min(64 * 1024, _probeBytes)];
            while (total < _probeBytes)
            {
                var toRead = (int)Math.Min(buffer.Length, _probeBytes - total);
                var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), timeoutCts.Token).ConfigureAwait(false);
                if (read <= 0)
                    break;
                total += read;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            timedOut = true;
        }
        catch (Exception ex)
        {
            return new MobileSourceProbeStatus(
                source.Name,
                "failed",
                Ok: false,
                BytesPerSecond: 0,
                Bytes: total,
                TimedOut: false,
                Error: ex.Message);
        }

        var elapsedSec = Math.Max(stopwatch.Elapsed.TotalSeconds, 0.001);
        var ok = total >= _minUsefulBytes;
        var speed = total > 0 ? total / elapsedSec : 0;
        return new MobileSourceProbeStatus(
            source.Name,
            ok ? "done" : "failed",
            Ok: ok,
            BytesPerSecond: ok ? speed : 0,
            Bytes: total,
            TimedOut: timedOut,
            Error: ok ? null : (timedOut ? "timeout" : "too_slow"));
    }
}
