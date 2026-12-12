package com.tinyfish.jeekmusic.data.sync

import androidx.room.Room
import androidx.room.withTransaction
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.tinyfish.jeekmusic.data.db.JeekDatabase
import com.tinyfish.jeekmusic.data.db.TrackFeaturesEntity
import dagger.hilt.android.EntryPointAccessors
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
    fun cachePressureKeepsManualLanguageAndUserEditsAndDoesNotReplayEvictions() = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val db = Room.inMemoryDatabaseBuilder(context, JeekDatabase::class.java).build()
        try {
            val rows = GroupSqlRows(db)
            var available = true
            val mesh = MeshReplica(rows, cacheLimit = 2400L, cacheSpaceAvailable = { available }) { 1000L }
            val ref = "collection:music/专辑🎵/a.mp3"
            fun language(source: String) = GroupSeed(GroupUserData.canonical(JSONObject().put("source", source)
                .put("state", if (source == "MANUAL") "auto" else "unknown").put("languages", org.json.JSONArray())
                .put("size", 1).put("duration_ms", 2).put("start_ms", 0)))
            fun feature(n: Int) = GroupUserData.canonical(JSONObject().put("analyzer_version", 7).put("size", 1)
                .put("duration_ms", 2).put("start_ms", 0).put("features", JSONObject().put("data", "a".repeat(n))))
            val manual = GroupUserData.tupleKey("language", ref, "MANUAL:1:2:0")
            val auto = GroupUserData.tupleKey("language", ref, "AUTO:1:2:0")
            val key = GroupUserData.tupleKey("features", ref, "7:1:2:0")
            val tag = GroupUserData.tupleKey("tag", ref, "VOICE")
            val seeds = mutableMapOf(manual to language("MANUAL"), auto to language("AUTO"), key to GroupSeed(feature(800)),
                tag to GroupSeed("\"VOCAL\""), "playlist:one" to GroupSeed(null))
            db.withTransaction {
                mesh.ensureInitialized("phone", "inc")
                mesh.capture(seeds)
                mesh.savePeerCursor("pc", "pc-inc", 18, 1)
                val original = GroupSyncContract.readMutation(JSONObject(rows.read("register:mesh", key)!!))
                val meta = JSONObject(rows.read("meta", "mesh")!!)
                meta.remove("cacheBytes")
                rows.put("meta", "mesh", meta.toString())
                rows.put("projection:mesh", key, JSONObject().put("payload", seeds.getValue(key).payload).toString())
                mesh.prepareCacheStorage()
                mesh.prepareCacheStorage()
                assertEquals(64, JSONObject(rows.read("projection:mesh", key)!!).getString("sha256").length)
                val other = GroupMutation("mesh", 1, GroupUserData.tupleKey("features", "collection:music/b.mp3", "7:1:2:0"),
                    GroupVersion(GroupClock(2000, 0), "pc", "pc-inc", 1), feature(1600))
                val cover = GroupMutation("mesh", 1, "artist-cover:周深", GroupVersion(GroupClock(2001, 0), "pc", "pc-inc", 2),
                    GroupUserData.canonical(ref))
                mesh.mergeIncoming(listOf(other, cover))
                assertEquals(null, rows.read("register:mesh", key))
                assertEquals(null, rows.read("register:mesh", auto))
                for (keep in listOf(manual, tag, "playlist:one", other.key, cover.key)) checkNotNull(rows.read("register:mesh", keep))
                val head = mesh.info().getLong("head")
                mesh.capture(seeds)
                mesh.mergeIncoming(listOf(original))
                assertEquals(head, mesh.info().getLong("head"))
                assertEquals(18L, mesh.readPeerCursor("pc").pullSeq)
                val after = JSONObject(rows.read("meta", "mesh")!!)
                assertEquals(2L, after.getLong("cacheEvictions"))
                assertEquals(("register:mesh" + other.key + rows.read("register:mesh", other.key)).toByteArray().size.toLong(),
                    after.getLong("cacheBytes"))
                available = false
                val reset = cover.copy(payload = null, version = GroupVersion(GroupClock(3000, 0), "pc", "pc-inc", 3))
                mesh.mergeIncoming(listOf(other.copy(key = key), reset))
                assertEquals(listOf(reset), mesh.pendingApply())
                available = true
                seeds[key] = GroupSeed(feature(100))
                mesh.capture(seeds)
                check(rows.read("register:mesh", key) != null)
            }
        } finally {
            db.close()
        }
    }

    @Test
    fun rejectedCacheWriteRetriesTheRoomTransactionWithoutCaches() = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        check(android.os.Build.HARDWARE in setOf("ranchu", "goldfish") && context.packageName.endsWith(".debug"))
        val lan = EntryPointAccessors.fromApplication(context, LanSyncWorker.Dependencies::class.java).lan()
        val rows = GroupSqlRows(lan.db)
        val ref = "collection:music/fixture.mp3"
        val key = GroupUserData.tupleKey("features", ref, "7:1:2:0")
        val feature = GroupMutation("mesh", 1, key, GroupVersion(GroupClock(1000, 0), "fixture", "inc", 1),
            GroupUserData.canonical(JSONObject().put("analyzer_version", 7).put("size", 1)
                .put("duration_ms", 2).put("start_ms", 0).put("features", JSONObject())))
        val cover = GroupMutation("mesh", 1, "artist-cover:fixture", GroupVersion(GroupClock(1001, 0), "fixture", "inc", 2),
            GroupUserData.canonical(ref))
        var attempts = 0
        // Roll back the fixture even on success. The trigger belongs to the first transaction.
        val rollback = IllegalStateException("fixture rollback")
        val result = runCatching {
            lan.sync.meshReceiveStep { mesh ->
                attempts++
                assertEquals(null, rows.read("register:mesh", cover.key))
                if (attempts == 1) lan.db.openHelper.writableDatabase.execSQL("""
                    CREATE TEMP TRIGGER refuse_cache BEFORE INSERT ON sync_group_row
                    WHEN NEW.kind='register:mesh' AND NEW.key GLOB 'features:*'
                    BEGIN SELECT RAISE(ABORT,'cache rejected'); END
                """)
                val reply = mesh.mergeIncoming(listOf(cover, feature))
                assertEquals(2, attempts)
                assertEquals(2, reply.getInt("accepted"))
                assertEquals(1, reply.getInt("applied"))
                checkNotNull(rows.read("register:mesh", cover.key))
                assertEquals(null, rows.read("register:mesh", key))
                throw rollback
            }
        }
        if (result.exceptionOrNull() !== rollback) throw result.exceptionOrNull() ?: error("expected rollback")
        assertEquals(null, lan.db.groupSyncRowDao().read("register:mesh", cover.key))
    }

    @Test
    fun largeLibraryCacheReplayStillAcceptsArtistChoice() = runBlocking {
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
                // Cross all three retired limits without allocating a large synthetic database.
                val meta = JSONObject(rows.read("meta", "mesh")!!).put("registerCount", 100_000)
                rows.put("meta", "mesh", meta.toString())
                val quota = JSONObject(rows.read("quota", "global")!!).put("bytes", 256L * 1024 * 1024).put("rows", 500_000)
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
