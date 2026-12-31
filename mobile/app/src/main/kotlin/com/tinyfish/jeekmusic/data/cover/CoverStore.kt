package com.tinyfish.jeekmusic.data.cover

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.util.Log
import androidx.core.graphics.scale
import androidx.room.InvalidationTracker
import com.tinyfish.jeekmusic.data.tags.TagEdit
import com.kyant.taglib.TagLib
import com.tinyfish.jeekmusic.data.db.FolderDao
import com.tinyfish.jeekmusic.data.db.JeekDatabase
import com.tinyfish.jeekmusic.data.db.LibraryFolderEntity
import com.tinyfish.jeekmusic.data.db.TrackDao
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.library.DocumentTree
import com.tinyfish.jeekmusic.data.library.appDirectory
import com.tinyfish.jeekmusic.data.library.AudioFileEditor
import com.tinyfish.jeekmusic.data.library.delete
import com.tinyfish.jeekmusic.data.library.writeFile
import com.tinyfish.jeekmusic.data.online.ChineseText
import com.tinyfish.jeekmusic.data.scanner.AudioUriResolver
import com.tinyfish.jeekmusic.data.scanner.MediaStoreSource
import com.tinyfish.jeekmusic.data.settings.CoverSaveMode
import com.tinyfish.jeekmusic.di.ApplicationScope
import com.tinyfish.jeekmusic.playback.ArtworkVersions
import com.tinyfish.jeekmusic.playback.NativeFfmpegAudio
import dagger.hilt.android.qualifiers.ApplicationContext
import com.tinyfish.jeekmusic.util.MemoryTrimRegistry
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withContext
import java.io.ByteArrayOutputStream
import java.io.File
import java.security.MessageDigest
import java.util.Locale
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import javax.inject.Inject
import javax.inject.Singleton

/** 轻量线程安全 LRU 缓存，不依赖 android.util.LruCache，便于 JVM 单元测试覆盖。 */
private class BoundedLruCache<K, V>(private val maxSize: Int) {
    private val map = object : LinkedHashMap<K, V>(16, 0.75f, true) {
        override fun removeEldestEntry(eldest: MutableMap.MutableEntry<K, V>?): Boolean = size > maxSize
    }

    @Synchronized fun get(key: K): V? = map[key]
    @Synchronized fun put(key: K, value: V): V? = map.put(key, value)
    @Synchronized fun remove(key: K): V? = map.remove(key)
    @Synchronized fun removeIf(predicate: (Map.Entry<K, V>) -> Boolean) {
        map.entries.removeIf(predicate)
    }
    @Synchronized fun size(): Int = map.size
    @Synchronized fun evictAll() = map.clear()
}

internal sealed interface CoverLookup {
    class Found(val bytes: ByteArray) : CoverLookup
    data object Missing : CoverLookup
    data object TransientFailure : CoverLookup
}

/** 预建大小写归一化索引的目录子项快照，消除封面查找中的线性文件名扫描。 */
internal class IndexedDirectoryListing(val children: List<DocumentTree.Child>) {
    private val byLowerName: Map<String, DocumentTree.Child>
    private val filesByLowerName: Map<String, DocumentTree.Child>

    init {
        if (children.isEmpty()) {
            byLowerName = emptyMap()
            filesByLowerName = emptyMap()
        } else {
            val all = HashMap<String, DocumentTree.Child>(children.size * 2)
            val files = HashMap<String, DocumentTree.Child>(children.size * 2)
            for (child in children) {
                val lower = child.name.lowercase(Locale.ROOT)
                all.putIfAbsent(lower, child)
                if (!child.isDirectory) files.putIfAbsent(lower, child)
            }
            byLowerName = all
            filesByLowerName = files
        }
    }

    fun find(name: String): DocumentTree.Child? = byLowerName[name.lowercase(Locale.ROOT)]

    fun findFile(name: String): DocumentTree.Child? = filesByLowerName[name.lowercase(Locale.ROOT)]

    fun findAll(names: Collection<String>): List<DocumentTree.Child> {
        if (children.isEmpty() || names.isEmpty()) return emptyList()
        val targets = names.mapTo(HashSet(names.size * 2)) { it.lowercase(Locale.ROOT) }
        return children.filter { it.name.lowercase(Locale.ROOT) in targets }
    }

    companion object {
        val EMPTY = IndexedDirectoryListing(emptyList())
    }
}

private sealed interface IndexedListResult {
    data class Ok(val listing: IndexedDirectoryListing) : IndexedListResult
    data object NotFound : IndexedListResult
    data object Failed : IndexedListResult
}

/**
 * 封面的查找、缓存和保存（需求 C-1～C-3，docs/design.md §7.4）。
 *
 * 封面按专辑共用。查找顺序：
 * 1. 这首歌自己的：.jeekmusic/covers/ 里的在线封面（用户选的，所以最优先）→ 歌曲旁边的同名图片 → 内嵌封面
 * 2. 同专辑其他歌曲的（同样的顺序）：专辑里只要有一个文件带封面，整张专辑都用它，也不会再去下载
 * 3. 同目录的 cover.jpg / folder.jpg 等
 *
 * 结果缩放后按专辑缓存在 cacheDir/artwork2（没有专辑时按歌曲），"没有封面"也会缓存。
 */
@Singleton
class CoverStore private constructor(
    private val context: Context?,
    private val trackDao: TrackDao,
    private val folderDao: FolderDao,
    private val tree: DocumentTree?,
    private val editor: AudioFileEditor?,
    db: JeekDatabase?,
    appScope: CoroutineScope?,
    private val cacheRootProvider: () -> File,
    private val listDirectory: (LibraryFolderEntity, String) -> DocumentTree.ListResult,
    private val readDocument: (LibraryFolderEntity, String) -> DocumentTree.ReadResult,
    private val readEmbedded: (TrackEntity) -> CoverLookup,
    private val scaleAndWrite: (ByteArray, Int, File) -> Boolean?,
    private val onArtworkVersionsBump: (Collection<Long>) -> Unit,
    trackKeyCacheEnabled: Boolean = false,
    coldExtractionConcurrency: Int = DEFAULT_COLD_EXTRACTION_CONCURRENCY,
    presenceCacheMaxSize: Int = DEFAULT_PRESENCE_CACHE_MAX_SIZE,
    folderCacheMaxSize: Int = DEFAULT_FOLDER_CACHE_MAX_SIZE,
    private val maxDiskCacheBytes: Long = DEFAULT_MAX_DISK_CACHE_BYTES,
    private val diskTrimWriteInterval: Int = DEFAULT_DISK_TRIM_WRITE_INTERVAL,
    private val touchIntervalMs: Long = DEFAULT_TOUCH_INTERVAL_MS,
    memoryTrimRegistry: MemoryTrimRegistry? = null,
) {
    @Inject constructor(
        @ApplicationContext context: Context,
        db: JeekDatabase,
        trackDao: TrackDao,
        folderDao: FolderDao,
        tree: DocumentTree,
        editor: AudioFileEditor,
        uriResolver: AudioUriResolver,
        @ApplicationScope appScope: CoroutineScope,
        memoryTrimRegistry: MemoryTrimRegistry,
    ) : this(
        context = context,
        trackDao = trackDao,
        folderDao = folderDao,
        tree = tree,
        editor = editor,
        db = db,
        appScope = appScope,
        cacheRootProvider = { context.cacheDir },
        listDirectory = tree::listDetailed,
        readDocument = tree::readDetailed,
        readEmbedded = { track -> readEmbeddedFromDevice(context, track, uriResolver) },
        scaleAndWrite = CoverStore::writeScaledBitmap,
        onArtworkVersionsBump = ArtworkVersions::bump,
        memoryTrimRegistry = memoryTrimRegistry,
    )

    constructor(
        context: Context,
        trackDao: TrackDao,
        folderDao: FolderDao,
        tree: DocumentTree,
        editor: AudioFileEditor,
    ) : this(
        context = context,
        trackDao = trackDao,
        folderDao = folderDao,
        tree = tree,
        editor = editor,
        db = null,
        appScope = null,
        cacheRootProvider = { context.cacheDir },
        listDirectory = tree::listDetailed,
        readDocument = tree::readDetailed,
        readEmbedded = { track -> readEmbeddedFromDevice(context, track) },
        scaleAndWrite = CoverStore::writeScaledBitmap,
        onArtworkVersionsBump = ArtworkVersions::bump,
    )

    internal constructor(
        cacheRoot: File,
        trackDao: TrackDao,
        folderDao: FolderDao,
        listDirectory: (LibraryFolderEntity, String) -> DocumentTree.ListResult = { _, _ -> DocumentTree.ListResult.NotFound },
        readDocument: (LibraryFolderEntity, String) -> DocumentTree.ReadResult = { _, _ -> DocumentTree.ReadResult.NotFound },
        readEmbedded: (TrackEntity) -> CoverLookup = { CoverLookup.Missing },
        scaleAndWrite: (ByteArray, Int, File) -> Boolean? = { bytes, _, target ->
            runCatching {
                target.parentFile?.mkdirs()
                target.writeBytes(bytes)
                true
            }.getOrNull()
        },
        onArtworkVersionsBump: (Collection<Long>) -> Unit = {},
        trackKeyCacheEnabled: Boolean = true,
        coldExtractionConcurrency: Int = DEFAULT_COLD_EXTRACTION_CONCURRENCY,
        presenceCacheMaxSize: Int = DEFAULT_PRESENCE_CACHE_MAX_SIZE,
        folderCacheMaxSize: Int = DEFAULT_FOLDER_CACHE_MAX_SIZE,
        maxDiskCacheBytes: Long = DEFAULT_MAX_DISK_CACHE_BYTES,
        diskTrimWriteInterval: Int = DEFAULT_DISK_TRIM_WRITE_INTERVAL,
        touchIntervalMs: Long = DEFAULT_TOUCH_INTERVAL_MS,
    ) : this(
        context = null,
        trackDao = trackDao,
        folderDao = folderDao,
        tree = null,
        editor = null,
        db = null,
        appScope = null,
        cacheRootProvider = { cacheRoot },
        listDirectory = listDirectory,
        readDocument = readDocument,
        readEmbedded = readEmbedded,
        scaleAndWrite = scaleAndWrite,
        onArtworkVersionsBump = onArtworkVersionsBump,
        trackKeyCacheEnabled = trackKeyCacheEnabled,
        coldExtractionConcurrency = coldExtractionConcurrency,
        presenceCacheMaxSize = presenceCacheMaxSize,
        folderCacheMaxSize = folderCacheMaxSize,
        maxDiskCacheBytes = maxDiskCacheBytes,
        diskTrimWriteInterval = diskTrimWriteInterval,
        touchIntervalMs = touchIntervalMs,
    )

    // 旧版本只看一首歌就缓存"没有封面"，同专辑其他文件里的封面会被漏掉：换个目录重建缓存
    private val cacheDir by lazy {
        val root = cacheRootProvider()
        File(root, "artwork").deleteRecursively()
        File(root, "artwork2").apply {
            mkdirs()
            // 一次性清理旧版可能因瞬态读取失败写入的 *.none 负缓存，保留已提取的 *.jpg 缩略图
            val migrated = File(this, NONE_MIGRATION_MARKER)
            if (!migrated.exists()) {
                listFiles { _, name -> name.endsWith(LEGACY_NONE_SUFFIX) }?.forEach { it.delete() }
                runCatching { migrated.createNewFile() }
            }
        }
    }
    /** 固定 64 槽分段锁：避免大曲库下按专辑键无限增长的 Mutex Map。 */
    private val lockStripes = Array(LOCK_STRIPE_COUNT) { Mutex() }
    private fun lockFor(key: String): Mutex = lockStripes[key.hashCode() and (LOCK_STRIPE_COUNT - 1)]

    /** 限制并发冷提取数量，避免多首不同专辑歌曲同时冷加载时争抢 SAF/TagLib/解码资源导致集体延迟出图。 */
    private val coldExtractionSemaphore = Semaphore(coldExtractionConcurrency.coerceAtLeast(1))

    /** 内存中的封面存在状态有界 LRU 缓存（"$cacheKey:$size" -> 是否有图），避免热点路径反复加锁与磁盘 stat。 */
    private val presence = BoundedLruCache<String, Boolean>(presenceCacheMaxSize.coerceAtLeast(1))

    /** trackId -> cacheKey 缓存，供封面快速路径命中正/负缓存时跳过 SQLite 点查。 */
    private val trackCacheKeys = BoundedLruCache<Long, String>(1024)
    private val trackKeyCacheReady = AtomicBoolean(trackKeyCacheEnabled)
    private val trackGeneration = AtomicLong(0)

    /** folderId -> LibraryFolderEntity 有界 LRU 缓存，减少封面查找时反复查询 library_folder 表。 */
    private val folderCache = BoundedLruCache<Long, LibraryFolderEntity>(folderCacheMaxSize.coerceAtLeast(1))

    private val diskWritesSinceTrim = AtomicInteger(0)
    private val diskTrimRunning = AtomicBoolean(false)

    private class InFlightListing(
        val deferred: CompletableDeferred<IndexedListResult>,
        val invalidated: AtomicBoolean = AtomicBoolean(false),
    )

    private val listingLock = Any()
    private val listingGeneration = AtomicLong(0)
    private val inFlightListings = HashMap<String, InFlightListing>()

    /** 目录的大小写归一化文件名索引；只有一个大目录时每次都列一遍很慢。本 App 写入封面或受影响变更后精确失效。 */
    private val listings = BoundedLruCache<String, IndexedDirectoryListing>(64)

    init {
        memoryTrimRegistry?.register { trimMemory() }
        if (db != null && appScope != null) {
            appScope.launch(Dispatchers.IO) {
                // 仅监听 library_folder 表变更；track 表的非封面字段更新（大小、内嵌歌词标记、修改时间精度、
                // MediaStore ID、播放统计等）不再触发全量缓存清空，封面相关变更由扫描/编辑/文件操作精确失效。
                db.invalidationTracker.addObserver(
                    object : InvalidationTracker.Observer(arrayOf("library_folder")) {
                        override fun onInvalidated(tables: Set<String>) = onTablesInvalidated(tables)
                    },
                )
                trackKeyCacheReady.set(true)
                trimDiskCacheIfNeeded(force = true)
            }
        }
    }

    /** 系统内存紧张或退后台时释放可重建的内存索引缓存。 */
    fun trimMemory() {
        trackGeneration.incrementAndGet()
        trackCacheKeys.evictAll()
        presence.evictAll()
        folderCache.evictAll()
        clearAllListings()
    }

    internal fun presenceCacheSize(): Int = presence.size()
    internal fun folderCacheSize(): Int = folderCache.size()

    internal fun onTablesInvalidated(tables: Set<String>) {
        if ("library_folder" in tables) {
            folderCache.evictAll()
            trackGeneration.incrementAndGet()
            trackCacheKeys.evictAll()
            clearAllListings()
            presence.removeIf { !it.value }
        }
    }

    private suspend fun cachedFolder(id: Long): LibraryFolderEntity? =
        folderCache.get(id) ?: folderDao.byId(id)?.also { folderCache.put(id, it) }

    private fun touchCacheFile(file: File) {
        val now = System.currentTimeMillis()
        if (touchIntervalMs <= 0L || now - file.lastModified() >= touchIntervalMs) {
            file.setLastModified(now)
        }
    }

    private fun onDiskCacheWritten() {
        if (maxDiskCacheBytes <= 0L) return
        val writes = diskWritesSinceTrim.incrementAndGet()
        if (diskTrimWriteInterval <= 1 || writes >= diskTrimWriteInterval) {
            diskWritesSinceTrim.set(0)
            trimDiskCacheIfNeeded(force = true)
        }
    }

    /**
     * 按 LRU 清理 `cacheDir/artwork2`：总字节超过 [maxDiskCacheBytes] 时按 `lastModified` 升序删旧文件，
     * 收缩至 80% 目标水位并同步移除对应的 [presence] 条目，避免频繁触发磁盘扫描。
     */
    internal fun trimDiskCacheIfNeeded(force: Boolean = false) {
        if (maxDiskCacheBytes <= 0L) return
        if (!force && diskWritesSinceTrim.get() < diskTrimWriteInterval) return
        if (!diskTrimRunning.compareAndSet(false, true)) return
        try {
            val files = cacheDir.listFiles { file ->
                file.isFile && file.name != NONE_MIGRATION_MARKER
            } ?: return
            var totalBytes = 0L
            for (f in files) totalBytes += f.length()
            if (totalBytes <= maxDiskCacheBytes) return
            val targetBytes = (maxDiskCacheBytes * DISK_TRIM_TARGET_RATIO).toLong().coerceAtLeast(0L)
            files.sortBy { it.lastModified() }
            for (f in files) {
                if (totalBytes <= targetBytes) break
                val len = f.length()
                if (f.delete()) {
                    totalBytes -= len
                    evictPresenceForFileName(f.name)
                }
            }
        } finally {
            diskTrimRunning.set(false)
        }
    }

    private fun evictPresenceForFileName(name: String) {
        when {
            name.endsWith(".jpg") -> {
                val base = name.removeSuffix(".jpg")
                val sep = base.lastIndexOf('_')
                if (sep > 0) {
                    val key = base.substring(0, sep)
                    val size = base.substring(sep + 1)
                    presence.remove("$key:$size")
                }
            }
            name.endsWith(NONE_SUFFIX) -> {
                val key = name.removeSuffix(NONE_SUFFIX)
                presence.remove("$key:$SMALL_PX")
                presence.remove("$key:$LARGE_PX")
            }
        }
    }

    private data class FastLookupHit(val file: File?)

    private fun fastCachedFileById(trackId: Long, large: Boolean): FastLookupHit? {
        if (!trackKeyCacheReady.get()) return null
        val key = trackCacheKeys.get(trackId) ?: return null
        val size = if (large) LARGE_PX else SMALL_PX
        val stateKey = "$key:$size"
        return when (presence.get(stateKey)) {
            false -> FastLookupHit(null)
            true -> {
                val file = File(cacheDir, "${key}_$size.jpg").takeIf { it.exists() }
                if (file != null) {
                    touchCacheFile(file)
                    FastLookupHit(file)
                } else {
                    presence.remove(stateKey)
                    null
                }
            }
            null -> null
        }
    }

    /**
     * 供 [com.tinyfish.jeekmusic.playback.ArtworkProvider.openFile] 在调用方后台线程上同步解析封面。
     *
     * 严禁在 runBlocking 内部再切回 Dispatchers.IO：Coil 默认在 Dispatchers.IO 上调用
     * ContentProvider.openFile，若 64 个 IO 线程同时阻塞在 runBlocking 里又等待 withContext(Dispatchers.IO)，
     * 会造成 Dispatchers.IO 线程池死锁，导致所有歌曲停留在默认封面。
     */
    fun cachedFileByIdBlocking(trackId: Long, large: Boolean): File? {
        fastCachedFileById(trackId, large)?.let { return it.file }
        return runBlocking { cachedFileByIdDirect(trackId, large) }
    }

    /**
     * 按 trackId 直接查找封面缓存文件：命中 trackCacheKeys + presence 时可 0 次 SQLite 查询返回，
     * 尤其消除长列表往返滚动时无封面曲目（Coil 不缓存失败结果）反复触发 DB 点查的开销。
     */
    suspend fun cachedFileById(trackId: Long, large: Boolean): File? = withContext(Dispatchers.IO) {
        cachedFileByIdDirect(trackId, large)
    }

    private suspend fun cachedFileByIdDirect(trackId: Long, large: Boolean): File? {
        fastCachedFileById(trackId, large)?.let { return it.file }
        val gen = trackGeneration.get()
        val track = trackDao.byId(trackId) ?: return null
        return cachedFileDirect(track, large, gen)
    }

    /** 缩放好的封面缓存文件；没有封面时返回 null。 */
    suspend fun cachedFile(track: TrackEntity, large: Boolean): File? = withContext(Dispatchers.IO) {
        cachedFileDirect(track, large, trackGeneration.get())
    }

    private suspend fun cachedFileDirect(track: TrackEntity, large: Boolean, trackGen: Long): File? {
        val size = if (large) LARGE_PX else SMALL_PX
        val otherSize = if (large) SMALL_PX else LARGE_PX
        val key = cacheKey(track)
        if (trackKeyCacheReady.get() && trackGeneration.get() == trackGen) {
            trackCacheKeys.put(track.id, key)
        }
        val stateKey = "$key:$size"
        val file = File(cacheDir, "${key}_$size.jpg")
        val otherFile = File(cacheDir, "${key}_$otherSize.jpg")
        when (presence.get(stateKey)) {
            true -> if (file.exists()) {
                touchCacheFile(file)
                return file
            } else {
                presence.remove(stateKey)
            }
            false -> return null
            null -> {}
        }
        if (file.exists()) {
            presence.put(stateKey, true)
            touchCacheFile(file)
            return file
        }
        val none = File(cacheDir, "$key$NONE_SUFFIX")
        if (none.exists()) {
            presence.put(stateKey, false)
            return null
        }
        var wroteDisk = false
        lockFor(key).withLock {
            if (!file.exists() && !none.exists()) {
                coldExtractionSemaphore.withPermit {
                    if (!file.exists() && !none.exists()) {
                        when (val lookup = albumImageLookupDirect(track)) {
                            is CoverLookup.Found -> {
                                // 写缓存失败（存储空间满）返回 null，不记"没有封面"；
                                // 仅当图片本身不可解码（false）且另一尺寸无有效缓存时才记无封面。
                                val written = scaleAndWrite(lookup.bytes, size, file)
                                if (written == true) {
                                    wroteDisk = true
                                } else if (written == false && !otherFile.exists()) {
                                    runCatching { none.createNewFile() }
                                }
                            }
                            CoverLookup.Missing -> {
                                if (!otherFile.exists()) runCatching { none.createNewFile() }
                            }
                            CoverLookup.TransientFailure -> {
                                // 权限/MediaStore/SAF/I/O 瞬态失败绝不写入永久负缓存，等待后续自动恢复
                            }
                        }
                    }
                }
            }
        }
        if (wroteDisk) onDiskCacheWritten()
        return if (file.exists()) {
            presence.put(stateKey, true)
            file
        } else {
            if (none.exists()) {
                presence.put(stateKey, false)
                if (!otherFile.exists()) presence.put("$key:$otherSize", false)
            }
            null
        }
    }

    suspend fun hasCover(track: TrackEntity): Boolean = cachedFile(track, large = false) != null

    /** 整张专辑的封面原图（查找顺序见类注释）；都没有时返回 null。 */
    suspend fun albumImage(track: TrackEntity): ByteArray? = withContext(Dispatchers.IO) {
        (albumImageLookupDirect(track) as? CoverLookup.Found)?.bytes
    }

    private suspend fun albumImageLookupDirect(track: TrackEntity): CoverLookup {
        var sawFailure = false
        for (t in albumOf(track).take(MAX_ALBUM_FILES)) {
            when (val result = ownImageLookup(cachedFolder(t.folderId), t)) {
                is CoverLookup.Found -> return result
                CoverLookup.TransientFailure -> sawFailure = true
                CoverLookup.Missing -> {}
            }
        }
        val folder = cachedFolder(track.folderId)
        if (folder != null) {
            when (val result = folderImageLookup(folder, track)) {
                is CoverLookup.Found -> return result
                CoverLookup.TransientFailure -> sawFailure = true
                CoverLookup.Missing -> {}
            }
        }
        return if (sawFailure) CoverLookup.TransientFailure else CoverLookup.Missing
    }

    /**
     * 同专辑的歌曲，[track] 排第一；没有专辑时只有它自己。
     * CUE 整轨的各首共用一个文件，只保留一首。
     */
    suspend fun albumOf(track: TrackEntity): List<TrackEntity> {
        val key = coverKey(track)
        val others = track.albumKey?.let { trackDao.byAlbum(it) }.orEmpty()
            .filter { it.id != track.id && coverKey(it) == key }
        return (listOf(track) + others).distinctBy { it.fileKey }
    }

    /**
     * 这首歌自己有没有按 [mode] 保存的封面：写入文件看文件里有没有内嵌封面，同名图片看有没有图片，
     * 隐藏目录则看整张专辑（隐藏目录里同一专辑本来就只存一张）。
     */
    suspend fun hasOwnCover(track: TrackEntity, mode: CoverSaveMode): Boolean = withContext(Dispatchers.IO) {
        when (mode) {
            CoverSaveMode.EMBED -> embeddedCover(track) != null
            CoverSaveMode.SIDECAR -> folderDao.byId(track.folderId)?.let { sidecar(it, track) } != null
            CoverSaveMode.HIDDEN_FOLDER -> hasCover(track)
        }
    }

    /** 能不能写入音乐文件（需要"所有文件访问权限"，见 [AudioFileEditor]）。 */
    fun canEmbed(): Boolean = editor?.canEdit() == true

    /** 实际会用的保存方式：选了写入文件但没有权限时，保存总会改存到隐藏目录。 */
    fun effectiveMode(mode: CoverSaveMode): CoverSaveMode =
        if (mode == CoverSaveMode.EMBED && !canEmbed()) CoverSaveMode.HIDDEN_FOLDER else mode

    private suspend fun ownImageLookup(folder: LibraryFolderEntity?, track: TrackEntity): CoverLookup {
        var sawFailure = false
        if (folder != null) {
            when (val hidden = hiddenCoverLookup(folder, track)) {
                is CoverLookup.Found -> return hidden
                CoverLookup.TransientFailure -> sawFailure = true
                CoverLookup.Missing -> {}
            }
            when (val side = sidecarLookup(folder, track)) {
                is CoverLookup.Found -> return side
                CoverLookup.TransientFailure -> sawFailure = true
                CoverLookup.Missing -> {}
            }
        }
        return when (val embedded = readEmbedded(track)) {
            is CoverLookup.Found -> embedded
            CoverLookup.TransientFailure -> CoverLookup.TransientFailure
            CoverLookup.Missing -> if (sawFailure) CoverLookup.TransientFailure else CoverLookup.Missing
        }
    }

    private suspend fun hiddenCoverLookup(folder: LibraryFolderEntity, track: TrackEntity): CoverLookup {
        val listing = when (val listed = listingResult(folder, coversPath(folder))) {
            is IndexedListResult.Ok -> listed.listing
            IndexedListResult.NotFound -> return CoverLookup.Missing
            IndexedListResult.Failed -> return CoverLookup.TransientFailure
        }
        val child = hiddenNames(track).firstNotNullOfOrNull { name -> listing.find(name) }
            ?: return CoverLookup.Missing
        return readCoverDocument(folder, child.documentId)
    }

    private suspend fun sidecarLookup(folder: LibraryFolderEntity, track: TrackEntity): CoverLookup {
        val listing = when (val listed = listingResult(folder, track.relativePath)) {
            is IndexedListResult.Ok -> listed.listing
            IndexedListResult.NotFound -> return CoverLookup.Missing
            IndexedListResult.Failed -> return CoverLookup.TransientFailure
        }
        val base = track.fileName.substringBeforeLast('.')
        val child = IMAGE_EXTENSIONS.firstNotNullOfOrNull { ext -> listing.findFile("$base.$ext") }
            ?: return CoverLookup.Missing
        return readCoverDocument(folder, child.documentId)
    }

    private suspend fun folderImageLookup(folder: LibraryFolderEntity, track: TrackEntity): CoverLookup {
        val listing = when (val listed = listingResult(folder, track.relativePath)) {
            is IndexedListResult.Ok -> listed.listing
            IndexedListResult.NotFound -> return CoverLookup.Missing
            IndexedListResult.Failed -> return CoverLookup.TransientFailure
        }
        val best = COVER_NAMES.firstNotNullOfOrNull { name -> listing.findFile(name) }
            ?: return CoverLookup.Missing
        return readCoverDocument(folder, best.documentId)
    }

    private fun readCoverDocument(folder: LibraryFolderEntity, documentId: String): CoverLookup =
        when (val read = readDocument(folder, documentId)) {
            is DocumentTree.ReadResult.Ok -> if (read.bytes.isNotEmpty()) CoverLookup.Found(read.bytes) else CoverLookup.Missing
            DocumentTree.ReadResult.NotFound -> CoverLookup.Missing
            DocumentTree.ReadResult.Failed -> CoverLookup.TransientFailure
        }

    private suspend fun sidecar(folder: LibraryFolderEntity, track: TrackEntity): ByteArray? =
        (sidecarLookup(folder, track) as? CoverLookup.Found)?.bytes

    private suspend fun hiddenFile(folder: LibraryFolderEntity, track: TrackEntity): DocumentTree.Child? {
        val listing = listing(folder, coversPath(folder))
        if (listing.children.isEmpty()) return null
        return hiddenNames(track).firstNotNullOfOrNull { name -> listing.find(name) }
    }

    private suspend fun sidecarFile(folder: LibraryFolderEntity, track: TrackEntity): DocumentTree.Child? {
        val base = track.fileName.substringBeforeLast('.')
        val listing = listing(folder, track.relativePath)
        return IMAGE_EXTENSIONS.firstNotNullOfOrNull { ext -> listing.findFile("$base.$ext") }
    }

    private fun embeddedCover(track: TrackEntity): ByteArray? = (readEmbedded(track) as? CoverLookup.Found)?.bytes

    /** 文件改名、移动后（[com.tinyfish.jeekmusic.data.library.FileOperations]）目录列表与曲目键缓存都作废。 */
    fun invalidateListings() {
        trackGeneration.incrementAndGet()
        trackCacheKeys.evictAll()
        clearAllListings()
        folderCache.evictAll()
        presence.removeIf { !it.value }
    }

    /** 艺术家/归属规则重建后（如 [com.tinyfish.jeekmusic.data.scanner.LibraryScanner.rebuildArtists]），仅清理曲目键与负缓存。 */
    fun invalidateTrackKeys() {
        trackGeneration.incrementAndGet()
        trackCacheKeys.evictAll()
        presence.removeIf { !it.value }
    }

    /** 曲目从数据库删除后移除对应 trackId 的键缓存，不影响其他曲目。 */
    fun invalidateRemovedTrackIds(trackIds: Collection<Long>) {
        if (trackIds.isEmpty()) return
        trackGeneration.incrementAndGet()
        for (id in trackIds) trackCacheKeys.remove(id)
    }

    /**
     * 扫描/同步新增或修改曲目后精确失效受影响缓存：
     * - 仅移除受影响曲目的 trackCacheKeys 与所在目录缓存，不影响其他未变更目录；
     * - 修改过的曲目：清掉旧图与负缓存，保证同步/编辑后的新内嵌封面立即生效；
     * - 新增曲目：清掉对应专辑的负缓存（例如同专辑首曲原本无封面，后续同步来的同专辑歌曲带封面）。
     */
    suspend fun invalidateTracks(updated: List<TrackEntity>, added: List<TrackEntity>) = withContext(Dispatchers.IO) {
        if (updated.isEmpty() && added.isEmpty()) return@withContext
        trackGeneration.incrementAndGet()
        val affectedFolders = HashSet<Long>()
        val affectedDirs = HashSet<Pair<Long, String>>()
        for (track in updated) {
            trackCacheKeys.remove(track.id)
            affectedFolders += track.folderId
            affectedDirs += track.folderId to track.relativePath
        }
        for (track in added) {
            trackCacheKeys.remove(track.id)
            affectedFolders += track.folderId
            affectedDirs += track.folderId to track.relativePath
        }
        for ((folderId, relPath) in affectedDirs) {
            invalidateDirectory(directoryKey(folderId, relPath))
        }
        for (folderId in affectedFolders) {
            cachedFolder(folderId)?.let { folder ->
                invalidateDirectory(directoryKey(folder.id, coversPath(folder)))
            }
        }
        val updatedKeys = HashSet<String>()
        val bumpIds = LinkedHashSet<Long>()
        for (track in updated.distinctBy { cacheKey(it) }) {
            val key = cacheKey(track)
            updatedKeys += key
            lockFor(key).withLock {
                deleteNoneMarkers(key)
                for (size in listOf(SMALL_PX, LARGE_PX)) {
                    File(cacheDir, "${key}_$size.jpg").delete()
                    presence.remove("$key:$size")
                }
            }
            bumpIds += coverGroupIds(track)
        }
        for (track in added.distinctBy { cacheKey(it) }) {
            val key = cacheKey(track)
            if (key in updatedKeys) continue
            var clearedNegative = false
            lockFor(key).withLock {
                if (deleteNoneMarkers(key)) clearedNegative = true
                for (size in listOf(SMALL_PX, LARGE_PX)) {
                    if (presence.get("$key:$size") == false) {
                        presence.remove("$key:$size")
                        clearedNegative = true
                    }
                }
            }
            if (clearedNegative) {
                bumpIds += coverGroupIds(track)
            }
        }
        if (bumpIds.isNotEmpty()) onArtworkVersionsBump(bumpIds)
    }

    /**
     * 单独同步（新增/更新/删除）封面图片文件时，失效对应目录索引及受影响歌曲的正/负封面缓存并触发界面刷新。
     *
     * [imageRelativePaths] 为卷内相对路径（如 `"Music/Album/cover.jpg"`、`"Music/Sub/Song.png"`、
     * `"Music/.jeekmusic/covers/Artist - Album.jpg"`）。
     */
    suspend fun invalidateCoverImages(
        volumeName: String,
        imageRelativePaths: Collection<String>,
    ) = withContext(Dispatchers.IO) {
        val imagePaths = imageRelativePaths
            .map { it.trimStart('/') }
            .filter { isCoverImageFileName(it.substringAfterLast('/')) }
        if (imagePaths.isEmpty()) return@withContext

        val folders = folderDao.all().filter { it.volumeName.equals(volumeName, ignoreCase = true) }
        if (folders.isEmpty()) return@withContext

        val folderTracksCache = HashMap<Long, List<TrackEntity>>()
        val dirTracksCache = HashMap<Pair<Long, String>, List<TrackEntity>>()
        val affectedTracks = LinkedHashMap<Long, TrackEntity>()

        for (relPath in imagePaths) {
            val fileName = relPath.substringAfterLast('/')
            val dirRel = relPath.substringBeforeLast('/', "").let { if (it.isEmpty()) "" else "$it/" }
            val matchedFolders = folders.filter { folder ->
                folder.relativePath.isEmpty() || dirRel.startsWith(folder.relativePath, ignoreCase = true)
            }
            for (folder in matchedFolders) {
                invalidateDirectory(directoryKey(folder.id, dirRel))
                val isHiddenCoversDir = dirRel.equals(coversPath(folder), ignoreCase = true)
                if (isHiddenCoversDir) {
                    val allInFolder = folderTracksCache.getOrPut(folder.id) { trackDao.allInFolder(folder.id) }
                    for (track in allInFolder) {
                        if (hiddenNames(track).any { it.equals(fileName, ignoreCase = true) }) {
                            affectedTracks[track.id] = track
                        }
                    }
                } else {
                    val dirTracks = dirTracksCache.getOrPut(folder.id to dirRel) {
                        trackDao.inDirectory(folder.id, dirRel)
                    }
                    if (fileName.lowercase(Locale.ROOT) in COVER_NAMES_SET) {
                        for (track in dirTracks) affectedTracks[track.id] = track
                    } else {
                        val base = fileName.substringBeforeLast('.')
                        for (track in dirTracks) {
                            if (track.fileName.substringBeforeLast('.').equals(base, ignoreCase = true)) {
                                affectedTracks[track.id] = track
                            }
                        }
                    }
                }
            }
        }

        if (affectedTracks.isEmpty()) return@withContext

        val bumpIds = LinkedHashSet<Long>()
        for (track in affectedTracks.values.distinctBy { cacheKey(it) }) {
            val key = cacheKey(track)
            lockFor(key).withLock {
                deleteNoneMarkers(key)
                for (size in listOf(SMALL_PX, LARGE_PX)) {
                    File(cacheDir, "${key}_$size.jpg").delete()
                    presence.remove("$key:$size")
                }
            }
            bumpIds += coverGroupIds(track)
        }
        if (bumpIds.isNotEmpty()) onArtworkVersionsBump(bumpIds)
    }

    private fun deleteNoneMarkers(key: String): Boolean {
        val removedCurrent = File(cacheDir, "$key$NONE_SUFFIX").delete()
        val removedLegacy = File(cacheDir, "$key$LEGACY_NONE_SUFFIX").delete()
        return removedCurrent || removedLegacy
    }

    private fun directoryKey(folderId: Long, relativePath: String): String =
        "$folderId:${relativePath.lowercase(Locale.ROOT)}"

    private fun invalidateDirectory(key: String) {
        synchronized(listingLock) {
            inFlightListings.remove(key)?.invalidated?.set(true)
            listings.remove(key)
        }
    }

    private fun clearAllListings() {
        synchronized(listingLock) {
            listingGeneration.incrementAndGet()
            inFlightListings.values.forEach { it.invalidated.set(true) }
            inFlightListings.clear()
            listings.evictAll()
        }
    }

    private suspend fun listingResult(folder: LibraryFolderEntity, relativePath: String): IndexedListResult {
        val key = directoryKey(folder.id, relativePath)
        var existing: InFlightListing? = null
        var created: InFlightListing? = null
        var gen = 0L
        synchronized(listingLock) {
            listings.get(key)?.let { return IndexedListResult.Ok(it) }
            val running = inFlightListings[key]
            if (running != null) {
                existing = running
            } else {
                val next = InFlightListing(CompletableDeferred())
                inFlightListings[key] = next
                created = next
                gen = listingGeneration.get()
            }
        }
        existing?.let { return it.deferred.await() }

        val leader = created!!
        var outcome: IndexedListResult = IndexedListResult.Failed
        return try {
            outcome = when (val result = listDirectory(folder, relativePath)) {
                is DocumentTree.ListResult.Ok -> IndexedListResult.Ok(IndexedDirectoryListing(result.children))
                DocumentTree.ListResult.NotFound -> IndexedListResult.NotFound
                DocumentTree.ListResult.Failed -> IndexedListResult.Failed
            }
            outcome
        } catch (_: Throwable) {
            IndexedListResult.Failed.also { outcome = it }
        } finally {
            synchronized(listingLock) {
                if (inFlightListings[key] === leader) {
                    inFlightListings.remove(key)
                }
                if (!leader.invalidated.get() && listingGeneration.get() == gen) {
                    when (val finalOutcome = outcome) {
                        is IndexedListResult.Ok -> listings.put(key, finalOutcome.listing)
                        IndexedListResult.NotFound -> listings.put(key, IndexedDirectoryListing.EMPTY)
                        IndexedListResult.Failed -> {}
                    }
                }
            }
            leader.deferred.complete(outcome)
        }
    }

    private suspend fun listing(folder: LibraryFolderEntity, relativePath: String): IndexedDirectoryListing =
        when (val result = listingResult(folder, relativePath)) {
            is IndexedListResult.Ok -> result.listing
            IndexedListResult.NotFound, IndexedListResult.Failed -> IndexedDirectoryListing.EMPTY
        }

    /**
     * 保存结果：实际的保存位置；写入文件或同名图片时 [files] 是写了几个。
     * [alsoDone] 是 [save] 的 `also` 里一起写入成功的文件（file_key）。
     */
    data class Saved(val mode: CoverSaveMode, val files: Int, val alsoDone: Set<String> = emptySet())

    /**
     * 把封面保存给同一专辑的 [tracks]（需求 C-3、C-4），第一首决定隐藏目录里的文件名。图片统一转成 JPEG。
     * - 隐藏目录：整张专辑存一张
     * - 写入文件 / 同名图片：每个文件都写；有写不进去的（比如没有"所有文件访问权限"）就再在隐藏目录存一张
     * 保存后立即用新封面替换缓存，并通知界面重新加载同一专辑的所有封面。
     *
     * [also]：写入文件时，这些文件（按 file_key）在同一次打开里再做的修改，用来把歌词和封面一起写入（docs/design.md §7.4）。
     */
    suspend fun save(
        tracks: List<TrackEntity>,
        image: ByteArray,
        mode: CoverSaveMode,
        also: Map<String, TagEdit> = emptyMap(),
    ): Saved? = withContext(Dispatchers.IO) {
        val first = tracks.firstOrNull() ?: return@withContext null
        val jpeg = toJpeg(image) ?: return@withContext null
        val folders = HashMap<Long, LibraryFolderEntity?>()
        suspend fun folderOf(t: TrackEntity) = folders.getOrPut(t.folderId) { folderDao.byId(t.folderId) }
        var files = 0
        var failed = false
        val alsoDone = HashSet<String>()
        if (mode != CoverSaveMode.HIDDEN_FOLDER) {
            for (t in tracks.distinctBy { it.fileKey }) {
                val folder = folderOf(t)
                val extra = also[t.fileKey]
                val ok = folder != null && if (mode == CoverSaveMode.EMBED) {
                    embed(folder, t, jpeg, extra)
                } else {
                    writeSidecar(folder, t, jpeg)
                }
                // 隐藏目录里的封面优先级最高：存到别处时删掉这首歌原来的，否则新封面不会显示；
                // 写入文件时同名图片也排在前面，同样删掉（需求 C-7）
                if (ok) {
                    if (mode == CoverSaveMode.EMBED && extra != null) alsoDone += t.fileKey
                    deleteHidden(folder, t)
                    if (mode == CoverSaveMode.EMBED) deleteSidecar(folder, t)
                    files++
                } else {
                    failed = true
                }
            }
        }
        val hidden = (mode == CoverSaveMode.HIDDEN_FOLDER || failed) && folderOf(first)?.let { writeHidden(it, first, jpeg) } == true
        val saved = when {
            files > 0 -> Saved(mode, files, alsoDone)
            hidden -> Saved(CoverSaveMode.HIDDEN_FOLDER, 0)
            else -> null
        }
        if (saved != null) replaceCache(first, jpeg)
        saved
    }

    /** 没有"所有文件访问权限"时不写入（保持修改时间不变需要它），由调用方改存到隐藏目录。 */
    /** 这首歌正在播放，封面先存到了隐藏目录，播放完后写入文件（需求 P-14）。 */
    fun embedDeferred(track: TrackEntity) = editor?.isDeferred(track) == true

    private suspend fun embed(
        folder: LibraryFolderEntity,
        track: TrackEntity,
        jpeg: ByteArray,
        extra: TagEdit? = null,
    ): Boolean = editor?.edit(folder, track, TagEdit(cover = jpeg, lyrics = extra?.lyrics)) == true

    private fun writeSidecar(folder: LibraryFolderEntity, track: TrackEntity, jpeg: ByteArray): Boolean {
        val docTree = tree ?: return false
        val dirId = DocumentTree.directoryDocumentId(folder, track.relativePath)
        val name = track.fileName.substringBeforeLast('.') + ".jpg"
        return docTree.writeFile(folder, dirId, name, jpeg).also { invalidateDirectory(directoryKey(folder.id, track.relativePath)) }
    }

    private fun writeHidden(folder: LibraryFolderEntity, track: TrackEntity, jpeg: ByteArray): Boolean {
        val docTree = tree ?: return false
        val dirId = docTree.appDirectory(folder, COVERS_DIR) ?: return false
        return docTree.writeFile(folder, dirId, hiddenNames(track).first(), jpeg).also { invalidateDirectory(directoryKey(folder.id, coversPath(folder))) }
    }

    private suspend fun deleteSidecar(folder: LibraryFolderEntity, track: TrackEntity) {
        val docTree = tree ?: return
        sidecarFile(folder, track)?.let { docTree.delete(folder, it.documentId) }
        invalidateDirectory(directoryKey(folder.id, track.relativePath))
    }

    /**
     * 把已经下载成文件的封面写入音乐文件（需求 C-7）：每个文件用它自己的（隐藏目录 > 同名图片，和显示时的顺序一样），
     * 写入成功后删掉同名图片；隐藏目录里的一张图片由整张专辑共用，专辑里的文件都写入成功才删。
     * 目录里的 cover.jpg 等不是下载的，不动。返回写入了几个文件。
     */
    suspend fun embedDownloaded(tracks: List<TrackEntity>, isStopped: () -> Boolean = { false }): Int = withContext(Dispatchers.IO) {
        if (!canEmbed()) return@withContext 0
        val folders = HashMap<Long, LibraryFolderEntity?>()
        // 隐藏目录里的图片 → 还有没写进去的文件
        val hiddenUsers = HashMap<Pair<Long, String>, Boolean>()
        val hiddenFiles = HashMap<Pair<Long, String>, DocumentTree.Child>()
        val changed = ArrayList<TrackEntity>()
        // 按目录排，目录列表的缓存才能命中
        for (t in tracks.distinctBy { it.fileKey }.sortedWith(compareBy({ it.folderId }, { it.relativePath }))) {
            if (isStopped()) break
            val folder = folders.getOrPut(t.folderId) { folderDao.byId(t.folderId) } ?: continue
            val hidden = hiddenFile(folder, t)
            val side = sidecarFile(folder, t)
            val source = hidden ?: side ?: continue
            val jpeg = tree?.read(folder, source.documentId)?.let(::toJpeg)
            val ok = jpeg != null && embed(folder, t, jpeg)
            hidden?.let {
                val key = folder.id to it.documentId
                hiddenFiles[key] = it
                hiddenUsers[key] = (hiddenUsers[key] ?: true) && ok
            }
            if (!ok) continue
            if (side != null) deleteSidecar(folder, t)
            changed += t
        }
        for ((key, allDone) in hiddenUsers) {
            if (!allDone || isStopped()) continue
            val folder = folders[key.first] ?: continue
            tree?.delete(folder, hiddenFiles.getValue(key).documentId)
            invalidateDirectory(directoryKey(folder.id, coversPath(folder)))
        }
        // 显示的还是同一张图，但来源变了：清掉缓存重新找，免得缓存和文件对不上
        changed.distinctBy { cacheKey(it) }.forEach { invalidate(it) }
        changed.size
    }

    private suspend fun invalidate(track: TrackEntity) {
        val key = cacheKey(track)
        lockFor(key).withLock {
            deleteNoneMarkers(key)
            for (size in listOf(SMALL_PX, LARGE_PX)) {
                File(cacheDir, "${key}_$size.jpg").delete()
                presence.remove("$key:$size")
            }
        }
        onArtworkVersionsBump(coverGroupIds(track))
    }

    private suspend fun coverGroupIds(track: TrackEntity): List<Long> {
        val key = coverKey(track)
        val ids = track.albumKey?.let { trackDao.byAlbum(it) }
            ?.filter { coverKey(it) == key }
            ?.map { it.id }
            .orEmpty()
        return ids + track.id
    }

    private suspend fun deleteHidden(folder: LibraryFolderEntity, track: TrackEntity) {
        val docTree = tree ?: return
        val listing = listing(folder, coversPath(folder))
        listing.findAll(hiddenNames(track)).forEach { docTree.delete(folder, it.documentId) }
        invalidateDirectory(directoryKey(folder.id, coversPath(folder)))
    }

    private suspend fun replaceCache(track: TrackEntity, jpeg: ByteArray) {
        val key = cacheKey(track)
        var wroteDisk = false
        lockFor(key).withLock {
            deleteNoneMarkers(key)
            for (size in listOf(SMALL_PX, LARGE_PX)) {
                val file = File(cacheDir, "${key}_$size.jpg")
                file.delete()
                if (scaleAndWrite(jpeg, size, file) == true) {
                    presence.put("$key:$size", true)
                    wroteDisk = true
                } else {
                    presence.remove("$key:$size")
                }
            }
        }
        if (wroteDisk) onDiskCacheWritten()
        onArtworkVersionsBump(coverGroupIds(track))
    }

    companion object {
        private const val TAG = "CoverStore"
        private const val SMALL_PX = 144
        private const val LARGE_PX = 720
        private const val MAX_SAVED_PX = 1200
        private const val LEGACY_NONE_SUFFIX = ".none"
        private const val NONE_SUFFIX = ".none2"
        private const val NONE_MIGRATION_MARKER = ".none2_migrated"
        private const val LOCK_STRIPE_COUNT = 64
        private const val DISK_TRIM_TARGET_RATIO = 0.80
        internal const val DEFAULT_PRESENCE_CACHE_MAX_SIZE = 2048
        internal const val DEFAULT_FOLDER_CACHE_MAX_SIZE = 2048
        internal const val DEFAULT_MAX_DISK_CACHE_BYTES = 128L * 1024 * 1024
        internal const val DEFAULT_DISK_TRIM_WRITE_INTERVAL = 32
        internal const val DEFAULT_TOUCH_INTERVAL_MS = 60_000L
        internal const val DEFAULT_COLD_EXTRACTION_CONCURRENCY = 4

        /** 找同专辑封面时最多看几个文件：专辑一般不会更大，避免误把几百首归成一张"专辑"时逐个读文件。 */
        private const val MAX_ALBUM_FILES = 50
        const val COVERS_DIR = "covers"

        private val IMAGE_EXTENSIONS = listOf("jpg", "jpeg", "png", "webp")
        private val IMAGE_EXTENSIONS_SET = IMAGE_EXTENSIONS.toHashSet()
        private val COVER_NAMES = listOf("cover", "folder", "front", "albumart", "album").flatMap { base -> IMAGE_EXTENSIONS.map { "$base.$it" } }
        private val COVER_NAMES_SET = COVER_NAMES.toHashSet()
        private val ILLEGAL = Regex("""[\\/:*?"<>|\x00-\x1f]""")

        fun isCoverImageFileName(fileName: String): Boolean {
            val dot = fileName.lastIndexOf('.')
            if (dot <= 0 || dot == fileName.lastIndex) return false
            return fileName.substring(dot + 1).lowercase(Locale.ROOT) in IMAGE_EXTENSIONS_SET
        }

        private fun coversPath(folder: LibraryFolderEntity) = DocumentTree.appPath(folder, COVERS_DIR)

        private fun readEmbeddedFromDevice(
            context: Context,
            track: TrackEntity,
            uriResolver: AudioUriResolver? = null,
        ): CoverLookup {
            val uri = uriResolver?.resolveSync(track) ?: MediaStoreSource.contentUri(track.volumeName, track.mediaStoreId)
            return try {
                val pfd = uriResolver?.openFileDescriptorSync(track)
                    ?: context.contentResolver.openFileDescriptor(uri, "r")
                    ?: return CoverLookup.TransientFailure
                pfd.use { descriptor ->
                    // TagLib 的 FileStream 会关闭传入的 fd，所以每次都传 dup 出来的副本
                    val front = runCatching { TagLib.getFrontCover(descriptor.dup().detachFd())?.data?.takeIf { it.isNotEmpty() } }.getOrNull()
                    if (front != null) return CoverLookup.Found(front)
                    val fallback = runCatching {
                        TagLib.getPictures(descriptor.dup().detachFd()).firstOrNull { it.data.isNotEmpty() }?.data
                    }.getOrNull()
                    if (fallback != null) return CoverLookup.Found(fallback)
                    // TagLib 不支持的格式（如 .tak）或特殊内嵌封面，回退使用 FFmpeg 提取
                    val ffmpegCover = NativeFfmpegAudio.extractCover(descriptor.dup().detachFd(), track.fileName)
                    if (ffmpegCover != null) CoverLookup.Found(ffmpegCover) else CoverLookup.Missing
                }
            } catch (e: Throwable) {
                runCatching { Log.w(TAG, "Cannot read embedded cover for track=${track.id} uri=$uri", e) }
                CoverLookup.TransientFailure
            }
        }

        /**
         * 缩放后写入缓存文件。图片解不开返回 false；写不进去返回 null：存储空间不足时系统会清掉缓存目录，
         * 目录没了要重建，空间满了写入会失败，都不能让 App 崩溃。
         */
        private fun writeScaledBitmap(bytes: ByteArray, size: Int, target: File): Boolean? {
            val bitmap = decodeScaled(bytes, size) ?: return false
            val tmp = File(target.parentFile, target.name + ".tmp")
            return try {
                runCatching {
                    target.parentFile?.mkdirs()
                    tmp.outputStream().use { check(bitmap.compress(Bitmap.CompressFormat.JPEG, 90, it)) }
                    check(tmp.renameTo(target))
                    true
                }.onFailure { tmp.delete() }.getOrNull()
            } finally {
                bitmap.recycle()
            }
        }

        /**
         * 隐藏目录里的文件名：有专辑时是"专辑艺术家（或第一位艺术家） - 专辑.jpg"，同一专辑共用；
         * 没有专辑时是"艺术家 - 歌名.jpg"。第一个是保存时用的名字。
         */
        fun hiddenNames(track: TrackEntity): List<String> {
            val artist = track.albumArtist?.takeIf { it.isNotBlank() } ?: CoverMatcher.primaryArtist(track.artistDisplay)
            val album = track.album?.takeIf { it.isNotBlank() }?.let { fileName(artist, it) }
            return listOfNotNull(album, fileName(track.artistDisplay, com.tinyfish.jeekmusic.data.scanner.TagSanitizer.sanitize(track.titleTag) ?: track.title))
        }

        private fun fileName(vararg parts: String): String =
            parts.map { it.trim() }.filter { it.isNotEmpty() }.joinToString(" - ")
                .replace(ILLEGAL, "_").trim('.', ' ').take(120).ifEmpty { "_" } + ".jpg"

        private val HEX_CHARS = charArrayOf('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', 'a', 'b', 'c', 'd', 'e', 'f')
        private val sha1Cache = BoundedLruCache<String, String>(512)

        private val keyMatcher = CoverMatcher { text ->
            runCatching { ChineseText.toSimplified(text) }.getOrNull()?.takeIf { it.isNotEmpty() } ?: text
        }

        /**
         * 封面归属键（同桌面端 CoverService.CoverKey）：有专辑艺术家时按专辑共用（albumKey）；
         * 没有专辑艺术家时，同一目录里的不同歌手可能各有同名专辑或单曲（如《大梦归》《广寒宫》），按第一位艺术家再区分，避免串封面；
         * 没有专辑标签时按歌曲。
         */
        fun coverKey(track: TrackEntity): String {
            val albumKey = track.albumKey?.takeIf { it.isNotBlank() } ?: return track.trackKey
            if (!track.albumArtist.isNullOrBlank() || albumKey.startsWith("a:")) return albumKey
            val primary = CoverMatcher.primaryArtist(track.artistDisplay)
            if (primary.isBlank()) return albumKey
            val norm = keyMatcher.normalize(primary).ifEmpty { primary.trim().lowercase(Locale.ROOT) }
            return "$albumKey|a:$norm"
        }

        private fun cacheKey(track: TrackEntity): String = sha1(coverKey(track))

        internal fun sha1(text: String): String {
            sha1Cache.get(text)?.let { return it }
            val digest = MessageDigest.getInstance("SHA-1").digest(text.toByteArray())
            val out = CharArray(digest.size * 2)
            for (i in digest.indices) {
                val b = digest[i].toInt() and 0xFF
                out[i * 2] = HEX_CHARS[b ushr 4]
                out[i * 2 + 1] = HEX_CHARS[b and 0x0F]
            }
            val hex = String(out)
            sha1Cache.put(text, hex)
            return hex
        }

        private fun decodeScaled(bytes: ByteArray, size: Int): Bitmap? {
            val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
            BitmapFactory.decodeByteArray(bytes, 0, bytes.size, bounds)
            if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null
            var sample = 1
            while (bounds.outWidth / (sample * 2) >= size && bounds.outHeight / (sample * 2) >= size) sample *= 2
            val decoded = BitmapFactory.decodeByteArray(bytes, 0, bytes.size, BitmapFactory.Options().apply { inSampleSize = sample })
                ?: return null
            val scale = size.toFloat() / maxOf(decoded.width, decoded.height)
            return if (scale < 1f) {
                decoded.scale((decoded.width * scale).toInt().coerceAtLeast(1), (decoded.height * scale).toInt().coerceAtLeast(1))
            } else {
                decoded
            }
        }

        /** 不大于 [MAX_SAVED_PX] 的 JPEG 原样保存；其他格式或过大的图片重新编码。不是图片时返回 null。 */
        fun toJpeg(bytes: ByteArray): ByteArray? {
            val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
            BitmapFactory.decodeByteArray(bytes, 0, bytes.size, bounds)
            if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null
            if (bounds.outMimeType == "image/jpeg" && maxOf(bounds.outWidth, bounds.outHeight) <= MAX_SAVED_PX) return bytes
            val bitmap = decodeScaled(bytes, MAX_SAVED_PX) ?: return null
            return ByteArrayOutputStream().use { out ->
                bitmap.compress(Bitmap.CompressFormat.JPEG, 92, out)
                out.toByteArray()
            }
        }
    }
}
