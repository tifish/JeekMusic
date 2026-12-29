namespace JeekMusic.Core.Analysis;

/// <summary>
/// 分析用 PCM 的取样窗口、下混和抽取（移动端 PcmDecoder.kt 中与平台无关的部分，移动端设计 §6.2）。
/// 两端用同样的算法，保证喂给模型的 16kHz 输入一样。解码本身各端自己做。
/// </summary>
public static class PcmMath
{
    /// <summary>Half-open source intervals, bounded by the logical track (including CUE).</summary>
    public static IReadOnlyList<(long StartMs, long EndMs)> Windows(long startMs, long durationMs)
    {
        if (durationMs <= 0) return [];
        if (durationMs < 40_000) return [(startMs, startMs + durationMs)];
        // Avoid overlap on 40–50 second tracks.
        var result = new List<(long StartMs, long EndMs)>();
        foreach (var p in new[] { .3, .5, .7 })
        {
            var from = Math.Min(startMs + (long)(durationMs * p), startMs + durationMs - 10_000);
            if (result.Count > 0) from = Math.Max(from, result[^1].EndMs);
            if (from + 10_000 <= startMs + durationMs) result.Add((from, from + 10_000));
        }
        return result;
    }

    public static IReadOnlyList<(long StartMs, long EndMs)> AdditionalWindows(long startMs, long durationMs,
        IReadOnlyList<(long StartMs, long EndMs)> used)
    {
        if (durationMs < 40_000) return []; // Already sampled the complete short track.
        var trackEnd = startMs + durationMs;
        var result = new List<(long StartMs, long EndMs)>();
        bool TryAdd(long from)
        {
            var end = from + 10_000;
            if (from < startMs || end > trackEnd) return false;
            if (used.Concat(result).Any(w => from < w.EndMs && end > w.StartMs)) return false;
            result.Add((from, end));
            return true;
        }
        // Extend each initial body window (30%/50%/70%) by +10s to form 3x20s body coverage,
        // avoiding intro (10%) and outro (85%) dilution.
        foreach (var w in used)
        {
            if (!TryAdd(w.EndMs)) TryAdd(w.StartMs - 10_000);
            if (result.Count == 3) break;
        }
        return result;
    }

    /// <summary>Arithmetic channel mean, finite and clamped to [-1,1]. Not BS.1770 loudness.</summary>
    public static float[] MixToMono(ReadOnlySpan<float> interleaved, int channels)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        var mono = new float[interleaved.Length / channels];
        for (var i = 0; i < mono.Length; i++)
        {
            double sum = 0;
            for (var c = 0; c < channels; c++)
            {
                var v = interleaved[i * channels + c];
                sum += float.IsFinite(v) ? Math.Clamp(v, -1f, 1f) : 0;
            }
            mono[i] = (float)(sum / channels);
        }
        return mono;
    }

    /// <summary>v5 contract: box reduction, linear interpolation for upsampling, floor output length.</summary>
    public static float[] Downsample(float[] input, int sourceRate, int target)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceRate, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(target, 1);
        if (sourceRate == target) return input;
        return Downsample(input.AsSpan(), sourceRate, target);
    }

    /// <summary>Span overload avoiding intermediate array copies when decoding pooled buffers.</summary>
    public static float[] Downsample(ReadOnlySpan<float> input, int sourceRate, int target)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceRate, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(target, 1);
        if (sourceRate == target) return input.ToArray();
        var ratio = (double)sourceRate / target;
        var output = new float[(int)(input.Length / ratio)];
        for (var i = 0; i < output.Length; i++)
        {
            var position = i * ratio;
            var from = (int)position;
            if (sourceRate < target)
            {
                output[i] = (float)(input[from] + (input[Math.Min(from + 1, input.Length - 1)] - input[from]) * (position - from));
                continue;
            }
            var to = Math.Min(input.Length, Math.Max((int)((i + 1) * ratio), from + 1));
            var sum = 0f;
            for (var j = from; j < to; j++) sum += input[j];
            output[i] = sum / (to - from);
        }
        return output;
    }

}
