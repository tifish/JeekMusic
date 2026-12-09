using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using JeekMusic.Core.Analysis;
using JeekMusic.Library;
using JeekMusic.Infrastructure;

namespace JeekMusic.Analysis;

/// <summary>Public, read-only production pipeline observer. Does not save features, audio or tags.</summary>
public static class AnalysisDiagnostics
{
    static JsonArray Numbers(IEnumerable<double> values) => new(values.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
    static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    public static async Task<JsonObject> Run(string path, Track track, CancellationToken ct)
    {
        if (track.DurationMs <= 0 || track.DurationMs > 24 * 60 * 60 * 1000L)
            throw new ArgumentException("Invalid logical duration");
        var timer = Stopwatch.StartNew();
        using var model = new AudioTagger();
        var modelLoadMs = timer.ElapsedMilliseconds;
        var segments = new JsonArray();
        var raw = new List<float[]>();
        long rhythmMs = 0, observerMs = 0;
        var features = await TrackAnalyzer.Analyze(path, track, ct, (pcm, token) =>
        {
            raw.Clear(); // retries never mix partial model runs
            return model.AnalyzeObserved(pcm, token, (_, emb) => raw.Add(emb));
        }, observe: (segment, pcm) =>
        {
            ct.ThrowIfCancellationRequested();
            var begin = timer.ElapsedMilliseconds;
            var rhythm = RhythmDiagnostics.Extract(PcmMath.Downsample(pcm, Clap2Model.SampleRate, FeatureExtractor.SampleRate));
            rhythmMs += timer.ElapsedMilliseconds - begin;
            var windows = new JsonArray();
            if (segment.Complete)
            {
                if (raw.Count != segment.Frames.Length) throw new InvalidDataException("observer_window_mismatch");
                for (int n = 0; n < raw.Count; n++)
                {
                    long chunkStart = segment.StartMs + n * 10_000L;
                    long chunkEnd = Math.Min(segment.EndMs, chunkStart + 10_000L);
                    windows.Add((JsonNode)new JsonObject {
                        ["startMs"] = chunkStart, ["endMs"] = chunkEnd,
                        ["vocal"] = segment.Frames[n].Vocal, ["classical"] = segment.Frames[n].Classical,
                        ["energy"] = segment.Frames[n].Energy, ["calm"] = segment.Frames[n].Calm,
                        ["sportScore"] = segment.Frames[n].Energy,
                        ["embeddingNorm"] = Math.Sqrt(raw[n].Sum(v => (double)v * v)) });
                }
            }
            segments.Add((JsonNode)new JsonObject {
                ["startMs"] = segment.StartMs, ["endMs"] = segment.EndMs, ["additional"] = segment.Additional,
                ["complete"] = segment.Complete, ["error"] = segment.Error,
                ["decodeAttempts"] = segment.DecodeAttempts, ["modelAttempts"] = segment.ModelAttempts,
                ["sampleCount"] = segment.SampleCount, ["productionBpm"] = rhythm.Features.Bpm,
                ["productionPeakRatio"] = rhythm.Features.BpmConfidence, ["onsetsPerSecond"] = rhythm.Features.OnsetRate,
                ["hopSeconds"] = rhythm.HopSeconds, ["envelope"] = Numbers(rhythm.Envelope),
                ["onsets"] = new JsonArray(rhythm.Onsets.Select(o => (JsonNode)new JsonObject {
                    ["seconds"] = o.Seconds, ["strength"] = o.Strength, ["intervalSeconds"] = o.IntervalSeconds }).ToArray()),
                ["tempoCandidates"] = new JsonArray(rhythm.Candidates.Select(c => (JsonNode)new JsonObject {
                    ["lag"] = c.Lag, ["bpm"] = c.Bpm, ["correlation"] = c.Correlation,
                    ["productionWeight"] = c.ProductionWeight, ["quarterCorrelations"] = Numbers(c.QuarterCorrelations) }).ToArray()),
                ["windows"] = windows });
            observerMs += timer.ElapsedMilliseconds - begin;
        });
        ct.ThrowIfCancellationRequested();
        var evidence = AnalysisEvidence.Parse(features.AnalysisEvidence)!;
        var evidenceJson = JsonNode.Parse(evidence.ToJson())!;
        return new JsonObject {
            ["contract"] = "analysis_diagnostics_v2", ["analyzerVersion"] = AnalysisVersions.AnalyzerVersion, ["rulesVersion"] = AnalysisVersions.RulesVersion,
            ["cacheCompatible"] = false, ["writesAudio"] = false, ["writesFeaturesOrTags"] = false,
            ["model"] = Clap2Model.ModelFileName,
            ["modelSha256"] = Hash(Path.Combine(AppPaths.AppDir, "Models", Clap2Model.ModelFileName)),
            ["logicalStartMs"] = track.StartMs ?? 0, ["durationMs"] = track.DurationMs,
            ["sampleRate"] = Clap2Model.SampleRate, ["modelChunkSamples"] = Clap2Model.MaxSamples,
            ["embeddingDim"] = Clap2Model.EmbeddingDim,
            ["complete"] = features.Complete, ["productionEvidence"] = evidenceJson,
            ["sportScore"] = evidence.Aggregate()?.Sport, ["segments"] = segments,
            ["modelLoadMs"] = modelLoadMs, ["rhythmExtraMs"] = rhythmMs, ["observerExtraMs"] = observerMs, ["elapsedMs"] = timer.ElapsedMilliseconds,
            ["interpretation"] = "Independent 32kHz intervals scored by CLAP2-XXS QInt8 audio tower against fixed 224-dim prompt vectors. No diagnostic result is imported into cache."
        };
    }
}

/// <summary>One bounded in-memory job shared by all MCP connections. Caller serializes controls.</summary>
public sealed class AnalysisDiagnosticJob : IDisposable
{
    readonly object gate = new();
    CancellationTokenSource? stop;
    JsonObject? result;
    string state = "idle";
    long? trackId;
    int budgetSeconds;
    readonly Stopwatch elapsed = new();
    string? error;

    public void Start(long id, int seconds, Func<CancellationToken, Task<JsonObject>> run)
    {
        if (seconds is < 15 or > 180) throw new ArgumentOutOfRangeException(nameof(seconds));
        lock (gate)
        {
            if (state is "running" or "cancelling") throw new InvalidOperationException("Diagnostic already running");
            stop?.Dispose(); stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            var token = stop.Token;
            trackId = id; budgetSeconds = seconds; result = null; error = null; state = "running"; elapsed.Restart();
            _ = Task.Run(async () =>
            {
                try
                {
                    var value = await run(token);
                    token.ThrowIfCancellationRequested();
                    lock (gate) { token.ThrowIfCancellationRequested(); result = value; state = "completed"; elapsed.Stop(); }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { lock (gate) { state = state == "cancelling" ? "cancelled" : "budget_exhausted"; elapsed.Stop(); } }
                catch (Exception e) { lock (gate) { state = "failed"; error = e.GetType().Name; elapsed.Stop(); } }
            });
        }
    }

    public JsonObject Read(int? segmentIndex = null)
    {
        lock (gate)
        {
            var value = new JsonObject { ["state"] = state, ["trackId"] = trackId, ["budgetSeconds"] = budgetSeconds,
                ["elapsedMs"] = elapsed.ElapsedMilliseconds, ["error"] = error, ["writesAudio"] = false, ["writesFeaturesOrTags"] = false };
            if (result is not null)
            {
                if (segmentIndex is { } index)
                {
                    var segments = result["segments"]!.AsArray();
                    if (index < 0 || index >= segments.Count) throw new ArgumentOutOfRangeException(nameof(segmentIndex));
                    value["segment"] = segments[index]!.DeepClone();
                }
                else
                {
                    var summary = new JsonObject();
                    foreach (var property in result.Where(p => p.Key != "segments"))
                        summary[property.Key] = property.Value?.DeepClone();
                    value["summary"] = summary;
                    value["summary"]!["segmentCount"] = result["segments"]!.AsArray().Count;
                }
            }
            return value;
        }
    }
    public void Cancel() { lock (gate) if (state == "running") { state = "cancelling"; stop!.Cancel(); } }
    public void Dispose() => Cancel();
}
