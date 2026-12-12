package com.tinyfish.jeekmusic.data.sync

import androidx.room.Room
import androidx.room.withTransaction
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.tinyfish.jeekmusic.data.db.JeekDatabase
import com.tinyfish.jeekmusic.data.db.TrackFeaturesEntity
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class MeshStorageTest {
    @Test
    fun cleanLocalAnalysisOnlyRemovesEarlierVersions() = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val db = Room.inMemoryDatabaseBuilder(context, JeekDatabase::class.java).build()
        try {
            val dao = db.tagDao()
            val current = TrackFeaturesEntity("current", "1:2", 7, null, 0.0, -70.0, 0.0, 0.0, 0.0, 0.0, 1L)
            dao.saveFeatures(current)
            dao.saveFeatures(current.copy(trackKey = "old", analyzerVersion = 6))
            assertEquals(1, dao.deleteObsoleteFeatures(7))
            assertEquals(0, dao.deleteObsoleteFeatures(7))
            assertEquals(null, dao.features("old"))
            assertEquals(current, dao.features("current"))
        } finally {
            db.close()
        }
    }

    @Test
    fun retiredCacheCleanupPreservesCurrentFeaturesAndSkipsOldPeerReplays() = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val db = Room.inMemoryDatabaseBuilder(context, JeekDatabase::class.java).build()
        try {
            val rows = GroupSqlRows(db)
            val mesh = MeshReplica(rows) { 1000L }
            val reference = "collection:music/专辑🎵/song.mp3"
            fun feature(v: Int) = GroupMutation("mesh", 1, GroupUserData.tupleKey("features", reference, "$v:1:2:0"),
                GroupVersion(GroupClock(20, 0), "pc", "inc", v.toLong()),
                GroupUserData.canonical(JSONObject().put("analyzer_version", v).put("size", 1)
                    .put("duration_ms", 2).put("start_ms", 0).put("features", JSONObject())))
            val old = feature(6)
            val current = feature(7)
            val cover = GroupMutation("mesh", 1, "artist-cover:周深", GroupVersion(GroupClock(30, 0), "pc", "inc", 8),
                GroupUserData.canonical(reference))
            db.withTransaction {
                mesh.ensureInitialized("phone", "phone-inc")
                mesh.mergeIncoming(listOf(current))
                rows.put("meta", "active", JSONObject().put("groupId", "old").put("incarnation", "phone-inc").toString())
                rows.put("snapshot-header", "s", JSONObject().put("groupId", "old").toString())
                rows.put("snapshot:s", old.key, "obsolete")
                rows.put("origin:old:phone:phone-inc", "1", "receipt")
                rows.put("register:old", old.key, "obsolete")
                rows.put("register:mesh", old.key, GroupSyncContract.writeMutation(old).toString(), 2)
                rows.put("projection:mesh", old.key, "{}")
                rows.put("apply:mesh", old.key, "")
                rows.put("meta", "mesh", JSONObject(rows.read("meta", "mesh")!!).put("head", 2).put("registerCount", 2).toString())
                mesh.savePeerCursor("pc", "inc", 17, 1)
            }
            db.withTransaction {
                rows.pruneRetiredCaches()
                val quota = rows.read("quota", "global")
                rows.pruneRetiredCaches()
                assertEquals(quota, rows.read("quota", "global"))
                assertEquals(0L, rows.count("snapshot:s"))
                assertEquals(0L, rows.count("origin:old:phone:phone-inc"))
                assertEquals(0L, rows.count("register:old"))
                assertEquals(2L, mesh.pullPage(1).getLong("next"))
                assertEquals(17L, mesh.readPeerCursor("pc").pullSeq)
                val response = mesh.mergeIncoming(listOf(old, cover))
                assertEquals(2, response.getInt("accepted"))
                assertEquals(1, response.getInt("applied"))
                assertEquals(listOf(cover, current), mesh.pendingApply())
                assertEquals(2, JSONObject(rows.read("meta", "mesh")!!).getInt("registerCount"))
                val actual = db.openHelper.writableDatabase.query(
                    "SELECT SUM(length(CAST(kind AS BLOB))+length(CAST(`key` AS BLOB))+length(CAST(value AS BLOB))) FROM sync_group_row WHERE kind<>'quota'"
                ).use { it.moveToFirst(); it.getLong(0) }
                assertEquals(actual, JSONObject(rows.read("quota", "global")!!).getLong("bytes"))
            }
        } finally {
            db.close()
        }
    }

    @Test
    fun nearQuotaCacheReplayStillAcceptsArtistChoice() = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val db = Room.inMemoryDatabaseBuilder(context, JeekDatabase::class.java).build()
        try {
            val rows = GroupSqlRows(db)
            val mesh = MeshReplica(rows) { 1000L }
            val choices = ArtistCoverChoices(rows)
            val reference = "collection:music/song.mp3"
            val key = GroupUserData.tupleKey("features", reference, "7:1:2:0")
            val payload = GroupUserData.canonical(JSONObject().put("analyzer_version", 7).put("size", 1)
                .put("duration_ms", 2).put("start_ms", 0).put("features", JSONObject().put("data", "a".repeat(32_768))))
            db.withTransaction {
                mesh.ensureInitialized("phone")
                mesh.capture(mapOf(key to GroupSeed(payload)))
                // Simulate a historical library with 8 KiB left, less than one cached payload.
                val quota = JSONObject(rows.read("quota", "global")!!).put("bytes", 256L * 1024 * 1024 - 8192)
                db.openHelper.writableDatabase.execSQL(
                    "UPDATE sync_group_row SET value=? WHERE kind='quota' AND `key`='global'", arrayOf(quota.toString()))
            }
            db.withTransaction { mesh.reapplyCaches() }
            db.withTransaction {
                val cover = GroupMutation("mesh", 1, "artist-cover:周深", GroupVersion(GroupClock(20, 0), "pc", "inc", 1),
                    GroupUserData.canonical(reference))
                mesh.mergeIncoming(listOf(cover))
                val pending = mesh.pendingApply()
                assertEquals(payload, pending.single { it.key == key }.payload)
                choices.apply(pending.single { it.key == cover.key }) { if (it == reference) "local-track" else null }
                val actual = mutableMapOf(key to GroupSeed(payload))
                choices.project(actual, mapOf("local-track" to reference)) { null }
                mesh.projected(actual, pending)
            }
            assertEquals("local-track", db.groupSyncRowDao().read(ArtistCoverChoices.KIND, "artist-cover:周深"))
        } finally {
            db.close()
        }
    }
}
