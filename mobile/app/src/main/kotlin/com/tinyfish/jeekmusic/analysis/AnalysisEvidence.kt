package com.tinyfish.jeekmusic.analysis

import org.json.JSONArray
import org.json.JSONObject
import kotlin.math.abs

data class SegmentEvidence(val startMs: Long, val endMs: Long, val additional: Boolean, val sampleCount: Int,
    val decodeAttempts: Int, val modelAttempts: Int, val mean: ModelScores?, val frames: List<ModelScores>, val error: String?) {
    val complete get() = mean != null && frames.isNotEmpty() && error == null
}
data class DimensionEvidence(val vocal: Double, val sport: Double, val classical: Double,
    val vocalSupport: Double, val sportSupport: Double, val classicalSupport: Double,
    val calm: Double? = null, val calmSupport: Double? = null)

data class AnalysisEvidence(val segments: List<SegmentEvidence>, val additionalReasons: List<String>,
    val featureComplete: Boolean, val featureError: String?, val elapsedMs: Long, val contract: Int = 7,
    val rhythmContract: Int = 0, val rhythmState: String? = null, val baseEvidenceReused: Boolean = false) {
    val complete get() = contract == 7 && featureComplete && segments.any { !it.additional } && segments.filter { !it.additional }.all { it.complete }
    fun scoredSegments() = segments.filter { s -> s.complete && (!s.additional || segments.none { it.additional && !it.complete }) }
    fun aggregate(): DimensionEvidence? {
        val good = scoredSegments()
        val frames = good.flatMap { it.frames }
        if (frames.isEmpty() || contract != 7) return null
        val vocal7 = frames.map { it.vocal }.average()
        val sport7 = frames.map { it.energy }.average()
        val classical7 = frames.map { it.classical }.average()
        val calm7 = frames.map { it.calm }.average()
        return DimensionEvidence(vocal7, sport7, classical7,
            frames.count { it.vocal >= Clap2Model.VOCAL_THRESHOLD }.toDouble() / frames.size,
            frames.count { it.energy >= Clap2Model.SPORT_THRESHOLD }.toDouble() / frames.size,
            frames.count { it.classical >= Clap2Model.CLASSICAL_THRESHOLD }.toDouble() / frames.size,
            calm7,
            frames.count { it.calm >= Clap2Model.CALM_THRESHOLD && it.energy < Clap2Model.SPORT_THRESHOLD }.toDouble() / frames.size)
    }
    fun reasons(): List<String> = buildList {
        val a = aggregate()
        val good = scoredSegments()
        if (a == null || good.isEmpty() || good.size != segments.size) add("insufficient_evidence")
        if (a != null) {
            if (abs(a.vocal - Clap2Model.VOCAL_THRESHOLD) <= Clap2Model.NEAR_THRESHOLD_MARGIN) add("voice_near_threshold")
            if (abs(a.sport - Clap2Model.SPORT_THRESHOLD) <= Clap2Model.NEAR_THRESHOLD_MARGIN) add("mood_near_threshold")
            if (abs(a.classical - Clap2Model.CLASSICAL_THRESHOLD) <= Clap2Model.NEAR_THRESHOLD_MARGIN) add("genre_near_threshold")
            if (a.calm != null && abs(a.calm - Clap2Model.CALM_THRESHOLD) <= Clap2Model.NEAR_THRESHOLD_MARGIN) add("calm_near_threshold")
            fun conflict7(positive: (SegmentEvidence) -> Boolean) = good.any(positive) && good.any { !positive(it) }
            if (conflict7 { it.mean!!.vocal >= Clap2Model.VOCAL_THRESHOLD }) add("voice_segment_conflict")
            if (conflict7 { it.mean!!.energy >= Clap2Model.SPORT_THRESHOLD }) add("mood_segment_conflict")
            if (conflict7 { it.mean!!.classical >= Clap2Model.CLASSICAL_THRESHOLD }) add("genre_segment_conflict")
            if (conflict7 { it.mean!!.calm >= Clap2Model.CALM_THRESHOLD && it.mean.energy < Clap2Model.SPORT_THRESHOLD }) add("calm_segment_conflict")
        }
    }
    fun toJson(): String = JSONObject().put("contract", contract).put("feature_complete", featureComplete)
        .put("rhythm_contract",rhythmContract).put("rhythm_state",rhythmState).put("base_evidence_reused",baseEvidenceReused)
        .put("feature_error", featureError).put("elapsed_ms", elapsedMs).put("additional_reasons", JSONArray(additionalReasons))
        .put("segments", JSONArray(segments.map { s -> JSONObject().put("start_ms", s.startMs).put("end_ms", s.endMs)
            .put("additional", s.additional).put("sample_count", s.sampleCount).put("decode_attempts", s.decodeAttempts)
            .put("model_attempts", s.modelAttempts).put("mean", s.mean?.json()).put("frames", JSONArray(s.frames.map { it.json() }))
            .put("error", s.error) })).toString()
    companion object {
        private fun ModelScores.json() = JSONObject().put("vocal", vocal).put("classical", classical)
            .put("calm", calm).put("energy", energy).put("orchestra", orchestra)
        private fun score(o: JSONObject) = ModelScores(o.getDouble("vocal"), o.getDouble("classical"),
            o.getDouble("calm"), o.getDouble("energy"), o.getDouble("orchestra")).also {
                require(listOf(it.vocal, it.classical, it.calm, it.energy, it.orchestra).all(Double::isFinite))
            }
        fun parse(json: String?): AnalysisEvidence? = try {
            val o = JSONObject(json ?: "")
            val contract = o.getInt("contract")
            require(contract == 7)
            val rhythmContract = o.optInt("rhythm_contract")
            val rhythmState = o.optString("rhythm_state").takeIf { it.isNotEmpty() && it != "null" }
            require(rhythmContract == 0 && rhythmState == null && !o.optBoolean("base_evidence_reused"))
            val array = o.getJSONArray("segments")
            require(array.length() <= 6)
            val segments = (0 until array.length()).map { i ->
                val s = array.getJSONObject(i)
                val f = s.getJSONArray("frames")
                require(f.length() <= 62 && s.getLong("end_ms") > s.getLong("start_ms"))
                SegmentEvidence(s.getLong("start_ms"), s.getLong("end_ms"), s.getBoolean("additional"), s.getInt("sample_count"),
                    s.getInt("decode_attempts"), s.getInt("model_attempts"), s.optJSONObject("mean")?.let(::score),
                    (0 until f.length()).map { score(f.getJSONObject(it)) }, s.optString("error").takeIf { it.isNotEmpty() && it != "null" })
            }
            val r = o.getJSONArray("additional_reasons")
            AnalysisEvidence(segments, (0 until r.length()).map(r::getString), o.getBoolean("feature_complete"),
                o.optString("feature_error").takeIf { it.isNotEmpty() && it != "null" }, o.getLong("elapsed_ms"), contract, rhythmContract, rhythmState, false)
        } catch (_: Exception) { null }
    }
}
