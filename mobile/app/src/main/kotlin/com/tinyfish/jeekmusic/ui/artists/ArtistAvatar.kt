package com.tinyfish.jeekmusic.ui.artists

import android.util.LruCache
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.listSaver
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.hilt.lifecycle.viewmodel.compose.hiltViewModel
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import androidx.room.InvalidationTracker
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.cover.CoverStore
import com.tinyfish.jeekmusic.data.db.ArtistEntity
import com.tinyfish.jeekmusic.data.db.JeekDatabase
import com.tinyfish.jeekmusic.data.db.SearchDao
import com.tinyfish.jeekmusic.data.db.TrackDao
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.sync.SyncService
import com.tinyfish.jeekmusic.di.ApplicationScope
import com.tinyfish.jeekmusic.playback.ArtworkVersions
import com.tinyfish.jeekmusic.playback.MediaItemMapper
import com.tinyfish.jeekmusic.ui.components.Artwork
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
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.flowOn
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.mapLatest
import kotlinx.coroutines.flow.shareIn
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit

internal data class ArtistCovers(val tracks: List<TrackEntity>, val choice: String?, val versions: List<Int?>)

internal fun artistCoverCandidates(songs: List<TrackEntity>, choice: String?, versions: Map<Long, Int>): ArtistCovers {
    val ordered = songs.sortedBy { it.id }
    val selected = ordered.find { it.trackKey == choice }
    val distinct = (listOfNotNull(selected) + ordered).distinctBy { it.albumKey ?: it.trackKey }
    return ArtistCovers(distinct, choice, distinct.map { versions[it.id] })
}

/**
 * 进程级艺术家头像封面解析与缓存：
 * - 列表展示时不再为每个可见艺术家常驻全量 observeByArtist(nameKey)，而是优先主键点查手选封面，
 *   再按索引分页（每次 16 首，命中即停）找到第一首有封面的歌；
 * - 结果在进程内共享 256 项 LRU 缓存，列表往返滚动、切回标签页时首帧直接命中不闪烁；
 * - 监听 track / track_artist / artist 表失效、用户手选变更与 ArtworkVersions 变更，保持一致性。
 */
@OptIn(ExperimentalCoroutinesApi::class)
@Singleton
internal class ArtistCoverResolver @Inject constructor(
    private val db: JeekDatabase,
    private val tracks: TrackDao,
    private val searchDao: SearchDao,
    private val sync: SyncService,
    private val covers: CoverStore,
    @param:ApplicationScope private val appScope: CoroutineScope,
) {
    private data class ResolveKey(val nameKey: String, val choice: String?, val generation: Long)
    private data class CachedEntry(
        val choice: String?,
        val generation: Long,
        val trackId: Long?,
        val trackVersion: Int,
        val emptyVersions: Map<Long, Int>?,
    ) {
        fun matches(choice: String?, generation: Long, versions: Map<Long, Int>): Boolean {
            if (this.choice != choice || this.generation != generation) return false
            if (trackId != null) return (versions[trackId] ?: 0) == trackVersion
            if (emptyVersions != null) return emptyVersions == versions
            return true
        }
    }

    private val choices = sync.artistCovers.shareIn(
        appScope,
        SharingStarted.WhileSubscribed(stopTimeoutMillis = 5_000, replayExpirationMillis = 0),
        replay = 1,
    )
    private val cache = LruCache<String, CachedEntry>(256)
    private val inFlight = ConcurrentHashMap<ResolveKey, Deferred<Long?>>()
    private val libraryGeneration = MutableStateFlow(0L)
    private val cacheReady = AtomicBoolean(false)
    private val autoSlots = Semaphore(2)
    private val checkSlots = Semaphore(4)

    init {
        appScope.launch(Dispatchers.IO) {
            db.invalidationTracker.addObserver(
                object : InvalidationTracker.Observer(arrayOf("track", "track_artist", "artist")) {
                    override fun onInvalidated(tables: Set<String>) {
                        cache.evictAll()
                        libraryGeneration.update { it + 1 }
                    }
                },
            )
            cacheReady.set(true)
        }
    }

    fun peek(nameKey: String): Long? {
        if (!cacheReady.get()) return null
        val entry = cache.get(nameKey) ?: return null
        return if (entry.generation == libraryGeneration.value) entry.trackId else null
    }

    fun observeCover(nameKey: String): Flow<Long?> = combine(
        choices.map { it[nameKey] }.distinctUntilChanged(),
        libraryGeneration,
        ArtworkVersions.versions,
    ) { choice, gen, versions ->
        Triple(choice, gen, versions)
    }.mapLatest { (choice, gen, versions) ->
        cache.get(nameKey)?.takeIf { it.matches(choice, gen, versions) }?.let { return@mapLatest it.trackId }
        val resolved = resolveDeduplicated(nameKey, choice, gen)
        if (cacheReady.get() && libraryGeneration.value == gen) {
            cache.put(
                nameKey,
                CachedEntry(
                    choice = choice,
                    generation = gen,
                    trackId = resolved,
                    trackVersion = resolved?.let { versions[it] ?: 0 } ?: 0,
                    emptyVersions = if (resolved == null) versions else null,
                ),
            )
        }
        resolved
    }.distinctUntilChanged().flowOn(Dispatchers.IO)

    fun candidates(nameKey: String): Flow<ArtistCovers> = combine(
        tracks.observeByArtist(nameKey),
        choices.map { it[nameKey] }.distinctUntilChanged(),
        ArtworkVersions.versions,
        transform = ::artistCoverCandidates,
    ).distinctUntilChanged().flowOn(Dispatchers.Default)

    suspend fun available(track: TrackEntity): Boolean = checkSlots.withPermit {
        try {
            covers.hasCover(track)
        } catch (_: IOException) {
            false
        } catch (_: SecurityException) {
            false
        }
    }

    private suspend fun resolveDeduplicated(nameKey: String, choice: String?, generation: Long): Long? {
        val key = ResolveKey(nameKey, choice, generation)
        val created = appScope.async(Dispatchers.IO, start = CoroutineStart.LAZY) {
            resolveCover(nameKey, choice)
        }
        val deferred = inFlight.putIfAbsent(key, created) ?: created.also { job ->
            job.invokeOnCompletion { inFlight.remove(key, job) }
            job.start()
        }
        if (deferred !== created) created.cancel()
        return deferred.await()
    }

    private suspend fun resolveCover(nameKey: String, choice: String?): Long? {
        if (!choice.isNullOrEmpty()) {
            val chosen = tracks.byTrackKey(choice)
            if (chosen != null && searchDao.artistsOfTrack(chosen.id).any { it.nameKey == nameKey } && available(chosen)) {
                return chosen.id
            }
        }
        return autoSlots.withPermit {
            val seen = HashSet<String>()
            var offset = 0
            while (true) {
                val page = tracks.coverCandidatesByArtist(nameKey, PAGE_SIZE, offset)
                if (page.isEmpty()) return@withPermit null
                for (track in page) {
                    val albumOrTrack = track.albumKey ?: track.trackKey
                    if (!seen.add(albumOrTrack)) continue
                    if (available(track)) return@withPermit track.id
                }
                if (page.size < PAGE_SIZE) return@withPermit null
                offset += page.size
            }
            @Suppress("UNREACHABLE_CODE")
            null
        }
    }

    private companion object {
        const val PAGE_SIZE = 16
    }
}

@HiltViewModel
internal class ArtistCoverViewModel @Inject constructor(
    private val resolver: ArtistCoverResolver,
    private val sync: SyncService,
    private val messages: MessageBus,
) : ViewModel() {
    fun peekCover(nameKey: String): Long? = resolver.peek(nameKey)

    fun cover(nameKey: String): Flow<Long?> = resolver.observeCover(nameKey)

    /** 仅在选择封面弹窗打开时调用，避免普通列表浏览时订阅整位艺术家的全部歌曲。 */
    fun candidates(nameKey: String): Flow<ArtistCovers> = resolver.candidates(nameKey)

    suspend fun available(track: TrackEntity): Boolean = resolver.available(track)

    fun select(nameKey: String, track: TrackEntity?, notify: Boolean = false) = viewModelScope.launch {
        try {
            when {
                track != null && !available(track) -> messages.post(UiMessage(R.string.artist_cover_missing))
                !sync.setArtistCover(nameKey, track) -> messages.post(UiMessage(R.string.artist_cover_unavailable))
                notify -> messages.post(UiMessage(R.string.artist_cover_set))
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            android.util.Log.w("ArtistCover", "Cannot update artist cover", e)
            messages.post(UiMessage(R.string.artist_cover_failed))
        }
    }
}

internal data class ArtistCoverTarget(val nameKey: String, val name: String)

internal val ArtistCoverTargetSaver = listSaver<ArtistCoverTarget?, Any>(
    save = { target -> if (target == null) emptyList() else listOf(target.nameKey, target.name) },
    restore = { list ->
        if (list.size == 2) {
            val nameKey = list[0] as? String
            val name = list[1] as? String
            if (nameKey != null && name != null) ArtistCoverTarget(nameKey, name) else null
        } else {
            null
        }
    },
)

@Composable
internal fun ArtistAvatar(
    artist: ArtistEntity,
    modifier: Modifier = Modifier,
    viewModel: ArtistCoverViewModel = hiltViewModel(),
) {
    val name = artistName(artist)
    val key = artist.nameKey
    val coverFlow = remember(viewModel, key) { viewModel.cover(key) }
    val initialCover = remember(viewModel, key) { viewModel.peekCover(key) }
    val coverTrackId by coverFlow.collectAsStateWithLifecycle(initialCover)
    val colors = MaterialTheme.colorScheme
    val (bg, fg) = when ((key.hashCode() and 0x7fffffff) % 3) {
        0 -> colors.primaryContainer to colors.onPrimaryContainer
        1 -> colors.secondaryContainer to colors.onSecondaryContainer
        else -> colors.tertiaryContainer to colors.onTertiaryContainer
    }
    Box(
        modifier.size(48.dp).clip(CircleShape).background(bg).testTag("artist_cover:$key"),
        contentAlignment = Alignment.Center,
    ) {
        val trackId = coverTrackId
        if (trackId == null) {
            Text(name.take(1).uppercase(), color = fg, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
        } else {
            val uri = remember(trackId) { MediaItemMapper.artworkUri(trackId) }
            Artwork(uri, 48.dp, cornerRadius = 24.dp)
        }
    }
}

@Composable
internal fun rememberArtistCoverPicker(
    viewModel: ArtistCoverViewModel = hiltViewModel(),
): (nameKey: String, name: String) -> Unit {
    val targetState = rememberSaveable(stateSaver = ArtistCoverTargetSaver) { mutableStateOf<ArtistCoverTarget?>(null) }
    targetState.value?.let { current ->
        ArtistCoverPickerDialog(
            name = current.name,
            nameKey = current.nameKey,
            viewModel = viewModel,
            onDismiss = { targetState.value = null },
        )
    }
    return remember(targetState) {
        { nameKey, name -> targetState.value = ArtistCoverTarget(nameKey, name) }
    }
}

@Composable
internal fun ArtistCoverPickerDialog(
    name: String,
    nameKey: String,
    viewModel: ArtistCoverViewModel = hiltViewModel(),
    onDismiss: () -> Unit,
) {
    val label = stringResource(R.string.artist_cover_choose)
    val flow = remember(viewModel, nameKey) { viewModel.candidates(nameKey) }
    val candidates by flow.collectAsStateWithLifecycle(null)
    fun choose(track: TrackEntity?) {
        viewModel.select(nameKey, track)
        onDismiss()
    }
    AlertDialog(
        onDismissRequest = onDismiss,
        modifier = Modifier.testTag("artist_cover_dialog"),
        title = { Text(label) },
        text = {
            Column {
                Text(name, maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.titleMedium)
                LazyColumn(Modifier.heightIn(max = 360.dp)) {
                    items(candidates?.tracks.orEmpty(), key = { it.id }, contentType = { "candidate" }) { track ->
                        val available by produceState<Boolean?>(null, track, candidates?.versions) {
                            value = viewModel.available(track)
                        }
                        Row(
                            Modifier.fillMaxWidth().clickable(enabled = available == true) { choose(track) }
                                .padding(vertical = 8.dp),
                            horizontalArrangement = Arrangement.spacedBy(12.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Artwork(if (available == true) MediaItemMapper.artworkUri(track.id) else null, 52.dp)
                            Column(Modifier.weight(1f)) {
                                Text(track.title, maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.titleSmall)
                                Text(
                                    if (available == false) stringResource(R.string.artist_cover_missing) else track.album ?: track.fileName,
                                    maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.bodySmall,
                                )
                            }
                            RadioButton(selected = candidates?.choice == track.trackKey, onClick = null, enabled = available == true)
                        }
                    }
                }
            }
        },
        confirmButton = {
            TextButton(onClick = { choose(null) }, enabled = candidates?.choice != null) { Text(stringResource(R.string.tags_automatic)) }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text(stringResource(R.string.cancel)) } },
    )
}
