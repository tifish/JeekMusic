package com.tinyfish.jeekmusic.ui.components

import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.material3.FilterChip
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.hilt.lifecycle.viewmodel.compose.hiltViewModel
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.analysis.Tag
import com.tinyfish.jeekmusic.analysis.TagDimension
import com.tinyfish.jeekmusic.analysis.modelScores
import com.tinyfish.jeekmusic.analysis.TagInfo
import com.tinyfish.jeekmusic.analysis.TagRepository
import com.tinyfish.jeekmusic.data.db.ArtistEntity
import com.tinyfish.jeekmusic.data.db.FolderDao
import com.tinyfish.jeekmusic.data.db.PlaylistEntity
import com.tinyfish.jeekmusic.data.db.SearchDao
import com.tinyfish.jeekmusic.data.db.TrackDao
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.ui.artists.ArtistCoverViewModel
import com.tinyfish.jeekmusic.ui.artists.artistName
import com.tinyfish.jeekmusic.data.playlist.PlaylistRepository
import com.tinyfish.jeekmusic.playback.PlayerConnection
import com.tinyfish.jeekmusic.ui.navigation.LocalNavigator
import com.tinyfish.jeekmusic.ui.navigation.MessageBus
import com.tinyfish.jeekmusic.ui.navigation.UiMessage
import dagger.hilt.android.lifecycle.HiltViewModel
import com.tinyfish.jeekmusic.data.cover.CoverCandidate
import com.tinyfish.jeekmusic.data.cover.CoverClient
import com.tinyfish.jeekmusic.data.settings.OnlineSource
import com.tinyfish.jeekmusic.data.cover.CoverStore
import com.tinyfish.jeekmusic.data.settings.CoverSaveMode
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import com.tinyfish.jeekmusic.data.lyrics.LyricsRepository
import com.tinyfish.jeekmusic.data.lyrics.OnlineLyrics
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import com.tinyfish.jeekmusic.data.library.AudioFileEditor
import com.tinyfish.jeekmusic.data.library.DocumentTree
import com.tinyfish.jeekmusic.data.library.childDocumentId
import com.tinyfish.jeekmusic.data.scanner.LibraryScanner
import com.tinyfish.jeekmusic.data.tags.FileTag
import com.tinyfish.jeekmusic.data.tags.TagEdit
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import javax.inject.Inject

/**
 * 打开某首歌的"更多"菜单（需求 U-2）。第二个参数不为 null 时菜单里有"多选"，点了调用它（需求 F-10）。
 */
val LocalTrackMenu = staticCompositionLocalOf<(TrackEntity, (() -> Unit)?) -> Unit> { { _, _ -> } }

/** 按歌曲 id 打开"更多"菜单（播放页使用）。 */
val LocalTrackMenuById = staticCompositionLocalOf<(Long) -> Unit> { {} }

@HiltViewModel
class TrackMenuViewModel @Inject constructor(
    private val player: PlayerConnection,
    private val playlists: PlaylistRepository,
    private val searchDao: SearchDao,
    private val folderDao: FolderDao,
    private val trackDao: TrackDao,
    private val messages: MessageBus,
    private val tags: TagRepository,
    private val settings: SettingsRepository,
    private val coverClient: CoverClient,
    private val coverStore: CoverStore,
    private val lyrics: LyricsRepository,
    private val editor: AudioFileEditor,
    private val tree: DocumentTree,
    private val scanner: LibraryScanner,
    val languageAnalysis: com.tinyfish.jeekmusic.analysis.LanguageAnalysisService,
    val languages: com.tinyfish.jeekmusic.data.filter.LanguageRepository,
) : ViewModel(), LyricsSearchHost {

    val onlineCovers: StateFlow<Boolean> = settings.settings.map { it.onlineCovers }
        .stateIn(viewModelScope, SharingStarted.Eagerly, false)

    fun enableOnlineCovers() = viewModelScope.launch { settings.setOnlineCovers(true) }

    val onlineLyrics: StateFlow<Boolean> = settings.settings.map { it.onlineLyrics }
        .stateIn(viewModelScope, SharingStarted.Eagerly, false)

    fun enableOnlineLyrics() = viewModelScope.launch { settings.setOnlineLyrics(true) }

    override suspend fun lyricsSources(): List<OnlineSource> = lyrics.lyricsSources()

    override suspend fun searchLyrics(source: OnlineSource, title: String, artist: String?): List<OnlineLyrics>? =
        runCatching { lyrics.search(source, title, artist) }.getOrNull()

    override fun saveLyrics(track: TrackEntity, lyrics: OnlineLyrics) {
        viewModelScope.launch { saveChosenLyrics(this@TrackMenuViewModel.lyrics, messages, track, lyrics) }
    }

    suspend fun coverSources(): List<OnlineSource> = coverClient.enabledSources()

    suspend fun searchCovers(source: OnlineSource, title: String, artist: String?): List<CoverCandidate> =
        runCatching { coverClient.search(source, title, artist) }.getOrDefault(emptyList())

    suspend fun coverThumbnail(candidate: CoverCandidate): ByteArray? = coverClient.thumbnail(candidate)

    /** 下载大图并按设置保存给整张专辑（需求 C-3：封面按专辑共用）。 */
    suspend fun saveCover(track: TrackEntity, candidate: CoverCandidate) {
        val image = coverClient.downloadImage(candidate)
        val saved = image?.let { coverStore.save(coverStore.albumOf(track), it, settings.current().coverSaveMode) }
        messages.post(
            when (saved?.mode) {
                CoverSaveMode.HIDDEN_FOLDER -> UiMessage(if (coverStore.embedDeferred(track)) R.string.cover_saved_after_playing else R.string.cover_saved_hidden)
                CoverSaveMode.EMBED -> UiMessage(R.string.cover_saved_embed, saved.files.toString())
                CoverSaveMode.SIDECAR -> UiMessage(R.string.cover_saved_sidecar, saved.files.toString())
                null -> UiMessage(R.string.cover_save_failed)
            },
        )
    }

    suspend fun saveFileTags(track: TrackEntity, fields: Map<FileTag, String>): Int? = withContext(Dispatchers.IO) {
        val folder = folderOf(track) ?: return@withContext R.string.file_tags_failed
        val current = trackDao.byId(track.id)
        if (current?.trackKey != track.trackKey || current.cueTrackNo != null) return@withContext R.string.file_tags_failed
        if (editor.isBusy(track)) return@withContext R.string.file_tags_busy
        if (!editor.edit(folder, current, TagEdit(fields = fields))) return@withContext R.string.file_tags_failed
        try {
            val document = childDocumentId(DocumentTree.directoryDocumentId(folder, current.relativePath), current.fileName)
            scanner.refreshEditedTags(current.id, current.fileKey, tree.documentUri(folder, document))
            messages.post(UiMessage(R.string.file_tags_saved))
        } catch (e: Exception) {
            android.util.Log.w("FileTags", "Refresh failed", e)
            messages.post(UiMessage(R.string.file_tags_refresh_failed))
        }
        null
    }

    suspend fun tagInfo(track: TrackEntity): TagInfo = tags.info(track.trackKey)

    /** 手动修正（需求 M-4）。每个维度总有一个标签，旧版本的"都不是"读成非运动 / 非古典。 */
    suspend fun setTag(track: TrackEntity, dimension: TagDimension, tag: Tag?) = tags.setManual(track.trackKey, dimension, tag)

    /** 恢复自动识别。 */
    suspend fun resetTag(track: TrackEntity, dimension: TagDimension) = tags.clearManual(track.trackKey, dimension)

    private val _track = MutableStateFlow<TrackEntity?>(null)
    val track = _track.asStateFlow()

    /** 菜单里"多选"要做的事；打开菜单的列表不支持多选时为 null。 */
    var onSelect: (() -> Unit)? = null
        private set

    fun show(track: TrackEntity, onSelect: (() -> Unit)? = null) {
        this.onSelect = onSelect
        _track.value = track
    }

    fun showById(trackId: Long) = viewModelScope.launch { trackDao.byId(trackId)?.let { show(it) } }

    fun dismiss() {
        _track.value = null
    }

    fun playNext(track: TrackEntity) {
        player.playNext(listOf(track))
        messages.post(UiMessage(R.string.added_to_queue))
    }

    fun addToQueue(track: TrackEntity) {
        player.addToQueue(listOf(track))
        messages.post(UiMessage(R.string.added_to_queue))
    }

    suspend fun playlists(): List<PlaylistEntity> = playlists.all()

    fun addToPlaylist(playlist: PlaylistEntity, track: TrackEntity) = viewModelScope.launch {
        playlists.add(playlist.id, listOf(track))
        messages.post(UiMessage(R.string.added_to_playlist, playlist.name))
    }

    fun createPlaylistAndAdd(name: String, track: TrackEntity) = viewModelScope.launch {
        val id = playlists.create(name)
        playlists.add(id, listOf(track))
        messages.post(UiMessage(R.string.added_to_playlist, name.trim()))
    }

    fun addToPlaylist(playlist: PlaylistEntity, tracks: List<TrackEntity>) = viewModelScope.launch {
        playlists.add(playlist.id, tracks)
        messages.post(UiMessage(R.string.added_to_playlist, playlist.name))
    }

    fun createPlaylistAndAdd(name: String, tracks: List<TrackEntity>) = viewModelScope.launch {
        val id = playlists.create(name)
        playlists.add(id, tracks)
        messages.post(UiMessage(R.string.added_to_playlist, name.trim()))
    }

    fun playNext(tracks: List<TrackEntity>) { player.playNext(tracks); messages.post(UiMessage(R.string.added_to_queue)) }
    fun addToQueue(tracks: List<TrackEntity>) { player.addToQueue(tracks); messages.post(UiMessage(R.string.added_to_queue)) }
    suspend fun applyTags(tracks: List<TrackEntity>, edits: Map<TagDimension, Tag?>) = tags.applyManualBatch(tracks, edits)

    suspend fun artistsOf(track: TrackEntity): List<ArtistEntity> = searchDao.artistsOfTrack(track.id)

    fun artistUnavailable() = messages.post(UiMessage(R.string.artist_cover_unavailable))

    suspend fun folderOf(track: TrackEntity) = folderDao.byId(track.folderId)
}

private sealed interface MenuDialog {
    data object Playlist : MenuDialog
    data class Artists(val artists: List<ArtistEntity>, val forCover: Boolean) : MenuDialog
    data object FileTags : MenuDialog
    data object Info : MenuDialog
    data object Tags : MenuDialog
    data object Cover : MenuDialog
    data object Lyrics : MenuDialog
}

/**
 * 在主界面根部放置一次；子页面通过 [LocalTrackMenu] 打开菜单。
 * [extraItems] 用于播放页追加"睡眠定时"等条目。
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun TrackMenuHost(
    viewModel: TrackMenuViewModel = hiltViewModel(),
    content: @Composable () -> Unit,
) {
    val track by viewModel.track.collectAsStateWithLifecycle()
    val onlineCovers by viewModel.onlineCovers.collectAsStateWithLifecycle()
    val onlineLyrics by viewModel.onlineLyrics.collectAsStateWithLifecycle()
    val navigator = LocalNavigator.current
    val scope = rememberCoroutineScope()
    var dialog by remember { mutableStateOf<MenuDialog?>(null) }
    var dialogTrack by remember { mutableStateOf<TrackEntity?>(null) }
    val fileActions = rememberFileActions()

    CompositionLocalProvider(
        LocalTrackMenu provides { track: TrackEntity, onSelect: (() -> Unit)? -> viewModel.show(track, onSelect) },
        LocalTrackMenuById provides { id: Long -> viewModel.showById(id) },
    ) { content() }

    val current = track
    val artistCovers: ArtistCoverViewModel = hiltViewModel()
    fun chooseArtist(song: TrackEntity, artist: ArtistEntity, forCover: Boolean) {
        if (forCover) artistCovers.select(artist.nameKey, song, notify = true)
        else navigator.openArtist(artist.nameKey)
    }
    if (current != null) {
        fun pickArtist(forCover: Boolean) {
            scope.launch {
                val artists = viewModel.artistsOf(current)
                if (viewModel.track.value != current) return@launch
                viewModel.dismiss()
                when (artists.size) {
                    0 -> viewModel.artistUnavailable()
                    1 -> chooseArtist(current, artists.single(), forCover)
                    else -> { dialogTrack = current; dialog = MenuDialog.Artists(artists, forCover) }
                }
            }
        }
        // 菜单项较多，直接完全展开，避免下面的选项被截掉
        ModalBottomSheet(
            onDismissRequest = viewModel::dismiss,
            sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true),
            modifier = Modifier.testTag("track_menu"),
        ) {
            Column(Modifier.navigationBarsPadding().verticalScrollWithScrollbar(rememberScrollState())) {
                Row(
                    Modifier.fillMaxWidth().padding(horizontal = 20.dp, vertical = 4.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Artwork(com.tinyfish.jeekmusic.playback.MediaItemMapper.artworkUri(current.id), 48.dp, cornerRadius = 10.dp)
                    Spacer(Modifier.width(14.dp))
                    Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                        Text(current.title, style = MaterialTheme.typography.titleMedium, maxLines = 2, overflow = TextOverflow.Ellipsis)
                        Text(trackSubtitle(current), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    }
                }
                HorizontalDivider(Modifier.padding(vertical = 8.dp), color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.5f))
                viewModel.onSelect?.let { select ->
                    MenuItem(R.drawable.ic_checklist, R.string.menu_select) { viewModel.dismiss(); select() }
                }
                MenuItem(R.drawable.ic_queue_play_next, R.string.menu_play_next) { viewModel.playNext(current); viewModel.dismiss() }
                MenuItem(R.drawable.ic_queue, R.string.menu_add_to_queue) { viewModel.addToQueue(current); viewModel.dismiss() }
                MenuItem(R.drawable.ic_playlist_add, R.string.menu_add_to_playlist) {
                    dialogTrack = current; dialog = MenuDialog.Playlist; viewModel.dismiss()
                }
                MenuItem(R.drawable.ic_person, R.string.menu_go_to_artist) { pickArtist(forCover = false) }
                MenuItem(R.drawable.ic_image, R.string.menu_set_artist_cover) { pickArtist(forCover = true) }
                current.albumKey?.let { key ->
                    MenuItem(R.drawable.ic_album, R.string.menu_go_to_album) { navigator.openAlbum(key); viewModel.dismiss() }
                }
                MenuItem(R.drawable.ic_folder, R.string.menu_open_folder) {
                    scope.launch {
                        val folder = viewModel.folderOf(current)
                        viewModel.dismiss()
                        if (folder != null) {
                            val name = current.relativePath.trimEnd('/').substringAfterLast('/').ifEmpty { folder.displayName }
                            navigator.openFolder(folder.id, current.relativePath, name)
                        }
                    }
                }
                MenuItem(R.drawable.ic_image, R.string.menu_search_cover) { dialogTrack = current; dialog = MenuDialog.Cover; viewModel.dismiss() }
                MenuItem(R.drawable.ic_lyrics, R.string.menu_search_lyrics) { dialogTrack = current; dialog = MenuDialog.Lyrics; viewModel.dismiss() }
                MenuItem(R.drawable.ic_bolt, R.string.menu_edit_tags) { dialogTrack = current; dialog = MenuDialog.Tags; viewModel.dismiss() }
                if (current.cueTrackNo == null && FileTag.supports(current.fileName)) {
                    MenuItem(R.drawable.ic_edit, R.string.file_tags_edit) {
                        dialogTrack = current; dialog = MenuDialog.FileTags; viewModel.dismiss()
                    }
                }
                MenuItem(R.drawable.ic_info, R.string.menu_song_info) { dialogTrack = current; dialog = MenuDialog.Info; viewModel.dismiss() }
                // CUE 整轨里的歌共用一个文件，不能单独做文件操作（需求 F-10）
                if (current.cueTrackNo == null) {
                    HorizontalDivider(Modifier.padding(vertical = 8.dp), color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.5f))
                    MenuItem(R.drawable.ic_edit, R.string.file_rename) { fileActions.renaming = current; viewModel.dismiss() }
                    MenuItem(R.drawable.ic_drive_file_move, R.string.menu_move_file) { fileActions.moving = listOf(current); viewModel.dismiss() }
                    MenuItem(R.drawable.ic_delete, R.string.menu_delete_file, danger = true) { fileActions.trashing = listOf(current); viewModel.dismiss() }
                }
            }
        }
    }

    val target = dialogTrack
    when (val d = dialog) {
        MenuDialog.Playlist -> if (target != null) AddToPlaylistDialog(viewModel, listOf(target)) { dialog = null }
        is MenuDialog.Artists -> if (target != null) AlertDialog(
            onDismissRequest = { dialog = null },
            title = { Text(stringResource(if (d.forCover) R.string.menu_set_artist_cover else R.string.choose_artist)) },
            text = {
                LazyColumn {
                    items(d.artists) { artist ->
                        Text(
                            artistName(artist),
                            Modifier.fillMaxWidth().clickable { chooseArtist(target, artist, d.forCover); dialog = null }.padding(vertical = 12.dp),
                        )
                    }
                }
            },
            confirmButton = {},
            dismissButton = { TextButton(onClick = { dialog = null }) { Text(stringResource(R.string.cancel)) } },
        )
        MenuDialog.FileTags -> if (target != null) FileTagsDialog(target, viewModel) { dialog = null }
        MenuDialog.Info -> if (target != null) SongInfoDialog(target, viewModel) { dialog = null }
        MenuDialog.Tags -> if (target != null) TagEditDialog(target, viewModel) { dialog = null }
        MenuDialog.Cover -> if (target != null) CoverSearchDialog(target, viewModel, onlineCovers) { dialog = null }
        MenuDialog.Lyrics -> if (target != null) {
            LyricsSearchDialog(target, viewModel, onDismiss = { dialog = null }, onlineLyrics = onlineLyrics, onEnable = viewModel::enableOnlineLyrics)
        }
        null -> Unit
    }
    FileActionDialogs(fileActions)
}

@Composable
private fun MenuItem(icon: Int, label: Int, danger: Boolean = false, onClick: () -> Unit) {
    val tint = if (danger) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant
    val textColor = if (danger) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurface
    Row(
        Modifier.fillMaxWidth().clickable(onClick = onClick).padding(horizontal = 24.dp, vertical = 14.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Icon(painterResource(icon), contentDescription = null, tint = tint)
        Spacer(Modifier.width(20.dp))
        Text(stringResource(label), style = MaterialTheme.typography.bodyLarge, color = textColor)
    }
}

@Composable
internal fun AddToPlaylistDialog(viewModel: TrackMenuViewModel, tracks: List<TrackEntity>, onDismiss: () -> Unit) {
    var lists by remember { mutableStateOf<List<PlaylistEntity>?>(null) }
    var newName by remember { mutableStateOf("") }
    LaunchedEffect(Unit) { lists = viewModel.playlists() }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(stringResource(R.string.menu_add_to_playlist)) },
        text = {
            Column {
                val listState = rememberLazyListState()
                LazyColumn(Modifier.heightIn(max = 280.dp).verticalScrollbar(listState), state = listState) {
                    items(lists.orEmpty(), key = { it.id }) { playlist ->
                        Text(
                            playlist.name,
                            Modifier.fillMaxWidth().clickable { viewModel.addToPlaylist(playlist, tracks); onDismiss() }.padding(vertical = 12.dp),
                        )
                    }
                }
                OutlinedTextField(
                    value = newName,
                    onValueChange = { newName = it },
                    label = { Text(stringResource(R.string.playlist_new)) },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth().testTag("new_playlist_name"),
                )
            }
        },
        confirmButton = {
            TextButton(enabled = newName.isNotBlank(), onClick = { viewModel.createPlaylistAndAdd(newName, tracks); onDismiss() }) {
                Text(stringResource(R.string.create))
            }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text(stringResource(R.string.cancel)) } },
    )
}

/**
 * 修正智能标签（需求 M-4）：四个维度各一行，"自动"表示用识别结果（括号里是识别出的标签），
 * 其余选项是手动指定；手动结果优先，重新扫描或重新分析后依然保留。
 */
@Composable
private fun TagEditDialog(track: TrackEntity, viewModel: TrackMenuViewModel, onDismiss: () -> Unit) =
    BatchTagDialog(listOf(track), viewModel, onDismiss)

@Composable
private fun SongInfoDialog(track: TrackEntity, viewModel: TrackMenuViewModel, onDismiss: () -> Unit) {
    val manualLabel = stringResource(R.string.tag_manual)
    var tags by remember(track.id) { mutableStateOf<TagInfo?>(null) }
    LaunchedEffect(track.id) { tags = viewModel.tagInfo(track) }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(track.title) },
        text = {
            Column(Modifier.verticalScrollWithScrollbar(rememberScrollState())) {
                InfoRow(R.string.info_path, track.relativePath + track.fileName)
                track.cueTrackNo?.let { cueNo ->
                    val start = formatDuration(track.startMs ?: 0L)
                    val end = track.endMs?.let(::formatDuration) ?: stringResource(R.string.info_cue_end)
                    InfoRow(R.string.info_cue, stringResource(R.string.info_cue_value, cueNo, start, end))
                }
                InfoRow(R.string.info_album, track.album)
                InfoRow(R.string.info_track, listOfNotNull(track.discNo?.let { "$it-" }, track.trackNo?.toString()).joinToString("").ifEmpty { null })
                InfoRow(R.string.info_year, track.year?.toString())
                InfoRow(R.string.info_genre, track.genre)
                InfoRow(R.string.info_duration, formatDuration(track.durationMs))
                InfoRow(R.string.info_format, track.mimeType)
                InfoRow(R.string.info_bitrate, track.bitrate?.let { "$it kbps" })
                InfoRow(R.string.info_sample_rate, track.sampleRate?.let { "$it Hz" })
                if (track.artistInferred) {
                    Text(stringResource(R.string.info_artist_inferred), Modifier.padding(top = 8.dp), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.primary)
                }
                tags?.let { t ->
                    // 智能标签：最终结果，手动修正的标注出来（需求 M-7）
                    val labels = TagDimension.entries.map { d ->
                        (t.tags[d]?.let { tagLabel(it) } ?: "–") + if (d in t.manual) "（$manualLabel）" else ""
                    }
                    InfoRow(R.string.info_tags, labels.joinToString(" · "))
                }
                tags?.features?.takeIf { !it.failed }?.let { f ->
                    val m = f.modelScores()
                    InfoRow(
                        R.string.info_analysis,
                        listOfNotNull(
                            f.bpm?.let { "BPM %.0f (×%.1f)".format(it, f.bpmConfidence) },
                            "%.1f LUFS".format(f.loudness),
                            "LRA %.1f".format(f.loudnessRange),
                            "%.1f onsets/s".format(f.onsetRate),
                            "%.0f Hz".format(f.centroidHz),
                            "low %.0f%%".format(f.lowRatio * 100),
                        ).joinToString(" · ") + (
                            m?.let {
                                "\nvocal %.3f · classical %.3f · sport %.3f · calm %.3f".format(
                                    it.vocal, it.classical, it.energy, it.calm,
                                )
                            } ?: ""
                        ),
                    )
                }
            }
        },
        confirmButton = { TextButton(onClick = onDismiss) { Text(stringResource(R.string.confirm)) } },
    )
}

@Composable
private fun InfoRow(label: Int, value: String?) {
    if (value.isNullOrEmpty()) return
    Column(Modifier.padding(vertical = 4.dp)) {
        Text(stringResource(label), style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
        Text(value, style = MaterialTheme.typography.bodyMedium)
    }
}
