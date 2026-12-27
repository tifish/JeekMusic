package com.tinyfish.jeekmusic.ui.main
import androidx.compose.material3.TextButton

import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.material3.LocalContentColor
import androidx.compose.material3.LocalMinimumInteractiveComponentSize
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.ui.layout.SubcomposeLayout
import androidx.compose.ui.layout.layout
import androidx.compose.ui.unit.Constraints
import androidx.compose.ui.unit.Dp
import androidx.compose.foundation.background
import androidx.compose.ui.graphics.Color
import com.tinyfish.jeekmusic.ui.components.selectedChipColors
import androidx.compose.foundation.layout.RowScope
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.selected
import com.tinyfish.jeekmusic.data.settings.SongSort
import com.tinyfish.jeekmusic.ui.components.sortLabel
import com.tinyfish.jeekmusic.ui.components.sortName
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.material3.FilterChip
import com.tinyfish.jeekmusic.analysis.Tag
import com.tinyfish.jeekmusic.analysis.TagDimension
import com.tinyfish.jeekmusic.ui.components.analysisStatusText
import com.tinyfish.jeekmusic.ui.components.dimensionLabel
import com.tinyfish.jeekmusic.ui.components.filterLabel
import com.tinyfish.jeekmusic.ui.components.tagLabel
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.awaitLongPressOrCancellation
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.positionChange
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.zIndex
import kotlinx.coroutines.delay
import kotlin.math.abs
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import com.tinyfish.jeekmusic.ui.components.verticalScrollWithScrollbar
import androidx.compose.material3.HorizontalDivider
import androidx.compose.ui.Alignment
import androidx.compose.foundation.shape.RoundedCornerShape
import com.tinyfish.jeekmusic.ui.components.WaveMark
import androidx.compose.ui.draw.clip
import androidx.activity.compose.BackHandler
import androidx.activity.compose.ReportDrawnWhen
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.tween
import androidx.compose.animation.expandVertically
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkVertically
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutVertically
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.PrimaryScrollableTabRow
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Surface
import androidx.compose.material3.Tab
import androidx.compose.material3.Text
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalResources
import androidx.compose.ui.platform.LocalWindowInfo
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.testTagsAsResourceId
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.navigation3.rememberViewModelStoreNavEntryDecorator
import androidx.navigation3.runtime.entryProvider
import androidx.navigation3.runtime.rememberSaveableStateHolderNavEntryDecorator
import androidx.navigation3.ui.NavDisplay
import androidx.hilt.lifecycle.viewmodel.compose.hiltViewModel
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.scanner.ScanState
import com.tinyfish.jeekmusic.ui.albums.AlbumScreen
import com.tinyfish.jeekmusic.ui.artists.ArtistDetailScreen
import com.tinyfish.jeekmusic.ui.artists.ArtistListScreen
import com.tinyfish.jeekmusic.ui.components.TrackMenuHost
import com.tinyfish.jeekmusic.ui.components.LocalPlaybackStatus
import com.tinyfish.jeekmusic.ui.folders.FolderRootScreen
import com.tinyfish.jeekmusic.ui.folders.FolderScreen
import com.tinyfish.jeekmusic.ui.navigation.LocalNavigator
import com.tinyfish.jeekmusic.ui.navigation.Tab
import com.tinyfish.jeekmusic.ui.navigation.TabRoute
import com.tinyfish.jeekmusic.ui.navigation.TopRoute
import com.tinyfish.jeekmusic.ui.nowplaying.MiniPlayer
import com.tinyfish.jeekmusic.ui.nowplaying.NowPlayingScreen
import com.tinyfish.jeekmusic.ui.nowplaying.PlayerViewModel
import com.tinyfish.jeekmusic.ui.nowplaying.SleepTimerCountdown
import com.tinyfish.jeekmusic.ui.nowplaying.SleepTimerDialog
import com.tinyfish.jeekmusic.ui.playlists.PlaylistDetailScreen
import com.tinyfish.jeekmusic.ui.playlists.PlaylistListScreen
import com.tinyfish.jeekmusic.ui.search.SearchScreen
import com.tinyfish.jeekmusic.ui.settings.ArtistSettingsScreen
import com.tinyfish.jeekmusic.ui.settings.SettingsScreen
import com.tinyfish.jeekmusic.ui.settings.SyncConflictSummary
import com.tinyfish.jeekmusic.ui.settings.TabManagerScreen
import com.tinyfish.jeekmusic.ui.theme.JeekTheme
import com.tinyfish.jeekmusic.ui.theme.MusicBackground
import com.tinyfish.jeekmusic.ui.theme.activeSurface
import com.tinyfish.jeekmusic.ui.theme.musicBackground
import kotlinx.coroutines.launch

@Composable
fun JeekMusicApp(viewModel: MainViewModel) {
    val appearance by viewModel.appearance.collectAsStateWithLifecycle()
    val syncOffer by viewModel.sync.offer.collectAsStateWithLifecycle()
    val playbackStatus by viewModel.playbackStatus.collectAsStateWithLifecycle()
    // 提示放在最外层收集：设置、搜索等页面发出的提示（比如"已是最新版本"）也要显示，
    // 以前只在主界面收集，其他页面打开时的提示都丢了
    val snackbar = remember { SnackbarHostState() }
    val resources = LocalResources.current
    LaunchedEffect(Unit) {
        launch { viewModel.messages.collect { snackbar.showSnackbar(resources.getString(it.res, it.arg)) } }
        launch { viewModel.playbackErrors.collect { snackbar.showSnackbar(resources.getString(R.string.playback_error, it)) } }
        launch {
            viewModel.sync.status.collect { status ->
                if (status.isNotEmpty() && status != resources.getString(R.string.sync_done)) {
                    snackbar.showSnackbar(status)
                }
            }
        }
    }
    JeekTheme(themeMode = appearance.mode, themeColor = appearance.color) {
        if (syncOffer) androidx.compose.material3.AlertDialog(
            onDismissRequest = viewModel.sync::dismissRestore,
            title = { androidx.compose.material3.Text(stringResource(R.string.sync_restore_title)) },
            text = { androidx.compose.material3.Text(stringResource(R.string.sync_restore_message)) },
            confirmButton = { androidx.compose.material3.TextButton(onClick = viewModel.sync::acceptRestore) { androidx.compose.material3.Text(stringResource(R.string.sync_merge)) } },
            dismissButton = { androidx.compose.material3.TextButton(onClick = viewModel.sync::dismissRestore) { androidx.compose.material3.Text(stringResource(android.R.string.cancel)) } },
        )
        CompositionLocalProvider(LocalNavigator provides viewModel, LocalSnackbar provides snackbar, LocalPlaybackStatus provides playbackStatus) {
            Surface(
                modifier = Modifier.fillMaxSize().semantics { testTagsAsResourceId = true },
                color = Color.Transparent,
                contentColor = MaterialTheme.colorScheme.onSurface,
            ) {
                Spacer(Modifier.fillMaxSize().musicBackground(MusicBackground.Library))
                UpdatePrompt()
                com.tinyfish.jeekmusic.ui.settings.LanPairingDialogs(viewModel.lan)
                TrackMenuHost {
                    val back: () -> Unit = viewModel::backTop
                    NavDisplay(
                        backStack = viewModel.topStack,
                        entryDecorators = listOf(
                            rememberSaveableStateHolderNavEntryDecorator(),
                            rememberViewModelStoreNavEntryDecorator(),
                        ),
                        entryProvider = entryProvider {
                            entry<TopRoute.Main> { MainScreen(viewModel) }
                            entry<TopRoute.Settings> { SettingsScreen(onBack = back) }
                            entry<TopRoute.SyncConflicts> { com.tinyfish.jeekmusic.ui.settings.SyncConflictsScreen(viewModel.lan,back) }
                            entry<TopRoute.Search> { SearchScreen(onBack = back, onSourceChanged = viewModel::followSearch) }
                            entry<TopRoute.TabManager> { TabManagerScreen(viewModel, onBack = back) }
                            entry<TopRoute.ArtistSettings> { ArtistSettingsScreen(onBack = back) }
                        },
                    )
                }
                // 主界面的 Scaffold 自己显示提示（在迷你播放条上方），其他全屏页面在这里显示
                if (viewModel.topStack.lastOrNull() != TopRoute.Main) {
                    Box(Modifier.fillMaxSize().navigationBarsPadding(), contentAlignment = Alignment.BottomCenter) {
                        SnackbarHost(snackbar)
                    }
                }
            }
        }
    }
}

/** 全局提示（[JeekMusicApp] 里收集 [MainViewModel.messages]）。 */
private val LocalSnackbar = staticCompositionLocalOf { SnackbarHostState() }

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun MainScreen(viewModel: MainViewModel) {
    val playerViewModel: PlayerViewModel = hiltViewModel()
    var showSleepTimer by remember { mutableStateOf(false) }
    var filterOpen by remember { mutableStateOf(false) }
    val tabs by viewModel.tabs.collectAsStateWithLifecycle()
    val scanState by viewModel.scanState.collectAsStateWithLifecycle()
    val scope = rememberCoroutineScope()
    val snackbar = LocalSnackbar.current
    var firstContentShown by remember { mutableStateOf(false) }

    // TTFD：首屏列表数据到达后上报（docs/design.md §9.2）
    ReportDrawnWhen { firstContentShown }
    LaunchedEffect(firstContentShown) { if (firstContentShown) viewModel.onFirstFrame() }

    if (tabs.isEmpty()) return
    var dragOrder by remember { mutableStateOf<List<Tab>?>(null) }
    var draggingKey by remember { mutableStateOf<String?>(null) }
    var dragOffset by remember { mutableFloatStateOf(0f) }
    val tabWidths = remember { mutableStateMapOf<String, Int>() }
    // 新顺序写入数据库并回到界面后，不再需要拖动时的临时顺序；万一写入失败，1 秒后也恢复
    LaunchedEffect(tabs, dragOrder, draggingKey) {
        val pending = dragOrder ?: return@LaunchedEffect
        if (draggingKey != null) return@LaunchedEffect
        if (pending.map { it.key } == tabs.map { it.key }) dragOrder = null else { delay(1_000); dragOrder = null }
    }
    val initialPage = tabs.indexOfFirst { it.key == viewModel.currentTabKey }.coerceAtLeast(0)
    val pagerState = rememberPagerState(initialPage = initialPage) { tabs.size }

    // Pager 页码 → 当前标签；标签列表变化（固定、取消固定、排序）后，保持选中同一个标签
    LaunchedEffect(pagerState) {
        snapshotFlow { pagerState.currentPage }.collect { page -> tabs.getOrNull(page)?.let(viewModel::selectTab) }
    }
    LaunchedEffect(tabs) {
        val index = tabs.indexOfFirst { it.key == viewModel.currentTabKey }
        if (index >= 0 && index != pagerState.currentPage) pagerState.scrollToPage(index)
    }

    Box(Modifier.fillMaxSize()) {
        Scaffold(
            containerColor = Color.Transparent,
            contentColor = MaterialTheme.colorScheme.onSurface,
            topBar = {
                MainTopBar(
                    filter = { TagFilterButton(viewModel, expanded = filterOpen, onToggle = { filterOpen = !filterOpen }) },
                    timer = {
                        val sleepTimer by playerViewModel.sleepTimer.collectAsStateWithLifecycle()
                        TopBarAction(
                            active = sleepTimer.active,
                            onClick = { filterOpen = false; showSleepTimer = true },
                            modifier = Modifier.testTag("top_sleep_timer"),
                        ) {
                            Icon(painterResource(R.drawable.ic_bedtime), contentDescription = stringResource(R.string.menu_sleep_timer))
                            SleepTimerCountdown(sleepTimer, Modifier.padding(start = 4.dp))
                        }
                    },
                ) { buttonSize, collapsed ->
                    val buttonModifier = Modifier.size(buttonSize)
                    if (collapsed) {
                        TopBarMoreMenu(viewModel, buttonModifier, onOpenMenu = { filterOpen = false })
                    } else {
                        IconButton(onClick = { filterOpen = false; viewModel.open(TopRoute.Search) }, modifier = buttonModifier.testTag("open_search")) {
                            Icon(painterResource(R.drawable.ic_search), contentDescription = stringResource(R.string.action_search))
                        }
                        IconButton(onClick = { filterOpen = false; viewModel.open(TopRoute.Settings) }, modifier = buttonModifier.testTag("open_settings")) {
                            Icon(painterResource(R.drawable.ic_settings), contentDescription = stringResource(R.string.action_settings))
                        }
                    }
                }
            },
            bottomBar = {
                MiniPlayer(
                    viewModel = playerViewModel,
                    onExpand = {
                        filterOpen = false
                        viewModel.nowPlayingOpen = true
                    },
                    onPlayPause = if (filterOpen) {
                        {
                            val playing = playerViewModel.state.value.isPlaying
                            filterOpen = false
                            if (playing) playerViewModel.togglePlayPause() else viewModel.playWithCurrentFilter(skipCurrent = false)
                        }
                    } else null,
                    onNext = if (filterOpen) {
                        {
                            filterOpen = false
                            viewModel.playWithCurrentFilter(skipCurrent = true)
                        }
                    } else null,
                )
            },
            snackbarHost = { SnackbarHost(snackbar) },
        ) { padding ->
            Box(Modifier.padding(padding).fillMaxSize()) {
            Column(Modifier.fillMaxSize()) {
                // 拖动排序（需求 T-5）：拖动时先在界面上调整顺序，松手后一次写入数据库；
                // 数据库的新顺序到达之前继续显示拖动后的顺序，避免闪回
                val shown = dragOrder ?: tabs
                val currentKey = tabs.getOrNull(pagerState.currentPage)?.key
                PrimaryScrollableTabRow(
                    selectedTabIndex = shown.indexOfFirst { it.key == currentKey }.coerceAtLeast(0),
                    edgePadding = 0.dp,
                    // 默认三个标签平分手机宽度。固定更多艺术家后仍可横向滚动。
                    minTabWidth = (LocalWindowInfo.current.containerDpSize.width / shown.size.coerceAtLeast(3)).coerceIn(90.dp, 160.dp),
                    containerColor = Color.Transparent,
                    divider = {},
                ) {
                    shown.forEachIndexed { index, tab ->
                        key(tab.key) {
                            TabWithMenu(
                                tab = tab,
                                selected = tab.key == currentKey,
                                canMoveLeft = index > 0,
                                canMoveRight = index < shown.lastIndex,
                                dragOffset = if (draggingKey == tab.key) dragOffset else 0f,
                                onSelect = { tabs.indexOfFirst { it.key == tab.key }.takeIf { it >= 0 }?.let { scope.launch { pagerState.animateScrollToPage(it) } } },
                                onUnpin = { viewModel.unpin(tab) },
                                onMove = { delta ->
                                    val from = tabs.indexOfFirst { it.key == tab.key }
                                    if (from >= 0) viewModel.moveTab(from, from + delta)
                                },
                                onDragStart = {
                                    dragOrder = shown
                                    draggingKey = tab.key
                                    dragOffset = 0f
                                },
                                onDrag = { dx ->
                                    val order = dragOrder ?: return@TabWithMenu
                                    dragOffset += dx
                                    val i = order.indexOfFirst { it.key == tab.key }
                                    // 越过相邻标签宽度的一半就交换，偏移量减去它的宽度，标签保持在手指下面
                                    val right = order.getOrNull(i + 1)?.let { tabWidths[it.key] }
                                    val left = order.getOrNull(i - 1)?.let { tabWidths[it.key] }
                                    if (right != null && dragOffset > right / 2f) {
                                        dragOrder = order.toMutableList().apply { add(i + 1, removeAt(i)) }
                                        dragOffset -= right
                                    } else if (left != null && dragOffset < -left / 2f) {
                                        dragOrder = order.toMutableList().apply { add(i - 1, removeAt(i)) }
                                        dragOffset += left
                                    }
                                },
                                onDragEnd = {
                                    val from = tabs.indexOfFirst { it.key == tab.key }
                                    val to = dragOrder?.indexOfFirst { it.key == tab.key } ?: from
                                    draggingKey = null
                                    dragOffset = 0f
                                    if (from >= 0 && to >= 0 && from != to) viewModel.moveTab(from, to) else dragOrder = null
                                },
                                modifier = Modifier
                                    .onSizeChanged { tabWidths[tab.key] = it.width }
                                    .testTag("tab_$index"),
                            )
                        }
                    }
                }
                val conflictCount by viewModel.lan.conflictCount.collectAsStateWithLifecycle()
                val pendingConflictCount by viewModel.lan.pendingConflictCount.collectAsStateWithLifecycle()
                var shownConflictCount by remember { mutableIntStateOf(conflictCount) }
                var shownPendingConflictCount by remember { mutableIntStateOf(pendingConflictCount) }
                if (conflictCount > 0) {
                    shownConflictCount = conflictCount
                    shownPendingConflictCount = pendingConflictCount
                }
                AnimatedVisibility(
                    visible = conflictCount > 0,
                    enter = expandVertically(tween(180)) + fadeIn(tween(180)),
                    exit = shrinkVertically(tween(180)) + fadeOut(tween(180)),
                ) {
                    Surface(
                        onClick = { viewModel.open(TopRoute.SyncConflicts) },
                        shape = RoundedCornerShape(12.dp),
                        color = MaterialTheme.colorScheme.errorContainer,
                        contentColor = MaterialTheme.colorScheme.onErrorContainer,
                        modifier = Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 6.dp).testTag("sync_conflict_notice"),
                    ) {
                        Box(Modifier.padding(horizontal = 14.dp, vertical = 10.dp)) {
                            SyncConflictSummary(shownConflictCount, shownPendingConflictCount)
                        }
                    }
                }
                var showScanProgress by remember { mutableStateOf(false) }
                val scanning = scanState is ScanState.Running
                LaunchedEffect(scanning) {
                    if (scanning) {
                        delay(150)
                        showScanProgress = true
                    } else {
                        showScanProgress = false
                    }
                }
                // 只组合当前页，避免固定标签很多时拖慢启动和滑动（docs/design.md §5.1）
                Box(Modifier.weight(1f).fillMaxWidth()) {
                    HorizontalPager(
                        state = pagerState,
                        beyondViewportPageCount = 0,
                        key = { tabs.getOrNull(it)?.key ?: it },
                        modifier = Modifier.fillMaxSize().testTag("main_pager"),
                    ) { page ->
                        val tab = tabs.getOrNull(page) ?: return@HorizontalPager
                        TabContent(tab = tab, viewModel = viewModel, onFirstContent = { firstContentShown = true })
                    }
                    val running = scanState as? ScanState.Running
                    if (showScanProgress && running != null) {
                        LinearProgressIndicator(
                            progress = { if (running.total > 0) running.done.toFloat() / running.total else 0f },
                            modifier = Modifier.align(Alignment.TopCenter).fillMaxWidth().testTag("scan_progress"),
                        )
                    }
                }
            }
            AnimatedVisibility(
                visible = filterOpen,
                enter = fadeIn(tween(150)),
                exit = fadeOut(tween(120)),
                modifier = Modifier.fillMaxSize(),
            ) {
                TagFilterOverlay(viewModel = viewModel, onDismiss = { filterOpen = false })
            }
            }
        }

        AnimatedVisibility(
            visible = viewModel.nowPlayingOpen,
            enter = slideInVertically { it },
            exit = slideOutVertically { it },
        ) {
            NowPlayingScreen(playerViewModel, onCollapse = { viewModel.nowPlayingOpen = false })
        }
    }
    if (showSleepTimer) {
        val sleepTimer by playerViewModel.sleepTimer.collectAsStateWithLifecycle()
        SleepTimerDialog(playerViewModel, sleepTimer, onDismiss = { showSleepTimer = false })
    }
}

/** 标题栏按钮的大小，放不下时依次缩小：先缩小按钮间距（点击区域），再缩小按钮本身。 */
private val TopBarButtonSizes = listOf(48.dp, 44.dp, 40.dp, 36.dp, 32.dp)

private enum class TopBarSlot { Brand, Filter, Timer, Buttons }

/** 高亮比点击区域每边小 4dp，使相邻的启用状态保持间隔。 */
@Composable
private fun TopBarAction(
    active: Boolean,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    content: @Composable RowScope.() -> Unit,
) {
    val colors = MaterialTheme.colorScheme
    CompositionLocalProvider(LocalContentColor provides if (active) colors.primary else colors.onSurfaceVariant) {
        Row(
            modifier.height(48.dp)
                .semantics { selected = active }
                .clip(CircleShape)
                .clickable(role = Role.Button, onClick = onClick)
                .padding(4.dp)
                .background(if (active) colors.activeSurface else Color.Transparent, CircleShape)
                .padding(horizontal = 8.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.Center,
            content = content,
        )
    }
}

/** 工具靠右等距排列，左侧按剩余空间显示波形和应用名。窄屏优先保留操作和筛选状态。 */
@Composable
private fun MainTopBar(
    filter: @Composable () -> Unit,
    timer: @Composable () -> Unit,
    buttons: @Composable (buttonSize: Dp, collapsed: Boolean) -> Unit,
) {
    Surface(color = Color.Transparent) {
        SubcomposeLayout(
            Modifier
                .windowInsetsPadding(TopAppBarDefaults.windowInsets)
                .fillMaxWidth()
                .height(56.dp)
                .padding(horizontal = 8.dp),
        ) { constraints ->
            val width = constraints.maxWidth
            val height = constraints.maxHeight
            val filterMeasurables = subcompose(TopBarSlot.Filter, filter)
            val timerButton = subcompose(TopBarSlot.Timer, timer).single()
            val timerFull = timerButton.maxIntrinsicWidth(height)
            val timerIcon = TopBarButtonSizes.first().roundToPx()
            // 筛选标签可截断，先预留图标宽度，避免长标签把其他按钮挤成大小不一的圆点。
            val filterIcon = TopBarButtonSizes.first().roundToPx()
            val (buttonSize, collapsed, timerWidth) = listOf(false, true).firstNotNullOfOrNull { collapsed ->
                val count = if (collapsed) 1 else 2
                listOf(timerFull, timerIcon).firstNotNullOfOrNull { timerWidth ->
                    TopBarButtonSizes.firstOrNull { filterIcon + timerWidth + count * it.roundToPx() <= width }
                        ?.let { Triple(it, collapsed, timerWidth) }
                }
            } ?: Triple(TopBarButtonSizes.last(), true, timerIcon)
            val timerPlaceable = timerButton.measure(Constraints(maxWidth = timerWidth, maxHeight = height))
            val buttonPlaceables = subcompose(TopBarSlot.Buttons) {
                CompositionLocalProvider(
                    LocalMinimumInteractiveComponentSize provides buttonSize,
                    LocalContentColor provides MaterialTheme.colorScheme.onSurfaceVariant,
                ) { buttons(buttonSize, collapsed) }
            }.map { it.measure(Constraints()) }
            val right = listOf(timerPlaceable) + buttonPlaceables
            val rightWidth = right.sumOf { it.width }
            val filterPlaceables = filterMeasurables.map {
                it.measure(Constraints(maxWidth = (width - rightWidth).coerceAtLeast(0), maxHeight = height))
            }
            // 大字号下优先保留筛选文字和操作按钮。
            val brandSpace = width - rightWidth - filterPlaceables.sumOf { it.width }
            val brand = subcompose(TopBarSlot.Brand) {
                Box(Modifier.padding(start = 8.dp, end = 6.dp)) { WaveMark() }
                Text(
                    stringResource(R.string.app_name), Modifier.padding(end = 8.dp),
                    style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Bold, maxLines = 1,
                )
            }.map { it.measure(Constraints()) }
            layout(width, height) {
                var brandX = 0
                for (part in brand) {
                    if (brandX + part.width > brandSpace || part.height > height) break
                    part.placeRelative(brandX, (height - part.height) / 2)
                    brandX += part.width
                }
                filterPlaceables.forEach { it.placeRelative(brandSpace, (height - it.height) / 2) }
                var x = width - rightWidth
                right.forEach {
                    it.placeRelative(x, (height - it.height) / 2)
                    x += it.width
                }
            }
        }
    }
}

/** 标题栏最右侧的"更多"菜单：搜索、设置。 */
@Composable
private fun TopBarMoreMenu(viewModel: MainViewModel, modifier: Modifier = Modifier, onOpenMenu: () -> Unit = {}) {
    var open by remember { mutableStateOf(false) }
    Box {
        IconButton(onClick = { onOpenMenu(); open = true }, modifier = modifier.testTag("top_more")) {
            Icon(painterResource(R.drawable.ic_more_vert), contentDescription = stringResource(R.string.action_more))
        }
        DropdownMenu(expanded = open, onDismissRequest = { open = false }) {
            DropdownMenuItem(
                text = { Text(stringResource(R.string.action_search)) },
                leadingIcon = { Icon(painterResource(R.drawable.ic_search), contentDescription = null) },
                onClick = { open = false; viewModel.open(TopRoute.Search) },
                modifier = Modifier.testTag("open_search"),
            )
            DropdownMenuItem(
                text = { Text(stringResource(R.string.action_settings)) },
                leadingIcon = { Icon(painterResource(R.drawable.ic_settings), contentDescription = null) },
                onClick = { open = false; viewModel.open(TopRoute.Settings) },
                modifier = Modifier.testTag("open_settings"),
            )
        }
    }
}

/**
 * 标题栏上的智能标签筛选（需求 M-6）：筛选中图标高亮并显示选中的标签（比如"非运动·纯音乐"）。
 * 面板以页内浮层展开在标题栏和底部播放条之间，不遮挡底部播放控件。
 */
@Composable
private fun TagFilterButton(viewModel: MainViewModel, expanded: Boolean, onToggle: () -> Unit) {
    val filter by viewModel.tagFilter.collectAsStateWithLifecycle()
    val sort by viewModel.songSort.collectAsStateWithLifecycle()
    val reversed by viewModel.sortReversed.collectAsStateWithLifecycle()
    val active = filter.isActive || sort != SongSort.MODIFIED || reversed
    TopBarAction(
        active = active || expanded,
        onClick = onToggle,
        modifier = Modifier.testTag("top_filter"),
    ) {
        Icon(painterResource(R.drawable.ic_filter_list), contentDescription = stringResource(R.string.action_filter))
        if (active) {
            // 比如"非运动·纯音乐·按歌名"；放不下时末尾显示省略号，连一个字都放不下就只显示图标
            val label = listOfNotNull(filterLabel(filter).takeIf { filter.isActive }, (sortLabel(sort) + if (reversed) " ↕" else "").takeIf { sort != SongSort.MODIFIED || reversed })
            val minLabelWidth = MaterialTheme.typography.labelMedium.fontSize * 2
            Text(
                label.joinToString("·"),
                Modifier
                    .weight(1f, fill = false)
                    .layout { measurable, constraints ->
                        if (constraints.maxWidth < minLabelWidth.roundToPx()) return@layout layout(0, 0) {}
                        val placeable = measurable.measure(constraints)
                        layout(placeable.width, placeable.height) { placeable.placeRelative(0, 0) }
                    }
                    .padding(start = 4.dp),
                style = MaterialTheme.typography.labelMedium,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
        }
    }
}

/**
 * 筛选和排序浮层：限定在 Scaffold 内容区域内，始终留出底部播放条以便直接点击播放或下一首。
 */
@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun TagFilterOverlay(viewModel: MainViewModel, onDismiss: () -> Unit) {
    BackHandler(onBack = onDismiss)
    val filter by viewModel.tagFilter.collectAsStateWithLifecycle()
    val sort by viewModel.songSort.collectAsStateWithLifecycle()
    val reversed by viewModel.sortReversed.collectAsStateWithLifecycle()
    val scrollState = rememberScrollState()
    Box(Modifier.fillMaxSize()) {
        Box(
            Modifier
                .fillMaxSize()
                .background(MaterialTheme.colorScheme.scrim.copy(alpha = 0.28f))
                .clickable(
                    interactionSource = remember { MutableInteractionSource() },
                    indication = null,
                    onClick = onDismiss,
                )
                .testTag("filter_scrim"),
        )
        Surface(
            shape = RoundedCornerShape(16.dp),
            color = MaterialTheme.colorScheme.surfaceContainer,
            contentColor = MaterialTheme.colorScheme.onSurface,
            tonalElevation = 3.dp,
            shadowElevation = 6.dp,
            modifier = Modifier
                .align(Alignment.TopEnd)
                .padding(start = 12.dp, end = 12.dp, top = 4.dp, bottom = 8.dp)
                .widthIn(max = 420.dp)
                .fillMaxWidth()
                .testTag("filter_panel"),
        ) {
            Column(Modifier.verticalScrollWithScrollbar(scrollState).padding(vertical = 8.dp)) {
                Column(Modifier.padding(horizontal = 16.dp, vertical = 4.dp)) {
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        FilterChip(selected=filter.onlyManual,onClick=viewModel::toggleManualFilter,label={Text(stringResource(R.string.filter_manual))},colors=selectedChipColors())
                        FilterChip(selected=filter.unannotated,onClick=viewModel::toggleUnannotatedFilter,label={Text(stringResource(R.string.filter_unannotated))},colors=selectedChipColors(),modifier=Modifier.testTag("filter_unannotated"))
                    }
                    TagDimension.entries.forEach { dimension ->
                        Text(
                            dimensionLabel(dimension),
                            Modifier.padding(top = 8.dp),
                            style = MaterialTheme.typography.labelMedium,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            Tag.of(dimension).forEach { tag ->
                                FilterChip(
                                    selected = filter[dimension] == tag,
                                    onClick = { viewModel.toggleFilter(tag) },
                                    label = { Text(tagLabel(tag)) },
                                    colors = selectedChipColors(),
                                    modifier = Modifier.testTag("filter_" + tag.name.lowercase()),
                                )
                            }
                        }
                    }
                    com.tinyfish.jeekmusic.ui.components.LanguageFilterControls(viewModel)
                    // 排序（需求 U-8）：单选
                    Text(
                        stringResource(R.string.sort_group),
                        Modifier.padding(top = 8.dp),
                        style = MaterialTheme.typography.labelMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        SongSort.entries.forEach { option ->
                            FilterChip(
                                selected = sort == option,
                                onClick = { viewModel.setSort(option) },
                                label = { Text(sortName(option)) },
                                colors = selectedChipColors(),
                                modifier = Modifier.testTag("sort_" + option.name.lowercase()),
                            )
                        }
                    }
                }
                DropdownMenuItem(
                    text = { Text(stringResource(R.string.sort_reverse)) },
                    trailingIcon = { if (reversed) Text("✓") },
                    onClick = viewModel::reverseSort,
                    modifier = Modifier.testTag("sort_reverse"),
                )
                if (filter.isActive) {
                    HorizontalDivider()
                    DropdownMenuItem(text = { Text(stringResource(R.string.filter_clear)) }, onClick = { viewModel.clearFilter(); onDismiss() })
                }
                val pending by viewModel.pendingAnalysis.collectAsStateWithLifecycle()
                val analysisStatus by viewModel.analysisStatus.collectAsStateWithLifecycle()
                if (pending > 0 || analysisStatus.cancellable) {
                    HorizontalDivider()
                    DropdownMenuItem(
                        text = { Text(analysisStatusText(pending, analysisStatus)) },
                        leadingIcon = if (analysisStatus.active) ({ CircularProgressIndicator(Modifier.size(16.dp), strokeWidth = 2.dp) }) else null,
                        onClick = {},
                        enabled = false,
                        modifier = Modifier.testTag("filter_analysis_status"),
                    )
                    DropdownMenuItem(
                        text = { Text(stringResource(if (analysisStatus.cancellable) R.string.mood_analyze_stop else R.string.mood_analyze_now)) },
                        onClick = {
                            if (analysisStatus.cancellable) viewModel.stopAnalysis() else viewModel.analyzeNow()
                            onDismiss()
                        },
                        modifier = Modifier.testTag("filter_analyze_action"),
                    )
                }
            }
        }
    }
}

/**
 * 标签：点击切换；长按后左右拖动可以调整顺序；长按不拖动弹出"取消固定 / 左移 / 右移"（需求 T-5）。
 */
@Composable
private fun TabWithMenu(
    tab: Tab,
    selected: Boolean,
    canMoveLeft: Boolean,
    canMoveRight: Boolean,
    dragOffset: Float,
    onSelect: () -> Unit,
    onUnpin: () -> Unit,
    onMove: (Int) -> Unit,
    onDragStart: () -> Unit,
    onDrag: (Float) -> Unit,
    onDragEnd: () -> Unit,
    modifier: Modifier = Modifier,
) {
    var menuOpen by remember { mutableStateOf(false) }
    val haptics = LocalHapticFeedback.current
    val dragging = dragOffset != 0f
    // 回调在拖动过程中会变（顺序变了），手势里总是调用最新的
    val currentOnDrag by rememberUpdatedState(onDrag)
    val currentOnDragEnd by rememberUpdatedState(onDragEnd)
    val currentOnDragStart by rememberUpdatedState(onDragStart)
    Tab(
        selected = selected,
        onClick = onSelect,
        selectedContentColor = MaterialTheme.colorScheme.primary,
        unselectedContentColor = MaterialTheme.colorScheme.onSurfaceVariant,
        modifier = modifier
            // 手势放在 graphicsLayer 之前：坐标不受拖动时的平移影响
            .pointerInput(tab.key) {
                awaitEachGesture {
                    val down = awaitFirstDown(requireUnconsumed = false)
                    // 长按之前移动（横向滚动标签栏）或抬起（普通点击）都不进入拖动
                    awaitLongPressOrCancellation(down.id) ?: return@awaitEachGesture
                    haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                    currentOnDragStart()
                    var moved = 0f
                    while (true) {
                        // Initial 阶段先处理，抬起事件也在这里消费掉，标签自己的点击就不会再触发
                        val change = awaitPointerEvent(PointerEventPass.Initial).changes.firstOrNull { it.id == down.id } ?: break
                        if (!change.pressed) {
                            change.consume()
                            break
                        }
                        val dx = change.positionChange().x
                        if (dx != 0f) {
                            change.consume()
                            moved += abs(dx)
                            currentOnDrag(dx)
                        }
                    }
                    currentOnDragEnd()
                    // 长按后没有拖动：弹出菜单
                    if (moved < viewConfiguration.touchSlop) menuOpen = true
                }
            }
            .zIndex(if (dragging) 1f else 0f)
            .graphicsLayer {
                translationX = dragOffset
                if (dragging) {
                    scaleX = 1.08f
                    scaleY = 1.08f
                }
            },
        text = {
            Box {
                Text(tabTitle(tab), style = MaterialTheme.typography.titleMedium, maxLines = 1, overflow = TextOverflow.Ellipsis, fontWeight = if (selected) FontWeight.Bold else FontWeight.Medium)
                DropdownMenu(expanded = menuOpen, onDismissRequest = { menuOpen = false }) {
                    if (tab is Tab.PinnedArtist) {
                        DropdownMenuItem(text = { Text(stringResource(R.string.menu_unpin_tab)) }, onClick = { menuOpen = false; onUnpin() })
                    }
                    if (canMoveLeft) DropdownMenuItem(text = { Text(stringResource(R.string.menu_move_left)) }, onClick = { menuOpen = false; onMove(-1) })
                    if (canMoveRight) DropdownMenuItem(text = { Text(stringResource(R.string.menu_move_right)) }, onClick = { menuOpen = false; onMove(1) })
                }
            }
        },
    )
}

@Composable
private fun TabContent(tab: Tab, viewModel: MainViewModel, onFirstContent: () -> Unit) {
    val stack = viewModel.stackOf(tab)
    val push: (TabRoute) -> Unit = { viewModel.pushTab(tab, it) }
    val pop: () -> Unit = { viewModel.popTab(tab) }
    LaunchedEffect(Unit) { if (tab !is Tab.Folders) onFirstContent() }
    NavDisplay(
        backStack = stack,
        onBack = pop,
        entryDecorators = listOf(
            rememberSaveableStateHolderNavEntryDecorator(),
            rememberViewModelStoreNavEntryDecorator(),
        ),
        entryProvider = entryProvider {
            entry<TabRoute.FolderRoot> { FolderRootScreen(onOpen = push, onLoaded = onFirstContent) }
            // 启动时文件夹标签可能恢复到某个子文件夹（需求 F-8），这时首屏是子文件夹：它也要报告首屏内容，否则推迟的启动任务不会执行
            entry<TabRoute.Folder> { route -> FolderScreen(route, onOpen = push, onBack = pop, onLoaded = onFirstContent) }
            entry<TabRoute.ArtistList> { ArtistListScreen(onOpen = { push(TabRoute.ArtistDetail(it.nameKey)) }) }
            entry<TabRoute.ArtistDetail> { route -> ArtistDetailScreen(route, onBack = pop) }
            entry<TabRoute.Album> { route -> AlbumScreen(route, onBack = pop) }
            entry<TabRoute.PlaylistList> { PlaylistListScreen(onOpen = { push(TabRoute.PlaylistDetail(it)) }) }
            entry<TabRoute.PlaylistDetail> { route -> PlaylistDetailScreen(route, onBack = pop) }
        },
    )
}

@Composable
fun tabTitle(tab: Tab): String = when (tab) {
    Tab.Folders -> stringResource(R.string.tab_folders)
    Tab.Artists -> stringResource(R.string.tab_artists)
    Tab.Playlists -> stringResource(R.string.tab_playlists)
    is Tab.PinnedArtist -> tab.name.ifEmpty { stringResource(R.string.unknown_artist) }
}
