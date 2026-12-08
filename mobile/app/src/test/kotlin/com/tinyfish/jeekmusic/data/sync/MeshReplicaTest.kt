package com.tinyfish.jeekmusic.data.sync

import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class MeshReplicaTest {
    private class MemoryRows : GroupRows {
        private val rows = mutableMapOf<Pair<String, String>, GroupRow>()
        override fun read(kind: String, key: String) = rows[kind to key]?.value
        override fun put(kind: String, key: String, value: String, cursor: Long) { rows[kind to key] = GroupRow(key, value, cursor) }
        override fun delete(kind: String, key: String) { rows.remove(kind to key) }
        override fun page(kind: String, after: Long, through: Long, limit: Int) =
            rows.filter { it.key.first == kind && it.value.cursor > after && it.value.cursor <= through }
                .values.sortedWith(compareBy({ it.cursor }, { it.key })).take(limit)
        override fun scan(kind: String, afterKey: String, limit: Int) =
            rows.filter { it.key.first == kind && it.key.second > afterKey }.values.sortedBy { it.key }.take(limit)
        override fun count(kind: String) = rows.count { it.key.first == kind }.toLong()
    }

    private fun syncPair(a: MeshReplica, b: MeshReplica) {
        val infoB = b.info()
        val idB = infoB.getString("deviceId")
        val incB = infoB.getString("incarnation")
        val cursor = a.readPeerCursor(idB)
        var pullSeq = if (cursor.remoteIncarnation == incB) cursor.pullSeq else 0L
        var pushSeq = if (cursor.remoteIncarnation == incB) cursor.pushSeq else 0L

        while (true) {
            val page = b.pullPage(pullSeq)
            val arr = page.getJSONArray("rows")
            val list = List(arr.length()) { GroupSyncContract.readMutation(arr.getJSONObject(it).getJSONObject("mutation")) }
            if (list.isNotEmpty()) a.mergeIncoming(list)
            pullSeq = page.getLong("next")
            if (!page.getBoolean("hasMore")) break
        }
        while (true) {
            val page = a.pullPage(pushSeq)
            val arr = page.getJSONArray("rows")
            val list = List(arr.length()) { GroupSyncContract.readMutation(arr.getJSONObject(it).getJSONObject("mutation")) }
            if (list.isNotEmpty()) b.mergeIncoming(list)
            pushSeq = page.getLong("next")
            if (!page.getBoolean("hasMore")) break
        }
        a.savePeerCursor(idB, incB, pullSeq, pushSeq)
    }

    @Test
    fun triangleMeshConvergesQuietlyAndMigratesLegacyGroup() {
        var clock = 1000L
        val rowsA = MemoryRows()
        val legacy = GroupReplica(rowsA) { 4000L }
        legacy.join(JSONObject().put("groupId", "legacy1").put("generation", 1).put("coordinatorDeviceId", "pc-a"), "phone-a", "inc-a", "peer-a")
        legacy.capture(mapOf("offset:collection:c1/s.flac" to GroupSeed("15", 777)))

        val a = MeshReplica(rowsA) { clock += 10; clock }
        val b = MeshReplica(MemoryRows()) { clock += 10; clock }
        val c = MeshReplica(MemoryRows()) { clock += 10; clock }
        a.ensureInitialized("phone-a")
        b.ensureInitialized("pc-b", "inc-b")
        c.ensureInitialized("pc-c", "inc-c")

        b.capture(mapOf(GroupUserData.tupleKey("tag", "collection:c1/s.flac", "MOOD") to GroupSeed("\"CALM\"", 888)))

        syncPair(a, b)
        syncPair(b, c)
        syncPair(c, a)

        val headA = a.info().getLong("head")
        val headB = b.info().getLong("head")
        val headC = c.info().getLong("head")
        syncPair(a, b); syncPair(b, c); syncPair(c, a)
        assertEquals(headA, a.info().getLong("head"))
        assertEquals(headB, b.info().getLong("head"))
        assertEquals(headC, c.info().getLong("head"))

        val rowsC = c.pullPage(0).getJSONArray("rows")
        assertEquals(2, rowsC.length())
        val offsetMutation = List(rowsC.length()) { GroupSyncContract.readMutation(rowsC.getJSONObject(it).getJSONObject("mutation")) }
            .single { it.key == "offset:collection:c1/s.flac" }
        assertEquals(777L, offsetMutation.version.clock.physicalMs)
        assertEquals("15", offsetMutation.payload)
    }
}
