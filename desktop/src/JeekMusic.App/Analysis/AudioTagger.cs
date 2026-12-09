using JeekMusic.Core.Analysis;
using Microsoft.ML.OnnxRuntime;

namespace JeekMusic.Analysis;

/// <summary>与移动端同一份 CLAP2-XXS QInt8 音频塔 ONNX，按最多 10 秒切片提取 224 维音频嵌入并投影为四维得分。</summary>
public sealed class AudioTagger : IDisposable
{
    readonly InferenceSession _session;
    readonly string[] _outputs;
    static readonly long[] PatchesShape = [1, Clap2Model.MaxPatches, Clap2Model.PatchDim];
    static readonly long[] CoordShape = [1, Clap2Model.MaxPatches, 2];
    static readonly long[] ValidShape = [1, Clap2Model.MaxPatches];

    public AudioTagger()
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
        _session = new InferenceSession(Path.Combine(JeekMusic.Infrastructure.AppPaths.AppDir, "Models", Clap2Model.ModelFileName), options);
        _outputs = _session.OutputNames.ToArray();
    }

    public ModelScores? Analyze(float[] pcm, CancellationToken ct = default)
        => AnalyzeWindows(pcm, ct).Mean;

    public ModelScores? Analyze(float[] pcm, int sampleRate, CancellationToken ct = default)
        => AnalyzeWindows(sampleRate == Clap2Model.SampleRate ? pcm : PcmMath.Downsample(pcm, sampleRate, Clap2Model.SampleRate), ct).Mean;

    public (ModelScores? Mean, ModelScores[] Frames) AnalyzeWindows(float[] pcm, CancellationToken ct = default)
        => AnalyzeObserved(pcm, ct, null);

    public (ModelScores? Mean, ModelScores[] Frames) AnalyzeObserved(float[] pcm, CancellationToken ct, Action<int, float[]>? observe)
    {
        if (pcm.Length < Clap2Model.MinSamples) return (null, []);
        var chunks = new List<(int Offset, int Length)>();
        for (int offset = 0; offset < pcm.Length; offset += Clap2Model.MaxSamples)
        {
            int len = Math.Min(Clap2Model.MaxSamples, pcm.Length - offset);
            if (chunks.Count > 0 && len < Clap2Model.SampleRate / 2) break;
            chunks.Add((offset, len));
        }
        var windows = new List<ModelScores>(chunks.Count);
        var sum = new double[Clap2Model.EmbeddingDim];
        using var options = new RunOptions();
        for (int n = 0; n < chunks.Count; n++)
        {
            ct.ThrowIfCancellationRequested();
            var (offset, len) = chunks[n];
            var input = Clap2Model.ExtractPatches(pcm.AsSpan(offset, len));
            using var patchesTensor = OrtValue.CreateTensorValueFromMemory(input.Patches, PatchesShape);
            using var coordTensor = OrtValue.CreateTensorValueFromMemory(input.PatchCoord, CoordShape);
            using var validTensor = OrtValue.CreateTensorValueFromMemory(input.PatchValid, ValidShape);
            var inputs = new Dictionary<string, OrtValue>(3)
            {
                ["patches"] = patchesTensor,
                ["patch_coord"] = coordTensor,
                ["patch_valid"] = validTensor,
            };
            using var output = _session.Run(options, inputs, _outputs);
            var emb = output[0].GetTensorDataAsSpan<float>();
            if (emb.Length != Clap2Model.EmbeddingDim) throw new InvalidDataException("CLAP2 嵌入维度不匹配");
            foreach (var v in emb) if (!float.IsFinite(v)) throw new InvalidDataException("Non-finite CLAP2 output");
            observe?.Invoke(n, emb.ToArray());
            windows.Add(Clap2Model.Score(emb));
            for (int i = 0; i < sum.Length; i++) sum[i] += emb[i];
        }
        var meanEmb = new float[Clap2Model.EmbeddingDim];
        for (int i = 0; i < meanEmb.Length; i++) meanEmb[i] = (float)(sum[i] / chunks.Count);
        return (Clap2Model.Score(meanEmb), windows.ToArray());
    }

    public void Dispose() => _session.Dispose();
}
