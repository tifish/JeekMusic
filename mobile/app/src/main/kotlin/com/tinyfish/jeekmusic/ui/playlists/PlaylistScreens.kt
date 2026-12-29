package com.tinyfish.jeekmusic.ui.playlists

import com.tinyfish.jeekmusic.data.library.QueueSourceRepository
import com.tinyfish.jeekmusic.playback.QueueSource
import com.tinyfish.jeekmusic.ui.components.rememberTrackSelection
import com.tinyfish.jeekmusic.ui.components.SelectionBar
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.ui.components.ListMoreButton
import com.tinyfish.jeekmusic.ui.components.rememberListDownload
import com.tinyfish.jeekmusic.ui.components.verticalScrollbar
import com.tinyfish.jeekmusic.data.filter.SongSorter
import com.tinyfish.jeekmusic.data.settings.SongSort
import com.tinyfish.jeekmusic.data.filter.TagFilterRepository
import com.tinyfish.jeekmusic.data.settings.TagFilter
import kotlinx.coroutines.flow.combine
import androidx.compose.foundation.background
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.ui.draw.clip
import com.tinyfish.jeekmusic.ui.components.PlayShuffleBar
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import com.tinyfish.jeekmusic.ui.components.ListAction
import com.tinyfish.jeekmusic.ui.components.ListActionBar
import com.tinyfish.jeekmusic.ui.components.ListActionDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.runtime.toMutableStateList
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.hilt.lifecycle.viewmodel.compose.hiltViewModel
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import android.content.Context
import android.net.Uri
import android.provider.OpenableColumns
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.scanner.CharsetDetector
import com.tinyfish.jeekmusic.ui.navigation.MessageBus
import com.tinyfish.jeekmusic.ui.navigation.UiMessage
import dagger.hilt.android.qualifiers.ApplicationContext
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import com.tinyfish.jeekmusic.data.db.PlaylistEntity
import com.tinyfish.jeekmusic.data.db.PlaylistEntry
import com.tinyfish.jeekmusic.data.db.PlaylistWithCount
import com.tinyfish.jeekmusic.data.playlist.PlaylistRepository
import com.tinyfish.jeekmusic.playback.PlayerConnection
import com.tinyfish.jeekmusic.ui.components.CenteredMessage
import com.tinyfish.jeekmusic.ui.components.LocateCurrentButton
import com.tinyfish.jeekmusic.ui.components.SubScreenHeader
import com.tinyfish.jeekmusic.ui.components.TrackRow
import com.tinyfish.jeekmusic.ui.components.songCount
import com.tinyfish.jeekmusic.ui.navigation.TabRoute
import dagger.assisted.Assisted
import dagger.assisted.AssistedFactory
import dagger.assisted.AssistedInject
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch
import sh.calvin.reorderable.ReorderableItem
import sh.calvin.reorderable.rememberReorderableLazyListState
import javax.inject.Inject

@HiltViewModel
class PlaylistListViewModel @Inject constructor(
    @param:ApplicationContext private val context: Context,
    private val repository: PlaylistRepository,
    private val messages: MessageBus,
) : ViewModel() {
    val playlists: StateFlow<List<PlaylistWithCount>?> = repository.playlists
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    fun create(name: String) = viewModelScope.launch { repository.create(name) }

    fun rename(id: Long, name: String) = viewModelScope.launch { repository.rename(id, name) }

    fun delete(id: Long, onDeleted: () -> Unit) = viewModelScope.launch {
        repository.delete(id)
        onDeleted()
    }

    fun export(playlistId: Long, uri: Uri) = viewModelScope.launch {
        val text = repository.exportM3u(playlistId)
        val ok = withContext(Dispatchers.IO) {
            runCatching { context.contentResolver.openOutputStream(uri, "wt")?.use { it.write(text.toByteArray(Charsets.UTF_8)) } != null }.getOrDefault(false)
        }
        messages.post(UiMessage(if (ok) R.string.m3u_exported else R.string.m3u_export_failed))
    }

    fun import(uri: Uri) = viewModelScope.launch {
        val (name, text) = withContext(Dispatchers.IO) {
            runCatching {
                val name = context.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)
                    ?.use { if (it.moveToFirst()) it.getString(0) else null }?.substringBeforeLast('.') ?: "m3u"
                name to context.contentResolver.openInputStream(uri)?.use { CharsetDetector.decode(it.readBytes()) }
            }.onFailure {
                if (it is kotlinx.coroutines.CancellationException) throw it
            }.getOrDefault("m3u" to null)
        }
        if (text == null) return@launch
        val result = repository.importM3u(name, text)
        messages.post(UiMessage(R.string.m3u_imported, "${result.matched} / ${result.missing}"))
    }
}

/** 列表长按和详情页共用菜单。对话框与文件选择器留在页面层，关闭菜单后仍能操作原列表。 */
@Composable
private fun rememberPlaylistMenuItems(
    viewModel: PlaylistListViewModel = hiltViewModel(),
    onDeleted: () -> Unit = {},
): @Composable (PlaylistEntity, () -> Unit) -> Unit {
    var renaming by remember { mutableStateOf<PlaylistEntity?>(null) }
    var deleting by remember { mutableStateOf<PlaylistEntity?>(null) }
    var exportId by rememberSaveable { mutableStateOf<Long?>(null) }
    val exportM3u = rememberLauncherForActivityResult(ActivityResultContracts.CreateDocument("audio/x-mpegurl")) { uri ->
        val id = exportId
        exportId = null
        if (uri != null && id != null) viewModel.export(id, uri)
    }
    renaming?.let { playlist ->
        NameDialog(stringResource(R.string.playlist_rename), playlist.name, stringResource(R.string.save), { renaming = null }) {
            viewModel.rename(playlist.id, it)
            renaming = null
        }
    }
    deleting?.let { playlist ->
        AlertDialog(
            onDismissRequest = { deleting = null },
            title = { Text(stringResource(R.string.playlist_delete)) },
            text = { Text(stringResource(R.string.playlist_delete_message, playlist.name)) },
            confirmButton = { TextButton(onClick = { deleting = null; viewModel.delete(playlist.id, onDeleted) }) { Text(stringResource(R.string.delete)) } },
            dismissButton = { TextButton(onClick = { deleting = null }) { Text(stringResource(R.string.cancel)) } },
        )
    }
    return { playlist, close ->
        DropdownMenuItem(text = { Text(stringResource(R.string.playlist_rename)) }, onClick = { close(); renaming = playlist })
        DropdownMenuItem(
            text = { Text(stringResource(R.string.m3u_export)) },
            onClick = {
                close()
                exportId = playlist.id
                exportM3u.launch("${playlist.name}.m3u8")
            },
        )
        DropdownMenuItem(text = { Text(stringResource(R.string.playlist_delete)) }, onClick = { close(); deleting = playlist })
    }
}

/** 播放列表标签页（需求 PL-1）。 */
@Composable
fun PlaylistListScreen(onOpen: (Long) -> Unit, viewModel: PlaylistListViewModel = hiltViewModel()) {
    val playlists by viewModel.playlists.collectAsStateWithLifecycle()
    var creating by remember { mutableStateOf(false) }
    val playlistMenuItems = rememberPlaylistMenuItems(viewModel)
    val pickM3u = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri -> if (uri != null) viewModel.import(uri) }
    Column(Modifier.fillMaxSize()) {
        ListActionBar {
            ListAction(
                R.drawable.ic_add,
                stringResource(R.string.playlist_new),
                onClick = { creating = true },
                modifier = Modifier.testTag("new_playlist"),
            )
            ListActionDivider()
            ListAction(
                R.drawable.ic_folder,
                stringResource(R.string.m3u_import),
                onClick = { pickM3u.launch(arrayOf("audio/x-mpegurl", "audio/mpegurl", "application/vnd.apple.mpegurl", "*/*")) },
                modifier = Modifier.testTag("import_m3u"),
            )
        }
        val list = playlists
        val listState = rememberLazyListState()
        when {
            list == null -> Unit
            list.isEmpty() -> CenteredMessage(stringResource(R.string.playlists_empty))
            else -> LazyColumn(Modifier.fillMaxSize().verticalScrollbar(listState, draggable = true).testTag("playlist_list"), state = listState) {
                items(list, key = { it.playlist.id }, contentType = { "playlist" }) { (playlist, count) ->
                    var menuOpen by remember { mutableStateOf(false) }
                    Row(
                        Modifier
                            .fillMaxWidth()
                            .padding(horizontal = 8.dp, vertical = 1.dp)
                            .clip(RoundedCornerShape(14.dp))
                            .combinedClickable(
                                onClick = { onOpen(playlist.id) },
                                onLongClickLabel = stringResource(R.string.action_more),
                                onLongClick = { menuOpen = true },
                            )
                            .padding(horizontal = 10.dp, vertical = 10.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Box(
                            Modifier
                                .size(44.dp)
                                .clip(RoundedCornerShape(12.dp))
                                .background(MaterialTheme.colorScheme.surfaceContainer),
                            contentAlignment = Alignment.Center,
                        ) {
                            Icon(
                                painterResource(R.drawable.ic_queue),
                                contentDescription = null,
                                modifier = Modifier.size(22.dp),
                                tint = MaterialTheme.colorScheme.primary,
                            )
                        }
                        Spacer(Modifier.width(14.dp))
                        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Text(playlist.name, maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.bodyLarge)
                            Text(songCount(count), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                        Box {
                            Icon(
                                painterResource(R.drawable.ic_chevron_right),
                                contentDescription = null,
                                modifier = Modifier.size(20.dp),
                                tint = MaterialTheme.colorScheme.onSurfaceVariant.copy(alpha = 0.6f),
                            )
                            DropdownMenu(expanded = menuOpen, onDismissRequest = { menuOpen = false }) {
                                playlistMenuItems(playlist) { menuOpen = false }
                            }
                        }
                    }
                }
            }
        }
    }
    if (creating) {
        NameDialog(title = stringResource(R.string.playlist_new), initial = "", confirm = stringResource(R.string.create), onDismiss = { creating = false }) {
            viewModel.create(it)
            creating = false
        }
    }
}

@HiltViewModel(assistedFactory = PlaylistDetailViewModel.Factory::class)
class PlaylistDetailViewModel @AssistedInject constructor(
    @Assisted private val playlistId: Long,
    private val repository: PlaylistRepository,
    private val player: PlayerConnection,
    tagFilters: TagFilterRepository,
    private val sorter: SongSorter,
    sources: QueueSourceRepository,
) : ViewModel() {

    /**
     * 筛选中或按其他方式排序时不能拖动排序：只看到部分条目时会打乱看不到的条目，
     * 按歌名等排序时拖动也没有意义（需求 M-6、U-8）。
     */
    val reorderLocked: StateFlow<Boolean> = combine(tagFilters.filter, sorter.orderedViewOrder) { filter, sort -> filter.isActive || !sort.manualPlaylistOrder }
        .stateIn(viewModelScope, SharingStarted.Eagerly, false)

    @AssistedFactory
    interface Factory {
        fun create(playlistId: Long): PlaylistDetailViewModel
    }

    val playlist: StateFlow<PlaylistEntity?> = repository.playlist(playlistId)
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    val entries: StateFlow<List<PlaylistEntry>?> = sources.playlistEntries(playlistId)
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    val currentTrackId: StateFlow<Long?> = player.state.map { it.nowPlaying?.trackId }.distinctUntilChanged()
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    /** 只播放可用的条目；点击的条目在可用列表中的位置作为起点。 */
    fun play(entry: PlaylistEntry) {
        val available = entries.value.orEmpty().mapNotNull { it.track }
        val start = entry.track?.let { t -> available.indexOfFirst { it.id == t.id } }?.coerceAtLeast(0) ?: 0
        player.play(QueueSource.Playlist(playlistId), playlist.value?.name.orEmpty(), available, start)
    }

    fun playAll(shuffle: Boolean? = null) {
        val available = entries.value.orEmpty().mapNotNull { it.track }
        if (available.isNotEmpty()) {
            player.play(QueueSource.Playlist(playlistId), playlist.value?.name.orEmpty(), available, startIndex = null, shuffle = shuffle)
        }
    }

    fun remove(entry: PlaylistEntry) = viewModelScope.launch { repository.removeItem(playlistId, entry.item.id) }

    /** 多选后"从播放列表移除"（需求 F-10）：去掉这些歌的所有条目，不动文件。 */
    fun removeTracks(tracks: List<TrackEntity>) = viewModelScope.launch {
        val ids = tracks.map { it.id }.toSet()
        entries.value.orEmpty().filter { it.track?.id in ids }.forEach { repository.removeItem(playlistId, it.item.id) }
    }

    fun reorder(itemIds: List<Long>) = viewModelScope.launch { repository.reorder(playlistId, itemIds) }
}

/** 播放列表详情（需求 PL-2、PL-3）：拖动排序、移除；文件不可用的条目显示为"不可用"。 */
@Composable
fun PlaylistDetailScreen(
    route: TabRoute.PlaylistDetail,
    onBack: () -> Unit,
    viewModel: PlaylistDetailViewModel = hiltViewModel<PlaylistDetailViewModel, PlaylistDetailViewModel.Factory>(
        key = route.toString(),
        creationCallback = { it.create(route.playlistId) },
    ),
) {
    val playlist by viewModel.playlist.collectAsStateWithLifecycle()
    val entries by viewModel.entries.collectAsStateWithLifecycle()
    val currentTrackId by viewModel.currentTrackId.collectAsStateWithLifecycle()
    val selection = rememberTrackSelection()
    val playlistMenuItems = rememberPlaylistMenuItems(onDeleted = onBack)
    val download = rememberListDownload(tracks = { viewModel.entries.value.orEmpty().mapNotNull { it.track } })

    Column(Modifier.fillMaxSize()) {
        if (selection.active) {
            SelectionBar(
                selection,
                tracks = { viewModel.entries.value.orEmpty().mapNotNull { it.track } },
                onRemoveFromPlaylist = viewModel::removeTracks,
            )
        } else SubScreenHeader(
            title = playlist?.name.orEmpty(),
            subtitle = entries?.let { songCount(it.size) },
            onBack = onBack,
            actions = {
                ListMoreButton(download, selection) { close ->
                    playlist?.let { playlistMenuItems(it, close) }
                }
            },
        )
        val list = entries ?: return@Column
        val reorderLocked by viewModel.reorderLocked.collectAsStateWithLifecycle()

        val items = remember(list) { list.toMutableStateList() }
        val hasAvailable = items.any { it.track != null }
        val listState = rememberLazyListState()
        val reorderState = rememberReorderableLazyListState(listState) { from, to ->
            val offset = if (hasAvailable) 1 else 0
            val fromIndex = from.index - offset
            val toIndex = to.index - offset
            if (fromIndex in items.indices && toIndex in items.indices) {
                items.add(toIndex, items.removeAt(fromIndex))
            }
        }
        val currentRow = items.indexOfFirst { it.track?.id == currentTrackId }.let { if (it >= 0) it + (if (hasAvailable) 1 else 0) else -1 }
        Box(Modifier.fillMaxSize()) {
            LazyColumn(Modifier.fillMaxSize().verticalScrollbar(listState, draggable = true).testTag("playlist_tracks"), state = listState) {
                if (hasAvailable) {
                    item(key = "actions", contentType = "actions") {
                        PlayShuffleBar(
                            onPlayAll = { viewModel.playAll() },
                            onShuffle = { viewModel.playAll(shuffle = true) },
                        )
                    }
                }
                items(items, key = { it.item.id }, contentType = { "entry" }) { entry ->
                    ReorderableItem(reorderState, key = entry.item.id) {
                        val track = entry.track
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            if (!reorderLocked) {
                                Icon(
                                    painterResource(R.drawable.ic_drag_handle),
                                    contentDescription = stringResource(R.string.action_reorder),
                                    modifier = Modifier.padding(start = 8.dp).size(40.dp).padding(8.dp).draggableHandle(
                                        onDragStopped = { viewModel.reorder(items.map { it.item.id }) },
                                    ),
                                    tint = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }
                            Box(Modifier.weight(1f)) {
                                if (track != null) {
                                    TrackRow(track = track, isCurrent = track.id == currentTrackId, onClick = { viewModel.play(entry) }, selection = selection)
                                } else {
                                    // 文件暂时不可用：保留条目，灰色显示（需求 PL-3）
                                    Column(Modifier.fillMaxWidth().alpha(0.5f).padding(horizontal = 16.dp, vertical = 12.dp)) {
                                        Text(entry.item.trackKey.removePrefix("foreign:").substringAfterLast('/'), maxLines = 1, overflow = TextOverflow.Ellipsis)
                                        Text(stringResource(R.string.playlist_unavailable), style = MaterialTheme.typography.bodySmall)
                                    }
                                }
                            }
                            // 多选时用操作栏里的"从播放列表移除"
                            if (!selection.active) {
                                IconButton(onClick = { viewModel.remove(entry) }) {
                                    Icon(painterResource(R.drawable.ic_close), contentDescription = stringResource(R.string.action_remove))
                                }
                            }
                        }
                    }
                }
            }
            LocateCurrentButton(listState, currentRow, Modifier.align(Alignment.BottomEnd))
        }
    }
}

@Composable
fun NameDialog(title: String, initial: String, confirm: String, onDismiss: () -> Unit, onConfirm: (String) -> Unit) {
    var name by remember { mutableStateOf(initial) }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(title) },
        text = {
            OutlinedTextField(
                value = name,
                onValueChange = { name = it },
                label = { Text(stringResource(R.string.playlist_name)) },
                singleLine = true,
                modifier = Modifier.fillMaxWidth().testTag("name_field"),
            )
        },
        confirmButton = { TextButton(enabled = name.isNotBlank(), onClick = { onConfirm(name) }) { Text(confirm) } },
        dismissButton = { TextButton(onClick = onDismiss) { Text(stringResource(R.string.cancel)) } },
    )
}
