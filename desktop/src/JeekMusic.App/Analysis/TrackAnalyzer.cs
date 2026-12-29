using System.Diagnostics;
using JeekMusic.Core.Analysis;
using JeekMusic.Library;

namespace JeekMusic.Analysis;

/// <summary>Bounded, per-module retries. Successful decoding is reused when model inference fails.</summary>
public static class TrackAnalyzer
{
    public static async Task<FeaturesData> Analyze(string path, Track track, CancellationToken ct,
        Func<float[], CancellationToken, (ModelScores? Mean, ModelScores[] Frames)> infer,
        Func<string, long, long, CancellationToken, Task<float[]>>? decode = null,
        Action<SegmentEvidence, float[]>? observe = null)
    {
        using var ownedSession = decode is null ? PcmDecoder.CreateSession() : null;
        decode ??= ownedSession!.WindowAsync;
        var timer = Stopwatch.StartNew();
        var segments = new List<SegmentEvidence>();
        float[] longest = [];
        async Task Sample((long StartMs, long EndMs) w, bool additional)
        {
            float[]? pcm = null;
            string? error = null;
            int decodes = 0, models = 0;
            ModelScores? mean = null;
            ModelScores[] frames = [];
            for (int attempt = 0; attempt < 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (attempt > 0) await Task.Delay(attempt == 1 ? 200 : 800, ct);
                try
                {
                    if (pcm is null) { decodes++; pcm = await decode(path, w.StartMs, w.EndMs, ct); }
                    var expectedSamples = (w.EndMs - w.StartMs) * (Clap2Model.SampleRate / 1000);
                    var minAcceptable = expectedSamples > 10 * Clap2Model.SampleRate
                        ? Math.Max(10 * Clap2Model.SampleRate, (long)(expectedSamples * 0.85))
                        : expectedSamples - (Clap2Model.SampleRate / 10);
                    if (pcm.Length < minAcceptable)
                    { pcm = null; throw new InvalidDataException("truncated_window"); }
                    if (pcm.Length < Clap2Model.MinSamples) { error = "decode:insufficient_samples"; break; }
                    if (pcm.Length > longest.Length) longest = pcm;
                    models++;
                    (mean, frames) = infer(pcm, ct);
                    if (mean is null || frames.Length == 0) throw new InvalidDataException("empty_model_output");
                    error = null;
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception e) { error = (pcm is null ? "decode:" : "model:") + e.GetType().Name; }
            }
            var segment = new SegmentEvidence(w.StartMs, w.EndMs, additional, pcm?.Length ?? 0, decodes, models, mean, frames, error);
            segments.Add(segment);
            if (pcm is not null) observe?.Invoke(segment, pcm);
        }
        var start = track.StartMs ?? 0;
        var duration = track.EndMs is { } end ? Math.Min(track.DurationMs, end - start) : track.DurationMs;
        var initial = PcmMath.Windows(start, duration);
        foreach (var w in initial) await Sample(w, false);
        // VBR MP3 files without a Xing/VBRI header can have overestimated metadata durations (e.g., 100s+ past EOF),
        // causing late-track windows to fail decoding past EOF. Re-plan with the real MP3 frame duration on failure.
        if (track.CueTrackNo is null && track.EndMs is null && segments.Any(s => !s.Complete)
            && PcmDecoder.TryProbeMp3DurationMs(path) is { } actualDuration && actualDuration > 0 && actualDuration < duration - 250)
        {
            duration = actualDuration;
            segments.Clear();
            longest = [];
            initial = PcmMath.Windows(start, duration);
            foreach (var w in initial) await Sample(w, false);
        }
        var first = new AnalysisEvidence(7, segments.ToArray(), [], false, null, 0);
        var reasons = first.Reasons();
        if (reasons.Length > 0)
            foreach (var w in PcmMath.AdditionalWindows(start, duration, initial)) await Sample(w, true);
        AudioFeatures? features = null;
        string? featureError = null;
        for (int attempt = 0; attempt < 3 && longest.Length > 0; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt > 0) await Task.Delay(attempt == 1 ? 200 : 800, ct);
            try { features = FeatureExtractor.Extract(PcmMath.Downsample(longest, Clap2Model.SampleRate, FeatureExtractor.SampleRate)); break; }
            catch (Exception e) { featureError = "features:" + e.GetType().Name; }
        }
        var good = new AnalysisEvidence(7, segments.ToArray(), [], false, null, 0).ScoredSegments();
        var count = good.Sum(s => s.ValidWindows);
        double Mean(Func<ModelScores, double> selector) => good.Sum(s => selector(s.Mean!) * s.ValidWindows) / count;
        var scores = count == 0 ? null : new ModelScores(Mean(m => m.Vocal), Mean(m => m.Classical),
            Mean(m => m.Calm), Mean(m => m.Energy), Mean(m => m.Orchestra));
        if (segments.Any(s => s.Additional && !s.Complete)) reasons = [.. reasons, "additional_failure_first_pass_retained"];
        var evidence = new AnalysisEvidence(7, segments.ToArray(), reasons, features is not null,
            features is null ? featureError ?? "features:no_pcm" : null, timer.ElapsedMilliseconds);
        return FeaturesData.Of(features, scores) with { AnalysisEvidence = evidence.ToJson(), AnalysisAttempts = evidence.Complete ? 1 : 3 };
    }
}
