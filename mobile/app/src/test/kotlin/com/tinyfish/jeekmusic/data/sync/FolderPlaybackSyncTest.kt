package com.tinyfish.jeekmusic.data.sync

import com.tinyfish.jeekmusic.data.db.FolderDao
import com.tinyfish.jeekmusic.data.db.FolderPlaybackDao
import com.tinyfish.jeekmusic.data.db.FolderPlaybackEntity
import com.tinyfish.jeekmusic.data.db.FolderWithCount
import com.tinyfish.jeekmusic.data.db.LibraryFolderEntity
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.playback.FolderPlayDecision
import com.tinyfish.jeekmusic.playback.FolderPlaybackPaths
import com.tinyfish.jeekmusic.playback.FolderPlaybackStore
import com.tinyfish.jeekmusic.playback.QueueSource
import com.tinyfish.jeekmusic.playback.RememberedFolderTrack
import com.tinyfish.jeekmusic.playback.resolveRememberedFolderTrack
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.emptyFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class FolderPlaybackSyncTest {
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

    private class FakeFolderDao(private val folders: List<LibraryFolderEntity>) : FolderDao {
        override suspend fun insert(folder: LibraryFolderEntity): Long = folder.id
        override suspend fun delete(ids: List<Long>) {}
        override fun observeAll(): Flow<List<LibraryFolderEntity>> = emptyFlow()
        override fun observeWithTrackCounts(): Flow<List<FolderWithCount>> = emptyFlow()
        override suspend fun all(): List<LibraryFolderEntity> = folders
        override suspend fun byId(id: Long): LibraryFolderEntity? = folders.firstOrNull { it.id == id }
        override fun observeWithCounts(
            mood: String?,
            voice: String?,
            genre: String?,
            calmness: String?,
            onlyManual: Boolean,
            onlyUnannotated: Boolean,
        ): Flow<List<FolderWithCount>> = emptyFlow()
    }

    private class FakeFolderPlaybackDao : FolderPlaybackDao {
        private val entries = MutableStateFlow<Map<Pair<Long, String>, FolderPlaybackEntity>>(emptyMap())
        override suspend fun get(folderId: Long, dir: String): FolderPlaybackEntity? = entries.value[folderId to dir]
        override fun observe(folderId: Long, dir: String): Flow<FolderPlaybackEntity?> =
            entries.map { it[folderId to dir] }
        override suspend fun all(): List<FolderPlaybackEntity> = entries.value.values.toList()
        override suspend fun upsert(entry: FolderPlaybackEntity) {
            entries.value = entries.value + ((entry.folderId to entry.dir) to entry)
        }
        override suspend fun delete(folderId: Long, dir: String) {
            entries.value = entries.value - (folderId to dir)
        }
    }

    private fun sampleTrack(id: Long, folderId: Long, relDir: String, fileName: String, durationMs: Long = 180_000L): TrackEntity {
        val key = "primary:$relDir$fileName"
        return TrackEntity(
            id = id,
            trackKey = key,
            fileKey = key,
            mediaStoreId = id,
            volumeName = "primary",
            folderId = folderId,
            relativePath = relDir,
            fileName = fileName,
            titleTag = fileName,
            title = fileName,
            album = null,
            albumArtist = null,
            albumKey = null,
            artistRaw = null,
            artistDisplay = "",
            artistInferred = false,
            trackNo = null,
            discNo = null,
            year = null,
            genre = null,
            durationMs = durationMs,
            mimeType = "audio/flac",
            bitrate = null,
            sampleRate = null,
            dateModified = 1L,
            size = 1000L,
            hasEmbeddedLyrics = false,
        )
    }

    private fun syncPair(a: MeshReplica, b: MeshReplica) {
        fun pullInto(local: MeshReplica, remote: MeshReplica) {
            val page = remote.pullPage(0)
            val arr = page.getJSONArray("rows")
            val incoming = List(arr.length()) { GroupSyncContract.readMutation(arr.getJSONObject(it).getJSONObject("mutation")) }
            if (incoming.isNotEmpty()) local.mergeIncoming(incoming)
        }
        pullInto(a, b)
        pullInto(b, a)
    }

    @Test
    fun crossPlatformWireFormatMatchesDesktopByteForByte() {
        val cid = MeshFolderCatalog.collectionIdForName("Music")
        val rootKey = GroupUserData.FOLDER_PLAYBACK_PREFIX + "collection:$cid/"
        val subKey = GroupUserData.FOLDER_PLAYBACK_PREFIX + "collection:$cid/Rock/Live/"

        assertTrue(GroupUserData.isFolderPlayback(rootKey))
        assertTrue(GroupUserData.validFolderPlaybackKey(rootKey))
        assertTrue(GroupUserData.validFolderPlaybackKey(subKey))
        assertEquals(cid to "", GroupUserData.tryParseFolderPlaybackKey(rootKey))
        assertEquals(cid to "Rock/Live/", GroupUserData.tryParseFolderPlaybackKey(subKey))

        assertFalse(GroupUserData.validFolderPlaybackKey(GroupUserData.FOLDER_PLAYBACK_PREFIX + "collection:$cid"))
        assertFalse(GroupUserData.validFolderPlaybackKey(GroupUserData.FOLDER_PLAYBACK_PREFIX + "collection:$cid/../evil/"))
        assertTrue(GroupUserData.keyReferencesCollection(subKey, cid))
        assertFalse(GroupUserData.deletesWhenMissing(rootKey))

        val payload = GroupUserData.formatFolderPlaybackPayload("Sub/disc.flac#02", 42_500L)
        assertEquals("""{"position_ms":42500,"track":"Sub/disc.flac#02"}""", payload)
        assertEquals("Sub/disc.flac#02" to 42_500L, GroupUserData.tryParseFolderPlaybackPayload(payload))

        val mutation = GroupMutation("mesh", 1, rootKey, GroupVersion(GroupClock(1_000, 0), "android-1", "inc-1", 1), payload)
        GroupUserData.materialize(listOf(mutation), 1_000)

        var threw = false
        try {
            GroupUserData.materialize(
                listOf(GroupMutation("mesh", 1, rootKey, GroupVersion(GroupClock(1_000, 0), "android-1", "inc-1", 2), """{"position_ms":-5,"track":"a.mp3"}""")),
                1_000,
            )
        } catch (_: GroupSyncException) {
            threw = true
        }
        assertTrue(threw)
    }

    @Test
    fun folderPlaybackStoreTracksIndependentFoldersAndFallsBackWhenTrackDeleted() = runBlocking {
        val folderA = LibraryFolderEntity(1, "content://a", "primary:MusicA", "primary", "MusicA/", "MusicA", 0L)
        val folderB = LibraryFolderEntity(2, "content://b", "primary:MusicB", "primary", "MusicB/", "MusicB", 0L)
        val dao = FakeFolderPlaybackDao()
        val store = FolderPlaybackStore(FakeFolderDao(listOf(folderA, folderB)), dao)

        val a1 = sampleTrack(1, 1, "MusicA/", "a1.flac", 120_000L)
        val a2 = sampleTrack(2, 1, "MusicA/Sub/", "a2.flac", 120_000L)
        val b1 = sampleTrack(3, 2, "MusicB/", "b1.flac", 120_000L)
        val b2 = sampleTrack(4, 2, "MusicB/", "b2.flac", 120_000L)

        val srcA = QueueSource.Folder(1, "MusicA/", recursive = true)
        val srcASub = QueueSource.Folder(1, "MusicA/Sub/", recursive = false)
        val srcB = QueueSource.Folder(2, "MusicB/", recursive = false)

        assertTrue(store.record(srcA, a2, 45_000L, nowMs = 1_000L))
        assertTrue(store.record(srcASub, a2, 12_000L, nowMs = 1_100L))
        assertTrue(store.record(srcB, b2, 77_000L, nowMs = 1_200L))
        // Track belonging to Folder B is ignored for Folder A source
        assertFalse(store.record(srcA, b1, 9_000L, nowMs = 1_300L))

        assertEquals(1 to 45_000L, store.resolveResume(srcA, listOf(a1, a2)))
        assertEquals(0 to 12_000L, store.resolveResume(srcASub, listOf(a2)))
        assertEquals(1 to 77_000L, store.resolveResume(srcB, listOf(b1, b2)))
        // Missing/deleted track gracefully returns null
        assertNull(store.resolveResume(srcA, listOf(a1)))

        // Path normalization parity
        assertEquals("", FolderPlaybackPaths.relativeDir("MusicA/", "MusicA/"))
        assertEquals("Sub/", FolderPlaybackPaths.relativeDir("MusicA/", "MusicA/Sub/"))
        assertEquals(119_000L, FolderPlaybackPaths.clampResumePositionMs(500_000L, 120_000L))
    }

    @Test
    fun meshReplicaLwwOfflineEditsIsolationAndLegacyFilter() {
        var clockA = 10_000L
        var clockB = 10_000L
        val rowsA = MemoryRows()
        val replicaA = MeshReplica(rowsA, now = { clockA })
        val replicaB = MeshReplica(MemoryRows(), now = { clockB })
        replicaA.ensureInitialized("phone-a")
        replicaB.ensureInitialized("pc-b")
        replicaA.capture(emptyMap())
        replicaB.capture(emptyMap())

        val cid = MeshFolderCatalog.collectionIdForName("Music")
        val key = GroupUserData.FOLDER_PLAYBACK_PREFIX + "collection:$cid/"
        val payloadA = GroupUserData.formatFolderPlaybackPayload("s1.mp3", 30_000L)
        val payloadB = GroupUserData.formatFolderPlaybackPayload("s2.mp3", 90_000L)

        // PC-B edits at T=20_000; Phone-A edited earlier offline at T=15_000 and captures later at T=50_000
        clockB = 20_000L
        replicaB.capture(mapOf(key to GroupSeed(payloadB, 20_000L)))
        clockA = 50_000L
        replicaA.capture(mapOf(key to GroupSeed(payloadA, 15_000L)))

        syncPair(replicaA, replicaB)

        val pendingA = replicaA.pendingApply()
        assertEquals(1, pendingA.size)
        assertEquals(payloadB, pendingA[0].payload)
        assertEquals(20_000L, pendingA[0].version.clock.physicalMs)
        assertTrue(replicaB.pendingApply().isEmpty())

        // Legacy peer filter hides folder-playback rows
        val legacyRows = replicaA.pullPage(0, includeFolderPlayback = false).getJSONArray("rows")
        assertEquals(0, legacyRows.length())
        val modernRows = replicaA.pullPage(0, includeFolderPlayback = true).getJSONArray("rows")
        assertEquals(1, modernRows.length())

        // Disabling folder sync drops local projection without tombstone; re-enabling re-enqueues apply
        replicaA.projected(mapOf(key to GroupSeed(payloadB, 20_000L)), pendingA)
        assertEquals(1, replicaA.forgetCollectionProjection(cid))
        assertNotNull(rowsA.read("register:mesh", key))
        assertNull(rowsA.read("projection:mesh", key))
        assertEquals(1, replicaA.reapplyCollectionFolderPlayback(cid))
        val reapplied = replicaA.pendingApply()
        assertEquals(1, reapplied.size)
        assertEquals(payloadB, reapplied[0].payload)
    }

    @Test
    fun folderTrackClickResumesRememberedKeepsCurrentPlaysOtherFromZeroAndReactsToSync() = runBlocking {
        val folderA = LibraryFolderEntity(1, "content://a", "primary:MusicA", "primary", "MusicA/", "MusicA", 0L)
        val folderB = LibraryFolderEntity(2, "content://b", "primary:MusicB", "primary", "MusicB/", "MusicB", 0L)
        val dao = FakeFolderPlaybackDao()
        val store = FolderPlaybackStore(FakeFolderDao(listOf(folderA, folderB)), dao)

        val a1 = sampleTrack(1, 1, "MusicA/", "a1.flac", 120_000L)
        val a2 = sampleTrack(2, 1, "MusicA/", "a2.flac", 120_000L)
        val a3 = sampleTrack(3, 1, "MusicA/", "a3.flac", 120_000L)
        val tracksA = listOf(a1, a2, a3)
        val srcA = QueueSource.Folder(1, "MusicA/", recursive = false)
        val srcB = QueueSource.Folder(2, "MusicB/", recursive = false)

        // Record a2 @ 45s in Folder A
        assertTrue(store.record(srcA, a2, 45_000L, nowMs = 1_000L))

        // Highlight target matches a2 with clamped position; missing/filtered track yields null
        val observed1 = store.observe(1, "MusicA/").first()
        assertEquals(RememberedFolderTrack(a2.id, 45_000L), resolveRememberedFolderTrack(observed1, tracksA))
        assertNull(resolveRememberedFolderTrack(observed1, listOf(a1, a3)))
        assertNull(resolveRememberedFolderTrack(null, tracksA))

        // 1. Clicking remembered track a2 while listening to Folder B resumes a2 at 45s
        assertEquals(
            FolderPlayDecision.Play(startIndex = 1, startPositionMs = 45_000L),
            store.resolvePlayDecision(
                source = srcA,
                tracks = tracksA,
                startIndex = 1,
                shuffle = null,
                currentSource = srcB,
                currentTrackId = 99L,
                currentIsManual = false,
                currentEnded = false,
            ),
        )

        // 2. Clicking a2 when ALREADY playing/paused on a2 in Folder A keeps current progress (no reset)
        assertEquals(
            FolderPlayDecision.KeepOrResumeCurrent,
            store.resolvePlayDecision(
                source = srcA,
                tracks = tracksA,
                startIndex = 1,
                shuffle = null,
                currentSource = srcA,
                currentTrackId = a2.id,
                currentIsManual = false,
                currentEnded = false,
            ),
        )

        // 3. Clicking a2 when loaded from another source or as manual queue item switches & resumes Folder A
        assertEquals(
            FolderPlayDecision.Play(startIndex = 1, startPositionMs = 45_000L),
            store.resolvePlayDecision(
                source = srcA,
                tracks = tracksA,
                startIndex = 1,
                shuffle = null,
                currentSource = QueueSource.Album("alb"),
                currentTrackId = a2.id,
                currentIsManual = false,
                currentEnded = false,
            ),
        )
        assertEquals(
            FolderPlayDecision.Play(startIndex = 1, startPositionMs = 45_000L),
            store.resolvePlayDecision(
                source = srcA,
                tracks = tracksA,
                startIndex = 1,
                shuffle = null,
                currentSource = srcA,
                currentTrackId = a2.id,
                currentIsManual = true,
                currentEnded = false,
            ),
        )

        // 4. Clicking another track (a1) in Folder A starts from 0ms
        assertEquals(
            FolderPlayDecision.Play(startIndex = 0, startPositionMs = 0L),
            store.resolvePlayDecision(
                source = srcA,
                tracks = tracksA,
                startIndex = 0,
                shuffle = null,
                currentSource = srcB,
                currentTrackId = 99L,
                currentIsManual = false,
                currentEnded = false,
            ),
        )

        // 5. Play All (startIndex == null) preserves auto-resume; Shuffle (shuffle == true) starts fresh
        assertEquals(
            FolderPlayDecision.Play(startIndex = 1, startPositionMs = 45_000L),
            store.resolvePlayDecision(
                source = srcA,
                tracks = tracksA,
                startIndex = null,
                shuffle = null,
                currentSource = srcB,
                currentTrackId = 99L,
                currentIsManual = false,
                currentEnded = false,
            ),
        )
        assertEquals(
            FolderPlayDecision.Play(startIndex = null, startPositionMs = 0L),
            store.resolvePlayDecision(
                source = srcA,
                tracks = tracksA,
                startIndex = null,
                shuffle = true,
                currentSource = srcB,
                currentTrackId = 99L,
                currentIsManual = false,
                currentEnded = false,
            ),
        )

        // 6. Remote Mesh sync updates folder_playback -> observe() reflects latest track & position (clamped)
        dao.upsert(FolderPlaybackEntity(folderId = 1, dir = "", trackKey = a3.trackKey, positionMs = 999_000L, updatedAt = 50_000L))
        val observed2 = store.observe(1, "MusicA/").first()
        assertEquals(RememberedFolderTrack(a3.id, 119_000L), resolveRememberedFolderTrack(observed2, tracksA))
        assertEquals(
            FolderPlayDecision.Play(startIndex = 2, startPositionMs = 119_000L),
            store.resolvePlayDecision(
                source = srcA,
                tracks = tracksA,
                startIndex = 2,
                shuffle = null,
                currentSource = srcB,
                currentTrackId = 99L,
                currentIsManual = false,
                currentEnded = false,
            ),
        )
    }
}
