namespace JeekMusic.Core.Analysis;

/// <summary>智能标签的四个维度（需求 M-1，移动端 TagClassifier.kt）。存储名（数据库、同步文件）是 MOOD、VOICE、GENRE、CALMNESS。</summary>
public enum TagDimension
{
    MOOD,
    VOICE,
    GENRE,
    CALMNESS,
}

/// <summary>智能标签。存储名同移动端：SPORT、NON_SPORT、VOCAL、INSTRUMENTAL、CLASSICAL、NON_CLASSICAL、CALM、NON_CALM。</summary>
public enum Tag
{
    SPORT,
    NON_SPORT,
    VOCAL,
    INSTRUMENTAL,
    CLASSICAL,
    NON_CLASSICAL,
    CALM,
    NON_CALM,
}

public static class Tags
{
    /// <summary>旧版本曲风分"古典 / 流行"、氛围分"运动 / 安静"，保存的筛选和手动修正里可能还是 POP、QUIET。</summary>
    private const string LegacyPop = "POP";

    private const string LegacyQuiet = "QUIET";

    public static readonly IReadOnlyList<Tag> All = Enum.GetValues<Tag>();

    public static TagDimension Dimension(this Tag tag) => tag switch
    {
        Tag.SPORT or Tag.NON_SPORT => TagDimension.MOOD,
        Tag.VOCAL or Tag.INSTRUMENTAL => TagDimension.VOICE,
        Tag.CALM or Tag.NON_CALM => TagDimension.CALMNESS,
        _ => TagDimension.GENRE,
    };

    /// <summary>存储名（数据库、同步文件里的值）就是枚举名，和移动端一致。</summary>
    public static string StorageName(this Tag tag) => tag.ToString();

    public static string StorageName(this TagDimension dimension) => dimension.ToString();

    public static TagDimension? ParseDimension(string? name) => name switch
    {
        "MOOD" => TagDimension.MOOD,
        "VOICE" => TagDimension.VOICE,
        "GENRE" => TagDimension.GENRE,
        "CALMNESS" => TagDimension.CALMNESS,
        _ => null,
    };

    /// <summary>移动端的 Tag.of(dimension, value)：存储名 → 标签，兼容旧值；不属于这个维度时返回 null。</summary>
    public static Tag? Of(TagDimension dimension, string? value)
    {
        if (dimension == TagDimension.GENRE && value == LegacyPop) return Tag.NON_CLASSICAL;
        if (dimension == TagDimension.MOOD && value == LegacyQuiet) return Tag.NON_SPORT;
        foreach (var tag in All)
        {
            if (tag.Dimension() == dimension && tag.StorageName() == value) return tag;
        }
        return null;
    }

    /// <summary>这个维度的所有标签。</summary>
    public static IReadOnlyList<Tag> Of(TagDimension dimension) => All.Where(t => t.Dimension() == dimension).ToList();
}

/// <summary>历史序列化枚举；所有输入统一采用固定普通规则。</summary>
public enum Sensitivity
{
    LOOSE,
    NORMAL,
    STRICT,
}

public static class SensitivityExtensions
{
    /// <summary>模型得分的运动阈值。</summary>
    public static double Sport(this Sensitivity s) => 3.25; // Legacy enum inputs all use the fixed normal policy.

    /// <summary>旧的规则分类器（还没用模型重新分析的歌）使用的阈值。</summary>
    public static double Legacy(this Sensitivity s) => 0.60;
}

/// <summary>YAMNet 模型给出的几组得分（移动端设计 §6.3）。</summary>
/// <param name="Vocal">ln(人声类 / 乐器类)，越大越像有人声。</param>
/// <param name="Classical">ln(古典曲风类 / 其他曲风类)，越大越像古典（v3 的分析结果是 ln(古典类和乐器类 / 流行类)）。</param>
/// <param name="Calm">舒缓类（Tender、Sad、Lullaby……）的得分之和。</param>
/// <param name="Energy">动感类（Exciting、Dance、Drum……）的得分之和。</param>
/// <param name="Orchestra">Orchestra 的得分：现在没有用到，留着供校准分析。</param>
public sealed record ModelScores(double Vocal, double Classical, double Calm, double Energy, double Orchestra);

/// <summary>
/// 一首歌的分析结果，对应移动端的 TrackFeaturesEntity（只保留分类用到的字段）。
/// 模型得分为 null 表示还没用模型分析过（旧版本的结果）。
/// </summary>
public sealed record TrackFeatures(
    int AnalyzerVersion,
    double? Bpm,
    double BpmConfidence,
    double Loudness,
    double LoudnessRange,
    double OnsetRate,
    double CentroidHz,
    double LowRatio,
    double? VocalScore = null,
    double? ClassicalScore = null,
    double? CalmLevel = null,
    double? EnergyLevel = null,
    double? OrchestraLevel = null,
    string? AnalysisEvidence = null)
{
    public ModelScores? ModelScores() =>
        VocalScore is { } v && ClassicalScore is { } c && CalmLevel is { } calm && EnergyLevel is { } e && OrchestraLevel is { } o
            ? new ModelScores(v, c, calm, e, o)
            : null;

    public AudioFeatures ToFeatures() => new(Bpm, BpmConfidence, Loudness, LoudnessRange, OnsetRate, CentroidHz, LowRatio);
}

/// <summary>CLAP2-XXS 零样本分类（AnalyzerVersion = 7）。</summary>
public static class TagClassifier
{
    /// <param name="f">分析结果（v7 CLAP2-XXS）</param>
    /// <param name="sensitivity">Legacy compatibility input; all values use fixed v7 thresholds.</param>
    /// <param name="classicalTitle">歌名或专辑名里有古典作品的标志（<see cref="ClassicalTitles"/>），模型判为非古典时用它补救（需求 M-10）</param>
    /// <returns>每个维度的标签；未分析或旧版本结果仅返回曲名古典补救（如有）</returns>
    public static IReadOnlyDictionary<TagDimension, Tag?> Classify(TrackFeatures f, Sensitivity sensitivity, bool classicalTitle = false)
    {
        if (f.AnalyzerVersion != AnalysisVersions.AnalyzerVersion || f.ModelScores() is not { } m)
        {
            var fallback = new Dictionary<TagDimension, Tag?>();
            if (classicalTitle) fallback[TagDimension.GENRE] = Tag.CLASSICAL;
            return fallback;
        }
        var ev7 = global::JeekMusic.Core.Analysis.AnalysisEvidence.Parse(f.AnalysisEvidence);
        var a7 = ev7?.Contract == AnalysisVersions.AnalyzerVersion && ev7.Complete ? ev7.Aggregate() : null;
        double vocal = a7?.Vocal ?? m.Vocal;
        double classical = a7?.Classical ?? m.Classical;
        double sport = a7?.Sport ?? m.Energy;
        double calm = a7?.Calm ?? m.Calm;
        bool isSport = sport >= Clap2Model.SportThreshold;
        return new Dictionary<TagDimension, Tag?>
        {
            [TagDimension.MOOD] = isSport ? Tag.SPORT : Tag.NON_SPORT,
            [TagDimension.VOICE] = vocal >= Clap2Model.VocalThreshold ? Tag.VOCAL : Tag.INSTRUMENTAL,
            [TagDimension.GENRE] = classicalTitle || classical >= Clap2Model.ClassicalThreshold ? Tag.CLASSICAL : Tag.NON_CLASSICAL,
            [TagDimension.CALMNESS] = !isSport && calm >= Clap2Model.CalmThreshold ? Tag.CALM : Tag.NON_CALM,
        };
    }
}

/// <summary>分析算法和分类规则的版本（移动端 TagRepository.kt）。</summary>
public static class AnalysisVersions
{
    /// <summary>分析算法版本：v7 切换为 CLAP2-XXS QInt8 音频塔 ONNX，旧结果在重新分析前按原规则保留。</summary>
    public const int AnalyzerVersion = 7;

    /// <summary>分类规则的版本：规则变了但不需要重新分析时提高，启动时按保存的版本判断是否全部重算一次。</summary>
    public const int RulesVersion = 11;

    public const string SourceAuto = "AUTO";
    public const string SourceManual = "MANUAL";
}
