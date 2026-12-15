package com.tinyfish.jeekmusic.data.db

import android.content.ContextWrapper
import androidx.room.InvalidationTracker
import androidx.room.Room
import androidx.room.withTransaction
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.tinyfish.jeekmusic.analysis.Tag
import com.tinyfish.jeekmusic.analysis.TagDimension
import com.tinyfish.jeekmusic.analysis.TagRepository
import com.tinyfish.jeekmusic.data.preference.DailyLearningFeedback
import com.tinyfish.jeekmusic.data.preference.PreferenceStore
import com.tinyfish.jeekmusic.data.preference.answerRevision
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import com.tinyfish.jeekmusic.data.sync.GroupClock
import com.tinyfish.jeekmusic.data.sync.GroupMutation
import com.tinyfish.jeekmusic.data.sync.GroupSqlRows
import com.tinyfish.jeekmusic.data.sync.GroupSyncContract
import com.tinyfish.jeekmusic.data.sync.GroupUserData
import com.tinyfish.jeekmusic.data.sync.GroupVersion
import com.tinyfish.jeekmusic.data.sync.MeshReplica
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.util.concurrent.atomic.AtomicInteger
import kotlin.system.measureTimeMillis

@RunWith(AndroidJUnit4::class)
class FirstSwitchRegressionTest {

    @Test
    fun preSyncedRoomTriggersPreventFirstSwitchFromBlockingOnWriteTransaction() = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val dbFile = File(context.cacheDir, "first_switch_reg_${System.nanoTime()}.db")
        val db = Room.databaseBuilder(context, JeekDatabase::class.java, dbFile.absolutePath).build()
        try {
            db.withTransaction {
                val fid = db.folderDao().insert(LibraryFolderEntity(0, "content://f", "primary:Song", "primary", "Song/", "Song", 1L))
                val aid = db.artistDao().insert(listOf(ArtistEntity(0, "周深", "周深", "zhou shen", "Z", 1))).single()
                val tid = db.trackDao().insert(
                    listOf(
                        TrackEntity(
                            0, "primary:Song/a.flac", "primary:Song/a.flac", 1L, "primary", fid, "Song/", "a.flac",
                            null, "大鱼", null, null, null, "周深", "周深", false, null, null, null, null,
                            200_000L, null, null, null, 1_700_000_000L, 0, 1000L, false,
                        ),
                    ),
                ).single()
                db.artistDao().insertLinks(listOf(TrackArtistEntity(tid, aid)))
            }
        } finally {
            db.close()
        }

        // Reopen fresh DB instance to mimic cold start, pre-sync core table triggers (as JeekApp does).
        val coldDb = Room.databaseBuilder(context, JeekDatabase::class.java, dbFile.absolutePath).build()
        try {
            coldDb.openHelper.writableDatabase
            coldDb.invalidationTracker.addObserver(
                object : InvalidationTracker.Observer(
                    arrayOf("library_folder", "track", "artist", "track_artist", "pinned_tab", "playlist", "playlist_item", "track_tag", "track_language", "sync_group_row"),
                ) {
                    override fun onInvalidated(tables: Set<String>) = Unit
                },
            )

            val txEntered = CompletableDeferred<Unit>()
            val releaseTx = CompletableDeferred<Unit>()
            val writer = launch(Dispatchers.IO) {
                coldDb.withTransaction {
                    txEntered.complete(Unit)
                    // Hold write transaction open for 600ms
                    releaseTx.await()
                }
            }
            txEntered.await()

            val folderJob = async(Dispatchers.Default) {
                measureTimeMillis {
                    val list = coldDb.trackDao().observeInDirectory(1L, "Song/").first()
                    assertEquals(1, list.size)
                }
            }
            val artistJob = async(Dispatchers.Default) {
                measureTimeMillis {
                    val list = coldDb.trackDao().observeByArtist("周深").first()
                    assertEquals(1, list.size)
                }
            }
            val folderMs = folderJob.await()
            val artistMs = artistJob.await()
            releaseTx.complete(Unit)
            writer.join()

            // Must complete via WAL reader BEFORE the 600ms writer finishes!
            assertTrue("First folder emit blocked on write tx: ${folderMs}ms", folderMs < 400L)
            assertTrue("First artist emit blocked on write tx: ${artistMs}ms", artistMs < 400L)
        } finally {
            coldDb.close()
            dbFile.delete()
            File(dbFile.path + "-wal").delete()
            File(dbFile.path + "-shm").delete()
        }
    }

    @Test
    fun recomputeIfRulesChangedSkipsUnchangedDesktopHeadsAndRecomputesOnChange() = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val db = Room.inMemoryDatabaseBuilder(context, JeekDatabase::class.java).build()
        val isolated = object : ContextWrapper(context) {
            private val dir = File(context.cacheDir, "tag-recompute-reg-${System.nanoTime()}").apply { mkdirs() }
            override fun getNoBackupFilesDir(): File = dir
        }
        val settings = SettingsRepository(context)
        val prevRulesVersion = settings.current().tagRulesVersion
        val feedback = DailyLearningFeedback(isolated, db)
        val repo = TagRepository(db, db.tagDao(), settings, feedback)
        try {
            val fid = db.folderDao().insert(LibraryFolderEntity(0, "content://f", "primary:F", "primary", "F/", "F", 1L))
            val track = TrackEntity(
                0, "primary:F/s.mp3", "primary:F/s.mp3", 1L, "primary", fid, "F/", "s.mp3",
                null, "Song", null, null, null, "Artist", "Artist", false, null, null, null, null,
                180_000L, null, null, null, 42L, 0, 123L, false,
            )
            db.trackDao().insert(listOf(track))
            val version = PreferenceStore.hash("v1")
            feedback.store.append(PreferenceStore.DATASET, "m1", "model", JSONObject().put("dimension", "VOICE").put("state", "active").put("version", version))
            fun headsJson(ver: String) = JSONObject()
                .put("generation", feedback.store.generation)
                .put("resultProtocol", 1)
                .put("analyzerVersion", TagRepository.ANALYZER_VERSION)
                .put("rulesVersion", TagRepository.RULES_VERSION)
                .put("heads", JSONArray().put(JSONObject().put("dimension", "VOICE").put("enabled", true).put("version", ver).put("answerRevision", feedback.answerRevision("VOICE"))))
                .toString()

            feedback.store.setLocal("desktop-heads", headsJson(version))
            feedback.store.setLocal("desktop-result:${track.trackKey}", JSONObject().put("signature", "42:123").put("heads", JSONObject().put("VOICE", JSONObject().put("version", version).put("value", "VOCAL"))).toString())
            settings.setTagRulesVersion(TagRepository.RULES_VERSION)

            // First call applies desktop-heads
            repo.recomputeIfRulesChanged()
            assertEquals(Tag.VOCAL, repo.info(track.trackKey).auto[TagDimension.VOICE])

            // Second call with identical desktop-heads must NOT touch track_tag table at all
            val invalidations = AtomicInteger(0)
            db.invalidationTracker.addObserver(
                object : InvalidationTracker.Observer(arrayOf("track_tag")) {
                    override fun onInvalidated(tables: Set<String>) {
                        invalidations.incrementAndGet()
                    }
                },
            )
            repo.recomputeIfRulesChanged()
            delay(50)
            assertEquals("Unchanged cold start must not rewrite track_tag", 0, invalidations.get())

            // Changing desktop-heads must trigger recompute
            val version2 = PreferenceStore.hash("v2")
            feedback.store.append(PreferenceStore.DATASET, "m2", "model", JSONObject().put("dimension", "VOICE").put("state", "active").put("version", version2))
            feedback.store.setLocal("desktop-heads", headsJson(version2))
            feedback.store.setLocal("desktop-result:${track.trackKey}", JSONObject().put("signature", "42:123").put("heads", JSONObject().put("VOICE", JSONObject().put("version", version2).put("value", "INSTRUMENTAL"))).toString())
            repo.recomputeIfRulesChanged()
            assertEquals(Tag.INSTRUMENTAL, repo.info(track.trackKey).auto[TagDimension.VOICE])
        } finally {
            settings.setTagRulesVersion(prevRulesVersion)
            feedback.close()
            db.close()
        }
    }

    @Test
    fun hasRetiredCachesMatchesPruneNeedWithoutWriteLock() = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val db = Room.inMemoryDatabaseBuilder(context, JeekDatabase::class.java).build()
        try {
            val rows = GroupSqlRows(db)
            val mesh = MeshReplica(rows) { 1000L }
            db.withTransaction { mesh.ensureInitialized("phone", "inc") }
            assertFalse(rows.hasRetiredCaches())

            val oldKey = GroupUserData.tupleKey("features", "collection:c/s.mp3", "6:1:2:0")
            val oldMut = GroupMutation("mesh", 1, oldKey, GroupVersion(GroupClock(1, 0), "pc", "inc", 1), "{}")
            db.withTransaction {
                rows.put("register:mesh", oldKey, GroupSyncContract.writeMutation(oldMut).toString(), 1)
            }
            assertTrue(rows.hasRetiredCaches())
            db.withTransaction { rows.pruneRetiredCaches() }
            assertFalse(rows.hasRetiredCaches())
        } finally {
            db.close()
        }
    }
}
