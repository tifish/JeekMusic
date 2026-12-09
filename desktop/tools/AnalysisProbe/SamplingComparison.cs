using System.Diagnostics;
using System.Text.Json.Nodes;
using JeekMusic.Analysis;
using JeekMusic.Core.Analysis;
using JeekMusic.Library;

// Read-only diagnostic, deliberately not a cache producer or a production sampling switch.
// Uses the production decoder/model/feature extractor and the actual v7 classifier.
internal static class SamplingComparison
{
    public static async Task<JsonObject> Run(string path, Track track, CancellationToken ct)
    {
        if (track.DurationMs < 100_000) throw new ArgumentException("Comparison requires at least 100 seconds to avoid overlapping positions");
        var load = Stopwatch.StartNew();
        using var model = new AudioTagger();
        load.Stop();
        var timer = Stopwatch.StartNew();
        var baseline = await TrackAnalyzer.Analyze(path, track, ct, model.AnalyzeWindows);
        var baselineMs = timer.Elapsed.TotalMilliseconds;
        var original = AnalysisEvidence.Parse(baseline.AnalysisEvidence);
        if (!baseline.Complete || original is null) throw new InvalidDataException("Incomplete baseline");
        var plans = new JsonArray {
            Describe("production_initial_3x10", original with { Segments = original.Segments.Where(s => !s.Additional).ToArray() }, null),
            Describe("production_with_bounded_additional", original, baselineMs)
        };
        foreach (var (name, positions, length) in new[] {
            ("continuous_3x20", new[] { .3, .5, .7 }, 20_000L),
            ("distributed_6x10", new[] { .1, .25, .4, .55, .7, .85 }, 10_000L) })
        {
            timer.Restart();
            var segments = new List<SegmentEvidence>();
            float[] longest = [];
            foreach (var position in positions)
            {
                var start = (track.StartMs ?? 0) + (long)(track.DurationMs * position);
                // A <40s logical track makes the existing public decoder read exactly one interval.
                var window = new Track { TrackKey = "probe", Title = "", ArtistDisplay = "", FileName = "", Dir = "",
                    StartMs = start, EndMs = start + length, DurationMs = length };
                var pcm = await PcmDecoder.Decode(path, window, ct);
                if (pcm.Length < length * (Clap2Model.SampleRate / 1000) - (Clap2Model.SampleRate / 10)) throw new InvalidDataException("Truncated diagnostic interval");
                var (mean, frames) = model.AnalyzeWindows(pcm, ct);
                if (mean is null || frames.Length == 0) throw new InvalidDataException("Empty diagnostic inference");
                segments.Add(new(start, start + length, false, pcm.Length, 1, 1, mean, frames, null));
                if (pcm.Length > longest.Length) longest = pcm;
            }
            _ = FeatureExtractor.Extract(PcmMath.Downsample(longest, Clap2Model.SampleRate, FeatureExtractor.SampleRate));
            var evidence = new AnalysisEvidence(7, segments.ToArray(), [], true, null, (long)timer.Elapsed.TotalMilliseconds);
            plans.Add(Describe(name, evidence, timer.Elapsed.TotalMilliseconds));
        }
        return new JsonObject {
            ["provenance"] = "desktop_production_v7_clap2_decoder_onnx_diagnostic_plans",
            ["cacheCompatible"] = false, ["modelChunkSeconds"] = Clap2Model.MaxSamples / (double)Clap2Model.SampleRate,
            ["modelLoadMs"] = load.Elapsed.TotalMilliseconds,
            ["modelSha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Models", Clap2Model.ModelFileName)))).ToLowerInvariant(),
            ["timingNote"] = "Single warm-model run per plan, includes decode/inference/features, excludes process startup; initial is a reused subset",
            ["plans"] = plans
        };
    }

    private static JsonObject Describe(string name, AnalysisEvidence e, double? elapsedMs)
    {
        var a = e.Aggregate() ?? throw new InvalidDataException("No usable v7 evidence");
        var segments = e.ScoredSegments();
        bool isSport = a.Sport >= Clap2Model.SportThreshold;
        bool isCalm = !isSport && (a.Calm ?? double.NegativeInfinity) >= Clap2Model.CalmThreshold;
        return new JsonObject {
            ["plan"] = name, ["sampledSeconds"] = segments.Sum(s => s.EndMs - s.StartMs) / 1000.0,
            ["windows"] = segments.Sum(s => s.ValidWindows), ["elapsedMs"] = elapsedMs,
            ["voice"] = new JsonObject { ["tag"] = a.Vocal >= Clap2Model.VocalThreshold ? "VOCAL" : "INSTRUMENTAL", ["score"] = a.Vocal, ["support"] = a.VocalSupport },
            ["genre"] = new JsonObject { ["tag"] = a.Classical >= Clap2Model.ClassicalThreshold ? "CLASSICAL" : "NON_CLASSICAL", ["score"] = a.Classical, ["support"] = a.ClassicalSupport },
            ["mood"] = new JsonObject { ["tag"] = isSport ? "SPORT" : "NON_SPORT", ["score"] = a.Sport, ["support"] = a.SportSupport },
            ["calmness"] = new JsonObject { ["tag"] = isCalm ? "CALM" : "NON_CALM", ["score"] = a.Calm, ["support"] = a.CalmSupport },
            ["samplingReasons"] = new JsonArray(e.Reasons().Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
            ["rawSegments"] = JsonNode.Parse(e.ToJson())!["segments"]!.DeepClone()
        };
    }
}
