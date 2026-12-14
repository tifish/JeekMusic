package com.tinyfish.jeekmusic.ui.folders

import android.net.Uri
import android.util.LruCache
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.room.InvalidationTracker
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.cover.CoverStore
import com.tinyfish.jeekmusic.data.cover.FolderChoice
import com.tinyfish.jeekmusic.data.cover.FolderCoverStore
import com.tinyfish.jeekmusic.data.db.JeekDatabase
import com.tinyfish.jeekmusic.data.db.TrackDao
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.library.PathPrefixRange
import com.tinyfish.jeekmusic.di.ApplicationScope
import com.tinyfish.jeekmusic.playback.ArtworkVersions
import com.tinyfish.jeekmusic.playback.MediaItemMapper
import com.tinyfish.jeekmusic.ui.navigation.MessageBus
import com.tinyfish.jeekmusic.ui.navigation.UiMessage
import dagger.hilt.android.lifecycle.HiltViewModel
import java.io.IOException
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean
import javax.inject.Inject
import javax.inject.Singleton
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.async
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.flowOn
import kotlinx.coroutines.flow.mapLatest
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit

internal data class FolderCovers(
    val tracks: List<TrackEntity>,
    val choice: String?,
    val image: Uri?,
    val versions: Map<Long, Int>,
    val fallback: Uri?,
)

// 目录路径末尾有 /，按路径排序时父目录在子目录之前。先放手选歌曲，再按专辑去重。
internal fun folderCoverCandidates(songs: List<TrackEntity>, path: String, choice: String?): List<TrackEntity> {
    val ordered = songs.filter { it.relativePath.startsWith(path) }
        .sortedWith(compareBy<TrackEntity> { it.relativePath }
            .thenBy(String.CASE_INSENSITIVE_ORDER) { it.fileName }.thenBy { it.trackKey })
    val selected = ordered.find { it.trackKey == choice }
    return (listOfNotNull(selected) + ordered).distinctBy { it.albumKey ?: it.trackKey }
}

/**
 * 进程级文件夹封面解析与缓存：
 * - 普通列表展示时不再为每个可见子文件夹做全子树 SELECT *，而是优先走自定义图/主键点查/同步预览图，
 *   最后按索引分页（先取 16 首，命中即停）挑选第一首有封面的歌；
 * - 结果跨页面共享缓存，切换子文件夹、返回上级、重复进入同一文件夹时 0ms 直接命中；
 * - 监听 track / library_folder 表失效、文件夹选择变更与 ArtworkVersions 变更，保证准确性。
 */
@OptIn(ExperimentalCoroutinesApi::class)
@Singleton
internal class FolderCoverResolver @Inject constructor(
    private val db: JeekDatabase,
    private val choices: FolderCoverStore,
    private val tracks: TrackDao,
    private val covers: CoverStore,
    @param:ApplicationScope private val appScope: CoroutineScope,
) {
    private data class CoverKey(val folderId: Long, val path: String)
    private data class ResolveKey(val folderId: Long, val path: String, val choice: FolderChoice, val generation: Long)
    private data class Resolved(val uri: Uri?, val trackId: Long?)
    private data class CachedEntry(
        val choice: FolderChoice,
        val generation: Long,
        val uri: Uri?,
        val trackId: Long?,
        val trackVersion: Int,
        val emptyVersions: Map<Long, Int>?,
    ) {
        fun matches(choice: FolderChoice, generation: Long, versions: Map<Long, Int>): Boolean {
            if (this.choice != choice || this.generation != generation) return false
            if (trackId != null) return (versions[trackId] ?: 0) == trackVersion
            if (emptyVersions != null) return emptyVersions == versions
            return true
        }
    }

    private val cache = LruCache<CoverKey, CachedEntry>(256)
    private val inFlight = ConcurrentHashMap<ResolveKey, Deferred<Resolved>>()
    private val libraryGeneration = MutableStateFlow(0L)
    private val cacheReady = AtomicBoolean(false)
    private val autoSlots = Semaphore(2)
    private val checkSlots = Semaphore(4)

    init {
        appScope.launch(Dispatchers.IO) {
            db.invalidationTracker.addObserver(
                object : InvalidationTracker.Observer(arrayOf("track", "library_folder")) {
                    override fun onInvalidated(tables: Set<String>) {
                        if ("library_folder" in tables) choices.invalidateFolderCache()
                        cache.evictAll()
                        libraryGeneration.update { it + 1 }
                    }
                },
            )
            cacheReady.set(true)
        }
    }

    fun peek(id: Long, path: String): Uri? {
        if (!cacheReady.get()) return null
        val entry = cache.get(CoverKey(id, path)) ?: return null
        return if (entry.generation == libraryGeneration.value) entry.uri else null
    }

    fun observeCover(id: Long, path: String): Flow<Uri?> {
        val key = CoverKey(id, path)
        return combine(choices.observe(id, path), libraryGeneration, ArtworkVersions.versions) { choice, gen, versions ->
            Triple(choice, gen, versions)
        }.mapLatest { (choice, gen, versions) ->
            cache.get(key)?.takeIf { it.matches(choice, gen, versions) }?.let { return@mapLatest it.uri }
            val resolved = resolveDeduplicated(id, path, choice, gen)
            if (cacheReady.get() && libraryGeneration.value == gen) {
                val trackId = resolved.trackId
                val entry = CachedEntry(
                    choice = choice,
                    generation = gen,
                    uri = resolved.uri,
                    trackId = trackId,
                    trackVersion = trackId?.let { versions[it] ?: 0 } ?: 0,
                    emptyVersions = if (trackId == null && choice.image == null && choice.fallback == null) versions else null,
                )
                cache.put(key, entry)
            }
            resolved.uri
        }.distinctUntilChanged().flowOn(Dispatchers.IO)
    }

    private suspend fun resolveDeduplicated(id: Long, path: String, choice: FolderChoice, generation: Long): Resolved {
        choice.image?.let { return Resolved(it, null) }
        val rKey = ResolveKey(id, path, choice, generation)
        val created = appScope.async(Dispatchers.IO, start = CoroutineStart.LAZY) {
            resolveCover(id, path, choice)
        }
        val deferred = inFlight.putIfAbsent(rKey, created) ?: created.also { job ->
            job.invokeOnCompletion { inFlight.remove(rKey, job) }
            job.start()
        }
        if (deferred !== created) created.cancel()
        return deferred.await()
    }

    private suspend fun resolveCover(id: Long, path: String, choice: FolderChoice): Resolved {
        choice.image?.let { return Resolved(it, null) }
        val selectedKey = choice.value?.takeIf { it != "shared-image" && !it.startsWith("image:") }
        if (selectedKey != null) {
            val selected = tracks.byTrackKey(selectedKey)
            if (selected != null && selected.folderId == id && selected.relativePath.startsWith(path) && available(selected)) {
                return Resolved(MediaItemMapper.artworkUri(selected.id), selected.id)
            }
        }
        choice.fallback?.let { return Resolved(it, null) }
        return autoSlots.withPermit {
            val upper = PathPrefixRange.upperBound(path)
            val seenAlbums = HashSet<String>()
            var offset = 0
            var pageSize = INITIAL_PAGE_SIZE
            while (true) {
                val batch = if (upper == null) {
                    tracks.coverCandidatesAll(id, pageSize, offset)
                } else {
                    tracks.coverCandidatesInRange(id, path, upper, pageSize, offset)
                }
                if (batch.isEmpty()) return@withPermit Resolved(null, null)
                for (track in batch) {
                    if (!seenAlbums.add(track.albumKey ?: track.trackKey)) continue
                    if (available(track)) return@withPermit Resolved(MediaItemMapper.artworkUri(track.id), track.id)
                }
                if (batch.size < pageSize) return@withPermit Resolved(null, null)
                offset += batch.size
                pageSize = NEXT_PAGE_SIZE
            }
            @Suppress("UNREACHABLE_CODE")
            Resolved(null, null)
        }
    }

    suspend fun available(track: TrackEntity) = checkSlots.withPermit {
        try {
            covers.hasCover(track)
        } catch (_: IOException) {
            false
        } catch (_: SecurityException) {
            false
        }
    }

    companion object {
        private const val INITIAL_PAGE_SIZE = 16
        private const val NEXT_PAGE_SIZE = 64
    }
}

@HiltViewModel
internal class FolderCoverViewModel @Inject constructor(
    private val choices: FolderCoverStore,
    private val tracks: TrackDao,
    private val resolver: FolderCoverResolver,
    private val messages: MessageBus,
) : ViewModel() {

    fun peekCover(id: Long, path: String): Uri? = resolver.peek(id, path)

    fun cover(id: Long, path: String): Flow<Uri?> = resolver.observeCover(id, path)

    // 仅在点击封面打开选择对话框时订阅，加载该目录完整去重候选；走范围索引避免 LIKE 全表扫描。
    fun candidates(id: Long, path: String): Flow<FolderCovers> {
        val upper = PathPrefixRange.upperBound(path)
        val underFlow = if (upper == null) tracks.observeAllInFolder(id) else tracks.observeInRange(id, path, upper)
        return combine(
            underFlow.distinctUntilChanged(),
            choices.observe(id, path),
        ) { all, choice ->
            FolderCovers(folderCoverCandidates(all, path, choice.value), choice.value, choice.image, emptyMap(), choice.fallback)
        }.combine(ArtworkVersions.versions) { options, versions ->
            options.copy(versions = if (versions.isEmpty()) emptyMap() else buildMap {
                for (track in options.tracks) versions[track.id]?.let { put(track.id, it) }
            })
        }.distinctUntilChanged().flowOn(Dispatchers.Default)
    }

    suspend fun available(track: TrackEntity) = resolver.available(track)

    fun select(id: Long, path: String, track: TrackEntity? = null, image: Uri? = null) = viewModelScope.launch(Dispatchers.IO) {
        try {
            if (track != null && !available(track)) {
                messages.post(UiMessage(R.string.artist_cover_missing))
                return@launch
            }
            choices.select(id, path, track?.trackKey, image)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            android.util.Log.w("FolderCover", "Cannot update folder cover", e)
            messages.post(UiMessage(R.string.folder_cover_failed))
        }
    }
}
