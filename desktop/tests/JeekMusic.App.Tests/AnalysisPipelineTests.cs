using JeekMusic.Analysis;
using JeekMusic.Core.Analysis;
using JeekMusic.Library;

namespace JeekMusic.App.Tests;
public sealed class AnalysisPipelineTests
{
    static Track Track(long duration = 10000) => new() { Id = 1, TrackKey = "synthetic", Title = "Synthetic", FileName = "synthetic.wav", Dir = "", ArtistDisplay = "", DurationMs = duration, StartMs = 90000, EndMs = 90000 + duration };
    static readonly ModelScores Score = new(-0.08, -0.05, 0.0, -0.05, 0);
    [Fact]
    public async Task ModelRetryReusesPcmAndIsTerminalAfterThreeAttempts()
    {
        int decodes = 0, calls = 0;
        var track = Track();
        Task<float[]> Decode(string p, long s, long e, CancellationToken ct) { decodes++; Assert.Equal(90000, s); Assert.Equal(100000, e); return Task.FromResult(new float[320000]); }
        var data = await TrackAnalyzer.Analyze("synthetic", track, default, (pcm, ct) => {
            calls++; if (calls < 3) throw new IOException(); return (Score, [Score]);
        }, Decode);
        Assert.True(data.Complete); Assert.Equal(1, decodes); Assert.Equal(3, calls);
        Assert.False(FeaturesData.NeedsAnalysis(new("synthetic", AnalysisFeature.Signature(track), AnalysisVersions.AnalyzerVersion, data.ToJson(), false), AnalysisFeature.Signature(track)));
        data = await TrackAnalyzer.Analyze("synthetic", track, default, (pcm, ct) => throw new IOException(), Decode);
        Assert.False(data.Complete); Assert.Equal(3, data.AnalysisAttempts);
        var failed = new FeaturesRow("synthetic", "s", AnalysisVersions.AnalyzerVersion, data.ToJson(), true);
        Assert.False(FeaturesData.NeedsAnalysis(failed, "s")); Assert.True(FeaturesData.NeedsAnalysis(failed, "changed"));
        Assert.True(FeaturesData.NeedsAnalysis(failed with { AnalyzerVersion = 4 }, "s"));
        Assert.True(FeaturesData.NeedsAnalysis(failed with { Data = FeaturesData.Of(null, null).ToJson() }, "s"));
    }
    [Fact]
    public async Task CancellationDoesNotBecomeFailureAndWindowsNeverCrossSeams()
    {
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TrackAnalyzer.Analyze("synthetic", Track(), cancel.Token, (_, _) => (Score, [])));
        var lengths = new List<int>();
        var data = await TrackAnalyzer.Analyze("synthetic", Track(100000), default, (pcm, ct) => {
            lengths.Add(pcm.Length); return (Score, [Score]);
        }, (_, _, _, _) => Task.FromResult(new float[320000]));
        Assert.Equal(new[] {320000, 320000, 320000}, lengths);
        Assert.Empty(AnalysisEvidence.Parse(data.AnalysisEvidence)!.AdditionalReasons);
    }
    [Fact]
    public async Task FailedAdditionalRoundKeepsFirstPassAndIncompleteV5CannotMasqueradeAsCurrent()
    {
        int n = 0;
        var data = await TrackAnalyzer.Analyze("synthetic", Track(100000), default, (pcm, ct) => {
            var score = ++n == 1 ? Score with { Vocal = 0.05 } : Score;
            return (score, [score]);
        }, (_, start, _, _) => start == 130000 ? throw new IOException() : Task.FromResult(new float[320000]));
        var e = AnalysisEvidence.Parse(data.AnalysisEvidence)!;
        Assert.True(data.Complete);
        Assert.Contains("additional_failure_first_pass_retained", e.AdditionalReasons);
        Assert.Equal(3, e.ScoredSegments().Length);
        var incomplete = FeaturesData.Of(null, Score);
        Assert.Null(FeaturesData.FromRow(new("s", "sig", 5, incomplete.ToJson(), false)));
        Assert.NotNull(FeaturesData.FromRow(new("s", "sig", 4, incomplete.ToJson(), false)));
        Assert.Equal(e.Aggregate(), AnalysisEvidence.Parse(FeaturesData.Parse(data.ToJson())!.AnalysisEvidence)!.Aggregate());
    }

    [Fact]
    public async Task ConflictsAddAtMostThirtySecondsAndShortFragmentsAreExplicitFailures()
    {
        int n = 0;
        var data = await TrackAnalyzer.Analyze("synthetic", Track(100000), default, (pcm, ct) => {
            var score = ++n == 1 ? Score with { Vocal = 0.05 } : Score;
            return (score, [score]);
        }, (_, _, _, _) => Task.FromResult(new float[320000]));
        var e = AnalysisEvidence.Parse(data.AnalysisEvidence)!;
        Assert.Equal(6, e.Segments.Length); Assert.Contains("voice_segment_conflict", e.AdditionalReasons);
        Assert.Equal(30_000, e.Segments.Where(s => s.Additional).Sum(s => s.EndMs - s.StartMs));
        data = await TrackAnalyzer.Analyze("synthetic", Track(20), default, (_, _) => throw new Exception("must not infer"),
            (_, _, _, _) => Task.FromResult(new float[640]));
        Assert.False(data.Complete); Assert.Equal("decode:insufficient_samples", AnalysisEvidence.Parse(data.AnalysisEvidence)!.Segments[0].Error);
    }

    [Fact]
    public async Task WholeTrackWindowAllowsSlightMetadataDurationOverestimateAndMp3ProbeMeasuresFrames()
    {
        var wholeTrack = new Track { Id = 2, TrackKey = "short", Title = "Short", FileName = "short.mp3", Dir = "", ArtistDisplay = "", DurationMs = 32_736 };
        var data = await TrackAnalyzer.Analyze("synthetic", wholeTrack, default, (_, _) => (Score, [Score]),
            (_, _, _, _) => Task.FromResult(new float[32_100 * 32])); // 32.1s real PCM vs 32.736s metadata
        Assert.True(data.Complete);

        // Synthetic MPEG1 Layer-3 128kbps 44.1kHz frames (417 bytes each, 1152 samples ~= 26.122ms/frame) + ID3v2 header + ID3v1 footer
        using var ms = new MemoryStream();
        ms.Write("ID3"u8);
        ms.Write([3, 0, 0, 0, 0, 0, 10]); // 10-byte ID3v2 body
        ms.Write(new byte[10]);
        for (int i = 0; i < 100; i++)
        {
            ms.Write([0xFF, 0xFB, 0x90, 0x00]); // MPEG1, Layer III, 128 kbps, 44100 Hz, no padding -> 417 bytes
            ms.Write(new byte[413]);
        }
        ms.Write("TAG"u8);
        ms.Write(new byte[125]);
        var probed = PcmDecoder.ProbeMp3FrameDurationMs(ms.ToArray());
        Assert.NotNull(probed);
        Assert.InRange(probed!.Value, 2600, 2625);
        Assert.Null(PcmDecoder.ProbeMp3FrameDurationMs("not-an-mp3"u8));
    }
}
