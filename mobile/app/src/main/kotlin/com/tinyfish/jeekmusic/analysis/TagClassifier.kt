package com.tinyfish.jeekmusic.analysis

import com.tinyfish.jeekmusic.data.db.TrackFeaturesEntity

/** 智能标签的四个维度（需求 M-1）：每首歌在每个维度上最多一个标签。 */
enum class TagDimension { MOOD, VOICE, GENRE, CALMNESS }

enum class Tag(val dimension: TagDimension) {
    SPORT(TagDimension.MOOD),
    NON_SPORT(TagDimension.MOOD),
    VOCAL(TagDimension.VOICE),
    INSTRUMENTAL(TagDimension.VOICE),
    CLASSICAL(TagDimension.GENRE),
    NON_CLASSICAL(TagDimension.GENRE),
    CALM(TagDimension.CALMNESS),
    NON_CALM(TagDimension.CALMNESS),
    ;

    companion object {
        /** 旧版本曲风分"古典 / 流行"、氛围分"运动 / 安静"，保存的筛选和手动修正里可能还是 POP、QUIET。 */
        private const val LEGACY_POP = "POP"
        private const val LEGACY_QUIET = "QUIET"

        fun of(dimension: TagDimension, value: String?): Tag? = when {
            dimension == TagDimension.GENRE && value == LEGACY_POP -> NON_CLASSICAL
            dimension == TagDimension.MOOD && value == LEGACY_QUIET -> NON_SPORT
            else -> entries.firstOrNull { it.dimension == dimension && it.name == value }
        }
        fun of(dimension: TagDimension): List<Tag> = entries.filter { it.dimension == dimension }
    }
}

/**
 * 历史枚举兼容；所有值都采用固定普通阈值，不再提供选择。
 * [legacy] 是旧的规则分类器（还没用模型重新分析的歌）使用的阈值。
 */
enum class Sensitivity(val sport: Double, val legacy: Double) {
    LOOSE(3.25, 0.60),
    NORMAL(3.25, 0.60),
    STRICT(3.25, 0.60),
}

/** YAMNet 模型给出的几组得分（docs/design.md §6.3）。 */
data class ModelScores(
    /** ln(人声类 / 乐器类)，越大越像有人声。 */
    val vocal: Double,
    /** ln(古典曲风类 / 其他曲风类)，越大越像古典（v3 的分析结果是 ln(古典类和乐器类 / 流行类)，见 [TagClassifier.genre]）。 */
    val classical: Double,
    /** 舒缓类（Tender、Sad、Lullaby……）的得分之和。 */
    val calm: Double,
    /** 动感类（Exciting、Dance、Drum……）的得分之和。 */
    val energy: Double,
    /** Orchestra 的得分：以前用来排除大编制管弦乐段落（不算"安静"），现在没有用到，留着供校准分析。 */
    val orchestra: Double,
)

/** CLAP2-XXS 零样本分类（AnalyzerVersion = 7）。 */
object TagClassifier {
    /**
     * [classicalTitle]：歌名或专辑名里有古典作品的标志（[ClassicalTitles]），模型判为非古典时用它补救（需求 M-10）。
     */
    fun classify(f: TrackFeaturesEntity, @Suppress("UNUSED_PARAMETER") sensitivity: Sensitivity, classicalTitle: Boolean = false): Map<TagDimension, Tag?> {
        val m = f.modelScores()
        if (f.analyzerVersion != TagRepository.ANALYZER_VERSION || m == null) {
            return if (classicalTitle) mapOf(TagDimension.GENRE to Tag.CLASSICAL) else emptyMap()
        }
        val ev7 = AnalysisEvidence.parse(f.analysisEvidence)
        val a7 = ev7?.takeIf { it.contract == TagRepository.ANALYZER_VERSION && it.complete }?.aggregate()
        val vocal = a7?.vocal ?: m.vocal
        val classical = a7?.classical ?: m.classical
        val sport = a7?.sport ?: m.energy
        val calm = a7?.calm ?: m.calm
        val isSport = sport >= Clap2Model.SPORT_THRESHOLD
        return mapOf(
            TagDimension.MOOD to if (isSport) Tag.SPORT else Tag.NON_SPORT,
            TagDimension.VOICE to if (vocal >= Clap2Model.VOCAL_THRESHOLD) Tag.VOCAL else Tag.INSTRUMENTAL,
            TagDimension.GENRE to if (classicalTitle || classical >= Clap2Model.CLASSICAL_THRESHOLD) Tag.CLASSICAL else Tag.NON_CLASSICAL,
            TagDimension.CALMNESS to if (f.failed) null else if (!isSport && calm >= Clap2Model.CALM_THRESHOLD) Tag.CALM else Tag.NON_CALM,
        )
    }
}

fun TrackFeaturesEntity.modelScores(): ModelScores? {
    return ModelScores(
        vocal = vocalScore ?: return null,
        classical = classicalScore ?: return null,
        calm = calmLevel ?: return null,
        energy = energyLevel ?: return null,
        orchestra = orchestraLevel ?: return null,
    )
}

fun TrackFeaturesEntity.complete() = !failed && modelScores() != null && AnalysisEvidence.parse(analysisEvidence)?.let { it.complete && it.contract == analyzerVersion } == true
fun TrackFeaturesEntity.usable() = analyzerVersion == TagRepository.ANALYZER_VERSION && complete()
