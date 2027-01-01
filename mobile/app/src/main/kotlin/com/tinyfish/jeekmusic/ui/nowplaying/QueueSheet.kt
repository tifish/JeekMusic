package com.tinyfish.jeekmusic.ui.nowplaying

import androidx.compose.foundation.background
import androidx.compose.ui.graphics.Color
import com.tinyfish.jeekmusic.ui.components.currentRowColor
import com.tinyfish.jeekmusic.ui.components.FollowCurrentTrack
import com.tinyfish.jeekmusic.ui.components.verticalScrollbar
import androidx.compose.foundation.combinedClickable
import com.tinyfish.jeekmusic.ui.components.LocalTrackMenuById
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.ui.draw.clip
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import com.tinyfish.jeekmusic.ui.components.scrollToCenter
import kotlinx.coroutines.flow.conflate
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.first
import androidx.compose.runtime.snapshotFlow
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.toMutableStateList
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.playback.PlayerUiState
import sh.calvin.reorderable.ReorderableItem
import sh.calvin.reorderable.rememberReorderableLazyListState

/**
 * 播放队列（需求 P-6、P-15）：查看完整逻辑队列、点击跳转、移除、拖动排序。
 * 曲目展示元数据按可视区间从 Room 按需分页加载，关闭弹窗后清空缓存，不常驻内存。
 * 当前歌曲后面分两段：手动添加的（"下一首播放""添加到队列"），然后是"来自 …"列表的，各有一个小标题。
 * 拖动时只改本地列表，松手后再把一次逻辑移动提交给播放器。
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun QueueSheet(viewModel: PlayerViewModel, state: PlayerUiState, onDismiss: () -> Unit) {
    val openMenu = LocalTrackMenuById.current
    val queueSnapshot by viewModel.queueSnapshot.collectAsStateWithLifecycle()
    val displays by viewModel.queueDisplays.collectAsStateWithLifecycle()
    val items = remember(queueSnapshot.version) { queueSnapshot.entries.toMutableStateList() }
    var draggingUid by remember { mutableStateOf<Long?>(null) }
    val listState = rememberLazyListState()
    // 列表里还有小标题，按 key（uid）找到歌曲在 items 里的位置；拖到小标题上不动
    val reorderState = rememberReorderableLazyListState(listState) { from, to ->
        val fromIndex = items.indexOfFirst { it.uid == from.key }
        val toIndex = items.indexOfFirst { it.uid == to.key }
        if (fromIndex >= 0 && toIndex >= 0) items.add(toIndex, items.removeAt(fromIndex))
    }
    DisposableEffect(Unit) {
        onDispose { viewModel.clearQueueDisplayCache() }
    }
    // 小标题都在当前歌曲后面，所以当前歌曲在列表里的位置和它在逻辑队列里的位置一样
    val currentUid = queueSnapshot.currentUid
    val currentPosition = if (draggingUid == null && items.getOrNull(queueSnapshot.currentIndex)?.uid == currentUid) {
        queueSnapshot.currentIndex
    } else {
        items.indexOfFirst { it.uid == currentUid }
    }
    val afterStart = (currentPosition + 1).coerceAtLeast(0)
    val firstManual = (afterStart until items.size).firstOrNull { items[it].manual } ?: -1
    val firstSource = (afterStart until items.size).firstOrNull { !items[it].manual } ?: -1
    val sourceHeader = state.sourceTitle?.let { stringResource(R.string.queue_section_source, it) } ?: stringResource(R.string.queue_section_next)

    // 打开弹窗或切歌时，提前预加载当前逻辑位置附近的展示信息
    LaunchedEffect(queueSnapshot.version, queueSnapshot.currentIndex) {
        val entries = queueSnapshot.entries
        if (entries.isEmpty()) return@LaunchedEffect
        val center = queueSnapshot.currentIndex.coerceIn(0, entries.lastIndex)
        viewModel.ensureQueueDisplaysLoaded(entries, center..center)
    }
    // 滚动时按可视区间按需加载轻量曲目信息（title / artist）
    LaunchedEffect(queueSnapshot.version) {
        if (queueSnapshot.entries.isEmpty()) return@LaunchedEffect
        snapshotFlow {
            val visible = listState.layoutInfo.visibleItemsInfo
            if (visible.isEmpty()) IntRange.EMPTY else visible.first().index..visible.last().index
        }
            .distinctUntilChanged()
            .conflate()
            .collect { range ->
                if (!range.isEmpty() && items.isNotEmpty()) {
                    viewModel.ensureQueueDisplaysLoaded(items, range)
                }
            }
    }
    LaunchedEffect(Unit) {
        // 等列表完成第一次布局（拿到可视区域高度和逻辑队列）后，把当前歌曲放到正中间
        snapshotFlow { listState.layoutInfo.viewportEndOffset > 0 && queueSnapshot.entries.isNotEmpty() }.first { it }
        if (queueSnapshot.currentIndex > 0) listState.scrollToCenter(queueSnapshot.currentIndex, animate = false)
    }
    // 打开队列时播到下一首，也让当前歌曲留在屏幕上（拖动排序时不跟随）
    FollowCurrentTrack(listState, queueSnapshot.currentIndex, enabled = draggingUid == null)

    val displayCurrent = if (queueSnapshot.size > 0 && queueSnapshot.currentIndex >= 0) queueSnapshot.currentIndex + 1 else 0

    ModalBottomSheet(onDismissRequest = onDismiss, sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true)) {
        Column(Modifier.fillMaxHeight(0.85f)) {
            Row(
                Modifier.fillMaxWidth().padding(horizontal = 20.dp, vertical = 8.dp),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                Text(
                    stringResource(R.string.queue_title),
                    style = MaterialTheme.typography.titleMedium,
                )
                Surface(
                    shape = CircleShape,
                    color = MaterialTheme.colorScheme.secondaryContainer,
                    contentColor = MaterialTheme.colorScheme.onSecondaryContainer,
                ) {
                    Text(
                        stringResource(R.string.queue_count, displayCurrent, queueSnapshot.size),
                        Modifier.padding(horizontal = 10.dp, vertical = 3.dp).testTag("queue_count"),
                        style = MaterialTheme.typography.labelSmall,
                    )
                }
            }
            LazyColumn(state = listState, modifier = Modifier.verticalScrollbar(listState).testTag("queue_list")) {
                itemsIndexed(items, key = { _, item -> item.uid }, contentType = { _, _ -> "queue_item" }) { index, item ->
                    if (index == firstManual || index == firstSource) {
                        Text(
                            if (index == firstManual) stringResource(R.string.queue_section_manual) else sourceHeader,
                            Modifier.fillMaxWidth().padding(start = 20.dp, end = 20.dp, top = 14.dp, bottom = 4.dp),
                            style = MaterialTheme.typography.labelMedium,
                            color = MaterialTheme.colorScheme.primary,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                    }
                    ReorderableItem(reorderState, key = item.uid) { isDragging ->
                        val current = item.uid == currentUid
                        val display = displays[item.trackId]
                        val title = display?.title
                            ?: state.nowPlaying?.takeIf { it.trackId == item.trackId }?.title
                            ?: ""
                        val artist = when {
                            display != null -> display.artistDisplay.ifEmpty { stringResource(R.string.unknown_artist) }
                            state.nowPlaying?.trackId == item.trackId -> state.nowPlaying.artist ?: stringResource(R.string.unknown_artist)
                            else -> ""
                        }
                        val rowShape = RoundedCornerShape(14.dp)
                        Surface(
                            tonalElevation = if (isDragging) 6.dp else 0.dp,
                            shape = rowShape,
                            color = Color.Transparent,
                            modifier = Modifier.padding(horizontal = 8.dp, vertical = 1.dp),
                        ) {
                            Row(
                                Modifier.fillMaxWidth()
                                    .clip(rowShape)
                                    .background(if (current) currentRowColor() else Color.Transparent)
                                    .combinedClickable(
                                        onClick = {
                                            val pos = queueSnapshot.entries.indexOfFirst { it.uid == item.uid }
                                            if (pos >= 0) viewModel.skipTo(pos)
                                        },
                                        onLongClickLabel = stringResource(R.string.action_more),
                                        onLongClick = { openMenu(item.trackId) },
                                    )
                                    .padding(start = 4.dp, end = 4.dp, top = 6.dp, bottom = 6.dp),
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                Icon(
                                    painterResource(R.drawable.ic_drag_handle),
                                    contentDescription = stringResource(R.string.action_reorder),
                                    modifier = Modifier.padding(12.dp).draggableHandle(
                                        onDragStarted = { draggingUid = item.uid },
                                        onDragStopped = {
                                            val uid = draggingUid
                                            draggingUid = null
                                            val from = queueSnapshot.entries.indexOfFirst { it.uid == uid }
                                            val to = items.indexOfFirst { it.uid == uid }
                                            if (from >= 0 && to >= 0 && from != to) viewModel.move(from, to)
                                        },
                                    ),
                                    tint = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                                Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                                    Text(
                                        title,
                                        maxLines = 2,
                                        overflow = TextOverflow.Ellipsis,
                                        color = if (current) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurface,
                                        fontWeight = if (current) FontWeight.Bold else FontWeight.Normal,
                                        style = MaterialTheme.typography.bodyLarge,
                                    )
                                    Text(
                                        artist,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis,
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    )
                                }
                                IconButton(onClick = {
                                    val pos = queueSnapshot.entries.indexOfFirst { it.uid == item.uid }
                                    if (pos >= 0) viewModel.remove(pos)
                                }) {
                                    Icon(painterResource(R.drawable.ic_close), contentDescription = stringResource(R.string.action_remove))
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}
