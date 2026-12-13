using JeekMusic.Core.Analysis;

namespace JeekMusic.Core.Tests.Analysis;

public sealed class AnalysisEvidenceTests
{
    [Fact]
    public void SharedAggregationAndSerialization()
    {
        var calm = new ModelScores(-0.15, 0.10, 0.14, -0.08, 0.0);
        var sport = new ModelScores(0.12, -0.10, 0.05, 0.11, 0.0);
        var e7 = new AnalysisEvidence(7, [
            new(0, 10000, false, 320000, 1, 1, calm, [calm], null),
            new(20000, 30000, false, 320000, 1, 1, sport, [sport], null),
        ], [], true, null, 42);
        Assert.True(e7.Complete);
        var a = e7.Aggregate()!;
        Assert.Equal(a, AnalysisEvidence.Parse(e7.ToJson())!.Aggregate());
        Assert.Contains("voice_segment_conflict", e7.Reasons());
        Assert.Contains("mood_segment_conflict", e7.Reasons());
        Assert.Null(AnalysisEvidence.Parse("""{"contract":5,"segments":[],"additional_reasons":[],"feature_complete":true,"elapsed_ms":1}"""));
        var f = new TrackFeatures(7, null, 0, -20, 0, 0, 0, 0, calm.Vocal, -0.10, calm.Calm, calm.Energy, 0, e7.ToJson());
        Assert.Equal(Tag.CLASSICAL, TagClassifier.Classify(f, Sensitivity.NORMAL, true)[TagDimension.GENRE]);
    }
    [Theory]
    [InlineData(40000)] [InlineData(45000)] [InlineData(100000)] [InlineData(300000)]
    public void SamplingIsBoundedAndDoesNotOverlap(long duration)
    {
        var initial = PcmMath.Windows(90000, duration);
        var extra = PcmMath.AdditionalWindows(90000, duration, initial);
        Assert.InRange(extra.Count, 0, 3);
        Assert.InRange(extra.Sum(w => w.EndMs - w.StartMs), 0, 30000);
        if (duration >= 100000) Assert.Equal(3, extra.Count);
        var all = initial.Concat(extra).OrderBy(w => w.StartMs).ToArray();
        Assert.All(all, w => { Assert.True(w.StartMs >= 90000); Assert.True(w.EndMs <= 90000 + duration); });
        for (int i = 1; i < all.Length; i++) Assert.True(all[i - 1].EndMs <= all[i].StartMs);
        Assert.Empty(PcmMath.AdditionalWindows(90000, 30000, PcmMath.Windows(90000, 30000)));
    }
    [Fact]
    public void LowRateAndChannelsStayWithinContract()
    {
        Assert.Equal(new float[] { 0, .5f, 1, 1 }, PcmMath.Downsample([0, 1], 8000, 16000));
        Assert.Equal(16000, PcmMath.Downsample(new float[11025], 11025, 16000).Length);
        Assert.Empty(PcmMath.Downsample([], 8000, 16000));
        Assert.Equal(new float[] { 1, 0, .25f }, PcmMath.MixToMono([2, 2, -1, 1, float.NaN, .5f], 2));
    }
}
