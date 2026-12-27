package com.tinyfish.jeekmusic.ui.main

import com.tinyfish.jeekmusic.data.filter.SongSorter
import com.tinyfish.jeekmusic.data.settings.SongSort
import com.jeektools.update.AppUpdater
import com.tinyfish.jeekmusic.analysis.Tag
import com.tinyfish.jeekmusic.analysis.TagRepository
import com.tinyfish.jeekmusic.data.filter.TagFilterRepository
import com.tinyfish.jeekmusic.data.settings.TagFilter
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.stateIn
import com.tinyfish.jeekmusic.ui.components.PlaybackStatus
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshots.SnapshotStateList
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.analysis.AnalysisScheduler
import com.tinyfish.jeekmusic.analysis.AnalysisStartResult
import com.tinyfish.jeekmusic.analysis.AnalysisStatus
import com.tinyfish.jeekmusic.data.online.OnlineFetchScheduler
import com.tinyfish.jeekmusic.data.library.EmbedDownloadedScheduler
import com.tinyfish.jeekmusic.data.scanner.LibraryObserver
import com.tinyfish.jeekmusic.data.scanner.LibraryScanner
import com.tinyfish.jeekmusic.data.scanner.ScanState
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import com.tinyfish.jeekmusic.data.settings.Appearance
import com.tinyfish.jeekmusic.data.tabs.TabRepository
import com.tinyfish.jeekmusic.playback.PlayerConnection
import com.tinyfish.jeekmusic.playback.QueueSource
import com.tinyfish.jeekmusic.startup.StartupSnapshot
import com.tinyfish.jeekmusic.ui.navigation.MessageBus
import com.tinyfish.jeekmusic.ui.navigation.Navigator
import com.tinyfish.jeekmusic.ui.navigation.Tab
import com.tinyfish.jeekmusic.ui.navigation.TabRoute
import com.tinyfish.jeekmusic.ui.navigation.TopRoute
import com.tinyfish.jeekmusic.ui.navigation.UiMessage
import dagger.hilt.android.lifecycle.HiltViewModel
import androidx.compose.runtime.snapshotFlow
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import javax.inject.Inject

@HiltViewModel
class MainViewModel @Inject constructor(
    private val settingsRepository: SettingsRepository,
    private val tabRepository: TabRepository,
    private val snapshot: StartupSnapshot,
    private val scanner: LibraryScanner,
    private val observer: LibraryObserver,
    private val player: PlayerConnection,
    val sync: com.tinyfish.jeekmusic.data.sync.SyncService,
    val lan: com.tinyfish.jeekmusic.data.sync.LanSyncService,
    private val preferences: com.tinyfish.jeekmusic.data.preference.PreferenceService,
    private val analysis: AnalysisScheduler,
    private val onlineFetch: OnlineFetchScheduler,
    private val embedDownloaded: EmbedDownloadedScheduler,
    private val tagFilters: TagFilterRepository,
    private val tags: TagRepository,
    private val sorter: SongSorter,
    private val updater: AppUpdater,
    val languageAnalysis: com.tinyfish.jeekmusic.analysis.LanguageAnalysisService,
    languages: com.tinyfish.jeekmusic.data.filter.LanguageRepository,
    private val messageBus: MessageBus,
) : ViewModel(), Navigator {

    /** 全局的智能标签筛选（需求 M-6）。 */
    val tagFilter: StateFlow<TagFilter> = tagFilters.filter.stateIn(viewModelScope, SharingStarted.Eagerly, TagFilter())

    /** 还没分析的歌曲数；只在筛选菜单打开时订阅，避免启动时查询。 */
    val pendingAnalysis: StateFlow<Int> = tags.pendingCount().stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), 0)
    val analysisStatus: StateFlow<AnalysisStatus> = analysis.status().stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), AnalysisStatus())
    val languageCoverage = languages.coverage.map { it as com.tinyfish.jeekmusic.data.filter.LanguageCoverage? }
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    private var lastFilterWrite: Job? = null

    private fun enqueueFilterUpdate(block: suspend () -> Unit) {
        val previous = lastFilterWrite
        lastFilterWrite = viewModelScope.launch {
            previous?.join()
            block()
        }
    }

    fun toggleFilter(tag: Tag) = enqueueFilterUpdate { tagFilters.set(tagFilters.filter.first().toggle(tag)) }
    fun toggleLanguage(value: com.tinyfish.jeekmusic.analysis.LanguageFilter) = enqueueFilterUpdate {
        tagFilters.set(tagFilters.filter.first().toggleLanguage(value))
    }

    fun toggleUnannotatedFilter() = enqueueFilterUpdate {
        val current = tagFilters.filter.first()
        tagFilters.set(current.copy(onlyManual = false, onlyUnannotated = !current.unannotated))
    }
    fun toggleManualFilter() = enqueueFilterUpdate {
        val current = tagFilters.filter.first()
        tagFilters.set(current.copy(onlyManual = !current.onlyManual, onlyUnannotated = false))
    }

    fun clearFilter() = enqueueFilterUpdate { tagFilters.set(TagFilter()) }

    /** 全局的歌曲排序（需求 U-8）。 */
    val songSort: StateFlow<SongSort> = sorter.sort.stateIn(viewModelScope, SharingStarted.Eagerly, SongSort.MODIFIED)

    val sortReversed = sorter.order.map { it.reversed }.stateIn(viewModelScope, SharingStarted.Eagerly, false)

    fun setSort(sort: SongSort) = enqueueFilterUpdate { settingsRepository.setSongSort(sort) }
    fun reverseSort() = enqueueFilterUpdate { settingsRepository.setSortReversed(!sorter.order.first().reversed) }

    /** 筛选窗口打开时直接点击播放或下一首：等筛选/排序写入完成后立即按新筛选播放。 */
    fun playWithCurrentFilter(skipCurrent: Boolean) {
        val writeJob = lastFilterWrite
        val fallback = currentListSource()
        viewModelScope.launch {
            writeJob?.join()
            val empty = player.playFiltered(skipCurrent, fallback?.first, fallback?.second.orEmpty())
            if (empty) messageBus.post(UiMessage(R.string.filter_empty_playback))
        }
    }

    fun analyzeNow() = viewModelScope.launch {
        val message = when (analysis.runNow()) {
            AnalysisStartResult.STARTED -> R.string.mood_analysis_started
            AnalysisStartResult.WAITING_BATTERY -> R.string.mood_analysis_waiting_battery_toast
            AnalysisStartResult.ALREADY_RUNNING -> R.string.mood_analysis_already_running
        }
        messageBus.post(UiMessage(message))
    }

    fun stopAnalysis() = viewModelScope.launch {
        analysis.cancel()
        messageBus.post(UiMessage(R.string.mood_analysis_stopped))
    }

    /** 启动快照读完之前保持启动画面（docs/design.md §9.2）。 */
    private val _ready = MutableStateFlow(false)
    val ready: StateFlow<Boolean> = _ready.asStateFlow()

    private val _appearance = MutableStateFlow(Appearance())
    val appearance: StateFlow<Appearance> = _appearance.asStateFlow()

    private val _tabs = MutableStateFlow<List<Tab>>(emptyList())
    val tabs: StateFlow<List<Tab>> = _tabs.asStateFlow()

    /** 当前选中标签的 key；界面据此计算 Pager 的页码。 */
    var currentTabKey by mutableStateOf<String?>(null)
        private set

    var nowPlayingOpen by mutableStateOf(false)

    val scanState: StateFlow<ScanState> = scanner.state
    val messages: SharedFlow<UiMessage> = messageBus.messages
    val playbackErrors: SharedFlow<String> = player.errors

    /** 各列表跟随正在播放的歌要用（需求 U-10）。 */
    val playbackStatus: StateFlow<PlaybackStatus> = player.state.map { PlaybackStatus(it.nowPlaying?.trackId, it.isPlaying) }
        .distinctUntilChanged()
        .stateIn(viewModelScope, SharingStarted.Eagerly, PlaybackStatus())

    /** 顶层返回栈：主界面、设置等全屏页面。 */
    val topStack: SnapshotStateList<TopRoute> = mutableStateListOf(TopRoute.Main)

    /** 每个标签各自的返回栈，切换标签时保留浏览位置。 */
    private val tabStacks = mutableMapOf<String, SnapshotStateList<TabRoute>>()

    init {
        viewModelScope.launch {
            val saved = snapshot.read()
            _appearance.value = saved.appearance
            launch {
                settingsRepository.settings.map { Appearance(it.themeMode, it.themeColor) }.distinctUntilChanged().collect {
                    _appearance.value = it
                    snapshot.saveTheme(it)
                }
            }
            if (saved.tabs.isNotEmpty()) _tabs.value = saved.tabs
            currentTabKey = saved.lastTabKey
            player.applySnapshot(saved)
            _ready.value = true
            restoreFolderStack(saved.folderStack)
        }
        viewModelScope.launch {
            tabRepository.tabs.collect { tabs ->
                _tabs.value = tabs
                _ready.value = true
                snapshot.saveTabs(tabs)
            }
        }
    }

    /**
     * 恢复"文件夹"标签里上次打开的子文件夹（需求 F-8），之后每次进出文件夹都保存。
     * 滚动位置由各个文件夹页面自己保存和恢复（[StartupSnapshot.folderScroll]）。
     */
    private suspend fun restoreFolderStack(saved: List<TabRoute.Folder>) {
        val stack = stackOf(Tab.Folders)
        if (stack.size == 1 && saved.isNotEmpty()) stack.addAll(saved)
        snapshotFlow { stack.filterIsInstance<TabRoute.Folder>() }
            .distinctUntilChanged()
            .collect { snapshot.saveFolderStack(it) }
    }

    fun stackOf(tab: Tab): SnapshotStateList<TabRoute> = tabStacks.getOrPut(tab.key) { mutableStateListOf(tab.root) }

    fun selectTab(tab: Tab) {
        if (currentTabKey == tab.key) return
        val userNavigation = currentTabKey != null
        currentTabKey = tab.key
        if (userNavigation) followCurrentList()
        viewModelScope.launch { snapshot.saveLastTab(tab.key) }
    }

    fun pushTab(tab: Tab, route: TabRoute) {
        val stack = stackOf(tab)
        if (stack.lastOrNull() == route) return
        stack.add(route)
        if (tab == currentTab()) followCurrentList()
    }

    fun popTab(tab: Tab) {
        val stack = stackOf(tab)
        if (stack.size <= 1) return
        stack.removeAt(stack.lastIndex)
        if (tab == currentTab()) followCurrentList()
    }

    fun backTop() {
        val previous = topStack.removeLastOrNull()
        if (previous == TopRoute.Search) followCurrentList()
    }

    fun followSearch(query: String, title: String) {
        if (topStack.lastOrNull() == TopRoute.Search) player.followSource(QueueSource.Search(query.trim()), title)
    }

    // Only explicit navigation changes the source. Startup restoration, precomposed pager pages,
    // selection, settings and ordinary recomposition never take ownership of the queue.
    private fun currentListSource(): Pair<QueueSource, String>? {
        val route = currentTab()?.let { stackOf(it).lastOrNull() } ?: return null
        return when (route) {
            is TabRoute.Folder -> QueueSource.Folder(route.folderId, route.relativePath, false) to route.title
            is TabRoute.ArtistDetail -> QueueSource.Artist(route.nameKey) to route.nameKey
            is TabRoute.Album -> QueueSource.Album(route.albumKey) to ""
            is TabRoute.PlaylistDetail -> QueueSource.Playlist(route.playlistId) to ""
            else -> null // Root/artist/playlist indexes contain no displayed song list.
        }
    }

    private fun followCurrentList() {
        val (source, title) = currentListSource() ?: return
        player.followSource(source, title)
    }

    fun unpin(tab: Tab) = viewModelScope.launch { tabRepository.unpin(tab) }

    fun moveTab(from: Int, to: Int) = viewModelScope.launch { tabRepository.move(from, to) }

    private fun currentTab(): Tab? = _tabs.value.firstOrNull { it.key == currentTabKey } ?: _tabs.value.firstOrNull()

    private fun pushToCurrentTab(route: TabRoute) {
        nowPlayingOpen = false
        while (topStack.size > 1) topStack.removeAt(topStack.lastIndex)
        val tab = currentTab() ?: return
        val stack = stackOf(tab)
        if (stack.lastOrNull() != route) {
            stack.add(route)
        }
        followCurrentList()
    }

    override fun openArtist(nameKey: String) = pushToCurrentTab(TabRoute.ArtistDetail(nameKey))

    override fun openAlbum(albumKey: String) = pushToCurrentTab(TabRoute.Album(albumKey))

    override fun openFolder(folderId: Long, relativePath: String, title: String) =
        pushToCurrentTab(TabRoute.Folder(folderId, relativePath, title))

    override fun open(route: TopRoute) {
        if (topStack.last() != route) topStack.add(route)
    }

    private var startupDone = false

    fun onForeground() { player.onForeground(); sync.onForeground(); preferences.onForeground(viewModelScope); lan.onForeground() }
    fun onBackground() = preferences.onBackground()

    /**
     * 首帧显示后才做的工作（docs/design.md §9.3）：连接播放服务、注册媒体库监听、增量扫描。
     */
    fun onFirstFrame() {
        if (startupDone) return
        startupDone = true
        viewModelScope.launch {
            delay(500)
            player.connect()
            delay(500)
            observer.register()
            delay(1_000)
            scanner.requestScan()
            sync.start()
            analysis.schedule()
            tags.recomputeIfRulesChanged()
            // 自动获取封面和歌词（需求 C-3、LY-8）：补上上次没联网或网络出错时漏掉的
            onlineFetch.scheduleAuto()
            // 保存位置是写入文件时，把以前下载成文件的封面、歌词写进去（需求 C-7、LY-14）；做完一次后不再做
            embedDownloaded.schedule()
            // 检查更新放在最后，不和启动抢资源；每天最多一次（需求 U-6）
            delay(5_000)
            updater.checkIfDue()
        }
    }
}
