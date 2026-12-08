package com.tinyfish.jeekmusic.data.sync

import org.json.JSONObject

/**
 * Checks actual managed destination overlap; does not infer which other apps use storage.
 * In peer-to-peer mesh mode, multiple peers sharing the same collectionId may bind to the
 * exact same local SAF folder (each with its own independent baseline/cursor), while
 * overlapping unrelated folders or duplicate mappings on the same peer remain forbidden.
 */
internal object LanMappingTargets {
    const val VERSION = 2
    fun isCurrent(mapping: JSONObject) = mapping.optInt("layoutVersion") == VERSION
    fun requireCurrent(mapping: JSONObject) {
        require(isCurrent(mapping)) { "Reselect destination: old mapping layout is no longer executable; existing files are retained" }
    }

    fun requireSeparate(
        mappings: List<JSONObject>,
        rootId: String,
        volume: String,
        relative: String,
        peerId: String? = null,
        collectionId: String? = null,
    ) {
        for (other in mappings.filter { isCurrent(it) && (it.getString("rootId") != rootId || (peerId != null && it.optString("peerId") != peerId)) }) {
            if (other.getString("volume") == volume) {
                val candidate = relative.lowercase(java.util.Locale.ROOT)
                val existing = other.getString("relative").lowercase(java.util.Locale.ROOT)
                val samePeer = peerId != null && other.optString("peerId") == peerId
                val otherCollection = other.optString("collectionId")
                val sameCollection = !collectionId.isNullOrEmpty() && otherCollection == collectionId
                if (!samePeer && sameCollection && candidate == existing) continue
                require(!candidate.startsWith(existing) && !existing.startsWith(candidate)) { "Overlapping managed destinations" }
            }
        }
    }
}
