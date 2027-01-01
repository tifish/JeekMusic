package com.tinyfish.jeekmusic.data.sync

import androidx.room.withTransaction
import com.tinyfish.jeekmusic.data.db.*
import org.json.JSONArray
import org.json.JSONObject
import kotlin.math.abs

/** Optional LAN metadata extension. No executable model, PCM, transcript or file hashing. */
class LanguageExchange(private val db: JeekDatabase) {
    suspend fun export(reference: (String) -> String?): JSONObject {
        val tracks = db.trackDao().all().associateBy { it.trackKey }
        val items = JSONObject()
        for (row in db.languageDao().all()) {
            val track = tracks[row.trackKey] ?: continue
            if (row.signature != track.languageSignature()) continue
            val ref = reference(row.trackKey) ?: continue
            val values = items.optJSONArray(ref) ?: JSONArray().also { items.put(ref, it) }
            values.put(JSONObject().put("source", row.source).put("state", row.state).put("languages", JSONArray(row.result().languages))
                .put("confidence", row.confidence ?: JSONObject.NULL).put("updated_at", row.updatedAt)
                .put("size", track.size).put("duration_ms", track.durationMs).put("start_ms", track.startMs ?: 0))
        }
        return JSONObject().put("version", 1).put("items", items)
    }
    suspend fun accept(input: JSONObject?, match: (String) -> String?) {
        if (input == null) return
        acceptBatch(listOf(input), match)
    }

    suspend fun acceptBatch(inputs: List<JSONObject>, match: (String) -> String?) {
        if (inputs.isEmpty()) return
        for (input in inputs) validateEnvelope(input)
        var received = 0; var matched = 0; var saved = 0; var metadataMismatch = 0
        db.withTransaction {
            val tracks = db.trackDao().all().associateBy { it.trackKey }
            val existingByTrack = mutableMapOf<String, MutableMap<String, TrackLanguageEntity>>()
            for (input in inputs) {
                val items = input.getJSONObject("items")
                received += items.length()
                for (ref in items.keys()) {
                    val track = match(ref)?.let(tracks::get) ?: continue
                    matched++
                    val parsed = parseRows(items.getJSONArray(ref))
                    val old = existingByTrack.getOrPut(track.trackKey) {
                        db.languageDao().forTrack(track.trackKey).associateByTo(mutableMapOf()) { it.source }
                    }
                    for (row in parsed) {
                        if (!SyncService.cacheTrackMatches(
                                track.size,
                                track.durationMs,
                                track.startMs ?: 0L,
                                track.cueTrackNo != null,
                                row.size,
                                row.durationMs,
                                row.startMs,
                            )
                        ) {
                            metadataMismatch++
                            continue
                        }
                        val prior = old[row.source]
                        if (prior != null && prior.signature == track.languageSignature() &&
                            shouldKeepPrior(prior.updatedAt, prior.state, prior.result().languages, prior.confidence, row)
                        ) continue
                        val entity = TrackLanguageEntity(
                            track.trackKey,
                            row.source,
                            track.languageSignature(),
                            row.state,
                            row.languages.joinToString(","),
                            row.confidence,
                            row.updatedAt,
                        )
                        db.languageDao().save(entity)
                        old[row.source] = entity
                        saved++
                    }
                }
            }
            val cached = db.languageDao().all().filter { row -> row.state != "auto" && tracks[row.trackKey]?.languageSignature() == row.signature }.map { it.trackKey }.distinct().size
            android.util.Log.i("LanguageExchange", "receivedTracks=$received matchedTracks=$matched savedRows=$saved metadataMismatchRows=$metadataMismatch validCachedTracks=$cached pendingTracks=${tracks.size - cached}")
        }
    }

    internal data class ParsedRow(
        val source: String,
        val state: String,
        val languages: List<String>,
        val confidence: Double?,
        val updatedAt: Long,
        val size: Long,
        val durationMs: Long,
        val startMs: Long,
    )

    companion object {
        private val LANGUAGE_CODE = Regex("[a-z]{2,3}|other")

        internal fun validateEnvelope(input: JSONObject): JSONObject {
            require(input.getInt("version") == 1) { "Unsupported vocal-language exchange" }
            val items = input.getJSONObject("items")
            require(items.length() <= 100_000) { "Too many vocal-language records" }
            return items
        }

        internal fun parseRows(rows: JSONArray): List<ParsedRow> {
            require(rows.length() <= 2) { "Invalid vocal-language records" }
            val seen = mutableSetOf<String>()
            return List(rows.length()) { i ->
                val row = rows.getJSONObject(i)
                val source = row.getString("source")
                val state = row.getString("state")
                require(seen.add(source)) { "Duplicate vocal-language source" }
                val languages = row.getJSONArray("languages").let { a -> List(a.length()) { a.getString(it) } }
                val at = row.getLong("updated_at")
                val confidence = if (row.isNull("confidence")) null else row.getDouble("confidence")
                require(source in listOf("AUTO", "MANUAL") && state in listOf("known", "unknown", "instrumental", "auto")) { "Invalid vocal-language evidence" }
                require(state != "auto" || source == "MANUAL") { "Invalid vocal-language evidence" }
                require(languages.size <= 16 && languages.distinct().size == languages.size && languages.all { it.matches(LANGUAGE_CODE) }) { "Invalid vocal-language evidence" }
                require((state == "known") == languages.isNotEmpty() && at >= 0 && (confidence == null || confidence.isFinite() && confidence in 0.0..1.0)) { "Invalid vocal-language evidence" }
                ParsedRow(source, state, languages, confidence, at, row.getLong("size"), row.getLong("duration_ms"), row.getLong("start_ms"))
            }
        }

        internal fun shouldKeepPrior(
            priorUpdatedAt: Long,
            priorState: String,
            priorLanguages: List<String>,
            priorConfidence: Double?,
            incoming: ParsedRow,
        ): Boolean {
            if (priorUpdatedAt > incoming.updatedAt) return true
            if (priorUpdatedAt < incoming.updatedAt) return false
            val previousKey = priorState + ":" + priorLanguages.sorted().joinToString(",")
            val incomingKey = incoming.state + ":" + incoming.languages.sorted().joinToString(",")
            return previousKey > incomingKey || previousKey == incomingKey && (priorConfidence ?: -1.0) >= (incoming.confidence ?: -1.0)
        }
    }
}
