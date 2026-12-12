package com.tinyfish.jeekmusic.ui.artists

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
import androidx.compose.runtime.setValue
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
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.cover.CoverStore
import com.tinyfish.jeekmusic.data.db.ArtistEntity
import com.tinyfish.jeekmusic.data.db.TrackDao
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.sync.SyncService
import com.tinyfish.jeekmusic.playback.ArtworkVersions
import com.tinyfish.jeekmusic.playback.MediaItemMapper
import com.tinyfish.jeekmusic.ui.components.Artwork
import com.tinyfish.jeekmusic.ui.navigation.MessageBus
import com.tinyfish.jeekmusic.ui.navigation.UiMessage
import kotlinx.coroutines.CancellationException
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.shareIn
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.flowOn
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit
import javax.inject.Inject

internal data class ArtistCovers(val tracks: List<TrackEntity>, val choice: String?, val versions: List<Int?>)

internal fun artistCoverCandidates(songs: List<TrackEntity>, choice: String?, versions: Map<Long, Int>): ArtistCovers {
    val ordered = songs.sortedBy { it.id }
    val selected = ordered.find { it.trackKey == choice }
    val distinct = (listOfNotNull(selected) + ordered).distinctBy { it.albumKey ?: it.trackKey }
    return ArtistCovers(distinct, choice, distinct.map { versions[it.id] })
}

@HiltViewModel
internal class ArtistCoverViewModel @Inject constructor(
    private val tracks: TrackDao,
    private val sync: SyncService,
    private val covers: CoverStore,
    private val messages: MessageBus,
) : ViewModel() {
    private val slots = Semaphore(4)
    private val choices = sync.artistCovers.shareIn(viewModelScope, SharingStarted.WhileSubscribed(5000), replay = 1)

    // 只为可见头像观察曲库。与歌曲列表共用专辑封面，不受临时标签筛选影响。
    fun candidates(nameKey: String) = combine(
        tracks.observeByArtist(nameKey), choices.map { it[nameKey] }.distinctUntilChanged(), ArtworkVersions.versions,
        transform = ::artistCoverCandidates,
    ).distinctUntilChanged().flowOn(Dispatchers.Default)

    suspend fun available(track: TrackEntity) = slots.withPermit {
        try {
            covers.hasCover(track)
        } catch (_: java.io.IOException) {
            false
        } catch (_: SecurityException) {
            false
        }
    }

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

@Composable
internal fun ArtistAvatar(artist: ArtistEntity, viewModel: ArtistCoverViewModel = hiltViewModel()) {
    val name = artistName(artist)
    val key = artist.nameKey
    val flow = remember(key, viewModel) { viewModel.candidates(key) }
    val candidates by flow.collectAsStateWithLifecycle(null)
    val cover by produceState<TrackEntity?>(null, candidates) {
        value = candidates?.tracks?.firstOrNull { viewModel.available(it) }
    }
    var choosing by remember(key) { mutableStateOf(false) }
    val label = stringResource(R.string.artist_cover_choose)
    val colors = MaterialTheme.colorScheme
    val (bg, fg) = when ((key.hashCode() and 0x7fffffff) % 3) {
        0 -> colors.primaryContainer to colors.onPrimaryContainer
        1 -> colors.secondaryContainer to colors.onSecondaryContainer
        else -> colors.tertiaryContainer to colors.onTertiaryContainer
    }
    Box(
        Modifier.size(48.dp).clip(CircleShape).background(bg).testTag("artist_cover:$key")
            .clickable(onClickLabel = label) { choosing = true },
        contentAlignment = Alignment.Center,
    ) {
        val track = cover
        if (track == null) {
            Text(name.take(1).uppercase(), color = fg, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
        } else {
            Artwork(MediaItemMapper.artworkUri(track.id), 48.dp, cornerRadius = 24.dp)
        }
    }
    if (choosing) {
        fun choose(track: TrackEntity?) {
            viewModel.select(key, track)
            choosing = false
        }
        AlertDialog(
            onDismissRequest = { choosing = false },
            title = { Text(label) },
            text = {
                Column {
                    Text(name, maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.titleMedium)
                    LazyColumn(Modifier.heightIn(max = 360.dp)) {
                        items(candidates?.tracks.orEmpty(), key = { it.id }) { track ->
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
            dismissButton = { TextButton(onClick = { choosing = false }) { Text(stringResource(R.string.cancel)) } },
        )
    }
}
