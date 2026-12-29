package com.tinyfish.jeekmusic.data.library

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.storage.StorageManager
import android.provider.DocumentsContract
import android.util.LruCache
import androidx.room.InvalidationTracker
import androidx.room.withTransaction
import com.tinyfish.jeekmusic.data.db.ArtistDao
import com.tinyfish.jeekmusic.data.db.ArtistEntity
import com.tinyfish.jeekmusic.data.db.DirectoryCount
import com.tinyfish.jeekmusic.data.db.FolderDao
import com.tinyfish.jeekmusic.data.db.FolderWithCount
import com.tinyfish.jeekmusic.data.db.JeekDatabase
import com.tinyfish.jeekmusic.data.db.LibraryFolderEntity
import com.tinyfish.jeekmusic.data.db.TrackDao
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.filter.SongOrder
import com.tinyfish.jeekmusic.data.filter.SongSorter
import com.tinyfish.jeekmusic.data.filter.TagFilterRepository
import com.tinyfish.jeekmusic.data.filter.filterByTags
import com.tinyfish.jeekmusic.data.scanner.LibraryScanner
import com.tinyfish.jeekmusic.data.scanner.SafPaths
import com.tinyfish.jeekmusic.data.scanner.VolumePath
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import com.tinyfish.jeekmusic.data.settings.SongSort
import com.tinyfish.jeekmusic.data.settings.TagFilter
import com.tinyfish.jeekmusic.di.ApplicationScope
import com.tinyfish.jeekmusic.util.MemoryTrimRegistry
import com.tinyfish.jeekmusic.util.NaturalOrderComparator
import com.tinyfish.jeekmusic.util.WeightedLruCache
import dagger.hilt.android.qualifiers.ApplicationContext
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.flatMapLatest
import kotlinx.coroutines.flow.flowOn
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong
import javax.inject.Inject
import javax.inject.Singleton

sealed interface AddFolderResult {
    data class Added(val folder: LibraryFolderEntity) : AddFolderResult
    /** 已经被某个音乐文件夹包含。 */
    data class AlreadyCovered(val by: LibraryFolderEntity) : AddFolderResult
    /** 新文件夹包含了已有的这些文件夹，需要用户确认是否替换（需求 L-3）。 */
    data class WouldReplace(val children: List<LibraryFolderEntity>) : AddFolderResult
    /** 不是本地存储上的文件夹（比如网盘），无法映射到 MediaStore。 */
    data object Unsupported : AddFolderResult
}

data class DirectoryContent(val folders: List<FolderNode>, val tracks: List<TrackEntity>)

@OptIn(ExperimentalCoroutinesApi::class)
@Singleton
class LibraryRepository @Inject constructor(
    @param:ApplicationContext private val context: Context,
    private val db: JeekDatabase,
    private val folderDao: FolderDao,
    private val trackDao: TrackDao,
    private val artistDao: ArtistDao,
    private val scanner: LibraryScanner,
    private val tagFilter: TagFilterRepository,
    private val sorter: SongSorter,
    private val settings: SettingsRepository,
    @param:ApplicationScope private val appScope: CoroutineScope,
    memoryTrimRegistry: MemoryTrimRegistry,
) {
    private sealed interface TrackListCacheKey {
        data class Directory(
            val folderId: Long,
            val path: String,
            val filter: TagFilter,
            val order: SongOrder,
        ) : TrackListCacheKey

        data class ArtistTracks(
            val nameKey: String,
            val filter: TagFilter,
            val order: SongOrder,
        ) : TrackListCacheKey
    }

    /** 按总 TrackEntity 条数共享限容（上限 4,000 条），避免多目录/多艺术家大列表驻留内存。 */
    private val trackListCache = WeightedLruCache<TrackListCacheKey, Any>(MAX_CACHED_TRACKS) { value ->
        when (value) {
            is DirectoryContent -> value.tracks.size.coerceAtLeast(1)
            is List<*> -> value.size.coerceAtLeast(1)
            else -> 1
        }
    }
    private val artistCache = LruCache<String, ArtistEntity>(64)
    private val dbGeneration = AtomicLong(0L)
    private val cacheReady = AtomicBoolean(false)

    init {
        memoryTrimRegistry.register { clearCaches() }
        // 异步注册表失效监听，避免构造阶段在主线程等待数据库打开锁；就绪前不写缓存，保证绝无陈旧数据。
        appScope.launch(Dispatchers.IO) {
            db.invalidationTracker.addObserver(
                object : InvalidationTracker.Observer(
                    arrayOf("track", "track_tag", "track_language", "library_folder", "artist", "track_artist"),
                ) {
                    override fun onInvalidated(tables: Set<String>) {
                        dbGeneration.incrementAndGet()
                        trackListCache.evictAll()
                        if ("artist" in tables || "track_artist" in tables || "track" in tables) {
                            artistCache.evictAll()
                        }
                    }
                },
            )
            cacheReady.set(true)
        }
    }

    /** 系统退后台或内存紧张时清空可重建的曲目/目录/艺术家缓存。 */
    fun clearCaches() {
        trackListCache.evictAll()
        artistCache.evictAll()
    }

    /** 根级音乐文件夹；歌曲数只算符合筛选的（需求 M-6），文件夹本身总是显示。 */
    val folders: Flow<List<FolderWithCount>> = tagFilter.allowedKeys.flatMapLatest { allowed ->
        if (allowed == null) {
            folderDao.observeWithTrackCounts()
        } else {
            combine(folderDao.observeAll(), trackDao.observeFolderKeys()) { folders, tracks ->
                val counts = tracks.filterByTags(allowed) { it.trackKey }.groupingBy { it.folderId }.eachCount()
                folders.map { FolderWithCount(it, counts[it.id] ?: 0) }
            }
        }
    }.distinctUntilChanged().flowOn(Dispatchers.Default)

    val artists: Flow<List<ArtistEntity>> = tagFilter.allowedKeys.flatMapLatest { allowed ->
        if (allowed == null) {
            artistDao.observeAll()
        } else {
            combine(artistDao.observeAll(), artistDao.observeLinks()) { artists, links ->
                val counts = links.filter { it.trackKey in allowed }.groupingBy { it.artistId }.eachCount()
                artists.mapNotNull { a -> counts[a.id]?.let { a.copy(trackCount = it) } }
            }
        }
    }.distinctUntilChanged().flowOn(Dispatchers.Default)

    val trackCount: Flow<Int> = trackDao.observeCount()

    suspend fun addFolder(treeUri: Uri, replaceChildren: Boolean = false): AddFolderResult {
        val documentId = DocumentsContract.getTreeDocumentId(treeUri)
        val path = SafPaths.fromTreeDocumentId(documentId) ?: return AddFolderResult.Unsupported
        val existing = folderDao.all().filter { it.volumeName == path.volumeName }

        existing.firstOrNull { path.relativePath.startsWith(it.relativePath) }?.let {
            return AddFolderResult.AlreadyCovered(it)
        }
        val children = existing.filter { it.relativePath.startsWith(path.relativePath) }
        if (children.isNotEmpty() && !replaceChildren) return AddFolderResult.WouldReplace(children)

        context.contentResolver.takePersistableUriPermission(
            treeUri,
            Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION,
        )
        val folder = LibraryFolderEntity(
            treeUri = treeUri.toString(),
            treeDocumentId = documentId,
            volumeName = path.volumeName,
            relativePath = path.relativePath,
            displayName = displayName(path),
            addedAt = System.currentTimeMillis(),
        )
        val id = db.withTransaction {
            if (children.isNotEmpty()) folderDao.delete(children.map { it.id })
            folderDao.insert(folder)
        }
        children.forEach { releasePermission(it) }
        scanner.requestScan()
        return AddFolderResult.Added(folder.copy(id = id))
    }

    /** The durable parent grant was taken by the SAF picker; register just the managed child. */
    suspend fun registerSyncDestination(folder: LibraryFolderEntity) {
        val existing = folderDao.all().filter { it.volumeName == folder.volumeName }
        if (existing.any { folder.relativePath.startsWith(it.relativePath) }) return
        require(existing.none { it.relativePath.startsWith(folder.relativePath) }) { "Sync destination contains an existing library root" }
        folderDao.insert(folder)
    }

    suspend fun removeFolder(folder: LibraryFolderEntity) {
        db.withTransaction {
            folderDao.delete(listOf(folder.id))
            artistDao.deleteOrphans()
            artistDao.updateTrackCounts()
        }
        releasePermission(folder)
    }

    /** 命中最近打开过的同目录且筛选/排序/曲库均未变化时，供界面首帧直接展示，避免白屏闪烁。 */
    fun cachedDirectory(folderId: Long, path: String): DirectoryContent? {
        if (!cacheReady.get()) return null
        val current = settings.latest ?: return null
        val key = TrackListCacheKey.Directory(folderId, path, current.tagFilter, SongOrder(current.songSort, current.sortReversed))
        return trackListCache.get(key) as? DirectoryContent
    }

    fun directory(folderId: Long, path: String): Flow<DirectoryContent> {
        val upper = PathPrefixRange.upperBound(path)
        // 筛选时没有符合歌曲的子文件夹不显示；未筛选时走 (folder_id, relative_path) 覆盖索引聚合，不再全量拉取子树 TrackEntity。
        val countsFlow: Flow<List<DirectoryCount>> = tagFilter.allowedKeys.flatMapLatest { allowed ->
            if (allowed == null) {
                if (upper == null) trackDao.observeAllDirectoryCounts(folderId)
                else trackDao.observeDirectoryCountsInRange(folderId, path, upper)
            } else {
                val pathKeys = if (upper == null) trackDao.observeAllPathKeys(folderId)
                else trackDao.observePathKeysInRange(folderId, path, upper)
                pathKeys.map { rows ->
                    val byPath = HashMap<String, Int>()
                    for (row in rows) {
                        if (row.trackKey in allowed) {
                            byPath[row.relativePath] = (byPath[row.relativePath] ?: 0) + 1
                        }
                    }
                    byPath.entries.map { (p, count) -> DirectoryCount(p, count) }
                }
            }
        }
        val directTracksFlow: Flow<List<TrackEntity>> = combine(
            trackDao.observeInDirectory(folderId, path),
            tagFilter.allowedKeys,
        ) { direct, allowed ->
            direct.filterByTags(allowed) { it.trackKey }
        }
        return combine(countsFlow, directTracksFlow, tagFilter.filter, sorter.order) { counts, tracks, filter, sort ->
            val gen = dbGeneration.get()
            val content = DirectoryContent(
                folders = FolderTree.children(path, counts, sorter::key),
                tracks = sortDirectoryTracks(tracks, sort),
            )
            if (cacheReady.get() && dbGeneration.get() == gen) {
                trackListCache.put(TrackListCacheKey.Directory(folderId, path, filter, sort), content)
            }
            content
        }.distinctUntilChanged().flowOn(Dispatchers.Default)
    }

    /** 仅当前目录直属歌曲（不含子目录统计），供播放队列跟随当前目录使用。 */
    fun directoryTracks(folderId: Long, path: String): Flow<List<TrackEntity>> =
        combine(trackDao.observeInDirectory(folderId, path), tagFilter.allowedKeys, tagFilter.filter, sorter.order) { direct, allowed, filter, sort ->
            if (cacheReady.get()) {
                (trackListCache.get(TrackListCacheKey.Directory(folderId, path, filter, sort)) as? DirectoryContent)?.let { return@combine it.tracks }
            }
            sortDirectoryTracks(direct.filterByTags(allowed) { it.trackKey }, sort)
        }.distinctUntilChanged().flowOn(Dispatchers.Default)

    private fun sortDirectoryTracks(tracks: List<TrackEntity>, sort: SongOrder): List<TrackEntity> =
        // 按文件名时 CUE 虚拟歌曲排在同目录普通歌曲的后面，按音轨号排序
        sorter.sortedDirectory(tracks, sort)

    /** 文件夹及其子文件夹中的全部歌曲（"播放全部（含子文件夹）"）；按文件名时先按所在目录、再按文件名。 */
    suspend fun tracksUnder(folderId: Long, path: String): List<TrackEntity> {
        val upper = PathPrefixRange.upperBound(path)
        val raw = if (upper == null) trackDao.allInFolder(folderId) else trackDao.inRange(folderId, path, upper)
        val tracks = raw.filterByTags(tagFilter.allowedKeys.first()) { it.trackKey }
        val sort = sorter.order.first()
        return if (sort.sort == SongSort.FILE_NAME) {
            val pathKeys = HashMap<String, String>()
            for (track in tracks) {
                pathKeys.getOrPut(track.relativePath) { sorter.key(track.relativePath) }
            }
            val dirComparator = compareBy<TrackEntity, String>(NaturalOrderComparator) { pathKeys.getValue(it.relativePath) }
                .let { if (sort.reversed) it.reversed() else it }
            tracks.sortedWith(dirComparator.then(sorter.comparator(sort)))
        } else {
            sorter.sorted(tracks, sort) { it }
        }
    }

    /** 命中最近打开过的艺术家元数据时，供界面首帧直接展示。 */
    fun cachedArtist(nameKey: String): ArtistEntity? = if (cacheReady.get()) artistCache.get(nameKey) else null

    /** 命中最近打开过的同艺术家且筛选/排序/曲库均未变化时，供界面首帧直接展示，避免切标签白屏。 */
    @Suppress("UNCHECKED_CAST")
    fun cachedArtistTracks(nameKey: String): List<TrackEntity>? {
        if (!cacheReady.get()) return null
        val current = settings.latest ?: return null
        val key = TrackListCacheKey.ArtistTracks(nameKey, current.tagFilter, SongOrder(current.songSort, current.sortReversed))
        return trackListCache.get(key) as? List<TrackEntity>
    }

    fun artist(nameKey: String): Flow<ArtistEntity?> = artistDao.observeByNameKey(nameKey).map { entity ->
        if (cacheReady.get()) {
            if (entity != null) artistCache.put(nameKey, entity) else artistCache.remove(nameKey)
        }
        entity
    }.distinctUntilChanged()

    /** 艺术家的全部歌曲，不分组，默认修改时间倒序（需求 A-6、U-8）。 */
    fun artistTracks(nameKey: String): Flow<List<TrackEntity>> =
        combine(trackDao.observeByArtist(nameKey), tagFilter.allowedKeys, tagFilter.filter, sorter.order) { tracks, allowed, filter, sort ->
            val gen = dbGeneration.get()
            val sorted = sorter.sorted(tracks.filterByTags(allowed) { it.trackKey }, sort) { it }
            if (cacheReady.get() && dbGeneration.get() == gen) {
                trackListCache.put(TrackListCacheKey.ArtistTracks(nameKey, filter, sort), sorted)
            }
            sorted
        }.distinctUntilChanged().flowOn(Dispatchers.Default)

    /** 专辑没有显式排序偏好时按碟号、音轨号，CUE 同源分轨按曲序。 */
    fun albumTracks(albumKey: String): Flow<List<TrackEntity>> =
        combine(trackDao.observeByAlbum(albumKey), tagFilter.allowedKeys, sorter.albumOrder) { tracks, allowed, sort ->
            sorter.albumOrdered(tracks.filterByTags(allowed) { it.trackKey }, sort)
        }.flowOn(Dispatchers.Default)

    suspend fun tracksByIds(ids: List<Long>): List<TrackEntity> {
        val byId = ids.chunked(500).flatMap { trackDao.byIds(it) }.associateBy { it.id }
        return ids.mapNotNull { byId[it] }
    }

    private fun displayName(path: VolumePath): String {
        val last = path.relativePath.trimEnd('/').substringAfterLast('/')
        if (last.isNotEmpty()) return last
        val storage = context.getSystemService(StorageManager::class.java)
        return storage.storageVolumes
            .firstOrNull { (it.mediaStoreVolumeName ?: "") == path.volumeName }
            ?.getDescription(context)
            ?: path.volumeName
    }

    private fun releasePermission(folder: LibraryFolderEntity) {
        runCatching {
            context.contentResolver.releasePersistableUriPermission(
                Uri.parse(folder.treeUri),
                Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION,
            )
        }
    }

    internal companion object {
        const val MAX_CACHED_TRACKS = 4_000
    }
}
