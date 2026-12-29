package com.tinyfish.jeekmusic.data.cover

import com.tinyfish.jeekmusic.data.db.FolderDao
import com.tinyfish.jeekmusic.data.db.LibraryFolderEntity
import com.tinyfish.jeekmusic.data.db.TrackDao
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.library.DocumentTree
import java.io.File
import java.lang.reflect.Proxy
import java.security.MessageDigest
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ConcurrentHashMap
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
                "inDirectory" -> {
                    val folderId = args[0] as Long
                    val relPath = args[1] as String
                    all.filter { it.folderId == folderId && it.relativePath == relPath }
                }
                "allInFolder" -> {
                    val folderId = args[0] as Long
                    all.filter { it.folderId == folderId }
                }
                else -> throw UnsupportedOperationException("Unexpected TrackDao method: ${method.name}")
            }
        }
        @Suppress("UNCHECKED_CAST")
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
                "all" -> foldersProvider()
                else -> throw UnsupportedOperationException("Unexpected FolderDao method: ${method.name}")
            }
        }
        @Suppress("UNCHECKED_CAST")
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
    fun unrelatedTrackTableInvalidation_preservesTrackKeysListingsAndNegativeCache() = runBlocking {
        val f = folder()
        val t = track(30L, album = "Old", albumKey = "a:old|art", relativePath = "Music/Sub/")
        val byIdCalls = AtomicInteger(0)
        val listCalls = AtomicInteger(0)
        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-track-inv-preserve"),
            trackDao = fakeTrackDao({ listOf(t) }, byIdCounter = byIdCalls),
            folderDao = fakeFolderDao({ listOf(f) }),
            listDirectory = { _, _ ->
                listCalls.incrementAndGet()
                DocumentTree.ListResult.Ok(emptyList())
            },
            readEmbedded = { CoverLookup.Missing },
        )

        assertNull(store.cachedFileById(30L, false))
        assertEquals(1, byIdCalls.get())
        val initialListCalls = listCalls.get()
        assertTrue(initialListCalls >= 1)

        // 模拟非封面相关字段（如播放统计、内嵌歌词标记、文件大小）触发 track 表 Room 失效：
        // 不应清空 trackCacheKeys、目录缓存或负缓存。
        store.onTablesInvalidated(setOf("track"))

        assertNull(store.cachedFileById(30L, false))
        assertEquals(1, byIdCalls.get())
        assertEquals(initialListCalls, listCalls.get())
    }

    @Test
    fun libraryFolderInvalidation_andExplicitTrackKeyInvalidation_evictStaleAlbumMapping() = runBlocking {
        var currentTrack = track(30L, album = "Old", albumKey = "a:old|art")
        var coverAvailable = false
        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-folder-inv"),
            trackDao = fakeTrackDao({ listOf(currentTrack) }),
            folderDao = fakeFolderDao({ listOf(folder()) }),
            readEmbedded = { if (coverAvailable) CoverLookup.Found("new-art".toByteArray()) else CoverLookup.Missing },
        )

        assertNull(store.cachedFileById(30L, false))

        // 1. library_folder 变更会清空键缓存与负缓存
        currentTrack = track(30L, album = "New", albumKey = "a:new|art")
        coverAvailable = true
        store.onTablesInvalidated(setOf("library_folder"))

        val file = store.cachedFileById(30L, false)
        assertNotNull(file)
        assertArrayEquals("new-art".toByteArray(), file!!.readBytes())

        // 2. 艺术家/归属重建后显式 invalidateTrackKeys() 同样让新归属生效
        currentTrack = track(30L, album = "Rebuilt", albumKey = "a:rebuilt|art")
        store.invalidateTrackKeys()
        val rebuilt = store.cachedFileById(30L, false)
        assertNotNull(rebuilt)
        assertArrayEquals("new-art".toByteArray(), rebuilt!!.readBytes())
    }

    @Test
    fun concurrentColdLoadsInSameDirectory_mergeDirectoryListingCalls() = runBlocking {
        val f = folder()
        val tracks = (1L..16L).map { id ->
            track(
                id = id,
                name = "Song$id.mp3",
                album = "Album$id",
                albumKey = "a:album$id|artist$id",
                relativePath = "Music/BigDir/",
            )
        }
        val dirListCount = AtomicInteger(0)
        val hiddenListCount = AtomicInteger(0)
        val dirEntered = CountDownLatch(1)
        val dirRelease = CountDownLatch(1)
        val dirChildren = tracks.map { t ->
            DocumentTree.Child("doc:${t.id}", "SONG${t.id}.JPG", isDirectory = false)
        }

        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-merge-dir"),
            trackDao = fakeTrackDao({ tracks }),
            folderDao = fakeFolderDao({ listOf(f) }),
            listDirectory = { _, rel ->
                when (rel) {
                    "Music/BigDir/" -> {
                        dirListCount.incrementAndGet()
                        dirEntered.countDown()
                        dirRelease.await(2, TimeUnit.SECONDS)
                        DocumentTree.ListResult.Ok(dirChildren)
                    }
                    "Music/.jeekmusic/covers/" -> {
                        hiddenListCount.incrementAndGet()
                        DocumentTree.ListResult.Ok(emptyList())
                    }
                    else -> DocumentTree.ListResult.NotFound
                }
            },
            readDocument = { _, docId ->
                DocumentTree.ReadResult.Ok("sidecar-$docId".toByteArray())
            },
            readEmbedded = { CoverLookup.Missing },
            coldExtractionConcurrency = 8,
        )

        withTimeout(10_000L) {
            val jobs = tracks.map { t ->
                async(Dispatchers.IO) { store.cachedFileById(t.id, large = false) }
            }
            assertTrue(dirEntered.await(2, TimeUnit.SECONDS))
            Thread.sleep(60)
            dirRelease.countDown()
            val files = jobs.awaitAll()
            assertTrue(files.all { it != null && it.exists() })
            tracks.forEachIndexed { idx, t ->
                assertArrayEquals("sidecar-doc:${t.id}".toByteArray(), files[idx]!!.readBytes())
            }
        }

        assertEquals(1, dirListCount.get())
        assertEquals(1, hiddenListCount.get())
    }

    @Test
    fun documentTreeMergeInFlight_coalescesConcurrentCallsForSameKey() {
        val inFlight = ConcurrentHashMap<String, CompletableFuture<DocumentTree.ListResult>>()
        val calls = AtomicInteger(0)
        val entered = CountDownLatch(1)
        val release = CountDownLatch(1)
        val pool = Executors.newFixedThreadPool(8)
        try {
            val futures = (1..8).map {
                pool.submit<DocumentTree.ListResult> {
                    DocumentTree.mergeInFlight(inFlight, "same-dir", onError = { DocumentTree.ListResult.Failed }) {
                        calls.incrementAndGet()
                        entered.countDown()
                        release.await(2, TimeUnit.SECONDS)
                        DocumentTree.ListResult.Ok(listOf(DocumentTree.Child("id1", "cover.jpg", false)))
                    }
                }
            }
            assertTrue(entered.await(2, TimeUnit.SECONDS))
            Thread.sleep(40)
            release.countDown()
            val results = futures.map { it.get(5, TimeUnit.SECONDS) }
            assertEquals(1, calls.get())
            assertTrue(results.all { it is DocumentTree.ListResult.Ok && it.children.size == 1 })
            assertTrue(inFlight.isEmpty())
        } finally {
            pool.shutdownNow()
        }
    }

    @Test
    fun indexedDirectoryListing_resolvesCaseInsensitivelyAndSkipsDirectoriesForFiles() {
        val listing = IndexedDirectoryListing(
            listOf(
                DocumentTree.Child("doc:dir", "Cover.JPG", isDirectory = true),
                DocumentTree.Child("doc:file", "COVER.jpg", isDirectory = false),
                DocumentTree.Child("doc:hidden1", "Artist - Album.JPG", isDirectory = false),
            ),
        )

        assertEquals("doc:dir", listing.find("cover.jpg")?.documentId)
        assertEquals("doc:file", listing.findFile("cover.jpg")?.documentId)
        assertEquals("doc:hidden1", listing.find("artist - album.jpg")?.documentId)
        assertEquals(listOf("doc:hidden1"), listing.findAll(listOf("ARTIST - ALBUM.jpg")).map { it.documentId })
        assertNull(listing.findFile("missing.jpg"))
    }

    @Test
    fun coldExtraction_respectsConcurrencyLimit_andCacheHitsBypassSemaphore() = runBlocking {
        val f = folder()
        val cachedTrack = track(100L, name = "Cached.mp3", album = "CachedAlb", albumKey = "a:cached|art")
        val coldTracks = (1L..10L).map { id ->
            track(id = id, name = "Cold$id.mp3", album = "ColdAlb$id", albumKey = "a:cold$id|art")
        }
        val all = listOf(cachedTrack) + coldTracks
        val active = AtomicInteger(0)
        val maxActive = AtomicInteger(0)
        val twoActive = CountDownLatch(2)
        val releaseCold = CountDownLatch(1)

        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-semaphore"),
            trackDao = fakeTrackDao({ all }),
            folderDao = fakeFolderDao({ listOf(f) }),
            readEmbedded = { t ->
                if (t.id == cachedTrack.id) {
                    CoverLookup.Found("cached-hit".toByteArray())
                } else {
                    val now = active.incrementAndGet()
                    maxActive.accumulateAndGet(now, ::maxOf)
                    twoActive.countDown()
                    try {
                        releaseCold.await(5, TimeUnit.SECONDS)
                    } finally {
                        active.decrementAndGet()
                    }
                    CoverLookup.Found("cold-${t.id}".toByteArray())
                }
            },
            coldExtractionConcurrency = 2,
        )

        // 先预热 cachedTrack
        assertNotNull(store.cachedFileById(cachedTrack.id, large = false))

        try {
            withTimeout(10_000L) {
                val coldJobs = coldTracks.map { t ->
                    async(Dispatchers.IO) { store.cachedFileById(t.id, large = false) }
                }
                assertTrue(twoActive.await(2, TimeUnit.SECONDS))
                // 即使冷提取信号量已占满，已缓存的歌曲仍应立即命中返回
                val fastHit = withTimeout(1_000L) { store.cachedFileById(cachedTrack.id, large = false) }
                assertNotNull(fastHit)
                assertArrayEquals("cached-hit".toByteArray(), fastHit!!.readBytes())

                releaseCold.countDown()
                val results = coldJobs.awaitAll()
                assertTrue(results.all { it != null && it.exists() })
            }
        } finally {
            releaseCold.countDown()
        }

        assertEquals(2, maxActive.get())
    }

    @Test
    fun invalidateTracks_onlyEvictsAffectedTrackKeysAndDirectories() = runBlocking {
        val f = folder()
        val trackA = track(1L, name = "A.mp3", album = "AlbA", albumKey = "a:alba|art", relativePath = "Music/DirA/")
        val trackB = track(2L, name = "B.mp3", album = "AlbB", albumKey = "a:albb|art", relativePath = "Music/DirB/")
        val byIdCalls = AtomicInteger(0)
        val dirALists = AtomicInteger(0)
        val dirBLists = AtomicInteger(0)

        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-scoped-inv"),
            trackDao = fakeTrackDao({ listOf(trackA, trackB) }, byIdCounter = byIdCalls),
            folderDao = fakeFolderDao({ listOf(f) }),
            listDirectory = { _, rel ->
                when (rel) {
                    "Music/DirA/" -> {
                        dirALists.incrementAndGet()
                        DocumentTree.ListResult.Ok(emptyList())
                    }
                    "Music/DirB/" -> {
                        dirBLists.incrementAndGet()
                        DocumentTree.ListResult.Ok(emptyList())
                    }
                    else -> DocumentTree.ListResult.Ok(emptyList())
                }
            },
            readEmbedded = { CoverLookup.Missing },
        )

        assertNull(store.cachedFileById(trackA.id, false))
        assertNull(store.cachedFileById(trackB.id, false))
        assertEquals(2, byIdCalls.get())
        assertEquals(1, dirALists.get())
        assertEquals(1, dirBLists.get())

        // 仅失效 DirA 中的 trackA
        store.invalidateTracks(updated = listOf(trackA), added = emptyList())

        // 未受影响的 trackB 仍走快速内存命中，不触发 DB 点查也不重列 DirB
        assertNull(store.cachedFileById(trackB.id, false))
        assertEquals(2, byIdCalls.get())
        assertEquals(1, dirBLists.get())

        // 受影响的 trackA 会重新查库并重列 DirA
        assertNull(store.cachedFileById(trackA.id, false))
        assertEquals(3, byIdCalls.get())
        assertEquals(2, dirALists.get())
    }

    @Test
    fun invalidateCoverImages_clearsNegativeCacheAndBumpsVersions_forFolderSidecarAndHiddenCovers() = runBlocking {
        val f = folder()
        val tFolder1 = track(1L, name = "F1.mp3", album = "FolderAlb", albumKey = "a:folder|art", relativePath = "Music/DirFolder/")
        val tFolderSibling = track(2L, name = "F2.mp3", album = "FolderAlb", albumKey = "a:folder|art", relativePath = "Music/Other/")
        val tSidecarTarget = track(3L, name = "Alpha.mp3", album = "SideAlbA", albumKey = "a:sidea|art", relativePath = "Music/DirSide/")
        val tSidecarOther = track(4L, name = "Beta.mp3", album = "SideAlbB", albumKey = "a:sideb|art", relativePath = "Music/DirSide/")
        val tHidden = track(5L, name = "H1.mp3", album = "HiddenAlb", albumKey = "a:hidden|art", relativePath = "Music/DirHidden/", artistDisplay = "Singer")
        val all = listOf(tFolder1, tFolderSibling, tSidecarTarget, tSidecarOther, tHidden)

        val dirFiles = ConcurrentHashMap<String, List<DocumentTree.Child>>()
        val docBytes = ConcurrentHashMap<String, ByteArray>()
        val bumped = mutableListOf<Long>()

        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-sync-images"),
            trackDao = fakeTrackDao({ all }),
            folderDao = fakeFolderDao({ listOf(f) }),
            listDirectory = { _, rel -> DocumentTree.ListResult.Ok(dirFiles[rel].orEmpty()) },
            readDocument = { _, docId ->
                docBytes[docId]?.let { DocumentTree.ReadResult.Ok(it) } ?: DocumentTree.ReadResult.NotFound
            },
            readEmbedded = { CoverLookup.Missing },
            onArtworkVersionsBump = { bumped += it },
        )

        // 先让所有歌曲写入 .none2 负缓存
        for (t in all) assertNull(store.cachedFileById(t.id, false))

        // 1. 单独同步目录封面 cover.jpg -> 清除同目录歌曲及同专辑兄弟的负缓存并刷新
        dirFiles["Music/DirFolder/"] = listOf(DocumentTree.Child("doc:folder-cover", "cover.jpg", false))
        docBytes["doc:folder-cover"] = "folder-img".toByteArray()
        store.invalidateCoverImages("external_primary", listOf("Music/DirFolder/cover.jpg"))
        assertTrue(1L in bumped)
        assertTrue(2L in bumped)
        assertArrayEquals("folder-img".toByteArray(), store.cachedFileById(1L, false)!!.readBytes())
        assertArrayEquals("folder-img".toByteArray(), store.cachedFileById(2L, false)!!.readBytes())

        // 2. 单独同步同名图片 Alpha.webp -> 仅失效 Alpha.mp3，不影响同目录 Beta.mp3
        bumped.clear()
        dirFiles["Music/DirSide/"] = listOf(DocumentTree.Child("doc:alpha-side", "Alpha.webp", false))
        docBytes["doc:alpha-side"] = "alpha-img".toByteArray()
        store.invalidateCoverImages("external_primary", listOf("Music/DirSide/Alpha.webp"))
        assertEquals(listOf(3L), bumped.distinct())
        assertArrayEquals("alpha-img".toByteArray(), store.cachedFileById(3L, false)!!.readBytes())
        assertNull(store.cachedFileById(4L, false))

        // 3. 单独同步隐藏目录封面 -> 精确匹配隐藏目录文件名并清除负缓存
        bumped.clear()
        val hiddenName = CoverStore.hiddenNames(tHidden).first()
        dirFiles["Music/.jeekmusic/covers/"] = listOf(DocumentTree.Child("doc:hidden-img", hiddenName, false))
        docBytes["doc:hidden-img"] = "hidden-img".toByteArray()
        store.invalidateCoverImages("external_primary", listOf("Music/.jeekmusic/covers/$hiddenName"))
        assertTrue(5L in bumped)
        assertArrayEquals("hidden-img".toByteArray(), store.cachedFileById(5L, false)!!.readBytes())

        // 4. 更新已有封面图片内容 -> 清除旧 jpg 缓存并加载新图
        bumped.clear()
        docBytes["doc:folder-cover"] = "folder-img-v2".toByteArray()
        store.invalidateCoverImages("external_primary", listOf("Music/DirFolder/cover.jpg"))
        assertTrue(1L in bumped)
        assertArrayEquals("folder-img-v2".toByteArray(), store.cachedFileById(1L, false)!!.readBytes())

        // 5. 非图片文件不触发任何失效或刷新
        bumped.clear()
        store.invalidateCoverImages("external_primary", listOf("Music/DirFolder/notes.txt", "Music/DirSide/Alpha.lrc"))
        assertTrue(bumped.isEmpty())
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

    @Test
    fun presenceAndFolderCache_areBoundedByMaxSize_andTrimMemoryClearsThem() = runBlocking {
        val folders = (1L..10L).map { id -> folder(id) }
        val tracks = (1L..10L).map { id -> track(id, folderId = id, album = "Album$id") }
        val store = CoverStore(
            cacheRoot = temp.newFolder("cache-bounded-maps"),
            trackDao = fakeTrackDao({ tracks }),
            folderDao = fakeFolderDao({ folders }),
            readEmbedded = { t -> CoverLookup.Found("img-${t.id}".toByteArray()) },
            presenceCacheMaxSize = 4,
            folderCacheMaxSize = 3,
        )

        for (t in tracks) {
            assertNotNull(store.cachedFile(t, large = false))
        }
        assertTrue(store.presenceCacheSize() <= 4)
        assertTrue(store.folderCacheSize() <= 3)

        store.trimMemory()
        assertEquals(0, store.presenceCacheSize())
        assertEquals(0, store.folderCacheSize())
    }

    @Test
    fun diskCacheLru_evictsOldestFilesWhenExceedingBudget_andClearsPresence() = runBlocking {
        val cacheRoot = temp.newFolder("cache-disk-lru")
        val tracks = (1L..5L).map { id -> track(id, album = "DiskAlbum$id") }
        val payload = ByteArray(100) { it.toByte() }
        val extractionCalls = AtomicInteger(0)
        val store = CoverStore(
            cacheRoot = cacheRoot,
            trackDao = fakeTrackDao({ tracks }),
            folderDao = fakeFolderDao({ listOf(folder()) }),
            readEmbedded = {
                extractionCalls.incrementAndGet()
                CoverLookup.Found(payload)
            },
            maxDiskCacheBytes = 350L,
            diskTrimWriteInterval = 1,
            touchIntervalMs = 0L,
        )

        val artworkDir = File(cacheRoot, "artwork2")
        val files = ArrayList<File>()
        for ((index, t) in tracks.take(3).withIndex()) {
            val file = store.cachedFile(t, large = false)!!
            file.setLastModified(1_000L + index * 1_000L)
            files += file
        }
        // 访问第 1 首使其变新（模拟 LRU 命中刷新 lastModified）
        assertNotNull(store.cachedFile(tracks[0], large = false))
        files[0].setLastModified(10_000L)

        // 写入第 4 首（总计 400B > 350B），应按 LRU 淘汰最旧的第 2 首（tracks[1]）并收缩至 <= 80%（<= 280B）
        val fourth = store.cachedFile(tracks[3], large = false)!!
        fourth.setLastModified(20_000L)
        store.trimDiskCacheIfNeeded(force = true)

        val remainingJpgs = artworkDir.listFiles { f -> f.isFile && f.name.endsWith(".jpg") }.orEmpty()
        assertTrue(remainingJpgs.sumOf { it.length() } <= 350L)
        assertTrue(files[0].exists())
        assertTrue(fourth.exists())
        assertFalse(files[1].exists())

        // 被淘汰的 tracks[1] 对应的 presence 也应已清理，再次访问可重新提取恢复
        val beforeCalls = extractionCalls.get()
        assertNotNull(store.cachedFile(tracks[1], large = false))
        assertEquals(beforeCalls + 1, extractionCalls.get())
    }
}
