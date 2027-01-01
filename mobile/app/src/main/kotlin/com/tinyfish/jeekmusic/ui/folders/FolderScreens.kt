package com.tinyfish.jeekmusic.ui.folders

import com.tinyfish.jeekmusic.ui.components.libraryPathLabel
import com.tinyfish.jeekmusic.playback.QueueSource
import com.tinyfish.jeekmusic.ui.components.rememberTrackSelection
import com.tinyfish.jeekmusic.ui.components.SelectionBar
import com.tinyfish.jeekmusic.ui.components.ListMoreButton
import com.tinyfish.jeekmusic.ui.components.rememberListDownload
import com.tinyfish.jeekmusic.ui.components.verticalScrollbar
import com.tinyfish.jeekmusic.data.filter.TagFilterRepository
import com.tinyfish.jeekmusic.data.settings.TagFilter
import com.tinyfish.jeekmusic.ui.components.FilterEmptyMessage
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.FilledTonalButton
import androidx.compose.ui.text.font.FontWeight
import com.tinyfish.jeekmusic.ui.components.RecordSleeve
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.ui.draw.clip
import com.tinyfish.jeekmusic.ui.components.PlayShuffleBar
import androidx.compose.foundation.layout.Arrangement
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
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.layout.Box
import com.tinyfish.jeekmusic.ui.components.LocateCurrentButton
import androidx.compose.material3.TextButton
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.hilt.lifecycle.viewmodel.compose.hiltViewModel
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.db.FolderWithCount
import com.tinyfish.jeekmusic.data.library.DirectoryContent
import com.tinyfish.jeekmusic.data.library.LibraryRepository
import com.tinyfish.jeekmusic.playback.PlayerConnection
import com.tinyfish.jeekmusic.ui.components.CenteredMessage
import com.tinyfish.jeekmusic.ui.components.SubScreenHeader
import com.tinyfish.jeekmusic.ui.components.TrackRow
import com.tinyfish.jeekmusic.ui.components.songCount
import com.tinyfish.jeekmusic.ui.navigation.TabRoute
import dagger.assisted.Assisted
import dagger.assisted.AssistedFactory
import dagger.assisted.AssistedInject
import dagger.hilt.android.lifecycle.HiltViewModel
import androidx.compose.foundation.interaction.collectIsDraggedAsState
import androidx.compose.runtime.saveable.rememberSaveable
import com.tinyfish.jeekmusic.playback.FolderPlaybackStore
import com.tinyfish.jeekmusic.playback.RememberedFolderTrack
import com.tinyfish.jeekmusic.playback.resolveRememberedFolderTrack
import com.tinyfish.jeekmusic.ui.components.LocalPlaybackStatus
import com.tinyfish.jeekmusic.ui.components.isFullyVisible
import com.tinyfish.jeekmusic.ui.components.scrollToCenter
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.collectLatest
import androidx.compose.runtime.snapshotFlow
import com.tinyfish.jeekmusic.startup.StartupSnapshot
import javax.inject.Inject

@HiltViewModel
class FolderRootViewModel @Inject constructor(library: LibraryRepository) : ViewModel() {
    val folders: StateFlow<List<FolderWithCount>?> = library.folders
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)
}

/** 根级：并列列出所有音乐文件夹（需求 F-1）；没有文件夹时显示引导（需求 L-4）。 */
@Composable
fun FolderRootScreen(
    onOpen: (TabRoute.Folder) -> Unit,
    onLoaded: () -> Unit,
    viewModel: FolderRootViewModel = hiltViewModel(),
) {
    val folders by viewModel.folders.collectAsStateWithLifecycle()
    val list = folders ?: return
    LaunchedEffect(Unit) { onLoaded() }
    if (list.isEmpty()) {
        EmptyLibrary()
        return
    }
    val addFolder = rememberAddFolder()
    val openCoverPicker = rememberFolderCoverPicker()
    val listState = rememberLazyListState()
    LazyColumn(Modifier.fillMaxSize().verticalScrollbar(listState, draggable = true).testTag("folder_list"), state = listState) {
        item(key = "library") {
            Row(
                Modifier.fillMaxWidth().padding(start = 18.dp, end = 8.dp, top = 4.dp, bottom = 4.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text(
                    songCount(list.sumOf { it.trackCount }),
                    modifier = Modifier.weight(1f),
                    style = MaterialTheme.typography.bodyMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                TextButton(onClick = addFolder, modifier = Modifier.testTag("add_folder")) {
                    Icon(painterResource(R.drawable.ic_add), contentDescription = null, modifier = Modifier.size(18.dp))
                    Spacer(Modifier.width(6.dp))
                    Text(stringResource(R.string.action_add_folder))
                }
            }
        }
        items(list, key = { it.folder.id }) { (folder, count) ->
            FolderRow(
                id = folder.id, path = folder.relativePath,
                name = folder.displayName,
                detail = songCount(count),
                onClick = { onOpen(TabRoute.Folder(folder.id, folder.relativePath, folder.displayName)) },
                onSetCover = { openCoverPicker(folder.id, folder.relativePath, folder.displayName) },
            )
        }
    }
}

@Composable
private fun EmptyLibrary() {
    val addFolder = rememberAddFolder()
    Column(
        Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(32.dp),
        verticalArrangement = Arrangement.Center,
        horizontalAlignment = Alignment.CenterHorizontally,
    ) {
        RecordSleeve(Modifier.size(112.dp).clip(RoundedCornerShape(24.dp)), centered = true)
        Spacer(Modifier.size(20.dp))
        Text(stringResource(R.string.empty_library_title), style = MaterialTheme.typography.headlineSmall, textAlign = TextAlign.Center)
        Spacer(Modifier.size(8.dp))
        Text(
            stringResource(R.string.empty_library_message),
            style = MaterialTheme.typography.bodyMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            textAlign = TextAlign.Center,
        )
        Spacer(Modifier.size(24.dp))
        FilledTonalButton(onClick = addFolder, shape = RoundedCornerShape(24.dp), modifier = Modifier.testTag("add_folder")) {
            Text(stringResource(R.string.action_add_folder))
        }
    }
}

@Composable
private fun FolderRow(
    id: Long,
    path: String,
    name: String,
    detail: String,
    onClick: () -> Unit,
    onSetCover: () -> Unit,
) {
    var menuOpen by remember(id, path) { mutableStateOf(false) }
    Row(
        Modifier
            .fillMaxWidth()
            .padding(horizontal = 8.dp, vertical = 1.dp)
            .clip(RoundedCornerShape(14.dp))
            .combinedClickable(
                onClick = onClick,
                onLongClickLabel = stringResource(R.string.action_more),
                onLongClick = { menuOpen = true },
            )
            .padding(start = 10.dp, end = 4.dp, top = 10.dp, bottom = 10.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        FolderCover(id, path)
        Spacer(Modifier.width(14.dp))
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
            Text(name, fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.bodyLarge)
            Text(detail, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        Box {
            IconButton(
                onClick = { menuOpen = true },
                modifier = Modifier.size(40.dp).testTag("folder_more:$id:$path"),
            ) {
                Icon(
                    painterResource(R.drawable.ic_more_vert),
                    contentDescription = stringResource(R.string.action_more),
                    modifier = Modifier.size(18.dp),
                    tint = MaterialTheme.colorScheme.onSurfaceVariant.copy(alpha = 0.7f),
                )
            }
            DropdownMenu(expanded = menuOpen, onDismissRequest = { menuOpen = false }) {
                DropdownMenuItem(
                    text = { Text(stringResource(R.string.menu_set_cover)) },
                    onClick = { menuOpen = false; onSetCover() },
                    leadingIcon = { Icon(painterResource(R.drawable.ic_image), contentDescription = null) },
                    modifier = Modifier.testTag("folder_set_cover"),
                )
            }
        }
    }
}

sealed interface RememberedPlaybackState {
    data object Loading : RememberedPlaybackState
    data class Loaded(val track: RememberedFolderTrack?) : RememberedPlaybackState
}

@HiltViewModel(assistedFactory = FolderViewModel.Factory::class)
class FolderViewModel @AssistedInject constructor(
    @Assisted private val route: TabRoute.Folder,
    private val library: LibraryRepository,
    private val player: PlayerConnection,
    private val snapshot: StartupSnapshot,
    private val folderPlayback: FolderPlaybackStore,
    tagFilters: TagFilterRepository,
) : ViewModel() {

    val filter: StateFlow<TagFilter> = tagFilters.filter.stateIn(viewModelScope, SharingStarted.Eagerly, TagFilter())

    /** 上次的滚动位置，重启 App 后也能恢复（需求 F-8）。 */
    val initialScroll: Pair<Int, Int> = snapshot.folderScroll(route)

    fun saveScroll(index: Int, offset: Int) = viewModelScope.launch { snapshot.saveFolderScroll(route, index, offset) }

    @AssistedFactory
    interface Factory {
        fun create(route: TabRoute.Folder): FolderViewModel
    }

    val content: StateFlow<DirectoryContent?> = library.directory(route.folderId, route.relativePath)
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), library.cachedDirectory(route.folderId, route.relativePath))

    val currentTrackId: StateFlow<Long?> = player.state.map { it.nowPlaying?.trackId }.distinctUntilChanged()
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    val rememberedState: StateFlow<RememberedPlaybackState> = combine(
        content,
        folderPlayback.observe(route.folderId, route.relativePath),
    ) { data, saved ->
        if (data == null) RememberedPlaybackState.Loading
        else RememberedPlaybackState.Loaded(resolveRememberedFolderTrack(saved, data.tracks))
    }.distinctUntilChanged().stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), RememberedPlaybackState.Loading)

    /** 点击歌曲：当前文件夹的歌曲（不含子文件夹）作为队列（需求 F-5），保持当前随机模式。 */
    fun play(index: Int, shuffle: Boolean? = null) {
        content.value?.tracks?.takeIf { it.isNotEmpty() }?.let {
            player.play(QueueSource.Folder(route.folderId, route.relativePath, recursive = false), route.title, it, index, shuffle = shuffle)
        }
    }

    fun playAll(shuffle: Boolean? = null) {
        content.value?.tracks?.takeIf { it.isNotEmpty() }?.let {
            player.play(QueueSource.Folder(route.folderId, route.relativePath, recursive = false), route.title, it, startIndex = null, shuffle = shuffle)
        }
    }

    /** 这个文件夹及子文件夹里的歌（按当前筛选），批量下载封面、歌词用。 */
    suspend fun tracksRecursive() = library.tracksUnder(route.folderId, route.relativePath)

    fun playAllRecursive(shuffle: Boolean? = null) {
        viewModelScope.launch {
            val tracks = library.tracksUnder(route.folderId, route.relativePath)
            player.play(QueueSource.Folder(route.folderId, route.relativePath, recursive = true), route.title, tracks, shuffle = shuffle)
        }
    }
}

/** 文件夹内：先列子文件夹，再列歌曲（需求 F-2）。 */
@Composable
fun FolderScreen(
    route: TabRoute.Folder,
    onOpen: (TabRoute.Folder) -> Unit,
    onBack: () -> Unit,
    /** 内容第一次加载出来；启动时恢复到子文件夹的话，首屏就是这里（docs/design.md §9.3）。 */
    onLoaded: () -> Unit = {},
    viewModel: FolderViewModel = hiltViewModel<FolderViewModel, FolderViewModel.Factory>(
        key = route.toString(),
        creationCallback = { it.create(route) },
    ),
) {
    val content by viewModel.content.collectAsStateWithLifecycle()
    val currentTrackId by viewModel.currentTrackId.collectAsStateWithLifecycle()
    val rememberedState by viewModel.rememberedState.collectAsStateWithLifecycle()
    val rememberedTrack = (rememberedState as? RememberedPlaybackState.Loaded)?.track
    val selection = rememberTrackSelection()
    val loaded = content != null
    LaunchedEffect(loaded) { if (loaded) onLoaded() }

    val download = rememberListDownload(tracks = viewModel::tracksRecursive)
    val openCoverPicker = rememberFolderCoverPicker()
    Column(Modifier.fillMaxSize()) {
        // 歌曲数包括子文件夹里的，和上一级列表里显示的一致；筛选时只算符合筛选的（需求 F-9）
        val total = content?.let { data -> data.tracks.size + data.folders.sumOf { it.trackCount } }
        if (selection.active) SelectionBar(selection, tracks = { content?.tracks.orEmpty() }) else SubScreenHeader(
            title = route.title,
            subtitle = listOfNotNull(libraryPathLabel(route.relativePath), total?.let { songCount(it) }).joinToString(" · "),
            onBack = onBack,
            actions = {
                FolderCover(route.folderId, route.relativePath)
                // 下载的是这个文件夹（包括子文件夹）里所有歌的封面、歌词（需求 C-6、LY-13）
                ListMoreButton(download, selection) { close ->
                    DropdownMenuItem(
                        text = { Text(stringResource(R.string.action_play_all_recursive)) },
                        onClick = { close(); viewModel.playAllRecursive() },
                        leadingIcon = { Icon(painterResource(R.drawable.ic_play), contentDescription = null) },
                    )
                    DropdownMenuItem(
                        text = { Text(stringResource(R.string.action_shuffle)) },
                        onClick = { close(); viewModel.playAllRecursive(shuffle = true) },
                        leadingIcon = { Icon(painterResource(R.drawable.ic_shuffle), contentDescription = null) },
                    )
                    DropdownMenuItem(
                        text = { Text(stringResource(R.string.menu_set_cover)) },
                        onClick = { close(); openCoverPicker(route.folderId, route.relativePath, route.title) },
                        leadingIcon = { Icon(painterResource(R.drawable.ic_image), contentDescription = null) },
                        modifier = Modifier.testTag("folder_set_cover"),
                    )
                }
            },
        )
        val data = content ?: return@Column
        if (data.folders.isEmpty() && data.tracks.isEmpty()) {
            val filter by viewModel.filter.collectAsStateWithLifecycle()
            if (filter.isActive) FilterEmptyMessage(filter) else CenteredMessage(stringResource(R.string.folder_empty))
            return@Column
        }
        val listState = rememberLazyListState(viewModel.initialScroll.first, viewModel.initialScroll.second)
        LaunchedEffect(listState) {
            snapshotFlow { listState.firstVisibleItemIndex to listState.firstVisibleItemScrollOffset }
                .distinctUntilChanged()
                .collectLatest { (index, offset) ->
                    delay(500) // 停止滚动后再保存
                    viewModel.saveScroll(index, offset)
                }
        }
        val hasPlayAction = data.tracks.isNotEmpty() || data.folders.isNotEmpty()
        val headerOffset = if (hasPlayAction) 1 else 0
        val currentRow = data.tracks.indexOfFirst { it.id == currentTrackId }.let { if (it >= 0) it + data.folders.size + headerOffset else -1 }
        val rememberedRow = rememberedTrack?.let { r -> data.tracks.indexOfFirst { it.id == r.trackId } }
            ?.let { if (it >= 0) it + data.folders.size + headerOffset else -1 } ?: -1
        val playbackStatus = LocalPlaybackStatus.current
        var autoScrolled by rememberSaveable(route.folderId, route.relativePath) { mutableStateOf(false) }
        val dragged by listState.interactionSource.collectIsDraggedAsState()
        LaunchedEffect(dragged) { if (dragged) autoScrolled = true }
        LaunchedEffect(rememberedState, rememberedRow, currentRow, playbackStatus.playing, autoScrolled) {
            if (autoScrolled) return@LaunchedEffect
            if (currentRow >= 0 && playbackStatus.playing) {
                autoScrolled = true
                return@LaunchedEffect
            }
            if (rememberedState !is RememberedPlaybackState.Loaded) return@LaunchedEffect
            if (rememberedRow < 0) {
                autoScrolled = true
                return@LaunchedEffect
            }
            snapshotFlow { listState.layoutInfo }.first { it.viewportEndOffset > 0 && it.totalItemsCount > rememberedRow }
            if (!dragged && !listState.isFullyVisible(rememberedRow)) {
                listState.scrollToCenter(rememberedRow, animate = false)
            }
            autoScrolled = true
        }
        Box(Modifier.fillMaxSize()) {
        LazyColumn(Modifier.fillMaxSize().verticalScrollbar(listState, draggable = true).testTag("folder_content"), state = listState) {
            if (hasPlayAction) {
                item(key = "actions", contentType = "actions") {
                    PlayShuffleBar(
                        onPlayAll = { if (data.tracks.isNotEmpty()) viewModel.playAll() else viewModel.playAllRecursive() },
                        onShuffle = { if (data.tracks.isNotEmpty()) viewModel.playAll(shuffle = true) else viewModel.playAllRecursive(shuffle = true) },
                    )
                }
            }
            items(data.folders, key = { "dir:" + it.relativePath }, contentType = { "folder" }) { node ->
                FolderRow(
                    id = route.folderId, path = node.relativePath,
                    name = node.name,
                    detail = songCount(node.trackCount),
                    onClick = { onOpen(TabRoute.Folder(route.folderId, node.relativePath, node.name)) },
                    onSetCover = { openCoverPicker(route.folderId, node.relativePath, node.name) },
                )
            }
            itemsIndexed(data.tracks, key = { _, t -> t.id }, contentType = { _, _ -> "track" }) { index, track ->
                val isRemembered = track.id == rememberedTrack?.trackId
                TrackRow(
                    track = track,
                    isCurrent = track.id == currentTrackId,
                    onClick = { viewModel.play(index) },
                    selection = selection,
                    isRemembered = isRemembered,
                    rememberedPositionMs = if (isRemembered) rememberedTrack.positionMs else null,
                )
            }
        }
        LocateCurrentButton(listState, currentRow, Modifier.align(Alignment.BottomEnd))
        }
    }
}
