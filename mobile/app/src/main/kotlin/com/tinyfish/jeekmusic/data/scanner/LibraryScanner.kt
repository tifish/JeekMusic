package com.tinyfish.jeekmusic.data.scanner

import android.os.Process
import android.util.Log
import androidx.room.withTransaction
import com.tinyfish.jeekmusic.analysis.AnalysisScheduler
import com.tinyfish.jeekmusic.data.cover.CoverStore
import com.tinyfish.jeekmusic.data.online.OnlineFetchScheduler
import com.tinyfish.jeekmusic.data.db.ArtistDao
import com.tinyfish.jeekmusic.data.db.ArtistEntity
import com.tinyfish.jeekmusic.data.db.FolderDao
import com.tinyfish.jeekmusic.data.db.JeekDatabase
import com.tinyfish.jeekmusic.data.db.LibraryFolderEntity
import com.tinyfish.jeekmusic.data.db.TrackArtistEntity
import com.tinyfish.jeekmusic.data.db.TrackDao
import com.tinyfish.jeekmusic.data.db.UNKNOWN_ARTIST_KEY
import com.tinyfish.jeekmusic.data.library.DocumentTree
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import com.tinyfish.jeekmusic.di.ApplicationScope
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.async
import kotlinx.coroutines.asCoroutineDispatcher
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.util.Collections
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicInteger
import javax.inject.Inject
import javax.inject.Singleton

sealed interface ScanState {
    data object Idle : ScanState
    data class Running(val done: Int, val total: Int) : ScanState
}

data class ScanResult(val added: Int, val updated: Int, val removed: Int, val unsupported: Int, val elapsedMs: Long)

/**
 * 曲库扫描（docs/design.md §4.2）。同一时间只有一个扫描任务，扫描期间的新请求会合并成一次后续扫描。
 */
@Singleton
class LibraryScanner @Inject constructor(
    private val db: JeekDatabase,
    private val folderDao: FolderDao,
    private val trackDao: TrackDao,
    private val artistDao: ArtistDao,
    private val mediaStore: MediaStoreSource,
    private val documentTree: DocumentTree,
    private val uriResolver: AudioUriResolver,
    private val tagReader: TagReader,
    private val cueResolver: CueResolver,
    private val analysisScheduler: dagger.Lazy<AnalysisScheduler>,
    private val onlineFetch: dagger.Lazy<OnlineFetchScheduler>,
    private val coverStore: dagger.Lazy<CoverStore>,
    private val settings: SettingsRepository,
    private val lan: com.tinyfish.jeekmusic.data.sync.LanSyncStore,
    @param:ApplicationScope private val scope: CoroutineScope,
) {
    private val _state = MutableStateFlow<ScanState>(ScanState.Idle)
    val state: StateFlow<ScanState> = _state.asStateFlow()

    /** 有扫描正在进行或排队（恢复备份要等扫描完成）。 */
    private val _busy = MutableStateFlow(false)
    val busy: StateFlow<Boolean> = _busy.asStateFlow()

    private val _lastResult = MutableStateFlow<ScanResult?>(null)
    val lastResult: StateFlow<ScanResult?> = _lastResult.asStateFlow()

    private val mutex = Mutex()
    private val requestLock = Any()
    private var running = false
    private var pending: Boolean? = null // null = 无；true/false = 有待执行的全量/增量请求
    private var pendingRecheckCue = false
    @Volatile private var urlAdSanitized = false

    /** 后台优先级的 4 线程池，不和 UI、播放抢 CPU。 */
    private val dispatcher = Executors.newFixedThreadPool(PARALLELISM) { runnable ->
        Thread({
            Process.setThreadPriority(Process.THREAD_PRIORITY_BACKGROUND)
            runnable.run()
        }, "scanner").apply { isDaemon = true }
    }.asCoroutineDispatcher()

    private val sortKeys by lazy { SortKeys.android() }

    /**
     * @param full 重新读取所有文件的标签（"重建曲库"）
     * @param recheckCue 对没有变化的整轨候选文件也重新检测 CUE（"重新扫描"）：新增或修改 .cue 不会触发 MediaStore 音频变化
     */
    fun requestScan(full: Boolean = false, recheckCue: Boolean = false) {
        synchronized(requestLock) {
            if (running) {
                pending = (pending ?: false) || full
                pendingRecheckCue = pendingRecheckCue || recheckCue
                return
            }
            running = true
            _busy.value = true
        }
        scope.launch(dispatcher) {
            var next: Boolean? = full
            var cue = recheckCue
            while (next != null) {
                runCatching { scan(next, cue) }.onFailure { Log.e(TAG, "scan failed", it) }
                cue = synchronized(requestLock) { pendingRecheckCue.also { pendingRecheckCue = false } }
                next = synchronized(requestLock) {
                    pending.also {
                        pending = null
                        if (it == null) {
                            running = false
                            _busy.value = false
                        }
                    }
                }
            }
        }
    }

    /** Re-read the committed file even when its size and timestamp did not change. */
    suspend fun refreshEditedTags(id: Long, fileKey: String, uri: android.net.Uri) = mutex.withLock {
        val config = settings.current().scan
        val tags = checkNotNull(tagReader.read(uri, config.legacyCharset))
        val updatedEntity = db.withTransaction {
            val track = checkNotNull(trackDao.byId(id))
            check(track.trackKey == fileKey && track.cueTrackNo == null)
            val audio = MediaStoreAudio(
                track.mediaStoreId, track.volumeName, track.relativePath, track.fileName, track.dateModified,
                track.size, track.durationMs, track.mimeType, track.bitrate?.times(1000), track.modifiedNanos,
            )
            val built = TrackFactory(config).build(audio, track.folderId, tags, id)
            trackDao.update(listOf(built.entity))
            writeArtistLinks(listOf(id to built.artists))
            artistDao.deleteOrphans()
            artistDao.updateTrackCounts()
            built.entity
        }
        coverStore.get().invalidateTracks(updated = listOf(updatedEntity), added = emptyList())
    }

    suspend fun refreshFiles(fileKeys: Set<String>): ScanResult = scan(full = true, recheckCue = true, onlyFiles = fileKeys)

    suspend fun scan(full: Boolean, recheckCue: Boolean = false, onlyFiles: Set<String>? = null): ScanResult = mutex.withLock {
        if(onlyFiles==null && (full || recheckCue)) mediaStore.requestFileRefresh()
        val start = System.currentTimeMillis()
        val config = settings.current().scan
        val factory = TrackFactory(config)
        val committing = lan.pendingFileKeys()

        // 1-3. 查询 MediaStore 并补充扫描 MediaStore 未索引的受支持格式（如 .ape / .wv / .tak / .mpc）
        val folders = folderDao.all()
        uriResolver.updateFolders(folders)
        val found = LinkedHashMap<String, Pair<MediaStoreAudio, LibraryFolderEntity>>()
        var unsupported = 0
        for (folder in folders) {
            if (onlyFiles != null && onlyFiles.none { it.startsWith("${folder.volumeName}:${folder.relativePath}", ignoreCase = true) }) continue
            val knownLower = HashSet<String>()
            for (audio in mediaStore.query(folder.volumeName, folder.relativePath)) {
                knownLower += audio.fileKey.lowercase(java.util.Locale.ROOT)
                if (audio.fileKey in committing) continue
                if (onlyFiles != null && audio.fileKey !in onlyFiles) continue
                if (SupportedFormats.isSupported(audio.fileName)) found[audio.fileKey] = audio to folder else unsupported++
            }
            for (audio in documentTree.scanMissingAudioFiles(folder, knownLower, onlyFiles)) {
                if (audio.fileKey in committing) continue
                if (onlyFiles != null && audio.fileKey !in onlyFiles) continue
                if (audio.fileKey !in found) found[audio.fileKey] = audio to folder
            }
        }

        // 4. 与库中记录比对
        val existing = trackDao.signatures().filter { it.fileKey !in committing && (onlyFiles == null || it.fileKey in onlyFiles) }.groupBy { it.fileKey }
        val removedIds = existing.filterKeys { it !in found }.values.flatten().map { it.id }
        // Backfill upgraded libraries without re-reading tags, changing IDs or retraining.
        val precisionUpdates = found.values.mapNotNull { (audio, _) ->
            audio.takeIf { existing[audio.fileKey]?.any { it.modifiedNanos != audio.modifiedNanos } == true }
        }
        val mediaIdUpdates = found.values.mapNotNull { (audio, _) ->
            audio.takeIf { existing[audio.fileKey]?.any { it.mediaStoreId != audio.mediaStoreId } == true }
        }
        if (precisionUpdates.isNotEmpty() || mediaIdUpdates.isNotEmpty()) {
            db.withTransaction {
                for (audio in precisionUpdates) {
                    trackDao.updateModifiedPrecision(audio.fileKey, audio.dateModified, audio.size, audio.modifiedNanos)
                }
                for (audio in mediaIdUpdates) {
                    trackDao.updateMediaStoreId(audio.fileKey, audio.mediaStoreId)
                }
            }
        }
        val toParse = found.values.filter { (audio, _) ->
            val old = existing[audio.fileKey]?.firstOrNull()
            full || old == null || old.dateModified != audio.dateModified || old.size != audio.size ||
                (recheckCue && cueResolver.isCandidate(audio))
        }
        val directoryCache = ConcurrentHashMap<String, List<DocumentTree.Child>>()
        val staleIds = Collections.synchronizedList(mutableListOf<Long>())

        if (toParse.isNotEmpty()) _state.value = ScanState.Running(0, toParse.size)
        val done = AtomicInteger()
        var added = 0
        var updated = 0

        try {
            // 5-7. 分批解析和写入；整轨文件可能展开成多条 CUE 虚拟歌曲；每批提交后立即分批失效受影响封面
            for (chunk in toParse.chunked(BATCH_SIZE)) {
                val built = coroutineScope {
                    chunk.map { (audio, folder) ->
                        async {
                            val tags = tagReader.read(uriResolver.resolve(audio, folder), config.legacyCharset, audio.fileName)
                            val old = existing[audio.fileKey].orEmpty()
                            val idsByKey = old.associate { it.trackKey to it.id }
                            val explicitCues = lan.cues(audio.fileKey)
                            val cue = if (tags?.cueSheet != null || cueResolver.isCandidate(audio, tags?.durationMs) || explicitCues.isNotEmpty()) {
                                runCatching { cueResolver.resolve(folder, audio, tags?.cueSheet, directoryCache, explicitCues, tags?.durationMs) }
                                    .onFailure { Log.w(TAG, "CUE resolve failed for ${audio.fileKey}", it) }
                                    .getOrNull()
                            } else {
                                null
                            }
                            val tracks = if (cue != null) {
                                factory.buildCue(audio, folder.id, tags, cue, idsByKey)
                            } else {
                                listOf(factory.build(audio, folder.id, tags, idsByKey[audio.fileKey] ?: 0))
                            }
                            // 原来的虚拟歌曲在新结果中不存在了（比如删掉了 .cue），要删除
                            val keys = tracks.map { it.entity.trackKey }.toSet()
                            old.filter { it.trackKey !in keys }.forEach { staleIds += it.id }
                            _state.value = ScanState.Running(done.incrementAndGet(), toParse.size)
                            tracks
                        }
                    }.awaitAll().flatten()
                }
                var batchUpdated = emptyList<com.tinyfish.jeekmusic.data.db.TrackEntity>()
                var batchAdded = emptyList<com.tinyfish.jeekmusic.data.db.TrackEntity>()
                db.withTransaction {
                    val (updates, inserts) = built.partition { it.entity.id != 0L }
                    val updatedEntities = updates.map { it.entity }
                    trackDao.update(updatedEntities)
                    val insertedIds = trackDao.insert(inserts.map { it.entity })
                    val withIds = updates.map { it.entity.id to it.artists } +
                        inserts.mapIndexed { i, b -> insertedIds[i] to b.artists }
                    writeArtistLinks(withIds)
                    batchUpdated = updatedEntities
                    batchAdded = inserts.mapIndexed { i, b -> b.entity.copy(id = insertedIds[i]) }
                    added += inserts.size
                    updated += updates.size
                }
                if (batchUpdated.isNotEmpty() || batchAdded.isNotEmpty()) {
                    coverStore.get().invalidateTracks(batchUpdated, batchAdded)
                }
            }

            // 自动清洗已有曲库中未重读文件但命中网址/广告标签的曲目，无需手动全量重建。
            if (onlyFiles == null && !urlAdSanitized) {
                val parsedKeys = toParse.mapTo(HashSet()) { it.first.fileKey }
                val removedSet = removedIds.toHashSet()
                val staleSet = staleIds.toHashSet()
                val dirtyExisting = trackDao.all().filter { t ->
                    t.fileKey !in parsedKeys &&
                        t.id !in removedSet &&
                        t.id !in staleSet &&
                        (TagSanitizer.needsSanitize(t.title, t.album, t.albumArtist, t.artistDisplay) ||
                            (TagSanitizer.isUrlAdTag(t.titleTag) && t.title == t.titleTag))
                }
                if (dirtyExisting.isNotEmpty()) {
                    val rebuilt = dirtyExisting.map(factory::rebuild)
                    rebuilt.chunked(BATCH_SIZE).forEach { chunk ->
                        val entities = chunk.map { it.entity }
                        db.withTransaction {
                            trackDao.update(entities)
                            writeArtistLinks(chunk.map { it.entity.id to it.artists })
                        }
                        coverStore.get().invalidateTracks(entities, emptyList())
                        updated += entities.size
                    }
                }
                urlAdSanitized = true
            }

            // 无增删改时跳过空清理事务，避免每次无变化增量扫描误写 artist 表并触发全页 Room 失效重查。
            val deferred = lan.pendingFileKeys()
            val protectedIds = if (deferred.isEmpty()) emptySet()
            else existing.filterKeys { it in deferred }.values.flatten().mapTo(HashSet()) { it.id }
            val toDelete = (removedIds + staleIds).filterNot { it in protectedIds }
            if (added > 0 || updated > 0 || toDelete.isNotEmpty()) {
                db.withTransaction {
                    toDelete.chunked(BATCH_SIZE).forEach { trackDao.delete(it) }
                    artistDao.deleteOrphans()
                    artistDao.updateTrackCounts()
                }
                if (toDelete.isNotEmpty()) {
                    coverStore.get().invalidateRemovedTrackIds(toDelete)
                }
            }
            if (onlyFiles == null) settings.setUnsupportedFileCount(unsupported)

            val result = ScanResult(added, updated, removedIds.size, unsupported, System.currentTimeMillis() - start)
            if (added + updated > 0) {
                analysisScheduler.get().schedule()
                onlineFetch.get().scheduleAuto()
            }
            Log.i(TAG, "scan(full=$full) $result")
            _lastResult.value = result
            result
        } finally {
            _state.value = ScanState.Idle
        }
    }

    /** 修改艺术家拆分或文件名推断设置后，用库里已存的字段重新计算，不重新解析文件。 */
    suspend fun rebuildArtists() = mutex.withLock {
        val factory = TrackFactory(settings.current().scan)
        val rebuilt = trackDao.all().map(factory::rebuild)
        db.withTransaction {
            artistDao.deleteAllLinks()
            rebuilt.chunked(BATCH_SIZE).forEach { chunk ->
                trackDao.update(chunk.map { it.entity })
                writeArtistLinks(chunk.map { it.entity.id to it.artists })
            }
            artistDao.deleteOrphans()
            artistDao.updateTrackCounts()
        }
        coverStore.get().invalidateTrackKeys()
    }

    private suspend fun writeArtistLinks(tracks: List<Pair<Long, List<String>>>) {
        if (tracks.isEmpty()) return
        val namesByKey = LinkedHashMap<String, String>()
        for ((_, artists) in tracks) {
            if (artists.isEmpty()) namesByKey.putIfAbsent(UNKNOWN_ARTIST_KEY, "")
            for (name in artists) namesByKey.putIfAbsent(ArtistSplitter.nameKey(name), name)
        }
        val keys = namesByKey.keys.toList()
        val known = keys.chunked(BATCH_SIZE).flatMap { artistDao.byNameKeys(it) }.associateBy { it.nameKey }
        val missing = keys.filter { it !in known }.map { key ->
            val name = namesByKey.getValue(key)
            val sortKey = if (key == UNKNOWN_ARTIST_KEY) "￿" else sortKeys.sortKey(name)
            ArtistEntity(name = name, nameKey = key, sortKey = sortKey, indexLetter = if (key == UNKNOWN_ARTIST_KEY) "#" else sortKeys.indexLetter(sortKey))
        }
        artistDao.insert(missing)
        val ids = keys.chunked(BATCH_SIZE).flatMap { artistDao.byNameKeys(it) }.associate { it.nameKey to it.id }

        artistDao.deleteLinks(tracks.map { it.first })
        artistDao.insertLinks(
            tracks.flatMap { (trackId, artists) ->
                val artistKeys = if (artists.isEmpty()) listOf(UNKNOWN_ARTIST_KEY) else artists.map(ArtistSplitter::nameKey)
                artistKeys.distinct().map { TrackArtistEntity(trackId, ids.getValue(it)) }
            },
        )
    }

    private companion object {
        const val TAG = "LibraryScanner"
        const val PARALLELISM = 4
        const val BATCH_SIZE = 500
    }
}
