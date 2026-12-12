package com.tinyfish.jeekmusic.data.sync

import androidx.room.Room
import androidx.room.withTransaction
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.tinyfish.jeekmusic.data.db.JeekDatabase
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class MeshStorageTest {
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
