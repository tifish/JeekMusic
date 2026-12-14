package com.tinyfish.jeekmusic.ui.search

import com.tinyfish.jeekmusic.ui.components.rememberTrackSelection
import com.tinyfish.jeekmusic.ui.components.LocateCurrentButton
import androidx.compose.foundation.layout.Box
import com.tinyfish.jeekmusic.ui.components.SelectionBar
import androidx.compose.foundation.lazy.rememberLazyListState
import com.tinyfish.jeekmusic.ui.components.verticalScrollbar
import com.tinyfish.jeekmusic.data.library.QueueSourceRepository
import com.tinyfish.jeekmusic.playback.QueueSource
import kotlinx.coroutines.flow.combine
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.systemBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Surface
import androidx.compose.ui.draw.clip
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextField
import androidx.compose.material3.TextFieldDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import androidx.hilt.lifecycle.viewmodel.compose.hiltViewModel
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.db.ArtistEntity
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.playback.PlayerConnection
import com.tinyfish.jeekmusic.ui.artists.artistName
import com.tinyfish.jeekmusic.ui.components.CenteredMessage
import com.tinyfish.jeekmusic.ui.components.SectionHeader
import com.tinyfish.jeekmusic.ui.components.TrackRow
import com.tinyfish.jeekmusic.ui.components.songCount
import com.tinyfish.jeekmusic.ui.navigation.LocalNavigator
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.FlowPreview
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.debounce
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.mapLatest
import kotlinx.coroutines.flow.stateIn
import javax.inject.Inject

data class SearchResults(val query: String, val artists: List<ArtistEntity>, val tracks: List<TrackEntity>)

@OptIn(FlowPreview::class, kotlinx.coroutines.ExperimentalCoroutinesApi::class)
@HiltViewModel
class SearchViewModel @Inject constructor(
    private val player: PlayerConnection,
    private val sources: QueueSourceRepository,
    private val search: com.tinyfish.jeekmusic.data.filter.LibrarySearch,
) : ViewModel() {

    val query = MutableStateFlow("")

    /** 标题、艺术家、专辑、文件名模糊匹配（需求 S-1）。1 万首规模下 LIKE 足够快（docs/design.md §5.6）。 */
    val results: StateFlow<SearchResults?> = query
        .debounce(200)
        .map { it.trim() }
        .distinctUntilChanged()
        // 曲库变了（扫描、文件改名 / 移动 / 删除）、筛选或排序变了也重新查询
        .combine(sources.searchChanges()) { q, _ -> q }
        .mapLatest { q ->
            if (q.isEmpty()) {
                null
            } else {
                coroutineScope {
                    val artists = async { search.artists(q, MAX_ARTISTS) }
                    val tracks = async { sources.searchTracks(q) }
                    SearchResults(q, artists.await(), tracks.await())
                }
            }
        }
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    val currentTrackId: StateFlow<Long?> = player.state.map { it.nowPlaying?.trackId }.distinctUntilChanged()
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    fun play(results: SearchResults, index: Int, title: String) = player.play(QueueSource.Search(results.query), title, results.tracks, index)

    private companion object {
        const val MAX_ARTISTS = 20
    }
}

@Composable
fun SearchScreen(onBack: () -> Unit, onSourceChanged: (String, String) -> Unit = { _, _ -> }, viewModel: SearchViewModel = hiltViewModel()) {
    val query by viewModel.query.collectAsStateWithLifecycle()
    val results by viewModel.results.collectAsStateWithLifecycle()
    val currentTrackId by viewModel.currentTrackId.collectAsStateWithLifecycle()
    val navigator = LocalNavigator.current
    val focus = remember { FocusRequester() }
    LaunchedEffect(Unit) { focus.requestFocus() }
    val selection = rememberTrackSelection()
    val resources = androidx.compose.ui.platform.LocalResources.current
    fun changeQuery(value: String) {
        viewModel.query.value = value
        onSourceChanged(value, resources.getString(R.string.queue_source_search, value.trim()))
    }

    Column(Modifier.fillMaxSize().systemBarsPadding()) {
        Row(
            Modifier.fillMaxWidth().padding(start = 6.dp, end = 12.dp, top = 8.dp, bottom = 8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            IconButton(onClick = onBack) {
                Icon(painterResource(R.drawable.ic_arrow_back), contentDescription = stringResource(R.string.action_back))
            }
            Surface(
                shape = RoundedCornerShape(24.dp),
                color = MaterialTheme.colorScheme.surfaceContainerHigh,
                modifier = Modifier.weight(1f),
            ) {
                TextField(
                    value = query,
                    onValueChange = ::changeQuery,
                    placeholder = { Text(stringResource(R.string.search_hint), maxLines = 1) },
                    singleLine = true,
                    colors = TextFieldDefaults.colors(
                        focusedContainerColor = Color.Transparent,
                        unfocusedContainerColor = Color.Transparent,
                        focusedIndicatorColor = Color.Transparent,
                        unfocusedIndicatorColor = Color.Transparent,
                    ),
                    leadingIcon = {
                        Icon(
                            painterResource(R.drawable.ic_search),
                            contentDescription = null,
                            modifier = Modifier.size(20.dp),
                            tint = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    },
                    trailingIcon = {
                        if (query.isNotEmpty()) {
                            IconButton(onClick = { changeQuery("") }) {
                                Icon(painterResource(R.drawable.ic_close), contentDescription = stringResource(R.string.cancel))
                            }
                        }
                    },
                    modifier = Modifier.fillMaxWidth().focusRequester(focus).testTag("search_field"),
                )
            }
        }
        val data = results
        if (data == null) {
            CenteredMessage(stringResource(R.string.search_empty_prompt))
            return@Column
        }
        if (selection.active) SelectionBar(selection, tracks = { data.tracks })
        if (data.artists.isEmpty() && data.tracks.isEmpty()) {
            CenteredMessage(stringResource(R.string.search_no_results))
            return@Column
        }
        val listState = rememberLazyListState()
        val searchTitle = stringResource(R.string.queue_source_search, data.query)
        // 歌曲前面还有艺术家标题、艺术家和歌曲标题
        val currentRow = data.tracks.indexOfFirst { it.id == currentTrackId }
            .let { if (it < 0) -1 else it + 1 + if (data.artists.isEmpty()) 0 else data.artists.size + 1 }
        Box(Modifier.fillMaxSize()) {
        LazyColumn(Modifier.fillMaxSize().verticalScrollbar(listState, draggable = true).testTag("search_results"), state = listState) {
            if (data.artists.isNotEmpty()) {
                item(key = "h:artists", contentType = "header") { SectionHeader(stringResource(R.string.search_artists)) }
                items(data.artists, key = { "a:" + it.nameKey }, contentType = { "artist" }) { artist ->
                    val displayName = artistName(artist)
                    Row(
                        Modifier
                            .fillMaxWidth()
                            .padding(horizontal = 8.dp, vertical = 1.dp)
                            .clip(RoundedCornerShape(14.dp))
                            .clickable { navigator.openArtist(artist.nameKey) }
                            .padding(horizontal = 10.dp, vertical = 8.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Box(
                            Modifier.size(40.dp).clip(CircleShape).background(MaterialTheme.colorScheme.secondaryContainer),
                            contentAlignment = Alignment.Center,
                        ) {
                            Text(
                                displayName.take(1).uppercase(),
                                color = MaterialTheme.colorScheme.onSecondaryContainer,
                                style = MaterialTheme.typography.titleMedium,
                                fontWeight = FontWeight.SemiBold,
                            )
                        }
                        Spacer(Modifier.width(14.dp))
                        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Text(displayName, style = MaterialTheme.typography.bodyLarge)
                            Text(songCount(artist.trackCount), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                    }
                }
            }
            if (data.tracks.isNotEmpty()) {
                item(key = "h:songs", contentType = "header") { SectionHeader(stringResource(R.string.search_songs)) }
                itemsIndexed(data.tracks, key = { _, t -> "t:" + t.id }, contentType = { _, _ -> "track" }) { index, track ->
                    TrackRow(track, isCurrent = track.id == currentTrackId, onClick = { viewModel.play(data, index, searchTitle) }, selection = selection)
                }
            }
        }
        LocateCurrentButton(listState, currentRow, Modifier.align(Alignment.BottomEnd))
        }
    }
}
