package com.tinyfish.jeekmusic.ui.settings

import com.tinyfish.jeekmusic.ui.components.libraryPathLabel
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.saveable.rememberSaveableStateHolder
import androidx.compose.foundation.lazy.rememberLazyListState
import com.tinyfish.jeekmusic.ui.components.verticalScrollbar
import com.jeektools.update.AppUpdater
import com.jeektools.update.CheckResult
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.systemBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import com.tinyfish.jeekmusic.ui.folders.FolderCover
import com.tinyfish.jeekmusic.ui.folders.rememberFolderCoverPicker
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.pluralStringResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import androidx.hilt.lifecycle.viewmodel.compose.hiltViewModel
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import com.tinyfish.jeekmusic.BuildConfig
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.db.FolderWithCount
import com.tinyfish.jeekmusic.data.db.LibraryFolderEntity
import com.tinyfish.jeekmusic.data.library.LibraryRepository
import com.tinyfish.jeekmusic.data.scanner.LibraryScanner
import com.tinyfish.jeekmusic.data.scanner.ScanState
import com.tinyfish.jeekmusic.data.settings.Settings
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import android.content.Context
import android.content.Intent
import android.net.Uri
import androidx.core.net.toUri
import android.os.Environment
import android.provider.Settings as SystemSettings
import androidx.compose.ui.platform.LocalContext
import androidx.lifecycle.compose.LifecycleResumeEffect
import com.tinyfish.jeekmusic.ui.navigation.MessageBus
import com.tinyfish.jeekmusic.ui.navigation.UiMessage
import com.tinyfish.jeekmusic.analysis.AnalysisScheduler
import com.tinyfish.jeekmusic.analysis.AnalysisStartResult
import com.tinyfish.jeekmusic.analysis.AnalysisState
import com.tinyfish.jeekmusic.analysis.AnalysisStatus
import com.tinyfish.jeekmusic.analysis.TagRepository
import com.tinyfish.jeekmusic.data.lyrics.LyricsRepository
import com.tinyfish.jeekmusic.data.settings.AnalysisMode
import com.tinyfish.jeekmusic.data.settings.CoverSaveMode
import com.tinyfish.jeekmusic.data.settings.OnlineSource
import com.tinyfish.jeekmusic.data.online.SourceCheck
import com.tinyfish.jeekmusic.ui.components.analysisStatusText
import com.tinyfish.jeekmusic.ui.components.sourceName
import androidx.compose.foundation.layout.size
import androidx.compose.material3.CircularProgressIndicator
import kotlinx.coroutines.flow.MutableStateFlow
import com.tinyfish.jeekmusic.data.settings.FetchMode
import com.tinyfish.jeekmusic.data.online.DownloadKind
import com.tinyfish.jeekmusic.data.online.FetchProgress
import com.tinyfish.jeekmusic.data.online.OnlineFetchScheduler
import com.tinyfish.jeekmusic.data.library.EmbedDownloadedScheduler
import androidx.compose.runtime.LaunchedEffect
import com.tinyfish.jeekmusic.data.settings.LyricsSaveLocation
import com.tinyfish.jeekmusic.data.settings.LowPowerMode
import com.tinyfish.jeekmusic.data.settings.ThemeMode
import com.tinyfish.jeekmusic.data.settings.ThemeColor
import com.tinyfish.jeekmusic.ui.navigation.LocalNavigator
import com.tinyfish.jeekmusic.ui.navigation.TopRoute
import com.tinyfish.jeekmusic.ui.components.SubScreenHeader
import com.tinyfish.jeekmusic.ui.components.songCount
import com.tinyfish.jeekmusic.ui.folders.rememberAddFolder
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch
import javax.inject.Inject

@HiltViewModel
class SettingsViewModel @Inject constructor(
    private val library: LibraryRepository,
    private val scanner: LibraryScanner,
    private val settingsRepository: SettingsRepository,
    val sync: com.tinyfish.jeekmusic.data.sync.SyncService,
    val lan: com.tinyfish.jeekmusic.data.sync.LanSyncService,
    private val messages: MessageBus,
    private val tags: TagRepository,
    private val analysis: AnalysisScheduler,
    private val lyrics: LyricsRepository,
    private val updater: AppUpdater,
    private val onlineFetch: OnlineFetchScheduler,
    private val sourceCheck: SourceCheck,
    private val embedDownloaded: EmbedDownloadedScheduler,
) : ViewModel() {
    /** 勾选 / 取消在线来源；至少保留一个（需求 LY-8、C-3）。 */
    fun toggleLyricsSource(source: OnlineSource) = viewModelScope.launch {
        val current = settings.value.lyricsSources
        val next = if (source in current) current - source else current + source
        if (next.isNotEmpty()) settingsRepository.setLyricsSources(next)
    }

    fun toggleCoverSource(source: OnlineSource) = viewModelScope.launch {
        val current = settings.value.coverSources
        val next = if (source in current) current - source else current + source
        if (next.isNotEmpty()) settingsRepository.setCoverSources(next)
    }

    /** 连接检测：null 表示没在显示；结果为 null 表示正在检测。 */
    private val _sourceCheck = MutableStateFlow<SourceCheckState?>(null)
    val sourceCheckState: StateFlow<SourceCheckState?> = _sourceCheck

    fun checkSources(sources: List<OnlineSource>) {
        _sourceCheck.value = SourceCheckState(null)
        viewModelScope.launch {
            val results = sourceCheck.check(sources)
            // 检测期间关掉了对话框就不再显示
            if (_sourceCheck.value != null) _sourceCheck.value = SourceCheckState(results)
        }
    }

    fun dismissSourceCheck() {
        _sourceCheck.value = null
    }

    fun setAutoUpdateCheck(enabled: Boolean) = viewModelScope.launch { settingsRepository.setAutoUpdateCheck(enabled) }

    private val _checkingUpdate = MutableStateFlow(false)
    val checkingUpdate: StateFlow<Boolean> = _checkingUpdate

    /** 手动检查更新；有新版本时由最外层的更新提示接管（需求 U-6）。 */
    fun checkUpdate() {
        if (_checkingUpdate.value) return
        _checkingUpdate.value = true
        viewModelScope.launch {
            try {
                when (updater.checkNow()) {
                    CheckResult.UP_TO_DATE -> messages.post(UiMessage(R.string.update_up_to_date))
                    CheckResult.FAILED -> messages.post(UiMessage(R.string.update_check_failed))
                    CheckResult.UPDATE_AVAILABLE -> Unit
                }
            } finally {
                _checkingUpdate.value = false
            }
        }
    }

    val folders: StateFlow<List<FolderWithCount>> = library.folders
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), emptyList())
    val settings: StateFlow<Settings> = settingsRepository.settings
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), Settings())
    val scanState: StateFlow<ScanState> = scanner.state

    fun removeFolder(folder: LibraryFolderEntity) = viewModelScope.launch { library.removeFolder(folder) }
    fun setLibraryFolderSyncEnabled(folder: LibraryFolderEntity, enabled: Boolean) = viewModelScope.launch {
        runCatching { lan.setLibraryFolderSyncEnabled(folder, enabled) }
            .onFailure { err ->
                val res = when (err) {
                    is com.tinyfish.jeekmusic.data.sync.LanMappingBusyException -> R.string.folder_sync_busy
                    is com.tinyfish.jeekmusic.data.sync.LanLocalDeferred -> R.string.folder_sync_pending_transactions
                    else -> R.string.folder_sync_toggle_failed
                }
                messages.post(UiMessage(res))
            }
    }
    fun rescan() = scanner.requestScan(full = false, recheckCue = true)
    fun rebuild() = scanner.requestScan(full = true)
    fun setThemeColor(color: ThemeColor) = viewModelScope.launch { settingsRepository.setThemeColor(color) }
    fun setTheme(mode: ThemeMode) = viewModelScope.launch { settingsRepository.setThemeMode(mode) }
    fun setLowPower(mode: LowPowerMode) = viewModelScope.launch { settingsRepository.setLowPowerMode(mode) }

    val pendingAnalysis: StateFlow<Int> = tags.pendingCount()
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), 0)

    val analysisStatus: StateFlow<AnalysisStatus> = analysis.status()
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), AnalysisStatus())

    fun setAnalysisMode(mode: AnalysisMode) = viewModelScope.launch {
        settingsRepository.setAnalysisMode(mode)
        analysis.modeChanged()
    }

    fun analyzeNow() = viewModelScope.launch {
        val message = when (analysis.runNow()) {
            AnalysisStartResult.STARTED -> R.string.mood_analysis_started
            AnalysisStartResult.WAITING_BATTERY -> R.string.mood_analysis_waiting_battery_toast
            AnalysisStartResult.ALREADY_RUNNING -> R.string.mood_analysis_already_running
        }
        messages.post(UiMessage(message))
    }

    fun stopAnalysis() = viewModelScope.launch {
        analysis.cancel()
        messages.post(UiMessage(R.string.mood_analysis_stopped))
    }

    fun setOnlineLyrics(enabled: Boolean) = viewModelScope.launch {
        settingsRepository.setOnlineLyrics(enabled)
        if (enabled) onlineFetch.scheduleAuto() else onlineFetch.cancel(DownloadKind.LYRICS)
    }
    fun setLyricsFetchMode(mode: FetchMode) = viewModelScope.launch {
        settingsRepository.setLyricsFetchMode(mode)
        onlineFetch.onModeChanged()
    }
    fun setLyricsSaveLocation(location: LyricsSaveLocation) = viewModelScope.launch {
        settingsRepository.setLyricsSaveLocation(location)
        embedDownloaded.schedule()
    }
    fun setOnlineCovers(enabled: Boolean) = viewModelScope.launch {
        settingsRepository.setOnlineCovers(enabled)
        if (enabled) onlineFetch.scheduleAuto() else onlineFetch.cancel(DownloadKind.COVERS)
    }
    fun setCoverFetchMode(mode: FetchMode) = viewModelScope.launch {
        settingsRepository.setCoverFetchMode(mode)
        onlineFetch.onModeChanged()
    }
    fun setCoverSaveMode(mode: CoverSaveMode) = viewModelScope.launch {
        settingsRepository.setCoverSaveMode(mode)
        embedDownloaded.schedule()
    }

    /** 选择写入文件后去授予了"所有文件访问权限"：把已下载的写进去（需求 C-7、LY-14）。 */
    fun onAllFilesAccessGranted() = viewModelScope.launch { embedDownloaded.schedule() }

    val coverProgress: StateFlow<FetchProgress?> = onlineFetch.progress(DownloadKind.COVERS)
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)
    val lyricsProgress: StateFlow<FetchProgress?> = onlineFetch.progress(DownloadKind.LYRICS)
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    /** 正在获取时再点一下是停止；在等网络时点一下是立即用当前网络获取。 */
    fun toggleFetch(kind: DownloadKind) = viewModelScope.launch {
        val progress = if (kind == DownloadKind.COVERS) coverProgress.value else lyricsProgress.value
        if (progress?.running == true) onlineFetch.cancel(kind) else onlineFetch.start(kind)
    }

    fun clearLyricsCache() = viewModelScope.launch {
        lyrics.clearCache()
        messages.post(UiMessage(R.string.lyrics_cache_cleared))
    }
}

@Composable
fun SettingsScreen(onBack: () -> Unit, viewModel: SettingsViewModel = hiltViewModel()) {
    val folders by viewModel.folders.collectAsStateWithLifecycle()
    val settings by viewModel.settings.collectAsStateWithLifecycle()
    val scanState by viewModel.scanState.collectAsStateWithLifecycle()
    val addFolder = rememberAddFolder()
    val openFolderCoverPicker = rememberFolderCoverPicker()
    val navigator = LocalNavigator.current
    val pendingAnalysis by viewModel.pendingAnalysis.collectAsStateWithLifecycle()
    val analysisStatus by viewModel.analysisStatus.collectAsStateWithLifecycle()
    val coverProgress by viewModel.coverProgress.collectAsStateWithLifecycle()
    val lyricsProgress by viewModel.lyricsProgress.collectAsStateWithLifecycle()
    val sourceCheckState by viewModel.sourceCheckState.collectAsStateWithLifecycle()
    var removing by remember { mutableStateOf<LibraryFolderEntity?>(null) }
    var confirmOnline by remember { mutableStateOf(false) }
    var confirmCovers by remember { mutableStateOf(false) }
    // 对整个曲库获取缺失的封面 / 歌词前先确认（需求 C-3、LY-8）
    var confirmFetch by remember { mutableStateOf<DownloadKind?>(null) }
    fun fetchClicked(kind: DownloadKind, progress: FetchProgress?) {
        if (progress?.running == true) viewModel.toggleFetch(kind) else confirmFetch = kind
    }
    // 选择"写入音乐文件"但还没有"所有文件访问权限"时：说明后去授权，[askAllFiles] 是确认后要应用的选择
    var askAllFiles by remember { mutableStateOf<(() -> Unit)?>(null) }
    val allFilesAccess = rememberAllFilesAccess()
    LaunchedEffect(allFilesAccess) { if (allFilesAccess) viewModel.onAllFilesAccessGranted() }
    val context = LocalContext.current
    var showLicenses by remember { mutableStateOf(false) }

    var savedPage by rememberSaveable { mutableStateOf<SettingsPage?>(null) }
    // Historical data-sync saved states reopen the unified sync page.
    val page = if (savedPage == SettingsPage.DATA) SettingsPage.DEVICES else savedPage
    val pageStates = rememberSaveableStateHolder()
    val goBack: () -> Unit = { if (page == null) onBack() else savedPage = null }
    BackHandler(enabled = page != null) { savedPage = null }
    val checkingUpdate by viewModel.checkingUpdate.collectAsStateWithLifecycle()
    val lanStatus by viewModel.lan.status.collectAsStateWithLifecycle()
    val lanRevision by viewModel.lan.revision.collectAsStateWithLifecycle()
    val lanStoreRevision by viewModel.lan.store.revision.collectAsStateWithLifecycle()
    val lanLiveRoutes by viewModel.lan.liveRoutes.collectAsStateWithLifecycle()
    val peers = remember(lanRevision, lanStoreRevision) { viewModel.lan.store.peers() }
    val selectedPeerId = remember(lanRevision, lanStoreRevision) { viewModel.lan.store.selectedPeerId() }
    val selectedPeer = remember(peers, selectedPeerId) {
        peers.singleOrNull { it.optString("peerId") == selectedPeerId } ?: peers.firstOrNull()
    }
    val paired = peers.isNotEmpty()

    Column(Modifier.fillMaxSize().systemBarsPadding().testTag("settings")) {
        SubScreenHeader(title = stringResource(page?.title ?: R.string.settings_title), onBack = goBack)
        // Each page owns a saved scroll position, including when another top-level editor is opened.
        pageStates.SaveableStateProvider(page?.name ?: "home") {
            val listState = rememberLazyListState()
            val librarySummary = if (scanState is ScanState.Running) stringResource(R.string.settings_group_scanning)
                else pluralStringResource(R.plurals.settings_group_library_summary, folders.size, folders.size)
            val lyricsStatus = fetchSummary(lyricsProgress)
            val coversStatus = fetchSummary(coverProgress)
            val analysisSummary = analysisHomeSummary(pendingAnalysis, analysisStatus)
            val deviceSummary = when {
                lanStatus.running && !lanStatus.quiet -> stringResource(R.string.settings_group_sync_running)
                paired && selectedPeer != null -> {
                    val live = lanLiveRoutes[selectedPeer.optString("peerId")] as? com.tinyfish.jeekmusic.data.sync.LanConnectionRoute.Connected
                    val summary = com.tinyfish.jeekmusic.data.sync.LanPeerRoute.describe(selectedPeer)
                    when {
                        live != null -> stringResource(
                            if (live.viaLan) R.string.settings_group_device_paired_lan else R.string.settings_group_device_paired_external,
                            live.endpoint,
                        )
                        summary.lastViaLan != null && !summary.lastEndpoint.isNullOrEmpty() -> stringResource(
                            if (summary.lastViaLan) R.string.settings_group_device_paired_lan else R.string.settings_group_device_paired_external,
                            summary.lastEndpoint,
                        )
                        else -> stringResource(R.string.settings_group_device_paired)
                    }
                }
                else -> stringResource(R.string.settings_group_device_summary)
            }
            LazyColumn(Modifier.fillMaxSize().verticalScrollbar(listState, draggable = true), state = listState,
                contentPadding = PaddingValues(bottom = 24.dp)) {
                if (page == null) {
                    settingsHome(
                        onOpen = { savedPage = it },
                        librarySummary = librarySummary,
                        lyricsEnabled = settings.onlineLyrics,
                        coversEnabled = settings.onlineCovers,
                        lyricsStatus = lyricsStatus,
                        coversStatus = coversStatus,
                        analysisSummary = analysisSummary,
                        deviceSummary = deviceSummary,
                        version = BuildConfig.VERSION_NAME,
                        checkingUpdate = checkingUpdate,
                        onCheckUpdate = viewModel::checkUpdate,
                    )
                }
                if (page == SettingsPage.LIBRARY) {
                    item { SettingsSectionHeader(stringResource(R.string.settings_library)) }
                    items(folders, key = { it.folder.id }) { (folder, count) ->
                        var menuOpen by remember(folder.id) { mutableStateOf(false) }
                        val syncEnabled = remember(folder, lanStoreRevision) {
                            viewModel.lan.isLibraryFolderSyncEnabled(folder)
                        }
                        val syncStateLabel = stringResource(
                            if (syncEnabled) R.string.folder_sync_enabled_short else R.string.folder_sync_local_only_short,
                        )
                        Row(
                            Modifier
                                .fillMaxWidth()
                                .pointerInput(folder.id) {
                                    detectTapGestures(onLongPress = { menuOpen = true })
                                }
                                .padding(start = 16.dp, end = 4.dp, top = 4.dp, bottom = 4.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            FolderCover(folder.id, folder.relativePath)
                            Spacer(Modifier.width(16.dp))
                            Column(Modifier.weight(1f)) {
                                Text(folder.displayName)
                                Text(
                                    "${libraryPathLabel(folder.relativePath).ifEmpty { "/" }} · ${songCount(count)} · $syncStateLabel",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }
                            Switch(
                                checked = syncEnabled,
                                enabled = !lanStatus.running,
                                onCheckedChange = { checked -> viewModel.setLibraryFolderSyncEnabled(folder, checked) },
                                modifier = Modifier.testTag("library_folder_sync_${folder.id}"),
                            )
                            Box {
                                IconButton(
                                    onClick = { menuOpen = true },
                                    modifier = Modifier.testTag("settings_folder_more:${folder.id}"),
                                ) {
                                    Icon(
                                        painterResource(R.drawable.ic_more_vert),
                                        contentDescription = stringResource(R.string.action_more),
                                    )
                                }
                                DropdownMenu(expanded = menuOpen, onDismissRequest = { menuOpen = false }) {
                                    DropdownMenuItem(
                                        text = { Text(stringResource(R.string.menu_set_cover)) },
                                        onClick = {
                                            menuOpen = false
                                            openFolderCoverPicker(folder.id, folder.relativePath, folder.displayName)
                                        },
                                        leadingIcon = { Icon(painterResource(R.drawable.ic_image), contentDescription = null) },
                                        modifier = Modifier.testTag("folder_set_cover"),
                                    )
                                    DropdownMenuItem(
                                        text = { Text(stringResource(R.string.action_remove)) },
                                        onClick = {
                                            menuOpen = false
                                            removing = folder
                                        },
                                        leadingIcon = { Icon(painterResource(R.drawable.ic_delete), contentDescription = null) },
                                        modifier = Modifier.testTag("settings_folder_remove"),
                                    )
                                }
                            }
                        }
                    }
                    item {
                        SettingItem(
                            title = stringResource(R.string.action_add_folder),
                            icon = R.drawable.ic_add,
                            onClick = addFolder,
                            modifier = Modifier.testTag("settings_add_folder"),
                        )
                    }
                    item {
                        val running = scanState as? ScanState.Running
                        SettingAction(
                            title = stringResource(R.string.settings_rescan),
                            summary = running?.let { stringResource(R.string.scan_progress, it.done, it.total) }
                                ?: stringResource(R.string.settings_rescan_summary),
                            icon = R.drawable.ic_refresh,
                            onClick = viewModel::rescan,
                        )
                    }
                    item {
                        SettingAction(
                            title = stringResource(R.string.settings_rebuild),
                            summary = stringResource(R.string.settings_rebuild_summary),
                            onClick = viewModel::rebuild,
                        )
                    }
                    if (settings.unsupportedFileCount > 0) {
                        item {
                            Text(
                                pluralStringResource(R.plurals.settings_unsupported_files, settings.unsupportedFileCount, settings.unsupportedFileCount),
                                Modifier.padding(horizontal = 16.dp, vertical = 8.dp),
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                    }

                    item {
                        SettingItem(
                            title = stringResource(R.string.settings_artists),
                            summary = stringResource(R.string.settings_artists_summary),
                            icon = R.drawable.ic_person,
                            onClick = { navigator.open(TopRoute.ArtistSettings) },
                            modifier = Modifier.testTag("open_artist_settings"),
                        )
                    }
                }
                if (page == SettingsPage.PLAYBACK) {
                    item { SettingsSectionHeader(stringResource(R.string.settings_low_power)) }
                    items(LowPowerMode.entries) { mode ->
                        SettingRadio(
                            title = stringResource(when (mode) {
                                LowPowerMode.BACKGROUND -> R.string.low_power_background
                                LowPowerMode.ALWAYS -> R.string.low_power_always
                                LowPowerMode.OFF -> R.string.low_power_off
                            }),
                            selected = settings.lowPowerMode == mode, onClick = { viewModel.setLowPower(mode) },
                            modifier = Modifier.testTag("low_power_${mode.name}"),
                            summary = if (mode == LowPowerMode.ALWAYS) stringResource(R.string.low_power_always_summary) else null,
                        )
                    }
                }
                if (page == SettingsPage.APPEARANCE) {
                    item {
                        SettingItem(
                            title = stringResource(R.string.settings_tabs),
                            summary = stringResource(R.string.settings_tabs_summary),
                            icon = R.drawable.ic_push_pin,
                            onClick = { navigator.open(TopRoute.TabManager) },
                            modifier = Modifier.testTag("open_tab_manager"),
                        )
                    }
                    item { SettingsSectionHeader(stringResource(R.string.theme_color)) }
                    item { ThemeColorPicker(settings.themeColor, viewModel::setThemeColor) }
                    item { SettingsSectionHeader(stringResource(R.string.theme_mode)) }
                    items(ThemeMode.entries) { mode ->
                        SettingRadio(
                            title = stringResource(when (mode) {
                                ThemeMode.SYSTEM -> R.string.theme_system
                                ThemeMode.LIGHT -> R.string.theme_light
                                ThemeMode.DARK -> R.string.theme_dark
                            }), selected = settings.themeMode == mode, onClick = { viewModel.setTheme(mode) },
                            modifier = Modifier.testTag("theme_${mode.name}"),
                        )
                    }
                }
                if (page == SettingsPage.LYRICS) {
                    item {
                        SwitchRow(
                            title = stringResource(R.string.online_lyrics),
                            summary = stringResource(R.string.online_lyrics_summary),
                            checked = settings.onlineLyrics,
                            // 开启时先说明会发送哪些信息、发给谁（需求 LY-9）
                            onChange = { if (it) confirmOnline = true else viewModel.setOnlineLyrics(false) },
                            modifier = Modifier.testTag("online_lyrics"),
                        )
                    }
                    if (settings.onlineLyrics) {
                        item { SettingsSectionHeader(stringResource(R.string.online_sources)) }
                        items(OnlineSource.FOR_LYRICS) { source ->
                            SourceRow(source, enabled = source !in settings.lyricsSources || settings.lyricsSources.size > 1, checked = source in settings.lyricsSources, onClick = { viewModel.toggleLyricsSource(source) }, modifier = Modifier.testTag("lyrics_source_${source.name}"))
                        }
                        item {
                            SettingAction(
                                title = stringResource(R.string.source_check),
                                summary = stringResource(R.string.source_check_summary),
                                onClick = { viewModel.checkSources(OnlineSource.FOR_LYRICS) },
                                modifier = Modifier.testTag("check_lyrics_sources"),
                            )
                        }
                        item {
                            val progress = lyricsProgress
                            SettingAction(
                                title = stringResource(if (progress?.running == true) R.string.list_download_stop else R.string.lyrics_fetch_missing),
                                summary = when {
                                    progress == null -> stringResource(R.string.lyrics_fetch_summary)
                                    progress.waiting -> stringResource(R.string.cover_fetch_waiting)
                                    progress.checking -> stringResource(R.string.lyrics_fetch_checking)
                                    progress.running -> stringResource(R.string.cover_fetch_progress, progress.done, progress.total, progress.found)
                                    else -> stringResource(R.string.lyrics_fetch_done, progress.found, progress.missing)
                                },
                                onClick = { fetchClicked(DownloadKind.LYRICS, progress) },
                                modifier = Modifier.testTag("fetch_lyrics"),
                            )
                        }
                        item { SettingsSectionHeader(stringResource(R.string.lyrics_fetch_mode)) }
                        items(FetchMode.entries) { mode ->
                            RadioRow(
                                selected = settings.lyricsFetchMode == mode,
                                text = stringResource(
                                    when (mode) {
                                        FetchMode.MANUAL -> R.string.lyrics_fetch_manual
                                        FetchMode.AUTO -> R.string.lyrics_fetch_auto
                                        FetchMode.WIFI -> R.string.lyrics_fetch_wifi
                                    },
                                ),
                                summary = if (mode == FetchMode.MANUAL) null else stringResource(R.string.auto_fetch_lyrics_summary),
                                onClick = { viewModel.setLyricsFetchMode(mode) },
                                modifier = Modifier.testTag("lyrics_fetch_${mode.name}"),
                            )
                        }
                        item { SettingsSectionHeader(stringResource(R.string.lyrics_save_location)) }
                        items(LyricsSaveLocation.entries) { location ->
                            val (title, summary) = when (location) {
                                LyricsSaveLocation.SIDECAR -> R.string.lyrics_save_folder to R.string.lyrics_save_folder_summary
                                LyricsSaveLocation.HIDDEN_FOLDER -> R.string.lyrics_save_hidden to R.string.lyrics_save_hidden_summary
                                LyricsSaveLocation.EMBED -> R.string.lyrics_save_embed to R.string.lyrics_save_embed_summary
                                LyricsSaveLocation.APP_CACHE -> R.string.lyrics_save_app to null
                            }
                            val embed = location == LyricsSaveLocation.EMBED
                            val missing = embed && settings.lyricsSaveLocation == location && !allFilesAccess
                            RadioRow(
                                selected = settings.lyricsSaveLocation == location,
                                text = stringResource(title),
                                summary = if (missing) stringResource(R.string.all_files_missing) else summary?.let { stringResource(it) },
                                warning = missing,
                                onClick = {
                                    // 写入文件要"所有文件访问权限"才能保持修改时间不变，先说明再去授权
                                    if (embed && !allFilesAccess) askAllFiles = { viewModel.setLyricsSaveLocation(location) } else viewModel.setLyricsSaveLocation(location)
                                },
                                modifier = Modifier.testTag("lyrics_save_${location.name}"),
                            )
                        }
                        item { SettingAction(title = stringResource(R.string.lyrics_clear_cache), onClick = viewModel::clearLyricsCache) }
                    }
                }
                if (page == SettingsPage.COVERS) {
                    item {
                        SwitchRow(
                            title = stringResource(R.string.online_covers),
                            summary = stringResource(R.string.online_covers_summary),
                            checked = settings.onlineCovers,
                            // 开启时先说明会发送哪些信息、发给谁（需求 C-3）
                            onChange = { if (it) confirmCovers = true else viewModel.setOnlineCovers(false) },
                            modifier = Modifier.testTag("online_covers"),
                        )
                    }
                    if (settings.onlineCovers) {
                        item { SettingsSectionHeader(stringResource(R.string.online_sources)) }
                        items(OnlineSource.FOR_COVERS) { source ->
                            SourceRow(source, enabled = source !in settings.coverSources || settings.coverSources.size > 1, checked = source in settings.coverSources, onClick = { viewModel.toggleCoverSource(source) }, modifier = Modifier.testTag("cover_source_${source.name}"))
                        }
                        item {
                            SettingAction(
                                title = stringResource(R.string.source_check),
                                summary = stringResource(R.string.source_check_summary),
                                onClick = { viewModel.checkSources(OnlineSource.FOR_COVERS) },
                                modifier = Modifier.testTag("check_cover_sources"),
                            )
                        }
                        item {
                            val progress = coverProgress
                            SettingAction(
                                title = stringResource(if (progress?.running == true) R.string.list_download_stop else R.string.cover_fetch_missing),
                                summary = when {
                                    progress == null -> stringResource(R.string.cover_fetch_summary)
                                    progress.waiting -> stringResource(R.string.cover_fetch_waiting)
                                    progress.checking -> stringResource(R.string.cover_fetch_checking)
                                    progress.running -> stringResource(R.string.cover_fetch_progress, progress.done, progress.total, progress.found)
                                    else -> stringResource(R.string.cover_fetch_done, progress.found, progress.missing)
                                },
                                onClick = { fetchClicked(DownloadKind.COVERS, progress) },
                                modifier = Modifier.testTag("fetch_covers"),
                            )
                        }
                        item { SettingsSectionHeader(stringResource(R.string.cover_fetch_mode)) }
                        items(FetchMode.entries) { mode ->
                            RadioRow(
                                selected = settings.coverFetchMode == mode,
                                text = stringResource(
                                    when (mode) {
                                        FetchMode.MANUAL -> R.string.cover_fetch_manual
                                        FetchMode.AUTO -> R.string.cover_fetch_auto
                                        FetchMode.WIFI -> R.string.cover_fetch_wifi
                                    },
                                ),
                                onClick = { viewModel.setCoverFetchMode(mode) },
                                modifier = Modifier.testTag("cover_fetch_${mode.name}"),
                            )
                        }
                        item { SettingsSectionHeader(stringResource(R.string.cover_save_mode)) }
                        items(CoverSaveMode.entries) { mode ->
                            val (title, summary) = when (mode) {
                                CoverSaveMode.HIDDEN_FOLDER -> R.string.cover_save_hidden to R.string.cover_save_hidden_summary
                                CoverSaveMode.EMBED -> R.string.cover_save_embed to R.string.cover_save_embed_summary
                                CoverSaveMode.SIDECAR -> R.string.cover_save_sidecar to R.string.cover_save_sidecar_summary
                            }
                            val embed = mode == CoverSaveMode.EMBED
                            val missing = embed && settings.coverSaveMode == mode && !allFilesAccess
                            RadioRow(
                                selected = settings.coverSaveMode == mode,
                                text = stringResource(title),
                                summary = stringResource(if (missing) R.string.all_files_missing else summary),
                                warning = missing,
                                onClick = { if (embed && !allFilesAccess) askAllFiles = { viewModel.setCoverSaveMode(mode) } else viewModel.setCoverSaveMode(mode) },
                                modifier = Modifier.testTag("cover_mode_${mode.name}"),
                            )
                        }
                    }
                }
                if (page == SettingsPage.ANALYSIS) {
                    item {
                        AnalysisActionSection(
                            pending = pendingAnalysis,
                            status = analysisStatus,
                            onStart = viewModel::analyzeNow,
                            onStop = viewModel::stopAnalysis,
                        )
                    }
                    item { SettingsSectionHeader(stringResource(R.string.settings_analysis_mode)) }
                    items(AnalysisMode.entries) { mode ->
                        RadioRow(
                            selected = settings.analysisMode == mode,
                            text = stringResource(when (mode) {
                                AnalysisMode.CHARGING -> R.string.analysis_charging
                                AnalysisMode.ANYTIME -> R.string.analysis_anytime
                                AnalysisMode.MANUAL -> R.string.analysis_manual
                            }),
                            onClick = { viewModel.setAnalysisMode(mode) },
                        )
                    }

                }
                if (page == SettingsPage.PREFERENCE) { item { com.tinyfish.jeekmusic.ui.preference.PreferencePanel() } }
                if (page == SettingsPage.DEVICES) {
                    item { LanSyncSettings(viewModel.lan, folders) }
                    item { SyncSettings(viewModel.sync) }
                }
                if (page == SettingsPage.ABOUT) {
                    item { com.tinyfish.jeekmusic.ui.main.UpdateDiagnosticsAction() }
                    // 检查更新放在最前面，打开设置就能点到，不用滚到底（需求 U-6）
                    item {
                        val pairedPc = paired
                        val versionSummary = stringResource(R.string.settings_version, BuildConfig.VERSION_NAME)
                        SettingAction(
                            title = stringResource(R.string.update_check_now),
                            summary = when {
                                checkingUpdate -> stringResource(R.string.update_checking)
                                pairedPc -> "$versionSummary · ${stringResource(R.string.update_paired_pc_summary)}"
                                else -> versionSummary
                            },
                            onClick = viewModel::checkUpdate,
                            enabled = !checkingUpdate,
                            modifier = Modifier.testTag("check_update"),
                        )
                    }
                    item {
                        SwitchRow(
                            title = stringResource(R.string.update_auto_check),
                            summary = stringResource(R.string.update_auto_check_summary),
                            checked = settings.autoUpdateCheck,
                            onChange = viewModel::setAutoUpdateCheck,
                            modifier = Modifier.testTag("auto_update"),
                        )
                    }
                    item { SettingItem(title = stringResource(R.string.settings_licenses), onClick = { showLicenses = true }) }
                    item { SettingItem(title = stringResource(R.string.settings_source), summary = "github.com/tifish/JeekMusic") }
                }
            }
        }
    }

    if (showLicenses) LicensesDialog(onDismiss = { showLicenses = false })

    sourceCheckState?.let { state ->
        AlertDialog(
            onDismissRequest = viewModel::dismissSourceCheck,
            title = { Text(stringResource(R.string.source_check)) },
            text = {
                val results = state.results
                if (results == null) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        CircularProgressIndicator(Modifier.size(24.dp))
                        Spacer(Modifier.width(16.dp))
                        Text(stringResource(R.string.source_checking))
                    }
                } else {
                    Column {
                        results.forEach { r ->
                            Row(Modifier.fillMaxWidth().padding(vertical = 4.dp)) {
                                Text(
                                    if (r.imageHost) stringResource(R.string.source_images, sourceName(r.source)) else sourceName(r.source),
                                    Modifier.weight(1f),
                                )
                                Text(
                                    r.millis?.let { stringResource(R.string.source_ok, it) } ?: stringResource(R.string.source_failed),
                                    color = if (r.millis == null) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.primary,
                                )
                            }
                        }
                        Text(stringResource(R.string.source_check_hint), Modifier.padding(top = 8.dp), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                }
            },
            confirmButton = { TextButton(onClick = viewModel::dismissSourceCheck) { Text(stringResource(R.string.confirm)) } },
        )
    }

    askAllFiles?.let { apply ->
        AlertDialog(
            onDismissRequest = { askAllFiles = null },
            title = { Text(stringResource(R.string.all_files_title)) },
            text = { Text(stringResource(R.string.all_files_message)) },
            confirmButton = {
                TextButton(onClick = {
                    apply()
                    askAllFiles = null
                    openAllFilesSettings(context)
                }) { Text(stringResource(R.string.all_files_grant)) }
            },
            dismissButton = { TextButton(onClick = { askAllFiles = null }) { Text(stringResource(R.string.cancel)) } },
        )
    }

    confirmFetch?.let { kind ->
        val covers = kind == DownloadKind.COVERS
        val embed = if (covers) settings.coverSaveMode == CoverSaveMode.EMBED else settings.lyricsSaveLocation == LyricsSaveLocation.EMBED
        AlertDialog(
            onDismissRequest = { confirmFetch = null },
            title = { Text(stringResource(if (covers) R.string.cover_fetch_confirm_title else R.string.lyrics_fetch_confirm_title)) },
            text = {
                Text(
                    stringResource(if (covers) R.string.cover_fetch_confirm else R.string.lyrics_fetch_confirm) +
                        if (embed) "\n\n" + stringResource(R.string.fetch_confirm_embed) else "",
                )
            },
            confirmButton = {
                TextButton(onClick = { viewModel.toggleFetch(kind); confirmFetch = null }, modifier = Modifier.testTag("confirm_fetch")) {
                    Text(stringResource(R.string.fetch_confirm_start))
                }
            },
            dismissButton = { TextButton(onClick = { confirmFetch = null }) { Text(stringResource(R.string.cancel)) } },
        )
    }

    if (confirmCovers) {
        AlertDialog(
            onDismissRequest = { confirmCovers = false },
            title = { Text(stringResource(R.string.online_covers_privacy_title)) },
            text = { Text(stringResource(R.string.online_covers_privacy)) },
            confirmButton = { TextButton(onClick = { viewModel.setOnlineCovers(true); confirmCovers = false }) { Text(stringResource(R.string.confirm)) } },
            dismissButton = { TextButton(onClick = { confirmCovers = false }) { Text(stringResource(R.string.cancel)) } },
        )
    }

    if (confirmOnline) {
        AlertDialog(
            onDismissRequest = { confirmOnline = false },
            title = { Text(stringResource(R.string.online_lyrics_privacy_title)) },
            text = { Text(stringResource(R.string.online_lyrics_privacy)) },
            confirmButton = { TextButton(onClick = { viewModel.setOnlineLyrics(true); confirmOnline = false }) { Text(stringResource(R.string.confirm)) } },
            dismissButton = { TextButton(onClick = { confirmOnline = false }) { Text(stringResource(R.string.cancel)) } },
        )
    }

    removing?.let { folder ->
        AlertDialog(
            onDismissRequest = { removing = null },
            title = { Text(stringResource(R.string.settings_remove_folder_title)) },
            text = { Text(stringResource(R.string.settings_remove_folder_message, folder.displayName)) },
            confirmButton = {
                TextButton(onClick = { viewModel.removeFolder(folder); removing = null }) { Text(stringResource(R.string.action_remove)) }
            },
            dismissButton = { TextButton(onClick = { removing = null }) { Text(stringResource(R.string.cancel)) } },
        )
    }
}

@Composable
private fun fetchSummary(progress: FetchProgress?): String? = when {
    progress == null -> null
    progress.waiting -> stringResource(R.string.settings_group_fetch_waiting)
    progress.checking -> stringResource(R.string.settings_group_fetch_checking)
    progress.running -> stringResource(R.string.settings_group_fetching, progress.done, progress.total)
    else -> null
}

@Composable
private fun analysisHomeSummary(pending: Int, status: AnalysisStatus): String = when {
    status.state == AnalysisState.RUNNING -> pluralStringResource(R.plurals.settings_group_analysis_running, pending, pending)
    status.state == AnalysisState.STARTING -> pluralStringResource(R.plurals.settings_group_analysis_starting, pending, pending)
    status.state == AnalysisState.WAITING_BATTERY && pending > 0 ->
        pluralStringResource(R.plurals.settings_group_analysis_waiting_battery, pending, pending)
    pending > 0 -> pluralStringResource(R.plurals.settings_group_pending, pending, pending)
    else -> stringResource(R.string.settings_group_analysis_done)
}

@Composable
private fun AnalysisActionSection(
    pending: Int,
    status: AnalysisStatus,
    onStart: () -> Unit,
    onStop: () -> Unit,
) {
    val cancellable = status.cancellable
    Column(
        Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 8.dp),
        verticalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        OutlinedButton(
            onClick = if (cancellable) onStop else onStart,
            enabled = cancellable || pending > 0,
            modifier = Modifier.testTag("settings_analyze_now").heightIn(min = 48.dp),
        ) {
            if (status.active) {
                CircularProgressIndicator(Modifier.size(16.dp), strokeWidth = 2.dp)
                Spacer(Modifier.width(8.dp))
            }
            Text(stringResource(if (cancellable) R.string.mood_analyze_stop else R.string.mood_analyze_now))
        }
        if (status.active) {
            val progressModifier = Modifier.fillMaxWidth().testTag("settings_analysis_progress")
            if (status.state == AnalysisState.RUNNING && status.total > 0 && status.done > 0) {
                LinearProgressIndicator(
                    progress = { (status.done.toFloat() / status.total).coerceIn(0f, 1f) },
                    modifier = progressModifier,
                )
            } else {
                LinearProgressIndicator(modifier = progressModifier)
            }
        }
        SettingSummary(
            analysisStatusText(pending, status),
            Modifier.testTag("settings_analysis_status"),
        )
    }
}

@Composable
private fun RadioRow(
    selected: Boolean,
    text: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    summary: String? = null,
    warning: Boolean = false,
) {
    val context = LocalContext.current
    // 有警告（缺少权限）时点一下去授权
    val click = if (warning) ({ openAllFilesSettings(context) }) else onClick
    SettingRadio(
        title = text, selected = selected, onClick = click, modifier = modifier,
        summary = summary,
    )
}

/** 一个在线来源：勾选框、名称和国内访问情况的说明。 */
@Composable
private fun SourceRow(source: OnlineSource, checked: Boolean, enabled: Boolean, onClick: () -> Unit, modifier: Modifier = Modifier) {
    SettingCheckbox(
        title = sourceName(source), checked = checked, enabled = enabled, onChange = { onClick() }, modifier = modifier,
        summary = stringResource(when (source) {
            OnlineSource.NETEASE -> R.string.source_netease_summary
            OnlineSource.QQ -> R.string.source_qq_summary
            OnlineSource.ITUNES -> R.string.source_itunes_summary
            OnlineSource.MUSICBRAINZ -> R.string.source_musicbrainz_summary
            OnlineSource.LRCLIB -> R.string.source_lrclib_summary
        }) + if (!enabled) "\n" + stringResource(R.string.settings_keep_source) else "",
    )
}

/** 连接检测的状态：[results] 为 null 表示正在检测。 */
data class SourceCheckState(val results: List<SourceCheck.Result>?)

/** 是否有"所有文件访问权限"；从系统设置返回时重新检查。 */
@Composable
internal fun rememberAllFilesAccess(): Boolean {
    var granted by remember { mutableStateOf(Environment.isExternalStorageManager()) }
    LifecycleResumeEffect(Unit) {
        granted = Environment.isExternalStorageManager()
        onPauseOrDispose {}
    }
    return granted
}

internal fun openAllFilesSettings(context: Context) {
    val intent = Intent(SystemSettings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION, "package:${context.packageName}".toUri())
    runCatching { context.startActivity(intent) }
        .onFailure { runCatching { context.startActivity(Intent(SystemSettings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION)) } }
}
