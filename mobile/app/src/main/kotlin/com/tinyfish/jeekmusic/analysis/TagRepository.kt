package com.tinyfish.jeekmusic.analysis

import android.util.Log
import org.json.JSONObject
import com.tinyfish.jeekmusic.data.db.TagReviewEntity
import androidx.room.withTransaction
import com.tinyfish.jeekmusic.data.db.JeekDatabase
import com.tinyfish.jeekmusic.data.db.TagDao
import com.tinyfish.jeekmusic.data.db.TagOverrideEntity
import com.tinyfish.jeekmusic.data.db.TrackFeaturesEntity
import com.tinyfish.jeekmusic.data.db.TrackTagEntity
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import javax.inject.Inject
import javax.inject.Singleton
import com.tinyfish.jeekmusic.data.preference.answerRevision
import com.tinyfish.jeekmusic.data.preference.personalResults

/**
 * 一首歌的智能标签：[tags] 是最终结果（手动修正优先），[auto] 是自动识别的结果，
 * [manual] 是被手动修正过的维度。
 */
data class TagInfo(
    val tags: Map<TagDimension, Tag?>,
    val auto: Map<TagDimension, Tag?>,
    val manual: Set<TagDimension>,
    val features: TrackFeaturesEntity?,
)

/**
 * 智能标签的数据（docs/design.md §6.1）：track_tag = 每个维度手动修正优先，否则用分类器的结果。
 * 1 万首规模下全部重算只需要几十毫秒，所以分析结果或设置变化后直接全部重算。
 */
@Singleton
class TagRepository @Inject constructor(
    private val db: JeekDatabase,
    private val dao: TagDao,
    private val settings: SettingsRepository,
    private val feedback: com.tinyfish.jeekmusic.data.preference.DailyLearningFeedback,
) {
    private val mutex = Mutex()
    init { feedback.resultsChanged={ recomputeAll() } }

    fun pendingCount(): Flow<Int> = dao.observePendingCount(ANALYZER_VERSION)

    suspend fun recomputeAll() = mutex.withLock {
        val fingerprint = desktopHeadsFingerprint()
        db.withTransaction { recomputeCore() }
        if (fingerprint != null) feedback.store.setLocal(KEY_APPLIED_DESKTOP_HEADS, fingerprint)
    }

    private fun desktopHeadsFingerprint(): String? {
        val raw = feedback.store.local("desktop-heads") ?: return null
        val revisions = TagDimension.entries.joinToString("|") { "${it.name}:${feedback.answerRevision(it.name)}" }
        return "${feedback.store.generation}:$revisions:$raw"
    }

    private suspend fun recomputeCore() {
        val sensitivity = Sensitivity.NORMAL
        val overrideRows = dao.overrides()
        val overrides = overrideRows.groupBy { it.trackKey }.mapValues { (_, list) -> list.mapTo(HashSet()) { it.dimension } }
        val classicalTitles = dao.titles().filter { ClassicalTitles.matches(it.title, it.album) }.mapTo(HashSet()) { it.trackKey }
        val features = dao.allFeatures()
        val auto = features.filter { it.usable() }.flatMap { f ->
            val manual = overrides[f.trackKey].orEmpty()
            TagClassifier.classify(f, sensitivity, f.trackKey in classicalTitles).mapNotNull { (dimension, tag) ->
                if (dimension.name in manual || tag == null) null else TrackTagEntity(f.trackKey, dimension.name, tag.name, SOURCE_AUTO)
            }
        }
        val personalMap = feedback.personalResults()
        val personal = if (personalMap.isEmpty()) {
            emptyList()
        } else {
            val signatures = db.trackDao().signatures().associate { it.trackKey to "${it.dateModified}:${it.size}" }
            personalMap.flatMap { (key, saved) ->
                if (saved.optString("signature") != signatures[key]) emptyList() else {
                    val result = saved.getJSONObject("heads")
                    TagDimension.entries.mapNotNull { d ->
                        val value = result.optJSONObject(d.name)?.optString("value")
                        if (d.name in overrides[key].orEmpty() || d == TagDimension.GENRE && key in classicalTitles) null
                        else Tag.of(d, value)?.let { TrackTagEntity(key, d.name, it.name, "PERSONAL") }
                    }
                }
            }
        }
        val learned = personal.mapTo(HashSet()) { it.trackKey to it.dimension }
        val combined = auto.filter { (it.trackKey to it.dimension) !in learned } + personal
        val manual = overrideRows.mapNotNull { o ->
            val dimension = TagDimension.entries.firstOrNull { it.name == o.dimension } ?: return@mapNotNull null
            overrideTag(dimension, o.value)?.let { TrackTagEntity(o.trackKey, o.dimension, it.name, SOURCE_MANUAL) }
        }
        dao.clearTags()
        val covered = (combined + manual).filter { it.dimension == TagDimension.GENRE.name }.mapTo(HashSet()) { it.trackKey }
        val titleOnly = classicalTitles.filter { it !in covered && TagDimension.GENRE.name !in overrides[it].orEmpty() }
            .map { TrackTagEntity(it, TagDimension.GENRE.name, Tag.CLASSICAL.name, SOURCE_AUTO) }
        dao.insertTags(combined + manual + titleOnly)
    }

    /** 仅重算受影响曲目的 track_tag，避免单曲/批量手动修正时清空并重算整库标签。 */
    private suspend fun recomputeTracks(keys: Set<String>, personalMap: Map<String, JSONObject>) {
        if (keys.isEmpty()) return
        val keyList = keys.toList()
        val sensitivity = Sensitivity.NORMAL
        val overrideRows = keyList.chunked(SQL_CHUNK).flatMap { dao.overridesByKeys(it) }
        val overrides = overrideRows.groupBy { it.trackKey }.mapValues { (_, list) -> list.mapTo(HashSet()) { it.dimension } }
        val classicalTitles = keyList.chunked(SQL_CHUNK).flatMap { dao.titlesByKeys(it) }
            .filter { ClassicalTitles.matches(it.title, it.album) }
            .mapTo(HashSet()) { it.trackKey }
        val features = keyList.chunked(SQL_CHUNK).flatMap { dao.currentFeaturesByKeys(it) }
        val auto = features.filter { it.usable() }.flatMap { f ->
            val manual = overrides[f.trackKey].orEmpty()
            TagClassifier.classify(f, sensitivity, f.trackKey in classicalTitles).mapNotNull { (dimension, tag) ->
                if (dimension.name in manual || tag == null) null else TrackTagEntity(f.trackKey, dimension.name, tag.name, SOURCE_AUTO)
            }
        }
        val matchingPersonal = keys.mapNotNull { k -> personalMap[k]?.let { k to it } }
        val personal = if (matchingPersonal.isEmpty()) {
            emptyList()
        } else {
            val signatures = matchingPersonal.map { it.first }.chunked(SQL_CHUNK)
                .flatMap { db.trackDao().signaturesByKeys(it) }
                .associate { it.trackKey to "${it.dateModified}:${it.size}" }
            matchingPersonal.flatMap { (key, saved) ->
                if (saved.optString("signature") != signatures[key]) emptyList() else {
                    val result = saved.getJSONObject("heads")
                    TagDimension.entries.mapNotNull { d ->
                        val value = result.optJSONObject(d.name)?.optString("value")
                        if (d.name in overrides[key].orEmpty() || d == TagDimension.GENRE && key in classicalTitles) null
                        else Tag.of(d, value)?.let { TrackTagEntity(key, d.name, it.name, "PERSONAL") }
                    }
                }
            }
        }
        val learned = personal.mapTo(HashSet()) { it.trackKey to it.dimension }
        val combined = auto.filter { (it.trackKey to it.dimension) !in learned } + personal
        val manual = overrideRows.mapNotNull { o ->
            val dimension = TagDimension.entries.firstOrNull { it.name == o.dimension } ?: return@mapNotNull null
            overrideTag(dimension, o.value)?.let { TrackTagEntity(o.trackKey, o.dimension, it.name, SOURCE_MANUAL) }
        }
        val covered = (combined + manual).filter { it.dimension == TagDimension.GENRE.name }.mapTo(HashSet()) { it.trackKey }
        val titleOnly = classicalTitles.filter { it !in covered && TagDimension.GENRE.name !in overrides[it].orEmpty() }
            .map { TrackTagEntity(it, TagDimension.GENRE.name, Tag.CLASSICAL.name, SOURCE_AUTO) }
        val rows = combined + manual + titleOnly
        keyList.chunked(SQL_CHUNK).forEach { dao.deleteTagsForTracks(it) }
        if (rows.isNotEmpty()) dao.insertTags(rows)
    }

    /**
     * 曲风规则改过之后（只有古典 / 非古典，原来没有曲风的歌现在是非古典）需要重算一次：App 启动时检查。
     */
    suspend fun recomputeIfRulesChanged() {
        val saved = settings.current().tagRulesVersion
        mutex.withLock {
            val hasObsolete = dao.hasObsoleteFeatures(ANALYZER_VERSION)
            val fingerprint = desktopHeadsFingerprint()
            val headsChanged = fingerprint != null && fingerprint != feedback.store.local(KEY_APPLIED_DESKTOP_HEADS)
            if (!hasObsolete && saved >= RULES_VERSION && !headsChanged) return@withLock
            db.withTransaction {
                val removed = if (hasObsolete) dao.deleteObsoleteFeatures(ANALYZER_VERSION) else 0
                if (removed > 0 || saved < RULES_VERSION || headsChanged) recomputeCore()
            }
            if (fingerprint != null) feedback.store.setLocal(KEY_APPLIED_DESKTOP_HEADS, fingerprint)
        }
        if (saved >= RULES_VERSION) return
        settings.setTagRulesVersion(RULES_VERSION)
        Log.i(TAG, "tag rules $saved -> $RULES_VERSION: recomputed ${dao.countTags()} tags")
    }

    /**
     * 手动修正的值。旧版本的曲风有"流行"（POP）和"都不是"（null），现在都算非古典。
     */
    private fun overrideTag(dimension: TagDimension, value: String?): Tag? =
        Tag.of(dimension, value) ?: when (dimension) {
            TagDimension.GENRE -> Tag.NON_CLASSICAL
            TagDimension.MOOD -> Tag.NON_SPORT
            TagDimension.VOICE, TagDimension.CALMNESS -> null
        }

    /** 手动修正（需求 M-4）：[tag] 为 null 表示"这个维度的哪个标签都不是"（只有氛围可以）。 */
    suspend fun setManual(trackKey: String, dimension: TagDimension, tag: Tag?) = mutex.withLock {
        require(tag == null || tag.dimension == dimension) { "Invalid tag dimension" }
        require(dimension != TagDimension.CALMNESS || tag != null) { "Use clearManual to restore automatic calmness" }
        val generation=feedback.prepare()
        val track=libraryTrackSignature(trackKey)
        val personal = feedback.personalResults()
        db.withTransaction {
            val before = reviewSnapshot(trackKey, personal)
            dao.setOverride(TagOverrideEntity(trackKey, dimension.name, tag?.name))
            recomputeTracks(setOf(trackKey), personal)
            dao.saveReview(TagReviewEntity(trackKey = trackKey, record = JSONObject()
                .put("recordedAt", System.currentTimeMillis()).put("provenance", "manual_correction_not_independent_truth").put("learningGeneration",generation).put("learningDevice",feedback.store.deviceId).put("recordingSignature",track).put("explicitCorrections",JSONObject().put(dimension.name,tag?.name ?: JSONObject.NULL))
                .put("before", before).put("after", reviewSnapshot(trackKey, personal)).toString()))
        }
        feedback.schedule()
    }

    /** 恢复自动识别。 */
    suspend fun clearManual(trackKey: String, dimension: TagDimension) = mutex.withLock {
        val generation=feedback.prepare()
        val track=libraryTrackSignature(trackKey)
        val personal = feedback.personalResults()
        db.withTransaction {
            val before = reviewSnapshot(trackKey, personal)
            dao.clearOverride(trackKey, dimension.name)
            recomputeTracks(setOf(trackKey), personal)
            dao.saveReview(TagReviewEntity(trackKey = trackKey, record = JSONObject()
                .put("recordedAt", System.currentTimeMillis()).put("provenance", "restore_automatic").put("learningGeneration",generation).put("learningDevice",feedback.store.deviceId).put("recordingSignature",track).put("explicitCorrections",JSONObject().put(dimension.name,JSONObject.NULL))
                .put("before", before).put("after", reviewSnapshot(trackKey, personal)).toString()))
        }
        feedback.schedule()
    }

    private suspend fun libraryTrackSignature(key: String) =
        db.trackDao().signaturesByKeys(listOf(key)).singleOrNull()?.let { "${it.dateModified}:${it.size}" }.orEmpty()

    /** One captured batch, one transaction/recompute; null explicitly restores AUTO. */
    suspend fun applyManualBatch(targets: List<com.tinyfish.jeekmusic.data.db.TrackEntity>, edits: Map<TagDimension, Tag?>) = mutex.withLock {
        val tracks = targets.distinctBy { it.trackKey }
        require(tracks.size in 1..1000 && edits.isNotEmpty())
        require(edits.all { (dimension, tag) -> tag == null || tag.dimension == dimension })
        val generation = feedback.prepare()
        val personal = feedback.personalResults()
        db.withTransaction {
            val loadedById = tracks.chunked(500).flatMap { chunk -> db.trackDao().byIds(chunk.map { it.id }) }.associateBy { it.id }
            val current = tracks.map { target ->
                loadedById[target.id]?.also {
                    check(it.trackKey == target.trackKey && it.dateModified == target.dateModified && it.size == target.size) { "Recording changed" }
                } ?: error("Recording removed")
            }
            val before = current.associate { it.trackKey to reviewSnapshot(it.trackKey, personal) }
            for (track in current) for ((dimension, tag) in edits) {
                if (tag == null) dao.clearOverride(track.trackKey, dimension.name)
                else dao.setOverride(TagOverrideEntity(track.trackKey, dimension.name, tag.name))
            }
            recomputeTracks(current.mapTo(HashSet()) { it.trackKey }, personal)
            for (track in current) {
                val explicit = JSONObject().also { o -> edits.forEach { (d, t) -> o.put(d.name, t?.name ?: JSONObject.NULL) } }
                dao.saveReview(TagReviewEntity(trackKey = track.trackKey, record = JSONObject()
                    .put("recordedAt", System.currentTimeMillis()).put("provenance", "manual_correction_not_independent_truth")
                    .put("learningGeneration", generation).put("learningDevice", feedback.store.deviceId)
                    .put("recordingSignature", "${track.dateModified}:${track.size}")
                    .put("explicitCorrections", explicit).put("before", before.getValue(track.trackKey))
                    .put("after", reviewSnapshot(track.trackKey, personal)).toString()))
            }
        }
        feedback.schedule()
    }
    private suspend fun reviewSnapshot(key: String, personal: Map<String, JSONObject>? = null): JSONObject {
        val info = info(key, personal)
        val evidence = AnalysisEvidence.parse(info.features?.analysisEvidence)
        val calm = evidence?.takeIf { it.contract == ANALYZER_VERSION && it.complete }?.aggregate()?.let {
            JSONObject().put("method", "clap2_zero_shot").put("score", it.calm).put("support", it.calmSupport)
                .put("threshold", Clap2Model.CALM_THRESHOLD).put("excludedBySport", it.sport >= Clap2Model.SPORT_THRESHOLD)
        }
        fun values(map: Map<TagDimension, Tag?>) = JSONObject().also { o -> map.forEach { (d, v) -> o.put(d.name, v?.name ?: JSONObject.NULL) } }
        return JSONObject().put("automatic", values(info.auto)).put("final", values(info.tags))
            .put("manual", org.json.JSONArray(info.manual.map { it.name })).put("analyzerVersion", info.features?.analyzerVersion)
            .put("rulesVersion", RULES_VERSION).put("workoutPolicy","fixed_normal").put("sensitivity","NORMAL").put("evidence", evidence?.toJson()?.let(::JSONObject))
            .put("calmness", calm ?: JSONObject.NULL)
            .put("classicalTitleMatched", dao.title(key)?.let { ClassicalTitles.matches(it.title, it.album) } == true)
    }

    suspend fun info(trackKey: String): TagInfo = info(trackKey, null)

    private suspend fun info(trackKey: String, personal: Map<String, JSONObject>?): TagInfo {
        val features = dao.currentFeatures(trackKey)?.takeIf { it.analyzerVersion == ANALYZER_VERSION }
        val classicalTitle = dao.title(trackKey)?.let { ClassicalTitles.matches(it.title, it.album) } == true
        val auto = features?.takeIf { it.usable() }?.let { TagClassifier.classify(it, Sensitivity.NORMAL, classicalTitle) }.orEmpty().toMutableMap().also { if (classicalTitle) it[TagDimension.GENRE] = Tag.CLASSICAL }
        val personalEntry = (personal ?: feedback.personalResults())[trackKey]
        personalEntry?.takeIf { it.optString("signature") == libraryTrackSignature(trackKey) }?.getJSONObject("heads")?.let { result ->
            for(d in TagDimension.entries) if(!(classicalTitle && d==TagDimension.GENRE)) Tag.of(d,result.optJSONObject(d.name)?.optString("value"))?.let { auto[d]=it }
        }
        val overrides = dao.overrides(trackKey).mapNotNull { o -> TagDimension.entries.firstOrNull { it.name == o.dimension }?.let { it to o } }.toMap()
        val tags = TagDimension.entries.associateWith { d ->
            if (d in overrides) overrideTag(d, overrides.getValue(d).value) else auto[d]
        }
        return TagInfo(tags, auto, overrides.keys, features)
    }

    companion object {
        /**
         * 分析算法的版本；提高后所有歌曲重新分析。
         * 2：下混改为功率守恒（÷√声道数），响度比 v1 高约 3dB。
         * 3：加入 YAMNet 模型，识别人声 / 纯音乐、古典 / 流行，运动 / 安静改用模型得分。
         * 4：classical_score 只比较曲风类（Classical music、Opera 对其他曲风），不再把钢琴、弦乐等乐器算作古典。
         */
        const val ANALYZER_VERSION = 7
        /** 分类规则（不需要重新分析的部分）的版本；11：切换为 CLAP2-XXS QInt8 零样本分类规则。 */
        const val RULES_VERSION = 11
        const val SOURCE_AUTO = "AUTO"
        private const val TAG = "TagRepository"
        const val SOURCE_MANUAL = "MANUAL"
        private const val SQL_CHUNK = 500
        private const val KEY_APPLIED_DESKTOP_HEADS = "desktop-heads-applied"
    }
}
