package com.tinyfish.jeekmusic.data.sync

import org.json.JSONArray
import org.json.JSONObject

/** Pure settings migration. connection remains an alias for the ONE legacy metadata/learning peer. */
internal object LanPeerSettings {
    const val VERSION = 2
    const val MAX_PEERS = 32
    fun rows(state: JSONObject): List<JSONObject> = state.optJSONArray("peers")?.let { a -> List(a.length()) { a.getJSONObject(it) } }.orEmpty()
    private fun legacyId(connection: JSONObject) = connection.optString("pin").takeIf { it.matches(Regex("[0-9a-f]{64}")) } ?: "legacy"

    fun migrate(original: JSONObject): JSONObject {
        val state = JSONObject(original.toString())
        require(state.optInt("schemaVersion") <= VERSION) { "Newer sync settings require a newer client" }
        if (state.optInt("schemaVersion") == VERSION) require(state.opt("peers") is JSONArray) { "Peer settings are incomplete" }
        if (state.optInt("schemaVersion") < VERSION) {
            val connection = state.optJSONObject("connection")
            val peers = JSONArray()
            if (connection != null) {
                val id = legacyId(connection)
                peers.put(JSONObject(connection.toString()).put("peerId", id))
                state.put("primaryPeerId", id).put("selectedPeerId", id)
            } else {
                val mappings=state.optJSONArray("mappings")
                if(mappings!=null) repeat(mappings.length()) { index ->
                    val mapping=mappings.getJSONObject(index)
                    if(!mapping.has("peerId"))mapping.put("peerId","unbound")
                }
            }
            state.put("peers", peers).put("schemaVersion", VERSION)
        }
        normalize(state)
        return state
    }

    fun normalize(state: JSONObject) {
        val peers = rows(state)
        require(peers.size <= MAX_PEERS && peers.map { it.getString("peerId") }.toSet().size == peers.size) { "Invalid peer list" }
        require(peers.all { it.getString("peerId").matches(Regex("[a-zA-Z0-9_-]{1,64}")) }) { "Invalid peer identity" }
        for (peer in peers) {
            seedDualEndpoints(peer)
            if (!peer.has("source")) peer.put("source", "paired")
            if (!peer.has("authorized")) peer.put("authorized", true)
            if (!peer.has("syncEnabled")) peer.put("syncEnabled", true)
        }
        val mesh = state.optJSONObject("mesh")
        if (mesh != null && mesh.optInt("folderSyncMigration", 0) < 1) {
            mesh.put("folderSyncMigration", 1)
            for (peer in peers) {
                if (peer.optString("source") == "mesh" && !peer.optBoolean("syncEnabledExplicit", false)) {
                    peer.put("syncEnabled", true)
                }
            }
        }
        migrateLocalFolders(state)
        val primary = state.optString("primaryPeerId")
        val connection = peers.singleOrNull { it.getString("peerId") == primary }
        if (connection != null) state.put("connection", JSONObject(connection.toString())) else state.remove("connection")
        if (peers.none { it.getString("peerId") == state.optString("selectedPeerId") })
            state.put("selectedPeerId", connection?.getString("peerId") ?: peers.firstOrNull()?.getString("peerId").orEmpty())
        val mappings = state.optJSONArray("mappings")
        if (connection != null && mappings != null) repeat(mappings.length()) { index ->
            val mapping = mappings.getJSONObject(index)
            if (!mapping.has("peerId")) mapping.put("peerId", primary)
        }
    }

    /** Preserves initial LAN or external endpoint separately so switching routes never erases the other. */
    internal fun seedDualEndpoints(peer: JSONObject) {
        val host = peer.optString("host").trim()
        val port = peer.optInt("port", 0)
        if (host.isEmpty() || port !in 1..65535) return
        if (LanDiscovery.isPrivateLanIp(host)) {
            if (!peer.has("lanEndpoints")) {
                peer.put("lanEndpoints", JSONArray().put(JSONObject().put("host", host).put("port", port)))
            }
        } else {
            if (!peer.has("externalEndpoint")) {
                peer.put("externalEndpoint", JSONObject().put("host", host).put("port", port))
            }
        }
    }

    /** Compatibility for existing internal callers that update the legacy connection explicitly. */
    fun importLegacyConnection(state: JSONObject) {
        val connection = state.optJSONObject("connection")
        if (connection == null) {
            state.put("primaryPeerId", "")
            return
        }
        val id = connection.optString("peerId").ifEmpty { legacyId(connection) }
        val primaryChanged = state.optString("primaryPeerId") != id
        val peers = rows(state).toMutableList()
        val index = peers.indexOfFirst { it.getString("peerId") == id }
        val copy = JSONObject(connection.toString()).put("peerId", id)
        if (index >= 0) peers[index] = copy else peers.add(copy)
        state.put("peers", JSONArray(peers)).put("primaryPeerId", id)
        if (primaryChanged) state.put("selectedPeerId", id)
    }

    fun add(state: JSONObject, connection: JSONObject): String {
        val id = legacyId(connection)
        require(id != "legacy") { "Missing authenticated PC fingerprint" }
        val peers = rows(state).toMutableList()
        val index = peers.indexOfFirst { it.getString("peerId") == id }
        require(index >= 0 || peers.size < MAX_PEERS) { "Too many paired computers" }
        val peer = JSONObject(connection.toString()).put("peerId", id)
        if (!peer.has("source")) peer.put("source", "paired")
        if (!peer.has("authorized")) peer.put("authorized", true)
        if (!peer.has("syncEnabled")) peer.put("syncEnabled", true)
        if (index >= 0) {
            val old = peers[index]
            if (old.has("syncEnabled") && old.optBoolean("syncEnabledExplicit", false) && peer.optString("source") != "paired") {
                peer.put("syncEnabled", old.optBoolean("syncEnabled", true))
                peer.put("syncEnabledExplicit", true)
            }
            old.optJSONObject("schedule")?.let { oldSchedule ->
                val nextSchedule = JSONObject(oldSchedule.toString())
                if (nextSchedule.optString("state") == "backoff") {
                    nextSchedule.put("failures", 0).put("backoffUntil", 0).remove("lastError")
                    nextSchedule.put("state", if (nextSchedule.optBoolean("cancelled")) "cancelled" else "idle")
                }
                peer.put("schedule", nextSchedule)
            }
            peers[index] = peer
        } else peers.add(peer)
        if (peers.size == 1 && state.optString("primaryPeerId").isEmpty()) state.put("primaryPeerId", id)
        state.put("peers", JSONArray(peers)).put("selectedPeerId", id)
        normalize(state)
        return id
    }

    fun isSyncEnabled(peer: JSONObject): Boolean =
        peer.optBoolean("syncEnabled", true)

    private fun migrateLocalFolders(state: JSONObject) {
        if (state.has("localFolders")) return
        val mappings = state.optJSONArray("mappings") ?: return
        val localFolders = JSONObject()
        val now = System.currentTimeMillis()
        for (i in 0 until mappings.length()) {
            val m = mappings.optJSONObject(i) ?: continue
            if (!LanMappingTargets.isCurrent(m)) continue
            val rawName = m.optString("name").ifBlank { m.optString("relative").trimEnd('/').substringAfterLast('/') }
            val name = MeshFolderCatalog.tryNormalizeName(rawName) ?: MeshFolderCatalog.deriveLocalFolderName(m.optString("relative"), rawName)
            val cid = MeshFolderCatalog.collectionIdForName(name)
            m.put("name", name)
            m.put("collectionId", cid)
            m.put("selection", JSONArray().put(""))
            if (!localFolders.has(cid)) {
                localFolders.put(
                    cid,
                    JSONObject()
                        .put("collectionId", cid)
                        .put("name", name)
                        .put("treeUri", m.optString("treeUri"))
                        .put("documentId", m.optString("documentId"))
                        .put("volume", m.optString("volume"))
                        .put("relative", m.optString("relative"))
                        .put("direction", m.optString("direction", FileReconciliation.DIRECTION_SEND_RECEIVE))
                        .put("enabled", m.optBoolean("enabled", true))
                        .put("updatedAt", now),
                )
            }
        }
        state.put("localFolders", localFolders)
    }

    fun sameMapping(left: JSONObject, right: JSONObject) =
        left.optString("peerId") == right.optString("peerId") && left.getString("rootId") == right.getString("rootId")

    internal fun isPeerInBackoff(peer: JSONObject, nowMs: Long = System.currentTimeMillis()): Boolean {
        val schedule = peer.optJSONObject("schedule") ?: return false
        if (schedule.optBoolean("cancelled")) return false
        return schedule.optString("state") == "backoff" && schedule.optLong("backoffUntil") > nowMs
    }
}
