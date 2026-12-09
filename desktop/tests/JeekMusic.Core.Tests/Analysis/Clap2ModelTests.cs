using System.Text.Json.Nodes;
using JeekMusic.Core.Analysis;
using Xunit;

namespace JeekMusic.Core.Tests.Analysis;

public sealed class Clap2ModelTests
{
    [Fact]
    public void ExtractPatchesMatchesOpenClipGoldenFixtures()
    {
        var root = SharedCases.Load("clap2-mel.json");
        foreach (var node in root["cases"]!.AsArray())
        {
            var c = node!.AsObject();
            int length = c["length"]!.GetValue<int>();
            int expectedValid = c["validPatches"]!.GetValue<int>();
            var wav = new float[length];
            for (int i = 0; i < length; i++)
            {
                double t = i / 32000.0;
                wav[i] = (float)(0.5 * Math.Sin(2 * Math.PI * 440.0 * t) + 0.25 * Math.Sin(2 * Math.PI * 1760.0 * t) + 0.1 * Math.Cos(2 * Math.PI * 95.0 * t));
            }
            var patch = Clap2Model.ExtractPatches(wav);
            Assert.Equal(expectedValid, patch.ValidPatches);
            Assert.Equal(Clap2Model.MaxPatches * Clap2Model.PatchDim, patch.Patches.Length);
            Assert.Equal(expectedValid, patch.PatchValid.Count(v => v));
            foreach (var cpNode in c["checkpoints"]!.AsArray())
            {
                var cp = cpNode!.AsObject();
                int pi = cp["patch"]!.GetValue<int>();
                var coord = cp["coord"]!.AsArray();
                Assert.Equal(coord[0]!.GetValue<long>(), patch.PatchCoord[pi * 2]);
                Assert.Equal(coord[1]!.GetValue<long>(), patch.PatchCoord[pi * 2 + 1]);
                Assert.True(patch.PatchValid[pi]);
                var first8 = cp["first8"]!.AsArray();
                for (int k = 0; k < 8; k++)
                    Assert.InRange(Math.Abs(patch.Patches[pi * Clap2Model.PatchDim + k] - first8[k]!.GetValue<double>()), 0, 0.05);
                double sum = 0;
                for (int k = 0; k < Clap2Model.PatchDim; k++) sum += patch.Patches[pi * Clap2Model.PatchDim + k];
                Assert.InRange(Math.Abs(sum - cp["sum"]!.GetValue<double>()), 0, 3.0);
            }
        }
    }

    [Fact]
    public void V7ClassifierAppliesCalibratedThresholdsAndExcludesCalmWhenSport()
    {
        static AnalysisEvidence Ev(double vocal, double classical, double calm, double sport)
        {
            var m = new ModelScores(vocal, classical, calm, sport, 0);
            var segs = new[]
            {
                new SegmentEvidence(0, 10000, false, 320000, 1, 1, m, [m], null),
                new SegmentEvidence(20000, 30000, false, 320000, 1, 1, m, [m], null),
                new SegmentEvidence(40000, 50000, false, 320000, 1, 1, m, [m], null),
            };
            return new AnalysisEvidence(7, segs, [], true, null, 280);
        }

        var calmVocal = Ev(-0.01, -0.05, 0.06, -0.04);
        var f1 = new TrackFeatures(7, 80, 2, -14, 3, 2, 1000, 0.2, -0.01, -0.05, 0.06, -0.04, 0, calmVocal.ToJson());
        var t1 = TagClassifier.Classify(f1, Sensitivity.NORMAL);
        Assert.Equal(Tag.VOCAL, t1[TagDimension.VOICE]);
        Assert.Equal(Tag.NON_CLASSICAL, t1[TagDimension.GENRE]);
        Assert.Equal(Tag.NON_SPORT, t1[TagDimension.MOOD]);
        Assert.Equal(Tag.CALM, t1[TagDimension.CALMNESS]);

        // Even if calm >= 0.030, SPORT excludes CALM.
        var sportAndCalm = Ev(-0.06, 0.05, 0.04, 0.04);
        var f2 = new TrackFeatures(7, 130, 5, -8, 2, 4, 2000, 0.3, -0.06, 0.05, 0.04, 0.04, 0, sportAndCalm.ToJson());
        var t2 = TagClassifier.Classify(f2, Sensitivity.NORMAL);
        Assert.Equal(Tag.INSTRUMENTAL, t2[TagDimension.VOICE]);
        Assert.Equal(Tag.CLASSICAL, t2[TagDimension.GENRE]);
        Assert.Equal(Tag.SPORT, t2[TagDimension.MOOD]);
        Assert.Equal(Tag.NON_CALM, t2[TagDimension.CALMNESS]);

        // Round-trip v7 JSON contract parsing.
        var parsed = AnalysisEvidence.Parse(calmVocal.ToJson());
        Assert.NotNull(parsed);
        Assert.Equal(7, parsed!.Contract);
        Assert.True(parsed.Complete);
        Assert.Empty(parsed.Reasons());
    }
}
