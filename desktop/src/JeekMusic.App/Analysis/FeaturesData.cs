using System.Text.Json;
using System.Text.Json.Serialization;
using JeekMusic.Core.Analysis;
using JeekMusic.Library;

namespace JeekMusic.Analysis;

/// <summary>
/// track_features.data 里存的分析结果（JSON）：声学特征和模型得分，字段同移动端的 TrackFeaturesEntity。
/// 也是同步文件里分析结果的格式（需求 SY-8，设计 §11.4）。
/// </summary>
public sealed record FeaturesData(
    double? Bpm,
    double BpmConfidence,
    double Loudness,
    double LoudnessRange,
    double OnsetRate,
    double CentroidHz,
    double LowRatio,
    double? VocalScore,
    double? ClassicalScore,
    double? CalmLevel,
    double? EnergyLevel,
    double? OrchestraLevel,
    string? AnalysisEvidence = null,
    int AnalysisAttempts = 0)
{
    public TrackFeatures ToFeatures(int analyzerVersion) =>
        new(analyzerVersion, Bpm, BpmConfidence, Loudness, LoudnessRange, OnsetRate, CentroidHz, LowRatio,
            VocalScore, ClassicalScore, CalmLevel, EnergyLevel, OrchestraLevel, AnalysisEvidence);

    public static FeaturesData Of(AudioFeatures? f, ModelScores? m) => new(
        f?.Bpm, f?.BpmConfidence ?? 0, f?.Loudness ?? -70, f?.LoudnessRange ?? 0, f?.OnsetRate ?? 0, f?.CentroidHz ?? 0, f?.LowRatio ?? 0,
        m?.Vocal, m?.Classical, m?.Calm, m?.Energy, m?.Orchestra);

    public bool Complete => ToFeatures(AnalysisVersions.AnalyzerVersion).ModelScores() is not null &&
        global::JeekMusic.Core.Analysis.AnalysisEvidence.Parse(AnalysisEvidence)?.Complete == true;

    [JsonIgnore]
    public bool CurrentComplete => ToFeatures(AnalysisVersions.AnalyzerVersion).ModelScores() is not null &&
        global::JeekMusic.Core.Analysis.AnalysisEvidence.Parse(AnalysisEvidence) is { Complete: true, Contract: AnalysisVersions.AnalyzerVersion };

    public static bool NeedsAnalysis(FeaturesRow? row, string signature)
    {
        if (row is null || row.Signature != signature || row.AnalyzerVersion != AnalysisVersions.AnalyzerVersion) return true;
        var data = Parse(row.Data);
        if (data is null) return true;
        if (!row.Failed && data.CurrentComplete) return false;
        // Attempts from a retired analyzer do not exhaust the current analyzer's retry budget.
        return data.AnalysisAttempts < 3 ||
            global::JeekMusic.Core.Analysis.AnalysisEvidence.Parse(data.AnalysisEvidence) is { Contract: < AnalysisVersions.AnalyzerVersion };
    }

    public string ToJson() => JsonSerializer.Serialize(this, AnalysisJson.Default.FeaturesData);

    public static FeaturesData? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize(json, AnalysisJson.Default.FeaturesData); }
        catch (JsonException) { return null; }
    }

    /// <summary>数据库行 → 分类用的特征；失败的、解析不了的返回 null。</summary>
    public static TrackFeatures? FromRow(FeaturesRow row) =>
        !row.Failed && row.AnalyzerVersion == AnalysisVersions.AnalyzerVersion && Parse(row.Data) is { CurrentComplete: true } data
            ? data.ToFeatures(row.AnalyzerVersion) : null;
}

/// <summary>导出给同步用的一首歌的分析结果（需求 SY-8）：带文件大小和时长作为校验。</summary>
public sealed record SharedFeatures(string TrackKey, int AnalyzerVersion, bool Failed, string? Data, long Size, long DurationMs);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FeaturesData))]
internal partial class AnalysisJson : JsonSerializerContext;
