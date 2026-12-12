package com.tinyfish.jeekmusic.data.sync

import org.json.JSONArray
import org.json.JSONObject
import java.security.MessageDigest
import java.util.UUID

data class GroupRow(val key: String, val value: String, val cursor: Long)

interface GroupRows {
    fun read(kind: String, key: String): String?
    fun put(kind: String, key: String, value: String, cursor: Long = 0)
    fun delete(kind: String, key: String)
    fun page(kind: String, after: Long, through: Long, limit: Int = 200): List<GroupRow>
    fun scan(kind: String, afterKey: String = "", limit: Int = 200): List<GroupRow>
    fun count(kind: String): Long
}

/**
 * Peer-to-peer CRDT register replica for Syncthing-style mesh synchronization.
 * Mirrors desktop MeshJournal: no sync groups, no coordinator, no generation resets.
 * Caller owns the shared Room business transaction.
 */
class MeshReplica(private val rows: GroupRows, private val now: () -> Long) {
    private fun check(value: Boolean, code: String) { if (!value) throw GroupSyncException(code) }
    private fun read(kind: String, key: String) = rows.read(kind, key)?.let(::JSONObject)
    private fun put(kind: String, key: String, value: JSONObject, cursor: Long = 0) = rows.put(kind, key, value.toString(), cursor)
    private fun meta() = read(META_KIND, META_KEY) ?: throw GroupSyncException("mesh_not_initialized")
    private fun save(meta: JSONObject) = put(META_KIND, META_KEY, meta)
    private fun clock(meta: JSONObject) = GroupClock(meta.optLong("clockMs"), meta.optInt("clockCounter"))
    private fun setClock(meta: JSONObject, value: GroupClock) { meta.put("clockMs", value.physicalMs).put("clockCounter", value.logicalCounter) }

    val active get() = rows.read(META_KIND, META_KEY) != null

    fun ensureInitialized(actorId: String, preferredIncarnation: String? = null) {
        if (active) return
        val legacy = read(META_KIND, "active")
        val incarnation: String
        var nextOrigin = 0L
        var clockMs = 0L
        var clockCounter = 0
        var head = 0L
        var registerCount = 0L
        var seeded = false

        if (legacy != null) {
            val oldGroupId = legacy.optString("groupId")
            incarnation = legacy.optString("incarnation").ifEmpty { preferredIncarnation ?: UUID.randomUUID().toString() }
            nextOrigin = legacy.optLong("nextOrigin")
            clockMs = legacy.optLong("clockMs")
            clockCounter = legacy.optInt("clockCounter")
            seeded = legacy.optBoolean("seeded")
            GroupSyncContract.validate(GroupVersion(GroupClock(0, 0), actorId, incarnation, 1))
            if (oldGroupId.isNotEmpty()) {
                var after = ""
                while (true) {
                    val page = rows.scan("register:$oldGroupId", after)
                    for (row in page) {
                        if (GroupUserData.isObsoleteAnalysis(row.key)) continue
                        val oldMutation = GroupSyncContract.readMutation(JSONObject(row.value))
                        val normalized = oldMutation.copy(groupId = MESH_GROUP_ID, generation = 1)
                        head++
                        registerCount++
                        put(REGISTER_KIND, normalized.key, GroupSyncContract.writeMutation(normalized), head)
                    }
                    if (page.isEmpty()) break
                    after = page.last().key
                }
                after = ""
                while (true) {
                    val page = rows.scan("projection:$oldGroupId", after)
                    for (row in page) if (!GroupUserData.isObsoleteAnalysis(row.key)) rows.put(PROJECTION_KIND, row.key, row.value, 0)
                    if (page.isEmpty()) break
                    after = page.last().key
                }
            }
        } else {
            incarnation = preferredIncarnation ?: UUID.randomUUID().toString()
            GroupSyncContract.validate(GroupVersion(GroupClock(0, 0), actorId, incarnation, 1))
        }

        save(
            JSONObject()
                .put("actorId", actorId)
                .put("incarnation", incarnation)
                .put("nextOrigin", nextOrigin)
                .put("head", head)
                .put("clockMs", clockMs)
                .put("clockCounter", clockCounter)
                .put("registerCount", registerCount)
                .put("seeded", seeded)
        )
    }

    fun info(): JSONObject {
        val meta = meta()
        return JSONObject()
            .put("deviceId", meta.getString("actorId"))
            .put("actorId", meta.getString("actorId"))
            .put("incarnation", meta.getString("incarnation"))
            .put("head", meta.optLong("head"))
            .put("registers", rows.count(REGISTER_KIND))
            .put("pendingApply", rows.count(APPLY_KIND))
            .put("clockAheadMs", maxOf(0L, meta.optLong("clockMs") - now()))
            .put("meshSyncProtocol", 1)
            .put("userDataFormat", 3)
    }

    private fun validateBusiness(mutation: GroupMutation) {
        GroupSyncContract.validate(mutation)
        check(mutation.groupId == MESH_GROUP_ID, "invalid_contract")
        mutation.payload?.let { check(it.toByteArray(Charsets.UTF_8).size <= MAX_PAYLOAD_BYTES, "payload_limit") }
        try { GroupUserData.materialize(listOf(mutation), 1) } catch (_: org.json.JSONException) { throw GroupSyncException("invalid_user_data") }
    }

    private fun registerValue(key: String) = GroupSyncContract.readMutation(read(REGISTER_KIND, key)!!).copy(generation = 1)

    private fun upsertRegister(meta: JSONObject, mutation: GroupMutation, enqueueApply: Boolean): Boolean {
        val old = read(REGISTER_KIND, mutation.key)
        if (old != null) {
            val previous = GroupSyncContract.readMutation(old)
            if (previous.version.originDeviceId == mutation.version.originDeviceId &&
                previous.version.deviceIncarnation == mutation.version.deviceIncarnation &&
                previous.version.originSequence == mutation.version.originSequence
            ) {
                check(fingerprint(previous) == fingerprint(mutation), "origin_reused")
                return false
            }
            if (GroupSyncContract.compare(mutation.version, previous.version) <= 0) return false
        } else {
            val count = meta.optLong("registerCount")
            check(count < MAX_KEYS, "register_limit")
            meta.put("registerCount", count + 1)
        }
        val seq = meta.optLong("head") + 1
        check(seq <= GroupSyncContract.MAX_INTEGER, "stream_exhausted")
        meta.put("head", seq)
        val written = GroupSyncContract.writeMutation(mutation.copy(groupId = MESH_GROUP_ID, generation = 1))
        put(REGISTER_KIND, mutation.key, written, seq)
        if (enqueueApply) put(APPLY_KIND, mutation.key, written, seq)
        return true
    }

    fun capture(current: Map<String, GroupSeed>) {
        val meta = meta()
        check(current.size <= MAX_KEYS, "register_limit")
        val existing = HashMap<String, String>(current.size)
        val changed = sortedMapOf<String, GroupSeed>()
        var after = ""
        while (true) {
            val page = rows.scan(PROJECTION_KIND, after)
            for (row in page) {
                existing[row.key] = row.value
                if (row.key !in current && GroupUserData.deletesWhenMissing(row.key)) {
                    val projected = JSONObject(row.value)
                    if (!projected.isNull("payload")) changed[row.key] = GroupSeed(null)
                }
            }
            if (page.isEmpty()) break
            after = page.last().key
        }
        for ((key, seed) in current) {
            if (GroupUserData.isObsoleteAnalysis(key)) continue
            val raw = existing[key]
            if (raw != null) {
                val projected = JSONObject(raw)
                val existingPayload = if (projected.isNull("payload")) null else projected.getString("payload")
                if (existingPayload == seed.payload) continue
            }
            changed[key] = seed
        }
        for ((key, seed) in changed) {
            seed.payload?.let { check(it.toByteArray(Charsets.UTF_8).size <= MAX_PAYLOAD_BYTES, "payload_limit") }
            val sequence = meta.getLong("nextOrigin") + 1
            check(sequence <= GroupSyncContract.MAX_INTEGER, "origin_exhausted")
            val versionClock = if (!meta.optBoolean("seeded")) {
                check(seed.editedAtMs in 0..GroupSyncContract.MAX_INTEGER, "invalid_contract")
                GroupClock(seed.editedAtMs, 0).also { if (it.physicalMs > clock(meta).physicalMs) setClock(meta, it) }
            } else {
                GroupSyncContract.nextClock(clock(meta), now()).also { setClock(meta, it) }
            }
            val mutation = GroupMutation(
                MESH_GROUP_ID, 1, key,
                GroupVersion(versionClock, meta.getString("actorId"), meta.getString("incarnation"), sequence),
                seed.payload
            )
            validateBusiness(mutation)
            meta.put("nextOrigin", sequence)
            upsertRegister(meta, mutation, enqueueApply = true)
            put(PROJECTION_KIND, key, JSONObject().put("payload", seed.payload ?: JSONObject.NULL))
            if (registerValue(key).payload == seed.payload) rows.delete(APPLY_KIND, key)
        }
        meta.put("seeded", true)
        save(meta)
    }

    fun rebindReferences(referenceMap: (String) -> String, actual: Map<String, GroupSeed>) {
        val meta = meta()
        var after = ""
        while (true) {
            val page = rows.scan(REGISTER_KIND, after)
            for (row in page) {
                val target = GroupUserData.rebindKey(row.key, referenceMap)
                if (target == row.key) continue
                val source = GroupSyncContract.readMutation(JSONObject(row.value))
                val sequence = meta.getLong("nextOrigin") + 1
                check(sequence <= GroupSyncContract.MAX_INTEGER, "origin_exhausted")
                val copy = source.copy(
                    groupId = MESH_GROUP_ID,
                    generation = 1,
                    key = target,
                    version = GroupVersion(source.version.clock, meta.getString("actorId"), meta.getString("incarnation"), sequence),
                )
                validateBusiness(copy)
                meta.put("nextOrigin", sequence)
                upsertRegister(meta, copy, enqueueApply = true)
                rows.delete(PROJECTION_KIND, row.key)
                put(PROJECTION_KIND, target, JSONObject().put("payload", actual[target]?.payload ?: JSONObject.NULL))
                put(APPLY_KIND, target, GroupSyncContract.writeMutation(registerValue(target)))
            }
            if (page.isEmpty()) break
            after = page.last().key
        }
        save(meta)
    }

    fun pullPage(afterSeq: Long, limit: Int = PAGE_SIZE, includeArtistCovers: Boolean = true): JSONObject {
        val meta = meta()
        check(afterSeq in 0..GroupSyncContract.MAX_INTEGER, "invalid_checkpoint")
        check(limit in 1..PAGE_SIZE, "batch_limit")
        val head = meta.optLong("head")
        val effectiveAfter = minOf(afterSeq, head)
        val page = rows.page(REGISTER_KIND, effectiveAfter, head, limit)
        val next = if (page.isEmpty()) effectiveAfter else page.last().cursor
        val hasMore = page.isNotEmpty() && rows.page(REGISTER_KIND, next, head, 1).isNotEmpty()
        val items = JSONArray()
        for (row in page) {
            if (!includeArtistCovers && GroupUserData.isArtistCover(row.key)) continue
            items.put(JSONObject().put("seq", row.cursor).put("mutation", JSONObject(row.value)))
        }
        return JSONObject()
            .put("meshSyncProtocol", 1)
            .put("deviceId", meta.getString("actorId"))
            .put("incarnation", meta.getString("incarnation"))
            .put("head", head)
            .put("next", if (hasMore) next else head)
            .put("hasMore", hasMore)
            .put("rows", items)
    }

    fun mergeIncoming(mutations: List<GroupMutation>): JSONObject {
        val meta = meta()
        check(mutations.size <= PAGE_SIZE, "batch_limit")
        var applied = 0
        for (raw in mutations) {
            val mutation = raw.copy(generation = 1)
            validateBusiness(mutation)
            if (GroupUserData.isObsoleteAnalysis(mutation.key)) continue
            setClock(meta, GroupSyncContract.nextClock(clock(meta), now(), mutation.version.clock))
            if (upsertRegister(meta, mutation, enqueueApply = true)) applied++
        }
        save(meta)
        return JSONObject()
            .put("accepted", mutations.size)
            .put("applied", applied)
            .put("head", meta.optLong("head"))
            .put("deviceId", meta.getString("actorId"))
            .put("incarnation", meta.getString("incarnation"))
    }

    fun pendingApply(): List<GroupMutation> = buildList {
        var bytes = 0
        for (row in rows.scan(APPLY_KIND)) {
            // Replay markers reference the winner. Full mutations from older queues remain readable.
            val raw = row.value.ifEmpty { rows.read(REGISTER_KIND, row.key) ?: throw GroupSyncException("projection_changed") }
            bytes += raw.toByteArray(Charsets.UTF_8).size
            if (isNotEmpty() && bytes > 1_048_576) break
            add(GroupSyncContract.readMutation(JSONObject(raw)).copy(generation = 1))
        }
    }

    fun reapplyCaches(currentProjection: Map<String, GroupSeed>? = null, canApply: ((String) -> Boolean)? = null) {
        var after = ""
        while (true) {
            val page = rows.scan(REGISTER_KIND, after)
            for (row in page) {
                if (!GroupUserData.isCache(row.key)) continue
                if (canApply != null && !canApply(row.key)) continue
                if (currentProjection != null) {
                    val local = currentProjection[row.key]
                    if (local != null) {
                        val node = JSONObject(row.value)
                        val payload = if (node.isNull("payload")) null else node.getString("payload")
                        if (local.payload == payload) continue
                    }
                }
                rows.put(APPLY_KIND, row.key, "", row.cursor)
            }
            if (page.isEmpty()) break
            after = page.last().key
        }
    }

    fun projected(actual: Map<String, GroupSeed>, applied: List<GroupMutation>) {
        for (mutation in applied) {
            check(fingerprint(registerValue(mutation.key)) == fingerprint(mutation), "projection_changed")
            put(PROJECTION_KIND, mutation.key, JSONObject().put("payload", actual[mutation.key]?.payload ?: JSONObject.NULL))
            rows.delete(APPLY_KIND, mutation.key)
        }
    }

    data class PeerCursor(val remoteIncarnation: String, val pullSeq: Long, val pushSeq: Long)

    fun readPeerCursor(remoteDeviceId: String): PeerCursor {
        val row = read(PEER_CURSOR_KIND, remoteDeviceId) ?: return PeerCursor("", 0L, 0L)
        return PeerCursor(row.optString("remoteIncarnation"), row.optLong("pullSeq"), row.optLong("pushSeq"))
    }

    fun savePeerCursor(remoteDeviceId: String, remoteIncarnation: String, pullSeq: Long, pushSeq: Long) {
        put(
            PEER_CURSOR_KIND,
            remoteDeviceId,
            JSONObject()
                .put("remoteIncarnation", remoteIncarnation)
                .put("pullSeq", pullSeq)
                .put("pushSeq", pushSeq)
        )
    }

    fun resetPeerCursor(remoteDeviceId: String) = rows.delete(PEER_CURSOR_KIND, remoteDeviceId)

    companion object {
        const val MESH_GROUP_ID = "mesh"
        const val PAGE_SIZE = 200
        const val MAX_KEYS = 100_000L
        const val MAX_PAYLOAD_BYTES = 524_288
        private const val META_KIND = "meta"
        private const val META_KEY = "mesh"
        private const val REGISTER_KIND = "register:$MESH_GROUP_ID"
        private const val PROJECTION_KIND = "projection:$MESH_GROUP_ID"
        private const val APPLY_KIND = "apply:$MESH_GROUP_ID"
        private const val PEER_CURSOR_KIND = "peer-cursor:$MESH_GROUP_ID"

        fun fingerprint(mutation: GroupMutation): String {
            GroupSyncContract.validate(mutation)
            val digest = MessageDigest.getInstance("SHA-256")
            for (field in listOf(
                mutation.groupId,
                mutation.key,
                mutation.version.clock.physicalMs.toString(),
                mutation.version.clock.logicalCounter.toString(),
                mutation.version.originDeviceId,
                mutation.version.deviceIncarnation,
                mutation.version.originSequence.toString(),
                mutation.payload,
            )) {
                val bytes = field?.toByteArray(Charsets.UTF_8)
                digest.update(((bytes?.size ?: -1).toString() + ":").toByteArray(Charsets.US_ASCII))
                if (bytes != null) digest.update(bytes)
            }
            return digest.digest().joinToString("") { "%02x".format(it) }
        }
    }
}
