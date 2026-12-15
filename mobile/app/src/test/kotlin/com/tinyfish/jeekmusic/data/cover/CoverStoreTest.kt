package com.tinyfish.jeekmusic.data.cover

import com.tinyfish.jeekmusic.data.db.FolderDao
import com.tinyfish.jeekmusic.data.db.LibraryFolderEntity
import com.tinyfish.jeekmusic.data.db.TrackDao
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.library.DocumentTree
import java.io.File
import java.lang.reflect.Proxy
import java.security.MessageDigest
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import kotlin.coroutines.Continuation
import kotlin.coroutines.intrinsics.COROUTINE_SUSPENDED
import kotlin.coroutines.resume
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class CoverStoreTest {

    @get:Rule
    val temp = TemporaryFolder()

    private fun folder(id: Long = 1L) = LibraryFolderEntity(
        id = id,
        treeUri = "content://com.android.externalstorage.documents/tree/primary%3AMusic",
        treeDocumentId = "primary:Music",
        volumeName = "external_primary",
        relativePath = "Music/",
        displayName = "Music",
        addedAt = 1L,
    )

    private fun track(
        id: Long,
        name: String = "Track$id.mp3",
        album: String? = "Album$id",
        albumKey: String? = album?.let { "a:$it|artist" },
        relativePath: String = "Music/Sub/",
        folderId: Long = 1L,
        artistDisplay: String = "Artist",
        albumArtist: String? = null,
    ) = TrackEntity(
        id = id,
        trackKey = "external_primary:$relativePath$name",
        fileKey = "external_primary:$relativePath$name",
        mediaStoreId = id,
        volumeName = "external_primary",
        folderId = folderId,
        relativePath = relativePath,
        fileName = name,
        titleTag = name.substringBeforeLast('.'),
        title = name.substringBeforeLast('.'),
        album = album,
        albumArtist = albumArtist,
        albumKey = albumKey,
        artistRaw = artistDisplay,
        artistDisplay = artistDisplay,
        artistInferred = false,
        trackNo = null,
        discNo = null,
        year = null,
        genre = null,
        durationMs = 1000L,
        mimeType = "audio/mpeg",
        bitrate = null,
        sampleRate = null,
        dateModified = 1L,
        size = 100L,
        hasEmbeddedLyrics = false,
    )

    private fun fakeTrackDao(
        tracksProvider: () -> List<TrackEntity>,
        byIdCounter: AtomicInteger = AtomicInteger(0),
        asyncExecutor: java.util.concurrent.Executor? = null,
    ): TrackDao = Proxy.newProxyInstance(
        TrackDao::class.java.classLoader,
        arrayOf(TrackDao::class.java),
    ) { _, method, args ->
        val invoke: () -> Any? = {
            val all = tracksProvider()
            when (method.name) {
                "byId" -> {
                    byIdCounter.incrementAndGet()
                    val id = args[0] as Long
                    all.firstOrNull { it.id == id }
                }
                "byAlbum" -> {
                    val albumKey = args[0] as String
                    all.filter { it.albumKey == albumKey }
                }
                "idsByAlbum" -> {
                    val albumKey = args[0] as String
                    all.filter { it.albumKey == albumKey }.map { it.id }
                }
                else -> throw UnsupportedOperationException("Unexpected TrackDao method: ${method.name}")
            }
        }
        val cont = args?.lastOrNull() as? Continuation<Any?>
        if (asyncExecutor != null && cont != null) {
            asyncExecutor.execute { cont.resume(invoke()) }
            COROUTINE_SUSPENDED
        } else {
            invoke()
        }
    } as TrackDao

    private fun fakeFolderDao(
        foldersProvider: () -> List<LibraryFolderEntity>,
        asyncExecutor: java.util.concurrent.Executor? = null,
    ): FolderDao = Proxy.newProxyInstance(
        FolderDao::class.java.classLoader,
        arrayOf(FolderDao::class.java),
    ) { _, method, args ->
        val invoke: () -> Any? = {
            when (method.name) {
                "byId" -> {
                    val id = args[0] as Long
                    foldersProvider().firstOrNull { it.id == id }
                }
                else -> throw UnsupportedOperationException("Unexpected FolderDao method: ${method.name}")
            }
        }
        val cont = args?.lastOrNull() as? Continuation<Any?>
        if (asyncExecutor != null && cont != null) {
            asyncExecutor.execute { cont.resume(invoke()) }
            COROUTINE_SUSPENDED
        } else {
            invoke()
        }
    } as FolderDao

    /**
     * 回归测试：Coil 默认在 Dispatchers.IO（64 线程）上同步调用 ArtworkProvider.openFile。
     * 若 openFile -> runBlocking 内部再次切回 withContext(Dispatchers.IO)，在并发超过 64 路时会
     * 造成 Dispatchers.IO 线程池饥饿死锁，导致所有歌曲停留在默认封面。
     */
    @Test
    fun cachedFileByIdBlocking_doesNotDeadlockWhenDispatchersIoIsSaturated() {
        val roomExecutor = Executors.newFixedThreadPool(4)
        try {
            val count = 96
            val tracks = (1L..count).map { track(it) }
            val store = CoverStore(
                cacheRoot = temp.newFolder("cache-deadlock"),
                trackDao = fakeTrackDao({ tracks }, asyncExecutor = roomExecutor),
                folderDao = fakeFolderDao({ listOf(folder()) }, asyncExecutor = roomExecutor),
                readEmbedded = { t -> CoverLookup.Found("img-${t.id}".toByteArray()) },
            )
            val allStarted = CountDownLatch(64)
            runBlocking {
                withTimeout(10_000L) {
                    // 第一轮：96 路并发冷提取（同时占满 64 个 Dispatchers.IO 线程）
                    val firstPass = tracks.map { t ->
                        async(Dispatchers.IO) {
                            allStarted.countDown()
                            allStarted.await(2, TimeUnit.SECONDS)
                            store.cachedFileByIdBlocking(t.id, large = false)
                        }
                    }.awaitAll()
                    assertTrue(firstPass.all { it != null && it.exists() })

                    // 第二轮：96 路并发命中 trackCacheKeys + presence 快速路径
                    val fastLatch = CountDownLatch(64)
                    val secondPass = tracks.map { t ->
                        async(Dispatchers.IO) {
                            fastLatch.countDown()
                            fastLatch.await(2, TimeUnit.SECONDS)
                            store.cachedFileByIdBlocking(t.id, large = false)
                        }
                    }.awaitAll()
                    assertTrue(secondPass.all { it != null && it.exists() })
                }
            }
        } finally {
            roomExecutor.shutdownNow()
        }
    }

    @Test
    fun transientReadFailure_doesNotWriteNegativeCache_andRecoversOnRetry() {
        val t = track(1L)
        val cacheRoot = temp.newFolder("cache-transient")
        val failEmbedded = AtomicBoolean(true)
        val failListing = AtomicBoolean(true)
        val store = CoverStore(
            cacheRoot = cacheRoot,
            trackDao = fakeTrackDao({ listOf(t) }),
            folderDao = fakeFolderDao({ listOf(folder()) }),
            listDirectory = { _, _ ->
                if (failListing.get()) DocumentTree.ListResult.Failed else DocumentTree.ListResult.NotFound
            },
            readEmbedded = {
                if (failEmbedded.get()) CoverLookup.TransientFailure else CoverLookup.Found("ok-cover".toByteArray())
            },
        )

        // 瞬态失败：返回 null，但不写 .none2，也不缓存负 presence
        assertNull(store.cachedFileByIdBlocking(t.id, large = false))
        val artworkDir = File(cacheRoot, "artwork2")
        assertTrue(artworkDir.listFiles { _, name -> name.endsWith(".none2") }.orEmpty().isEmpty())

        // 恢复后再次请求：应正常提取并返回封面
        failListing.set(false)
        failEmbedded.set(false)
        val recovered = store.cachedFileByIdBlocking(t.id, large = false)
        assertNotNull(recovered)
        assertArrayEquals("ok-cover".toByteArray(), recovered!!.readBytes())
    }

    @Test
    fun confirmedMissingCover_writesNegativeCache_andSkipsRepeatedDbLookup() {
        val t = track(2L)
        val byIdCalls = AtomicInteger(0)
        val embeddedCalls = AtomicInteger(0)
        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-missing"),
            trackDao = fakeTrackDao({ listOf(t) }, byIdCounter = byIdCalls),
            folderDao = fakeFolderDao({ listOf(folder()) }),
            readEmbedded = {
                embeddedCalls.incrementAndGet()
                CoverLookup.Missing
            },
        )

        assertNull(store.cachedFileByIdBlocking(t.id, large = false))
        assertEquals(1, byIdCalls.get())
        assertEquals(1, embeddedCalls.get())

        // 再次命中内存负缓存：0 次 DB 点查，0 次重新提取
        assertNull(store.cachedFileByIdBlocking(t.id, large = false))
        assertEquals(1, byIdCalls.get())
        assertEquals(1, embeddedCalls.get())
    }

    @Test
    fun largeCoverFailure_doesNotPoisonExistingSmallCover() {
        val t = track(3L)
        val failLarge = AtomicBoolean(false)
        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-cross-size"),
            trackDao = fakeTrackDao({ listOf(t) }),
            folderDao = fakeFolderDao({ listOf(folder()) }),
            readEmbedded = {
                if (failLarge.get()) CoverLookup.Missing else CoverLookup.Found("small-bytes".toByteArray())
            },
        )

        val small = store.cachedFileByIdBlocking(t.id, large = false)
        assertNotNull(small)

        // 大图查找失败（无论 Missing 还是 TransientFailure）绝不能污染已有的小图缓存或写入 .none2
        failLarge.set(true)
        assertNull(store.cachedFileByIdBlocking(t.id, large = true))
        val smallAgain = store.cachedFileByIdBlocking(t.id, large = false)
        assertNotNull(smallAgain)
        assertEquals(small!!.absolutePath, smallAgain!!.absolutePath)
    }

    @Test
    fun legacyNoneMarker_isCleanedOnInit_whilePreservingValidJpgCaches() {
        val t1 = track(10L)
        val t2 = track(11L)
        val cacheRoot = temp.newFolder("cache-legacy")
        val artwork2 = File(cacheRoot, "artwork2").apply { mkdirs() }
        val key1 = CoverStore.sha1(t1.albumKey!!)
        val key2 = CoverStore.sha1(t2.albumKey!!)
        val existingJpg = File(artwork2, "${key1}_144.jpg").apply { writeBytes("cached-jpg".toByteArray()) }
        val legacyNone = File(artwork2, "$key2.none").apply { createNewFile() }

        val extractedIds = mutableListOf<Long>()
        val store = CoverStore(
            cacheRoot = cacheRoot,
            trackDao = fakeTrackDao({ listOf(t1, t2) }),
            folderDao = fakeFolderDao({ listOf(folder()) }),
            readEmbedded = { t ->
                extractedIds += t.id
                CoverLookup.Found("fresh-${t.id}".toByteArray())
            },
        )

        // t1 保留旧版有效缓存 jpg，无需重新提取
        val f1 = store.cachedFileByIdBlocking(t1.id, large = false)
        assertNotNull(f1)
        assertArrayEquals("cached-jpg".toByteArray(), f1!!.readBytes())
        assertTrue(existingJpg.exists())
        assertFalse(legacyNone.exists())

        // t2 的旧版 .none 负缓存已被清理，按需重新提取成功
        val f2 = store.cachedFileByIdBlocking(t2.id, large = false)
        assertNotNull(f2)
        assertArrayEquals("fresh-11".toByteArray(), f2!!.readBytes())
        assertEquals(listOf(11L), extractedIds)
    }

    @Test
    fun coverSourcePriority_hiddenSidecarEmbeddedAlbumSiblingFolder() {
        val f = folder()
        val tHidden = track(1L, name = "A.mp3", album = "Alb1", albumKey = "a:alb1|art")
        val tSidecar = track(2L, name = "B.mp3", album = "Alb2", albumKey = "a:alb2|art")
        val tEmbedded = track(3L, name = "C.mp3", album = "Alb3", albumKey = "a:alb3|art")
        val tSiblingNoCover = track(4L, name = "D1.mp3", album = "Alb4", albumKey = "a:alb4|art")
        val tSiblingWithCover = track(5L, name = "D2.mp3", album = "Alb4", albumKey = "a:alb4|art")
        val tFolderCover = track(6L, name = "E.mp3", album = "Alb5", albumKey = "a:alb5|art", relativePath = "Music/WithCover/")
        val all = listOf(tHidden, tSidecar, tEmbedded, tSiblingNoCover, tSiblingWithCover, tFolderCover)

        val hiddenName = CoverStore.hiddenNames(tHidden).first()
        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-priority"),
            trackDao = fakeTrackDao({ all }),
            folderDao = fakeFolderDao({ listOf(f) }),
            listDirectory = { _, rel ->
                when (rel) {
                    "Music/.jeekmusic/covers/" -> DocumentTree.ListResult.Ok(
                        listOf(DocumentTree.Child("doc:hidden", hiddenName, false)),
                    )
                    "Music/Sub/" -> DocumentTree.ListResult.Ok(
                        listOf(DocumentTree.Child("doc:sidecar", "B.jpg", false)),
                    )
                    "Music/WithCover/" -> DocumentTree.ListResult.Ok(
                        listOf(DocumentTree.Child("doc:folder", "cover.jpg", false)),
                    )
                    else -> DocumentTree.ListResult.NotFound
                }
            },
            readDocument = { _, docId ->
                when (docId) {
                    "doc:hidden" -> DocumentTree.ReadResult.Ok("hidden".toByteArray())
                    "doc:sidecar" -> DocumentTree.ReadResult.Ok("sidecar".toByteArray())
                    "doc:folder" -> DocumentTree.ReadResult.Ok("folder".toByteArray())
                    else -> DocumentTree.ReadResult.NotFound
                }
            },
            readEmbedded = { t ->
                when (t.id) {
                    1L, 2L, 3L -> CoverLookup.Found("embedded-${t.id}".toByteArray())
                    5L -> CoverLookup.Found("sibling-5".toByteArray())
                    else -> CoverLookup.Missing
                }
            },
        )

        assertArrayEquals("hidden".toByteArray(), store.cachedFileByIdBlocking(1L, false)!!.readBytes())
        assertArrayEquals("sidecar".toByteArray(), store.cachedFileByIdBlocking(2L, false)!!.readBytes())
        assertArrayEquals("embedded-3".toByteArray(), store.cachedFileByIdBlocking(3L, false)!!.readBytes())
        assertArrayEquals("sibling-5".toByteArray(), store.cachedFileByIdBlocking(4L, false)!!.readBytes())
        assertArrayEquals("folder".toByteArray(), store.cachedFileByIdBlocking(6L, false)!!.readBytes())
    }

    @Test
    fun invalidateTracks_clearsStaleCacheOnUpdate_andClearsNegativeCacheOnAlbumSiblingAdd() = runBlocking {
        val bumped = mutableListOf<Long>()
        val t1 = track(20L, name = "S1.mp3", album = "Shared", albumKey = "a:shared|art")
        val t2 = track(21L, name = "S2.mp3", album = "Shared", albumKey = "a:shared|art")
        var currentTracks = listOf(t1)
        var t1Cover: CoverLookup = CoverLookup.Missing
        var t2Cover: CoverLookup = CoverLookup.Found("sibling-cover".toByteArray())

        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-invalidate"),
            trackDao = fakeTrackDao({ currentTracks }),
            folderDao = fakeFolderDao({ listOf(folder()) }),
            readEmbedded = { t -> if (t.id == 20L) t1Cover else t2Cover },
            onArtworkVersionsBump = { bumped += it },
        )

        // 1. 仅 t1 在库且无封面 -> 写入 .none2
        assertNull(store.cachedFileByIdBlocking(t1.id, false))

        // 2. 扫描新增同专辑带封面的 t2 -> 清除 .none2 并通知刷新
        currentTracks = listOf(t1, t2)
        store.invalidateTracks(updated = emptyList(), added = listOf(t2))
        assertTrue(20L in bumped)
        assertArrayEquals("sibling-cover".toByteArray(), store.cachedFileByIdBlocking(t1.id, false)!!.readBytes())

        // 3. t1 文件被修改/同步写入了新内嵌封面 -> invalidateTracks 清掉旧图并重建
        bumped.clear()
        t1Cover = CoverLookup.Found("updated-t1".toByteArray())
        store.invalidateTracks(updated = listOf(t1), added = emptyList())
        assertTrue(20L in bumped)
        assertArrayEquals("updated-t1".toByteArray(), store.cachedFileByIdBlocking(t1.id, false)!!.readBytes())
    }

    @Test
    fun tableInvalidation_evictsTrackKeyCacheAndNegativePresence() {
        var currentTrack = track(30L, album = "Old", albumKey = "a:old|art")
        var coverAvailable = false
        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-table-inv"),
            trackDao = fakeTrackDao({ listOf(currentTrack) }),
            folderDao = fakeFolderDao({ listOf(folder()) }),
            readEmbedded = { if (coverAvailable) CoverLookup.Found("new-art".toByteArray()) else CoverLookup.Missing },
        )

        assertNull(store.cachedFileByIdBlocking(30L, false))

        // 曲目归属专辑变更并触发 Room track 表失效
        currentTrack = track(30L, album = "New", albumKey = "a:new|art")
        coverAvailable = true
        store.onTablesInvalidated(setOf("track"))

        val file = store.cachedFileByIdBlocking(30L, false)
        assertNotNull(file)
        assertArrayEquals("new-art".toByteArray(), file!!.readBytes())
    }

    @Test
    fun sha1_matchesLegacyFormat_acrossUnicodeAndLargeKeyCounts() {
        fun legacySha1(text: String): String =
            MessageDigest.getInstance("SHA-1").digest(text.toByteArray()).joinToString("") { "%02x".format(it) }

        val samples = listOf(
            "",
            "a:album|artist",
            "d:周杰伦 范特西|external_primary:Music/华语/",
            "external_primary:Music/日本語/🎵.flac",
        ) + (0 until 600).map { "a:album-$it|artist-$it" }

        for (sample in samples) {
            assertEquals("SHA-1 mismatch for $sample", legacySha1(sample), CoverStore.sha1(sample))
        }
    }

    @Test
    fun sameAlbumWithoutAlbumArtist_doesNotShareCoverAcrossDifferentArtists() = runBlocking {
        val dirKey = "d:大梦归|external_primary:Music/散曲/"
        val yuyi = track(101L, name = "于奕 - 大梦归.mp3", album = "大梦归", albumKey = dirKey, relativePath = "Music/散曲/", artistDisplay = "于奕", albumArtist = null)
        val zhoushen = track(102L, name = "周深 - 大梦归.ogg", album = "大梦归", albumKey = dirKey, relativePath = "Music/散曲/", artistDisplay = "周深", albumArtist = null)
        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-cross-artist"),
            trackDao = fakeTrackDao({ listOf(yuyi, zhoushen) }),
            folderDao = fakeFolderDao({ listOf(folder()) }),
            readEmbedded = { t -> if (t.id == 101L) CoverLookup.Found("yuyi-cover".toByteArray()) else CoverLookup.Missing },
        )

        assertTrue(CoverStore.coverKey(yuyi) != CoverStore.coverKey(zhoushen))
        assertEquals(listOf(102L), store.albumOf(zhoushen).map { it.id })
        assertEquals(listOf(101L), store.albumOf(yuyi).map { it.id })
        assertNull(store.cachedFileByIdBlocking(zhoushen.id, large = false))
        assertArrayEquals("yuyi-cover".toByteArray(), store.cachedFileByIdBlocking(yuyi.id, large = false)!!.readBytes())
    }

    @Test
    fun sameAlbumWithoutAlbumArtist_preservesOwnCoversForEachArtist() {
        val dirKey = "d:广寒宫|external_primary:Music/散曲/"
        val he = track(201L, name = "何杰玲 - 广寒宫.mp3", album = "广寒宫", albumKey = dirKey, relativePath = "Music/散曲/", artistDisplay = "何杰玲", albumArtist = null)
        val wu = track(202L, name = "吴碧霞 - 广寒宫.mp3", album = "广寒宫", albumKey = dirKey, relativePath = "Music/散曲/", artistDisplay = "吴碧霞", albumArtist = null)
        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-distinct-own"),
            trackDao = fakeTrackDao({ listOf(he, wu) }),
            folderDao = fakeFolderDao({ listOf(folder()) }),
            readEmbedded = { t -> CoverLookup.Found("cover-${t.id}".toByteArray()) },
        )

        assertArrayEquals("cover-201".toByteArray(), store.cachedFileByIdBlocking(he.id, large = false)!!.readBytes())
        assertArrayEquals("cover-202".toByteArray(), store.cachedFileByIdBlocking(wu.id, large = false)!!.readBytes())
    }

    @Test
    fun sameArtistWithoutAlbumArtist_andExplicitAlbumArtist_stillShareCover() = runBlocking {
        val dirKey = "d:克卜勒|external_primary:Music/散曲/"
        val s1 = track(301L, name = "孙燕姿 - 克卜勒.mp3", album = "克卜勒", albumKey = dirKey, relativePath = "Music/散曲/", artistDisplay = "孙燕姿", albumArtist = null)
        val s2 = track(302L, name = "孙燕姿 - 围绕.mp3", album = "克卜勒", albumKey = dirKey, relativePath = "Music/散曲/", artistDisplay = "孙燕姿", albumArtist = null)

        val compKey = "a:compilation|various artists"
        val c1 = track(401L, name = "01.mp3", album = "Compilation", albumKey = compKey, artistDisplay = "Singer A", albumArtist = "Various Artists")
        val c2 = track(402L, name = "02.mp3", album = "Compilation", albumKey = compKey, artistDisplay = "Singer B", albumArtist = "Various Artists")

        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-same-share"),
            trackDao = fakeTrackDao({ listOf(s1, s2, c1, c2) }),
            folderDao = fakeFolderDao({ listOf(folder()) }),
            readEmbedded = { t ->
                when (t.id) {
                    301L -> CoverLookup.Found("kepler-cover".toByteArray())
                    401L -> CoverLookup.Found("comp-cover".toByteArray())
                    else -> CoverLookup.Missing
                }
            },
        )

        assertEquals(CoverStore.coverKey(s1), CoverStore.coverKey(s2))
        assertEquals(2, store.albumOf(s2).size)
        assertArrayEquals("kepler-cover".toByteArray(), store.cachedFileByIdBlocking(s2.id, large = false)!!.readBytes())

        assertEquals(CoverStore.coverKey(c1), CoverStore.coverKey(c2))
        assertEquals(2, store.albumOf(c2).size)
        assertArrayEquals("comp-cover".toByteArray(), store.cachedFileByIdBlocking(c2.id, large = false)!!.readBytes())
    }
}
