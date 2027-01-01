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
class MeshReplica(
    private val rows: GroupRows,
    private val cacheLimit: Long = CACHE_SOFT_LIMIT_BYTES,
    private val cacheSpaceAvailable: () -> Boolean = { true },
    private val now: () -> Long,
) {
    private fun check(value: Boolean, code: String) { if (!value) throw GroupSyncException(code) }
    private fun read(kind: String, key: String) = rows.read(kind, key)?.let(::JSONObject)
    private fun put(kind: String, key: String, value: JSONObject, cursor: Long = 0) = rows.put(kind, key, value.toString(), cursor)
    private fun meta() = read(META_KIND, META_KEY) ?: throw GroupSyncException("mesh_not_initialized")
    private fun save(meta: JSONObject) {
        if (meta.optLong("cacheBytes") > cacheLimit) trimCaches(meta)
        put(META_KIND, META_KEY, meta)
    }

    private fun cacheSize(key: String, raw: String) =
        REGISTER_KIND.length.toLong() + key.toByteArray().size + raw.toByteArray().size

    private fun digest(payload: String?, sha: MessageDigest = MessageDigest.getInstance("SHA-256")): String? {
        if (payload == null) return null
        sha.reset()
        val hex = "0123456789abcdef"
        return buildString(64) {
            for (byte in sha.digest(payload.toByteArray())) {
                append(hex[(byte.toInt() ushr 4) and 15])
                append(hex[byte.toInt() and 15])
            }
        }
    }

    private fun project(key: String, payload: String?, sha: MessageDigest = MessageDigest.getInstance("SHA-256")) {
        val projection = if (GroupUserData.isRebuildable(key) || GroupUserData.isFolderCover(key)) JSONObject().put("sha256", digest(payload, sha) ?: JSONObject.NULL)
            else JSONObject().put("payload", payload ?: JSONObject.NULL)
        put(PROJECTION_KIND, key, projection)
    }

    fun needsCachePreparation(): Boolean {
        val meta = read(META_KIND, META_KEY) ?: return true
        return meta.isNull("cacheBytes") || meta.optLong("cacheBytes") > cacheLimit
    }

    // Only replaceable register rows count against the budget. Hashes and versions are sync metadata.
    fun prepareCacheStorage() {
        val meta = meta()
        if (!meta.isNull("cacheBytes") && meta.optLong("cacheBytes") <= cacheLimit) return
        if (meta.isNull("cacheBytes")) {
            var bytes = 0L
            for (kind in listOf(REGISTER_KIND, PROJECTION_KIND, APPLY_KIND)) {
                var after = ""
                while (true) {
                    val page = rows.scan(kind, after)
                    if (page.isEmpty()) break
                    for (row in page) {
                        if (!GroupUserData.isRebuildable(row.key)) continue
                        when (kind) {
                            REGISTER_KIND -> bytes += cacheSize(row.key, row.value)
                            PROJECTION_KIND -> {
                                val old = JSONObject(row.value)
                                if (old.has("payload")) project(row.key, if (old.isNull("payload")) null else old.getString("payload"))
                            }
                            APPLY_KIND -> if (row.value.isNotEmpty()) rows.put(APPLY_KIND, row.key, "", row.cursor)
                        }
                    }
                    after = page.last().key
                }
            }
            meta.put("cacheBytes", bytes)
        }
        save(meta)
    }

    private fun trimCaches(meta: JSONObject) {
        var bytes = meta.optLong("cacheBytes")
        var after = 0L
        var removed = 0L
        val target = cacheLimit - cacheLimit / 10
        while (bytes > target) {
            val page = rows.page(REGISTER_KIND, after, meta.getLong("head"))
            if (page.isEmpty()) break
            for (row in page) {
                after = row.cursor
                if (!GroupUserData.isRebuildable(row.key)) continue
                // Keep local hash and version to suppress both unchanged captures and peer echoes.
                val marker = read(PROJECTION_KIND, row.key) ?: JSONObject()
                marker.put("evicted", JSONObject(row.value).getJSONObject("version"))
                put(PROJECTION_KIND, row.key, marker)
                rows.delete(APPLY_KIND, row.key)
                rows.delete(REGISTER_KIND, row.key)
                bytes -= cacheSize(row.key, row.value)
                removed++
                if (bytes <= target) break
            }
        }
        meta.put("cacheBytes", bytes)
            .put("registerCount", meta.optLong("registerCount") - removed)
            .put("cacheEvictions", meta.optLong("cacheEvictions") + removed)
    }

    private val cacheWritesAllowed get() = cacheLimit > 0 && cacheSpaceAvailable()

    private fun skipCache(key: String, payload: String?, allowed: Boolean) = GroupUserData.isRebuildable(key) &&
        (!allowed || GroupUserData.isObsoleteAnalysis(key) || (payload != null && payload.toByteArray().size > MAX_PAYLOAD_BYTES))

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
                .put("cacheBytes", if (legacy == null) 0L else JSONObject.NULL)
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

    internal fun folderRegisters(visit: (GroupRow) -> Unit) {
        var after = GroupUserData.FOLDER_COVER_PREFIX
        while (true) {
            val page = rows.scan(REGISTER_KIND, after)
            if (page.isEmpty()) return
            for (row in page) {
                if (!GroupUserData.isFolderCover(row.key)) return
                visit(row)
                after = row.key
            }
        }
    }

    private fun registerValue(key: String) = GroupSyncContract.readMutation(read(REGISTER_KIND, key)!!).copy(generation = 1)

    private fun upsertRegister(meta: JSONObject, mutation: GroupMutation, enqueueApply: Boolean): Boolean {
        val cache = GroupUserData.isRebuildable(mutation.key)
        val previousRaw = rows.read(REGISTER_KIND, mutation.key)
        val old = previousRaw?.let(::JSONObject)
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
            if (cache) {
                val evicted = read(PROJECTION_KIND, mutation.key)?.optJSONObject("evicted")
                if (evicted != null && GroupSyncContract.compare(mutation.version, GroupSyncContract.readVersion(evicted)) <= 0) return false
            }
            meta.put("registerCount", meta.optLong("registerCount") + 1)
        }
        val seq = meta.optLong("head") + 1
        check(seq <= GroupSyncContract.MAX_INTEGER, "stream_exhausted")
        meta.put("head", seq)
        val written = GroupSyncContract.writeMutation(mutation.copy(groupId = MESH_GROUP_ID, generation = 1))
        val raw = written.toString()
        rows.put(REGISTER_KIND, mutation.key, raw, seq)
        if (cache) meta.put("cacheBytes", meta.optLong("cacheBytes") + cacheSize(mutation.key, raw) -
            (previousRaw?.let { cacheSize(mutation.key, it) } ?: 0L))
        if (enqueueApply) rows.put(APPLY_KIND, mutation.key, if (cache) "" else raw, seq)
        return true
    }

    fun capture(current: Map<String, GroupSeed>) {
        val meta = meta()
        val allowCache = cacheWritesAllowed
        val sha = MessageDigest.getInstance("SHA-256")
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
            if (skipCache(key, seed.payload, allowCache)) continue
            val raw = existing[key]
            if (raw != null) {
                val projected = JSONObject(raw)
                val hashed = projected.has("sha256")
                val field = if (hashed) "sha256" else "payload"
                val previous = if (projected.isNull(field)) null else projected.getString(field)
                if (previous == (if (hashed) digest(seed.payload, sha) else seed.payload)) continue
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
            } else if (GroupUserData.isFolderPlayback(key) && seed.editedAtMs > 0) {
                check(seed.editedAtMs <= GroupSyncContract.MAX_INTEGER, "invalid_contract")
                val prev = read(REGISTER_KIND, key)?.let { GroupSyncContract.readMutation(it).version.clock }
                val next = if (prev == null || seed.editedAtMs > prev.physicalMs) {
                    GroupClock(seed.editedAtMs, 0)
                } else {
                    GroupSyncContract.nextClock(prev, seed.editedAtMs)
                }
                val currentClock = clock(meta)
                if (next.physicalMs > currentClock.physicalMs || (next.physicalMs == currentClock.physicalMs && next.logicalCounter > currentClock.logicalCounter)) {
                    setClock(meta, next)
                }
                next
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
            val won = upsertRegister(meta, mutation, enqueueApply = true)
            if (!won && rows.read(REGISTER_KIND, key) == null) continue
            project(key, seed.payload, sha)
            if (won || registerValue(key).payload == seed.payload) {
                rows.delete(APPLY_KIND, key)
            } else if (GroupUserData.isFolderPlayback(key)) {
                rows.read(REGISTER_KIND, key)?.let { winningRaw ->
                    rows.put(APPLY_KIND, key, winningRaw, meta.optLong("head"))
                }
            }
        }
        if (changed.isNotEmpty() || !meta.optBoolean("seeded") || meta.optLong("cacheBytes") > cacheLimit) {
            meta.put("seeded", true)
            save(meta)
        }
    }

    fun rebindReferences(referenceMap: (String) -> String, actual: Map<String, GroupSeed>) {
        val meta = meta()
        val allowCache = cacheWritesAllowed
        var after = ""
        while (true) {
            val page = rows.scan(REGISTER_KIND, after)
            for (row in page) {
                val target = GroupUserData.rebindKey(row.key, referenceMap)
                if (target == row.key || !allowCache && GroupUserData.isRebuildable(target)) continue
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
                if (!upsertRegister(meta, copy, enqueueApply = true) && rows.read(REGISTER_KIND, target) == null) continue
                rows.delete(PROJECTION_KIND, row.key)
                project(target, actual[target]?.payload)
                rows.put(APPLY_KIND, target, "")
            }
            if (page.isEmpty()) break
            after = page.last().key
        }
        save(meta)
    }

    /**
     * Drops local projection and pending-apply tracking for a collection without touching registers
     * or emitting tombstones, so disabling local folder sync never broadcasts deletions to the Mesh.
     */
    fun forgetCollectionProjection(collectionId: String): Int {
        if (!active || collectionId.isEmpty()) return 0
        var removed = 0
        for (kind in listOf(PROJECTION_KIND, APPLY_KIND)) {
            val keys = mutableListOf<String>()
            var after = ""
            while (true) {
                val page = rows.scan(kind, after)
                for (row in page) {
                    if (GroupUserData.keyReferencesCollection(row.key, collectionId)) keys += row.key
                }
                if (page.isEmpty()) break
                after = page.last().key
            }
            for (key in keys) {
                rows.delete(kind, key)
                if (kind == PROJECTION_KIND) removed++
            }
        }
        return removed
    }

    fun reapplyCollectionFolderPlayback(collectionId: String): Int {
        if (!active || collectionId.isEmpty()) return 0
        val prefix = GroupUserData.FOLDER_PLAYBACK_PREFIX + "collection:$collectionId/"
        var enqueued = 0
        var after = ""
        while (true) {
            val page = rows.scan(REGISTER_KIND, after)
            for (row in page) {
                if (row.key.startsWith(prefix)) {
                    rows.put(APPLY_KIND, row.key, row.value, row.cursor)
                    enqueued++
                }
            }
            if (page.isEmpty()) break
            after = page.last().key
        }
        return enqueued
    }

    fun pullPage(
        afterSeq: Long,
        limit: Int = PAGE_SIZE,
        includeArtistCovers: Boolean = true,
        includeFolderCovers: Boolean = true,
        includeFolderPlayback: Boolean = true,
    ): JSONObject {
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
            if (!includeFolderCovers && GroupUserData.isFolderCover(row.key)) continue
            if (!includeArtistCovers && GroupUserData.isArtistCover(row.key)) continue
            if (!includeFolderPlayback && GroupUserData.isFolderPlayback(row.key)) continue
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
        val allowCache = cacheWritesAllowed
        var applied = 0
        for (raw in mutations) {
            val mutation = raw.copy(generation = 1)
            validateBusiness(mutation)
            if (skipCache(mutation.key, mutation.payload, allowCache)) continue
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
        val allowCache = cacheWritesAllowed
        var bytes = 0
        var after = ""
        while (isEmpty()) {
            val page = rows.scan(APPLY_KIND, after)
            if (page.isEmpty()) break
            for (row in page) {
                if (!allowCache && GroupUserData.isRebuildable(row.key)) continue
                // Replay markers reference the winner. Full mutations from older queues remain readable.
                val raw = row.value.ifEmpty { rows.read(REGISTER_KIND, row.key) ?: throw GroupSyncException("projection_changed") }
                bytes += raw.toByteArray(Charsets.UTF_8).size
                if (isNotEmpty() && bytes > 1_048_576) break
                add(GroupSyncContract.readMutation(JSONObject(raw)).copy(generation = 1))
            }
            after = page.last().key
        }
    }

    fun reapplyCaches(currentProjection: Map<String, GroupSeed>? = null, canApply: ((String) -> Boolean)? = null) {
        val allowCache = cacheWritesAllowed
        var after = ""
        while (true) {
            val page = rows.scan(REGISTER_KIND, after)
            for (row in page) {
                if (!GroupUserData.isCache(row.key) || !allowCache && GroupUserData.isRebuildable(row.key)) continue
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
            project(mutation.key, if (GroupUserData.isFolderCover(mutation.key)) mutation.payload else actual[mutation.key]?.payload)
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
        const val CACHE_SOFT_LIMIT_BYTES = 512L * 1024 * 1024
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
