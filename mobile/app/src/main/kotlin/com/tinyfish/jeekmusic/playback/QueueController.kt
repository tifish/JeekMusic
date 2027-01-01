package com.tinyfish.jeekmusic.playback

import androidx.annotation.OptIn
import androidx.compose.runtime.Immutable
import androidx.media3.common.MediaItem
import androidx.media3.common.Player
import androidx.media3.common.Timeline
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.ShuffleOrder
import com.tinyfish.jeekmusic.data.db.TrackEntity
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.util.concurrent.atomic.AtomicLong

private val queueEntryUidSeq = AtomicLong(1L)

internal fun nextQueueEntryUid(): Long = queueEntryUidSeq.getAndIncrement()

/** 队列中的轻量曲目索引项：避免在 QueueController 中长期持有完整 TrackEntity（26 字段）或上万个重型 MediaItem。 */
@Immutable
data class QueueEntry(
    val trackId: Long,
    val trackKey: String,
    val manual: Boolean = false,
    val uid: Long = nextQueueEntryUid(),
)

/**
 * 播放队列（需求 P-6、P-15，docs/design.md §7.6）。队列分两部分：
 * - **手动添加的**（"下一首播放""添加到队列"）：紧跟在当前歌曲后面，先播完它们；
 * - **来自列表的**：记住队列来自哪个列表（[QueueSource]），筛选、排序或曲库变了就按新的列表重新生成，
 *   当前这首不打断，手动添加的不受影响。
 *
 * 超长队列（超过 [windowThreshold] 首）在内存中维护完整轻量 [QueueEntry] 逻辑队列，仅向 ExoPlayer 填充当前曲目
 * 周围的滑动窗口（±[windowRadius] 首）`MediaItem`，并在切歌、重排、随机、续播时按需滑动与同步。
 *
 * 随机播放不用 ExoPlayer 的打乱顺序（它和列表一变就重新打乱、也分不出手动添加的），而是把队列本身排成随机的顺序，
 * ExoPlayer 用不打乱的 [ShuffleOrder.UnshuffledShuffleOrder]，"随机"只是个标记。
 */
@OptIn(UnstableApi::class)
class QueueController(
    private val player: ExoPlayer,
    private val scope: CoroutineScope,
    private val tracksFor: (QueueSource) -> Flow<List<TrackEntity>>,
    private val sourceTitle: suspend (QueueSource, String) -> String = { _, title -> title },
    private val mediaItemOf: (TrackEntity, Boolean) -> MediaItem = { track, manual -> MediaItemMapper.toMediaItem(track, manual) },
    private val onEndedWhileLoading: () -> Unit = {},
    private val tracksByIds: suspend (List<Long>) -> List<TrackEntity> = { emptyList() },
    private val windowRadius: Int = DEFAULT_WINDOW_RADIUS,
    private val windowThreshold: Int = DEFAULT_WINDOW_THRESHOLD,
    private val onQueueChanged: (structureChanged: Boolean) -> Unit = {},
    private val mainDispatcher: CoroutineDispatcher = Dispatchers.Main,
    private val ioDispatcher: CoroutineDispatcher = Dispatchers.IO,
    private val defaultDispatcher: CoroutineDispatcher = Dispatchers.Default,
    private val onContextChanged: (QueueContext?) -> Unit,
) {
    /** 队列来自的列表和它的显示名称；没有时（只用"下一首播放"建立的队列、旧版本保存的队列）不重新生成。 */
    var context: QueueContext? = null
        private set

    /** 来自的列表里的轻量条目（按列表顺序），不长期持有完整 TrackEntity。 */
    private var sourceEntries: List<QueueEntry>? = null
    private var sourceJob: Job? = null
    private var windowJob: Job? = null
    private var generation = 0L
    private var mutationVersion = 0L
    private var pendingNavigation: (() -> Unit)? = null

    /** 完整逻辑播放队列（实际播放顺序），与 ExoPlayer 当前窗口 `[windowStart, windowEnd)` 保持同步。 */
    private val logicalQueue = ArrayList<QueueEntry>()
    var windowStart: Int = 0
        private set
    private var windowEnd: Int = 0
    private var lastLogicalIndex: Int = -1
    private var mutatingWindow: Boolean = false

    val totalCount: Int
        get() = if (logicalQueue.isNotEmpty()) logicalQueue.size else player.mediaItemCount

    fun logicalIndex(): Int {
        if (logicalQueue.isEmpty()) {
            return if (player.mediaItemCount == 0) -1 else player.currentMediaItemIndex.coerceAtLeast(0)
        }
        val c = player.currentMediaItemIndex
        return (windowStart + c).coerceIn(0, logicalQueue.lastIndex)
    }

    /** 导出完整逻辑队列的轻量快照供队列弹窗使用（仅索引项，不含展示文本或 TrackEntity）。 */
    fun logicalSnapshot(): List<QueueEntry> {
        ensureLogicalInitialized()
        return logicalQueue.toList()
    }

    /** 导出完整逻辑队列供持久化保存（超长队列不会因窗口化丢失窗口外曲目）。 */
    fun savedItems(): List<SavedQueueItem> {
        if (logicalQueue.isNotEmpty()) {
            return logicalQueue.mapNotNull { entry ->
                entry.trackKey.takeIf { it.isNotEmpty() }?.let { SavedQueueItem(it, entry.manual) }
            }
        }
        return List(player.mediaItemCount) { i ->
            val item = player.getMediaItemAt(i)
            SavedQueueItem(trackKeyOf(item), MediaItemMapper.isManual(item))
        }.filter { it.trackKey.isNotEmpty() }
    }

    internal fun logicalTrackIds(): List<Long> = logicalQueue.map { it.trackId }

    internal fun computeWindowRange(totalSize: Int, centerIndex: Int): IntRange {
        if (totalSize <= 0) return IntRange.EMPTY
        if (totalSize <= windowThreshold) return 0 until totalSize
        val clamped = centerIndex.coerceIn(0, totalSize - 1)
        val start = (clamped - windowRadius).coerceAtLeast(0)
        val endExclusive = (clamped + windowRadius + 1).coerceAtMost(totalSize)
        return start until endExclusive
    }

    /** Latest explicit Play/navigation wins even if an earlier database read finishes later. */
    fun beginPlay(): Long {
        sourceJob?.cancel()
        windowJob?.cancel()
        cancelNavigation()
        if (context?.pending == true) {
            context = context?.copy(pending = false)
            onContextChanged(context)
        }
        return ++generation
    }

    fun isCurrentRequest(value: Long) = value == generation

    fun currentGeneration(): Long = generation

    fun cancelNavigation() { pendingNavigation = null }

    fun navigate(action: () -> Unit) {
        if (context?.pending == true) pendingNavigation = action else action()
    }

    /** The outgoing current song is never a forward/loop target in the new source. */
    fun nextTarget(): Int? {
        val anchor = context?.anchorTrackId ?: return null
        // A deleted file can be dropped by queue restoration before this context is restored.
        if (player.mediaItemCount == 0 || idOf(player.getMediaItemAt(0)) != anchor) return null
        val next = player.currentMediaItemIndex + 1
        return if (next < player.mediaItemCount) next else if (player.mediaItemCount > 1) 1 else -1
    }

    fun follow(source: QueueSource, title: String) {
        beginPlay()
        if (player.mediaItemCount == 0) return
        val current = player.currentMediaItem ?: return
        val c = player.currentMediaItemIndex
        val manual = manualAfterCurrent()
        // Remove old preloaded source items now, before the asynchronous source read.
        context = QueueContext(source, title, anchorTrackId = idOf(current), pending = true)
        withWindowMutation {
            player.replaceMediaItems(c + 1, player.mediaItemCount, manual)
            player.removeMediaItems(0, c)
        }
        logicalQueue.clear()
        logicalQueue.add(entryOf(current))
        manual.forEach { logicalQueue.add(entryOf(it)) }
        windowStart = 0
        windowEnd = logicalQueue.size
        lastLogicalIndex = 0
        mutationVersion++
        notifyQueueChanged(structureChanged = true)
        setContext(context, initial = null)
    }

    /** 自己改随机标记时不按"用户切换了随机"处理。 */
    private var applyingShuffle = false

    init {
        player.setShuffleOrder(ShuffleOrder.UnshuffledShuffleOrder(player.mediaItemCount))
        player.addListener(object : Player.Listener {
            override fun onTimelineChanged(timeline: Timeline, reason: Int) {
                if (mutatingWindow || reason != Player.TIMELINE_CHANGE_REASON_PLAYLIST_CHANGED) return
                reconcileExternalTimelineMutation()
            }

            override fun onMediaItemTransition(mediaItem: MediaItem?, reason: Int) {
                // Don't mutate the timeline inside a Media3 transition callback.
                scope.launch(mainDispatcher) { handleMediaItemTransition() }
            }

            override fun onShuffleModeEnabledChanged(shuffleModeEnabled: Boolean) {
                if (applyingShuffle) return
                // 不能在播放器的回调里直接改队列：媒体会话还拿着旧的当前位置，收到变短的队列会崩溃。放到回调结束后再做
                scope.launch(mainDispatcher) { if (player.shuffleModeEnabled == shuffleModeEnabled) reorder(shuffleModeEnabled) }
            }
        })
    }

    /** 断点续播恢复：仅把当前窗口的 MediaItem 写入 ExoPlayer，完整队列保留在轻量 [logicalQueue]。 */
    fun restoreWindowed(
        entries: List<QueueEntry>,
        logicalStartIndex: Int,
        windowItems: List<MediaItem>,
        startOffset: Int,
        positionMs: Long,
        shuffle: Boolean,
        repeatMode: Int,
        context: QueueContext?,
        applyModes: Boolean = true,
    ) {
        windowJob?.cancel()
        logicalQueue.clear()
        logicalQueue.addAll(entries)
        windowStart = startOffset
        windowEnd = startOffset + windowItems.size
        lastLogicalIndex = if (entries.isEmpty()) -1 else logicalStartIndex.coerceIn(0, entries.lastIndex)
        mutationVersion++
        if (applyModes) {
            restoreShuffle(shuffle)
            player.repeatMode = repeatMode
        }
        val playerIndex = (logicalStartIndex - startOffset).coerceIn(0, (windowItems.size - 1).coerceAtLeast(0))
        withWindowMutation {
            player.setMediaItems(windowItems, playerIndex, positionMs)
        }
        notifyQueueChanged(structureChanged = true)
        restoreContext(context)
    }

    /** 断点续播只恢复来源；未完成的切源恢复后继续完成。 */
    fun restoreContext(value: QueueContext?) = setContext(value, initial = null)

    /** 断点续播时恢复随机标记；保存的队列已经是播放顺序，不重新排。 */
    fun restoreShuffle(enabled: Boolean) = setShuffle(enabled)

    /**
     * 播放 [tracks]（来自 [source] 的列表，按列表顺序），从 [startIndex] 开始；[startIndex] 为 null 时从头开始，随机时随机挑一首。
     * [shuffle] 为 null 时保持当前的随机模式。手动添加、还没播的歌保留在当前歌曲后面。
     */
    fun play(
        source: QueueSource,
        title: String,
        tracks: List<TrackEntity>,
        startIndex: Int?,
        shuffle: Boolean?,
        startPositionMs: Long = 0L,
    ) {
        if (tracks.isEmpty()) return
        beginPlay()
        val random = shuffle ?: player.shuffleModeEnabled
        val start = startIndex?.coerceIn(0, tracks.lastIndex) ?: if (random) tracks.indices.random() else 0
        val order = if (random) listOf(tracks[start]) + (tracks.take(start) + tracks.drop(start + 1)).shuffled() else tracks
        val current = if (random) 0 else start
        val manual = manualAfterCurrent()

        val newLogical = ArrayList<QueueEntry>(order.size + manual.size)
        for (i in 0..current) newLogical.add(QueueEntry(order[i].id, order[i].trackKey, false))
        for (m in manual) newLogical.add(entryOf(m))
        for (i in current + 1 until order.size) newLogical.add(QueueEntry(order[i].id, order[i].trackKey, false))

        val range = computeWindowRange(newLogical.size, current)
        val windowItems = ArrayList<MediaItem>(range.count())
        val manualEnd = current + manual.size
        for (idx in range) {
            val item = when {
                idx <= current -> mediaItemOf(order[idx], false)
                idx <= manualEnd -> manual[idx - current - 1]
                else -> mediaItemOf(order[idx - manual.size], false)
            }
            windowItems.add(item)
        }

        logicalQueue.clear()
        logicalQueue.addAll(newLogical)
        windowStart = range.first
        windowEnd = range.last + 1
        lastLogicalIndex = current
        mutationVersion++

        setShuffle(random)
        withWindowMutation {
            player.setMediaItems(windowItems, current - windowStart, startPositionMs.coerceAtLeast(0L))
        }
        player.prepare()
        player.play()
        notifyQueueChanged(structureChanged = true)
        setContext(QueueContext(source, title), initial = tracks.map { QueueEntry(it.id, it.trackKey, false) })
    }

    /**
     * 按最新筛选结果 [tracks] 更新队列并准备播放：
     * - 筛选结果为空时不播放旧曲，返回 [FilteredPlayResult.EMPTY]；
     * - 当前曲仍在同来源的新筛选结果中时，同步队列后返回 [FilteredPlayResult.CURRENT_MATCHED]；
     * - 否则直接按新筛选列表重新建队并开始播放，返回 [FilteredPlayResult.PLAYED_NEW]。
     */
    fun applyFiltered(source: QueueSource, title: String, tracks: List<TrackEntity>): FilteredPlayResult {
        if (tracks.isEmpty()) return FilteredPlayResult.EMPTY
        val current = if (player.mediaItemCount > 0) player.currentMediaItem else null
        val currentId = current?.let(::idOf)
        val sameSource = context?.source == source
        val currentMatched = sameSource && current != null && !MediaItemMapper.isManual(current) && tracks.any { it.id == currentId }
        if (!currentMatched) {
            play(source, title, tracks, startIndex = null, shuffle = null)
            return FilteredPlayResult.PLAYED_NEW
        }
        val entries = tracks.map { QueueEntry(it.id, it.trackKey, false) }
        if (context?.pending == true) {
            cancelNavigation()
            setContext(context?.copy(title = title, pending = false, anchorTrackId = null), initial = entries)
        } else if (context?.anchorTrackId != null) {
            context = context?.copy(title = title, anchorTrackId = null)
            onContextChanged(context)
        }
        sourceEntries = entries
        regenerate(tracks)
        return FilteredPlayResult.CURRENT_MATCHED
    }

    /** "下一首播放"：插到当前歌曲后面。队列为空时直接播放这些歌。 */
    fun playNext(tracks: List<TrackEntity>) {
        if (tracks.isEmpty()) return
        if (player.mediaItemCount == 0) return playWithoutSource(tracks)
        val insertPlayerIdx = player.currentMediaItemIndex + 1
        val newEntries = tracks.map { QueueEntry(it.id, it.trackKey, true) }
        val newItems = tracks.map { mediaItemOf(it, true) }
        ensureLogicalInitialized()
        val insertLogicalIdx = (windowStart + insertPlayerIdx).coerceIn(0, logicalQueue.size)
        logicalQueue.addAll(insertLogicalIdx, newEntries)
        windowEnd += newEntries.size
        mutationVersion++
        withWindowMutation {
            player.addMediaItems(insertPlayerIdx, newItems)
        }
        notifyQueueChanged(structureChanged = true)
    }

    /** "添加到队列"：加到手动添加的歌的最后，也就是来自列表的歌前面。 */
    fun addToQueue(tracks: List<TrackEntity>) {
        if (tracks.isEmpty()) return
        if (player.mediaItemCount == 0) return playWithoutSource(tracks)
        val manualCount = manualAfterCurrent().size
        val insertPlayerIdx = player.currentMediaItemIndex + 1 + manualCount
        val newEntries = tracks.map { QueueEntry(it.id, it.trackKey, true) }
        val newItems = tracks.map { mediaItemOf(it, true) }
        ensureLogicalInitialized()
        val insertLogicalIdx = (windowStart + insertPlayerIdx).coerceIn(0, logicalQueue.size)
        logicalQueue.addAll(insertLogicalIdx, newEntries)
        windowEnd += newEntries.size
        mutationVersion++
        withWindowMutation {
            player.addMediaItems(insertPlayerIdx, newItems)
        }
        notifyQueueChanged(structureChanged = true)
    }

    /** 跳转到完整逻辑队列中的 [logicalIndex] 并立即播放；超出当前窗口时重定位并滑动 ExoPlayer 窗口。 */
    fun skipTo(logicalIndex: Int) {
        ensureLogicalInitialized()
        if (logicalQueue.isEmpty() || logicalIndex !in logicalQueue.indices) return
        cancelNavigation()
        if (logicalIndex in windowStart until windowEnd) {
            val playerIdx = logicalIndex - windowStart
            if (playerIdx !in 0 until player.mediaItemCount) return
            lastLogicalIndex = logicalIndex
            player.seekToDefaultPosition(playerIdx)
            if (player.playbackState == Player.STATE_IDLE) player.prepare()
            player.play()
            removeDepartedAnchor()
            notifyQueueChanged(structureChanged = false)
            maybeSlideWindow()
        } else {
            reloadWindowAround(targetLogicalIndex = logicalIndex, playWhenReady = true)
        }
    }

    /** 从完整逻辑队列中移除 [logicalIndex] 处的曲目（支持窗口内与窗口外），并同步 ExoPlayer 窗口。 */
    fun removeAt(logicalIndex: Int) {
        ensureLogicalInitialized()
        if (logicalIndex !in logicalQueue.indices) return
        windowJob?.cancel()
        val removed = logicalQueue.removeAt(logicalIndex)
        mutationVersion++
        if (logicalIndex == 0 && context?.anchorTrackId == removed.trackId) {
            context = context?.copy(anchorTrackId = null)
            onContextChanged(context)
        }
        when {
            logicalIndex < windowStart -> {
                windowStart--
                windowEnd--
            }
            logicalIndex >= windowEnd -> Unit
            else -> {
                val playerIdx = logicalIndex - windowStart
                windowEnd--
                withWindowMutation {
                    if (playerIdx in 0 until player.mediaItemCount) {
                        player.removeMediaItem(playerIdx)
                    }
                }
            }
        }
        if (logicalQueue.isEmpty()) {
            windowStart = 0
            windowEnd = 0
            lastLogicalIndex = -1
            notifyQueueChanged(structureChanged = true)
            return
        }
        if (player.mediaItemCount == 0) {
            notifyQueueChanged(structureChanged = true)
            reloadWindowAround(logicalIndex.coerceAtMost(logicalQueue.lastIndex), playWhenReady = player.playWhenReady)
            return
        }
        lastLogicalIndex = logicalIndex()
        notifyQueueChanged(structureChanged = true)
        maybeSlideWindow()
    }

    /** 从完整逻辑队列中移除指定曲目（文件被删除后），同时清理窗口内与窗口外条目。 */
    fun removeTracks(trackIds: Set<Long>) {
        if (trackIds.isEmpty()) return
        ensureLogicalInitialized()
        if (logicalQueue.isEmpty() || logicalQueue.none { it.trackId in trackIds }) return
        windowJob?.cancel()
        var removedBeforeWindow = 0
        val playerIndicesToRemove = ArrayList<Int>()
        val oldStart = windowStart
        val oldEnd = windowEnd
        for (i in logicalQueue.lastIndex downTo 0) {
            if (logicalQueue[i].trackId in trackIds) {
                logicalQueue.removeAt(i)
                when {
                    i < oldStart -> removedBeforeWindow++
                    i < oldEnd -> playerIndicesToRemove.add(i - oldStart)
                }
            }
        }
        mutationVersion++
        val anchor = context?.anchorTrackId
        if (anchor != null && anchor in trackIds) {
            context = context?.copy(anchorTrackId = null)
            onContextChanged(context)
        }
        windowStart = (oldStart - removedBeforeWindow).coerceAtLeast(0)
        windowEnd = (oldEnd - removedBeforeWindow - playerIndicesToRemove.size).coerceAtLeast(windowStart)
        if (playerIndicesToRemove.isNotEmpty()) {
            withWindowMutation {
                for (playerIdx in playerIndicesToRemove) {
                    if (playerIdx in 0 until player.mediaItemCount) {
                        player.removeMediaItem(playerIdx)
                    }
                }
            }
        }
        if (logicalQueue.isEmpty()) {
            windowStart = 0
            windowEnd = 0
            lastLogicalIndex = -1
            notifyQueueChanged(structureChanged = true)
            return
        }
        if (player.mediaItemCount == 0) {
            notifyQueueChanged(structureChanged = true)
            reloadWindowAround(windowStart.coerceAtMost(logicalQueue.lastIndex), playWhenReady = player.playWhenReady)
            return
        }
        lastLogicalIndex = logicalIndex()
        notifyQueueChanged(structureChanged = true)
        maybeSlideWindow()
    }

    /** 在完整逻辑队列中把 [fromLogical] 处曲目移动到 [toLogical]（支持窗口内、窗口外及跨窗口拖拽）。 */
    fun move(fromLogical: Int, toLogical: Int) {
        ensureLogicalInitialized()
        if (fromLogical !in logicalQueue.indices || toLogical !in logicalQueue.indices || fromLogical == toLogical) return
        val s = windowStart
        val e = windowEnd
        val logicalCur = logicalIndex()
        windowJob?.cancel()

        fun clearAnchorIfMoved() {
            val anchor = context?.anchorTrackId ?: return
            if (logicalQueue.firstOrNull()?.trackId != anchor) {
                context = context?.copy(anchorTrackId = null)
                onContextChanged(context)
            }
        }

        // 1) 同侧窗口外移动：ExoPlayer 窗口与偏移不变
        if ((fromLogical < s && toLogical < s) || (fromLogical >= e && toLogical >= e)) {
            logicalQueue.add(toLogical, logicalQueue.removeAt(fromLogical))
            mutationVersion++
            clearAnchorIfMoved()
            notifyQueueChanged(structureChanged = true)
            return
        }
        // 2) 窗口前越过窗口移到窗口后（含紧贴窗口右侧 to == e - 1）
        if (fromLogical < s && toLogical >= e - 1) {
            logicalQueue.add(toLogical, logicalQueue.removeAt(fromLogical))
            windowStart = s - 1
            windowEnd = e - 1
            lastLogicalIndex = logicalIndex()
            mutationVersion++
            clearAnchorIfMoved()
            notifyQueueChanged(structureChanged = true)
            return
        }
        // 3) 窗口后越过窗口移到窗口前（含紧贴窗口左侧 to == s）
        if (fromLogical >= e && toLogical <= s) {
            logicalQueue.add(toLogical, logicalQueue.removeAt(fromLogical))
            windowStart = s + 1
            windowEnd = e + 1
            lastLogicalIndex = logicalIndex()
            mutationVersion++
            clearAnchorIfMoved()
            notifyQueueChanged(structureChanged = true)
            return
        }
        // 4) 窗口内移动
        if (fromLogical in s until e && toLogical in s until e) {
            logicalQueue.add(toLogical, logicalQueue.removeAt(fromLogical))
            withWindowMutation {
                player.moveMediaItem(fromLogical - s, toLogical - s)
            }
            lastLogicalIndex = logicalIndex()
            mutationVersion++
            clearAnchorIfMoved()
            notifyQueueChanged(structureChanged = true)
            return
        }
        // 5) 窗口内非当前曲目移出窗口
        if (fromLogical in s until e && fromLogical != logicalCur) {
            logicalQueue.add(toLogical, logicalQueue.removeAt(fromLogical))
            withWindowMutation {
                player.removeMediaItem(fromLogical - s)
            }
            if (toLogical < s) {
                windowStart = s + 1
                windowEnd = e
            } else {
                windowStart = s
                windowEnd = e - 1
            }
            lastLogicalIndex = logicalIndex()
            mutationVersion++
            clearAnchorIfMoved()
            notifyQueueChanged(structureChanged = true)
            maybeSlideWindow()
            return
        }
        // 6) 正在播放的当前曲目被拖到窗口外：保持当前播放不中断，围绕新逻辑位置重建两侧窗口
        if (fromLogical == logicalCur) {
            moveCurrentOutsideWindow(fromLogical, toLogical)
            return
        }
        // 7) 窗口外曲目拖入窗口内：按需加载该单曲 MediaItem 后原子写入逻辑队列与 ExoPlayer
        moveOutsideIntoWindow(fromLogical, toLogical)
    }

    private fun moveCurrentOutsideWindow(fromLogical: Int, toLogical: Int) {
        val newLogical = ArrayList(logicalQueue)
        val moved = newLogical.removeAt(fromLogical)
        newLogical.add(toLogical, moved)
        val range = computeWindowRange(newLogical.size, toLogical)
        val beforeEntries = newLogical.subList(range.first, toLogical).toList()
        val afterEntries = newLogical.subList(toLogical + 1, range.last + 1).toList()
        val existing = items().associateBy { idOf(it) to MediaItemMapper.isManual(it) }
        val missingIds = (beforeEntries + afterEntries)
            .filter { (it.trackId to it.manual) !in existing }
            .map { it.trackId }
            .distinct()

        fun apply(resolved: Map<Long, TrackEntity>) {
            fun itemFor(entry: QueueEntry): MediaItem? =
                existing[entry.trackId to entry.manual] ?: resolved[entry.trackId]?.let { mediaItemOf(it, entry.manual) }

            val curIdx = player.currentMediaItemIndex
            if (curIdx !in 0 until player.mediaItemCount) return
            val newBefore = beforeEntries.mapNotNull(::itemFor)
            val newAfter = afterEntries.mapNotNull(::itemFor)
            val missingWindowIds = (beforeEntries + afterEntries)
                .mapNotNull { if (itemFor(it) == null) it.trackId else null }
                .toSet()
            val finalLogical = if (missingWindowIds.isEmpty()) newLogical else ArrayList(newLogical.filterNot { it.trackId in missingWindowIds })
            val finalCurrentIdx = finalLogical.indexOfFirst { it.uid == moved.uid }.coerceAtLeast(0)
            logicalQueue.clear()
            logicalQueue.addAll(finalLogical)
            windowStart = (finalCurrentIdx - newBefore.size).coerceAtLeast(0)
            windowEnd = windowStart + newBefore.size + 1 + newAfter.size
            lastLogicalIndex = finalCurrentIdx
            mutationVersion++
            withWindowMutation {
                player.replaceMediaItems(curIdx + 1, player.mediaItemCount, newAfter)
                player.replaceMediaItems(0, curIdx, newBefore)
            }
            val anchor = context?.anchorTrackId
            if (anchor != null && logicalQueue.firstOrNull()?.trackId != anchor) {
                context = context?.copy(anchorTrackId = null)
                onContextChanged(context)
            }
            notifyQueueChanged(structureChanged = true)
        }

        if (missingIds.isEmpty()) {
            apply(emptyMap())
        } else {
            val gen = generation
            val snapVersion = mutationVersion
            windowJob = scope.launch {
                val resolved = withContext(ioDispatcher) { tracksByIds(missingIds) }.associateBy { it.id }
                withContext(mainDispatcher) {
                    if (gen != generation || snapVersion != mutationVersion) return@withContext
                    apply(resolved)
                }
            }
        }
    }

    private fun moveOutsideIntoWindow(fromLogical: Int, toLogical: Int) {
        val s = windowStart
        val e = windowEnd
        val entry = logicalQueue[fromLogical]
        val insertPlayerIdx = if (fromLogical < s) toLogical - (s - 1) else toLogical - s
        val gen = generation
        val snapVersion = mutationVersion
        windowJob = scope.launch {
            val track = withContext(ioDispatcher) { tracksByIds(listOf(entry.trackId)).firstOrNull() }
            withContext(mainDispatcher) {
                if (gen != generation || snapVersion != mutationVersion) return@withContext
                if (fromLogical !in logicalQueue.indices || toLogical !in logicalQueue.indices) return@withContext
                if (track == null) {
                    removeAt(fromLogical)
                    return@withContext
                }
                val item = mediaItemOf(track, entry.manual)
                logicalQueue.add(toLogical, logicalQueue.removeAt(fromLogical))
                if (fromLogical < s) {
                    windowStart = s - 1
                } else {
                    windowEnd = e + 1
                }
                withWindowMutation {
                    player.addMediaItems(insertPlayerIdx.coerceIn(0, player.mediaItemCount), listOf(item))
                }
                lastLogicalIndex = logicalIndex()
                mutationVersion++
                val anchor = context?.anchorTrackId
                if (anchor != null && logicalQueue.firstOrNull()?.trackId != anchor) {
                    context = context?.copy(anchorTrackId = null)
                    onContextChanged(context)
                }
                notifyQueueChanged(structureChanged = true)
                maybeSlideWindow()
            }
        }
    }

    private fun playWithoutSource(tracks: List<TrackEntity>) {
        beginPlay()
        val entries = tracks.map { QueueEntry(it.id, it.trackKey, false) }
        val range = computeWindowRange(entries.size, 0)
        val windowItems = range.map { mediaItemOf(tracks[it], false) }
        logicalQueue.clear()
        logicalQueue.addAll(entries)
        windowStart = range.first
        windowEnd = range.last + 1
        lastLogicalIndex = 0
        mutationVersion++
        withWindowMutation {
            player.setMediaItems(windowItems, 0, 0)
        }
        player.prepare()
        player.play()
        notifyQueueChanged(structureChanged = true)
        setContext(null, initial = null)
    }

    private fun setShuffle(enabled: Boolean) {
        applyingShuffle = true
        try {
            player.shuffleModeEnabled = enabled
        } finally {
            applyingShuffle = false
        }
    }

    private fun setContext(value: QueueContext?, initial: List<QueueEntry>?) {
        sourceJob?.cancel()
        val version = ++generation
        context = value
        sourceEntries = initial
        onContextChanged(value)
        val source = value?.source ?: return
        sourceJob = scope.launch {
            tracksFor(source).collect { tracks ->
                if (version != generation) return@collect
                val previous = sourceEntries
                val nextEntries = tracks.map { QueueEntry(it.id, it.trackKey, false) }
                sourceEntries = nextEntries
                if (context?.pending == true) {
                    val title = sourceTitle(source, value.title)
                    if (version != generation) return@collect
                    val ended = player.playWhenReady && player.playbackState == Player.STATE_ENDED
                    handoff(tracks, title)
                    val navigation = pendingNavigation
                    pendingNavigation = null
                    if (navigation != null) navigation()
                    else if (ended && player.hasNextMediaItem()) onEndedWhileLoading()
                    return@collect
                }
                // 断点续播时第一次拿到的就是保存时的列表，只记下来
                if (previous != null && previous.map { it.trackId } != nextEntries.map { it.trackId }) regenerate(tracks)
            }
        }
    }

    /** Cross-source changes start at the new list's beginning when current is absent. */
    private suspend fun handoff(tracks: List<TrackEntity>, title: String) {
        val c = player.currentMediaItemIndex
        val current = player.currentMediaItem ?: return
        val plan = SourceHandoff.plan(tracks.map { it.id }, idOf(current), MediaItemMapper.isManual(current), player.shuffleModeEnabled)
        val manual = manualAfterCurrent()
        val beforeEntries = plan.before.map { QueueEntry(tracks[it].id, tracks[it].trackKey, false) }
        val afterEntries = plan.after.map { QueueEntry(tracks[it].id, tracks[it].trackKey, false) }
        val manualEntries = manual.map(::entryOf)
        val currentEntry = entryOf(current)

        val newLogical = ArrayList<QueueEntry>(beforeEntries.size + 1 + manualEntries.size + afterEntries.size)
        newLogical.addAll(beforeEntries)
        newLogical.add(currentEntry)
        newLogical.addAll(manualEntries)
        newLogical.addAll(afterEntries)

        val newCurrentIdx = beforeEntries.size
        val range = computeWindowRange(newLogical.size, newCurrentIdx)
        val beforeStartInBefore = range.first
        val afterEndInAfter = (range.last + 1 - newCurrentIdx - 1 - manualEntries.size).coerceAtLeast(0)

        // 仅在后台线程构造窗口内 MediaItem，避免切入上千首大文件夹时在主线程或内存构造全量 MediaItem。
        val (beforeItems, afterItems) = withContext(defaultDispatcher) {
            val b = plan.before.subList(beforeStartInBefore, plan.before.size).map { mediaItemOf(tracks[it], false) }
            val a = plan.after.subList(0, afterEndInAfter).map { mediaItemOf(tracks[it], false) }
            b to a
        }

        logicalQueue.clear()
        logicalQueue.addAll(newLogical)
        windowStart = range.first
        windowEnd = range.last + 1
        lastLogicalIndex = newCurrentIdx
        mutationVersion++

        context = context?.copy(title = title, pending = false, anchorTrackId = if (plan.anchor) idOf(current) else null)
        withWindowMutation {
            player.replaceMediaItems(c + 1, player.mediaItemCount, manual + afterItems)
            player.replaceMediaItems(0, c, beforeItems)
        }
        notifyQueueChanged(structureChanged = true)
        onContextChanged(context)
    }

    fun removeDepartedAnchor() {
        val anchor = context?.anchorTrackId ?: return
        if (player.mediaItemCount == 0 || idOf(player.getMediaItemAt(0)) != anchor) return
        if (player.currentMediaItemIndex <= 0) return
        withWindowMutation {
            player.removeMediaItem(0)
        }
        if (logicalQueue.isNotEmpty() && windowStart == 0 && logicalQueue[0].trackId == anchor) {
            logicalQueue.removeAt(0)
            windowEnd = (windowEnd - 1).coerceAtLeast(0)
            if (lastLogicalIndex > 0) lastLogicalIndex--
            mutationVersion++
        }
        context = context?.copy(anchorTrackId = null)
        notifyQueueChanged(structureChanged = true)
        onContextChanged(context)
    }

    /** 响应切歌：清理离开的锚点、处理超长队列循环回绕到队首，并按需滑动 ExoPlayer 窗口。 */
    internal fun handleMediaItemTransition() {
        if (player.mediaItemCount == 0) return
        // 超长窗口队列在队尾通过 REPEAT_MODE_ALL 或"下一首"回绕到 player index 0 时，切回逻辑队首窗口
        if (windowStart > 0 &&
            windowEnd == logicalQueue.size &&
            lastLogicalIndex == logicalQueue.lastIndex &&
            player.currentMediaItemIndex == 0
        ) {
            reloadWindowAround(targetLogicalIndex = 0, playWhenReady = player.playWhenReady)
            return
        }
        removeDepartedAnchor()
        ensureLogicalInitialized()
        if (logicalQueue.isEmpty()) return
        lastLogicalIndex = (windowStart + player.currentMediaItemIndex).coerceIn(0, logicalQueue.lastIndex)
        notifyQueueChanged(structureChanged = false)
        maybeSlideWindow()
    }

    /** 外部控制器直接修改播放器队列（如清空/编辑）时，把窗口变更同步回完整逻辑队列。 */
    private fun reconcileExternalTimelineMutation() {
        val count = player.mediaItemCount
        if (count == 0) {
            if (logicalQueue.isEmpty() && windowStart == 0 && windowEnd == 0) return
            windowJob?.cancel()
            logicalQueue.clear()
            windowStart = 0
            windowEnd = 0
            lastLogicalIndex = -1
            mutationVersion++
            notifyQueueChanged(structureChanged = true)
            return
        }
        val windowEntries = List(count) { entryOf(player.getMediaItemAt(it)) }
        if (logicalQueue.isEmpty()) {
            logicalQueue.addAll(windowEntries)
            windowStart = 0
            windowEnd = windowEntries.size
        } else if (windowStart in 0..windowEnd && windowEnd <= logicalQueue.size) {
            logicalQueue.subList(windowStart, windowEnd).clear()
            logicalQueue.addAll(windowStart, windowEntries)
            windowEnd = windowStart + windowEntries.size
        }
        lastLogicalIndex = if (logicalQueue.isEmpty()) -1 else (windowStart + player.currentMediaItemIndex).coerceIn(0, logicalQueue.lastIndex)
        mutationVersion++
        notifyQueueChanged(structureChanged = true)
    }

    /** 当播放位置接近当前窗口边界且逻辑队列外仍有曲目时，异步加载相邻段并裁剪远端。 */
    internal fun maybeSlideWindow() {
        if (player.mediaItemCount == 0 || (windowStart == 0 && windowEnd >= logicalQueue.size)) return
        val margin = (windowRadius / 2).coerceAtLeast(1)
        val playerIdx = player.currentMediaItemIndex
        val needAhead = windowEnd < logicalQueue.size && (player.mediaItemCount - 1 - playerIdx) < margin
        val needBehind = windowStart > 0 && playerIdx < margin
        if (!needAhead && !needBehind) return

        val gen = generation
        val snapVersion = mutationVersion
        val snapStart = windowStart
        val snapEnd = windowEnd
        val aheadEntries = if (needAhead) {
            logicalQueue.subList(snapEnd, minOf(logicalQueue.size, snapEnd + windowRadius)).toList()
        } else emptyList()
        val behindEntries = if (needBehind) {
            logicalQueue.subList(maxOf(0, snapStart - windowRadius), snapStart).toList()
        } else emptyList()
        val idsToLoad = (aheadEntries + behindEntries).map { it.trackId }.distinct()
        if (idsToLoad.isEmpty()) return

        windowJob?.cancel()
        windowJob = scope.launch {
            val resolved = withContext(ioDispatcher) { tracksByIds(idsToLoad) }.associateBy { it.id }
            val (aheadItems, behindItems) = withContext(defaultDispatcher) {
                aheadEntries.mapNotNull { e -> resolved[e.trackId]?.let { mediaItemOf(it, e.manual) } } to
                    behindEntries.mapNotNull { e -> resolved[e.trackId]?.let { mediaItemOf(it, e.manual) } }
            }
            withContext(mainDispatcher) {
                if (gen != generation || snapVersion != mutationVersion || windowStart != snapStart || windowEnd != snapEnd) {
                    return@withContext
                }
                var prunedMissing = false
                withWindowMutation {
                    if (aheadEntries.isNotEmpty()) {
                        if (aheadItems.size != aheadEntries.size) {
                            for (i in (snapEnd + aheadEntries.size - 1) downTo snapEnd) {
                                if (logicalQueue[i].trackId !in resolved) {
                                    logicalQueue.removeAt(i)
                                    prunedMissing = true
                                }
                            }
                        }
                        if (aheadItems.isNotEmpty()) {
                            player.addMediaItems(aheadItems)
                            windowEnd += aheadItems.size
                        }
                    }
                    if (behindEntries.isNotEmpty()) {
                        val behindStart = snapStart - behindEntries.size
                        var removedBehind = 0
                        if (behindItems.size != behindEntries.size) {
                            for (i in (snapStart - 1) downTo behindStart) {
                                if (logicalQueue[i].trackId !in resolved) {
                                    logicalQueue.removeAt(i)
                                    removedBehind++
                                    prunedMissing = true
                                }
                            }
                            if (removedBehind > 0) {
                                windowStart -= removedBehind
                                windowEnd -= removedBehind
                            }
                        }
                        if (behindItems.isNotEmpty()) {
                            player.addMediaItems(0, behindItems)
                            windowStart -= behindItems.size
                        }
                    }
                    val curIdx = player.currentMediaItemIndex
                    val maxKeep = windowRadius * 2
                    if (curIdx > maxKeep) {
                        val trimFront = (curIdx - windowRadius).coerceAtMost(player.mediaItemCount - 1)
                        if (trimFront > 0) {
                            player.removeMediaItems(0, trimFront)
                            windowStart += trimFront
                        }
                    }
                    val curAfterFront = player.currentMediaItemIndex
                    val itemsAfter = player.mediaItemCount - 1 - curAfterFront
                    if (itemsAfter > maxKeep) {
                        val trimBack = itemsAfter - windowRadius
                        if (trimBack > 0) {
                            player.removeMediaItems(player.mediaItemCount - trimBack, player.mediaItemCount)
                            windowEnd -= trimBack
                        }
                    }
                }
                if (prunedMissing) {
                    mutationVersion++
                    lastLogicalIndex = logicalIndex()
                    notifyQueueChanged(structureChanged = true)
                }
            }
        }
    }

    private fun reloadWindowAround(targetLogicalIndex: Int, playWhenReady: Boolean) {
        if (logicalQueue.isEmpty()) return
        var target = targetLogicalIndex.coerceIn(0, logicalQueue.lastIndex)
        var anchorRemoved = false
        val anchor = context?.anchorTrackId
        if (anchor != null && target > 0 && logicalQueue.firstOrNull()?.trackId == anchor) {
            logicalQueue.removeAt(0)
            if (windowStart == 0 && windowEnd > 0) {
                withWindowMutation {
                    if (player.mediaItemCount > 0 && idOf(player.getMediaItemAt(0)) == anchor) {
                        player.removeMediaItem(0)
                    }
                }
                windowEnd = (windowEnd - 1).coerceAtLeast(0)
            } else if (windowStart > 0) {
                windowStart--
                windowEnd--
            }
            target--
            mutationVersion++
            context = context?.copy(anchorTrackId = null)
            onContextChanged(context)
            anchorRemoved = true
        }
        if (logicalQueue.isEmpty()) {
            windowStart = 0
            windowEnd = 0
            lastLogicalIndex = -1
            notifyQueueChanged(structureChanged = true)
            return
        }
        target = target.coerceIn(0, logicalQueue.lastIndex)
        val gen = generation
        val snapVersion = mutationVersion
        val range = computeWindowRange(logicalQueue.size, target)
        val targetEntries = logicalQueue.subList(range.first, range.last + 1).toList()
        val ids = targetEntries.map { it.trackId }.distinct()
        windowJob?.cancel()
        windowJob = scope.launch {
            val resolved = withContext(ioDispatcher) { tracksByIds(ids) }.associateBy { it.id }
            val items = withContext(defaultDispatcher) {
                targetEntries.mapNotNull { e -> resolved[e.trackId]?.let { mediaItemOf(it, e.manual) } }
            }
            withContext(mainDispatcher) {
                if (gen != generation || snapVersion != mutationVersion || items.isEmpty()) return@withContext
                var structureChanged = anchorRemoved
                val finalStart: Int
                val finalTarget: Int
                if (items.size == targetEntries.size) {
                    finalStart = range.first
                    finalTarget = target
                } else {
                    val missingIds = targetEntries.mapNotNull { if (it.trackId !in resolved) it.trackId else null }.toSet()
                    var adjustedTarget = 0
                    val filtered = ArrayList<QueueEntry>(logicalQueue.size)
                    logicalQueue.forEachIndexed { idx, entry ->
                        if (entry.trackId in missingIds) return@forEachIndexed
                        if (idx == target) adjustedTarget = filtered.size
                        filtered += entry
                    }
                    logicalQueue.clear()
                    logicalQueue.addAll(filtered)
                    mutationVersion++
                    structureChanged = true
                    if (logicalQueue.isEmpty()) {
                        windowStart = 0
                        windowEnd = 0
                        lastLogicalIndex = -1
                        withWindowMutation { player.clearMediaItems() }
                        notifyQueueChanged(structureChanged = true)
                        return@withContext
                    }
                    finalTarget = adjustedTarget.coerceIn(0, logicalQueue.lastIndex)
                    finalStart = range.first.coerceAtMost((logicalQueue.size - items.size).coerceAtLeast(0))
                }
                windowStart = finalStart
                windowEnd = finalStart + items.size
                lastLogicalIndex = finalTarget
                val playerIdx = (finalTarget - windowStart).coerceIn(0, items.lastIndex)
                withWindowMutation {
                    player.setMediaItems(items, playerIdx, 0)
                }
                if (playWhenReady) {
                    player.prepare()
                    player.play()
                }
                notifyQueueChanged(structureChanged = structureChanged)
            }
        }
    }

    private fun ensureLogicalInitialized() {
        if (logicalQueue.isEmpty() && player.mediaItemCount > 0) {
            for (i in 0 until player.mediaItemCount) {
                logicalQueue.add(entryOf(player.getMediaItemAt(i)))
            }
            windowStart = 0
            windowEnd = logicalQueue.size
            lastLogicalIndex = player.currentMediaItemIndex.coerceIn(0, logicalQueue.lastIndex)
        }
    }

    /** 当前歌曲后面连着的手动添加的歌。 */
    private fun manualAfterCurrent(): List<MediaItem> {
        if (player.mediaItemCount == 0) return emptyList()
        val after = (player.currentMediaItemIndex + 1 until player.mediaItemCount).map { player.getMediaItemAt(it) }
        return after.takeWhile { MediaItemMapper.isManual(it) }
    }

    /** 用户切换了随机：重新排列来自列表的歌。打开时当前这首之外的随机排；关闭时恢复列表顺序。 */
    private fun reorder(shuffle: Boolean) {
        if (player.mediaItemCount == 0) return
        if (context?.pending == true) return
        if (context?.anchorTrackId != null) {
            val source = context?.source
            val title = context?.title.orEmpty()
            if (source != null) {
                scope.launch {
                    val entries = sourceEntries ?: return@launch
                    val resolved = withContext(ioDispatcher) { tracksByIds(entries.map { it.trackId }) }
                    withContext(mainDispatcher) {
                        if (resolved.isNotEmpty() && context?.anchorTrackId != null) {
                            handoff(resolved, title)
                        }
                    }
                }
            }
            return
        }
        ensureLogicalInitialized()
        val list = sourceEntries ?: logicalQueue.filterNot { it.manual }.distinctBy { it.trackId }
        if (shuffle) {
            applyLogical(list, byId = null, history = emptyList(), reshuffle = true)
        } else {
            applyLogical(list, byId = null, history = null)
        }
    }

    /** 来自的列表变了（筛选、排序、曲库）：按新列表重新生成。 */
    private fun regenerate(tracks: List<TrackEntity>) {
        if (player.mediaItemCount == 0) return
        if (context?.anchorTrackId != null) {
            val title = context!!.title
            scope.launch(mainDispatcher) { handoff(tracks, title) }
            return
        }
        ensureLogicalInitialized()
        val logicalCur = logicalIndex()
        val history = if (player.shuffleModeEnabled) {
            logicalQueue.take(logicalCur).filterNot { it.manual }.map { it.trackId }
        } else null
        val entries = tracks.map { QueueEntry(it.id, it.trackKey, false) }
        applyLogical(entries, byId = tracks.associateBy { it.id }, history = history)
    }

    /**
     * 按列表 [list]（轻量条目，列表顺序）重排完整逻辑队列，并将当前曲目周围窗口同步到 ExoPlayer。
     * 当前歌曲与紧随其后的手动添加曲目保持不动，不打断播放。
     */
    private fun applyLogical(
        list: List<QueueEntry>,
        byId: Map<Long, TrackEntity>?,
        history: List<Long>?,
        reshuffle: Boolean = false,
    ) {
        val c = player.currentMediaItemIndex
        val current = player.currentMediaItem ?: return
        val currentId = idOf(current)
        val logicalCur = logicalIndex()
        val currentEntry = logicalQueue.getOrNull(logicalCur)?.takeIf { it.trackId == currentId } ?: entryOf(current)
        val keyById = HashMap<Long, String>(list.size + logicalQueue.size)
        for (e in logicalQueue) if (e.trackKey.isNotEmpty()) keyById[e.trackId] = e.trackKey
        for (e in list) if (e.trackKey.isNotEmpty()) keyById[e.trackId] = e.trackKey

        val listIds = list.map { it.trackId }
        val inList = listIds.toSet()
        val laterSource = logicalQueue.drop(logicalCur + 1).filterNot { it.manual }.map { it.trackId }
        val beforeIds: List<Long>
        val afterIds: List<Long>
        if (history != null) {
            beforeIds = history.filter { it in inList && it != currentId }.distinct()
            val played = beforeIds.toSet()
            val kept = if (reshuffle) mutableListOf() else laterSource.filter { it in inList && it != currentId && it !in played }.distinct().toMutableList()
            val keptSet = kept.toSet()
            listIds.filter { it != currentId && it !in played && it !in keptSet }.distinct().forEach { kept.add((0..kept.size).random(), it) }
            afterIds = kept
        } else {
            val here = if (!MediaItemMapper.isManual(current)) listIds.indexOf(currentId) else -1
            if (here >= 0) {
                beforeIds = listIds.take(here)
                afterIds = listIds.drop(here + 1)
            } else {
                val next = laterSource.firstOrNull { it in inList }?.let(listIds::indexOf) ?: listIds.size
                beforeIds = listIds.take(next)
                afterIds = listIds.drop(next)
            }
        }

        val manualItems = manualAfterCurrent()
        val manualEntries = manualItems.mapIndexed { idx, item ->
            logicalQueue.getOrNull(logicalCur + 1 + idx)
                ?.takeIf { it.trackId == idOf(item) && it.manual }
                ?: entryOf(item)
        }
        val oldBefore = logicalQueue.take(logicalCur)
        val oldAfter = logicalQueue.drop(logicalCur + 1)
        if (oldBefore.map { it.trackId } == beforeIds && oldBefore.none { it.manual } &&
            oldAfter.map { it.trackId } == manualEntries.map { it.trackId } + afterIds
        ) return

        val beforeEntries = beforeIds.map { QueueEntry(it, keyById[it].orEmpty(), false) }
        val afterEntries = afterIds.map { QueueEntry(it, keyById[it].orEmpty(), false) }
        val newLogical = ArrayList<QueueEntry>(beforeEntries.size + 1 + manualEntries.size + afterEntries.size)
        newLogical.addAll(beforeEntries)
        newLogical.add(currentEntry)
        newLogical.addAll(manualEntries)
        newLogical.addAll(afterEntries)

        val newCurrentIdx = beforeEntries.size
        val range = computeWindowRange(newLogical.size, newCurrentIdx)
        val windowBeforeIds = beforeIds.subList(range.first, beforeIds.size)
        val windowAfterCount = (range.last + 1 - newCurrentIdx - 1 - manualEntries.size).coerceAtLeast(0)
        val windowAfterIds = afterIds.subList(0, windowAfterCount)

        val playerItems = items()
        val existing = playerItems.filterNot(MediaItemMapper::isManual).associateBy(::idOf)
        val missingIds = (windowBeforeIds + windowAfterIds).filter { it !in existing && byId?.containsKey(it) != true }.distinct()

        fun applyWindowItems(resolved: Map<Long, TrackEntity>) {
            fun itemFor(id: Long): MediaItem? =
                existing[id] ?: byId?.get(id)?.let { mediaItemOf(it, false) } ?: resolved[id]?.let { mediaItemOf(it, false) }

            val curIdx = player.currentMediaItemIndex
            val newBeforeItems = windowBeforeIds.mapNotNull(::itemFor)
            val newAfterItems = windowAfterIds.mapNotNull(::itemFor)
            val missingWindowIds = (windowBeforeIds + windowAfterIds)
                .filter { itemFor(it) == null }
                .toSet()
            val finalLogical = if (missingWindowIds.isEmpty()) newLogical else ArrayList(newLogical.filterNot { it.trackId in missingWindowIds && it.uid != currentEntry.uid })
            val finalCurrentIdx = finalLogical.indexOfFirst { it.uid == currentEntry.uid }.coerceAtLeast(0)
            logicalQueue.clear()
            logicalQueue.addAll(finalLogical)
            windowStart = (finalCurrentIdx - newBeforeItems.size).coerceAtLeast(0)
            windowEnd = windowStart + newBeforeItems.size + 1 + manualItems.size + newAfterItems.size
            lastLogicalIndex = finalCurrentIdx
            mutationVersion++
            withWindowMutation {
                player.replaceMediaItems(curIdx + 1, player.mediaItemCount, manualItems + newAfterItems)
                player.replaceMediaItems(0, curIdx, newBeforeItems)
            }
            notifyQueueChanged(structureChanged = true)
        }

        if (missingIds.isEmpty()) {
            applyWindowItems(emptyMap())
        } else {
            val gen = generation
            val snapVersion = mutationVersion
            windowJob?.cancel()
            windowJob = scope.launch {
                val resolved = withContext(ioDispatcher) { tracksByIds(missingIds) }.associateBy { it.id }
                withContext(mainDispatcher) {
                    if (gen != generation || snapVersion != mutationVersion) return@withContext
                    applyWindowItems(resolved)
                }
            }
        }
    }

    private fun notifyQueueChanged(structureChanged: Boolean) {
        onQueueChanged(structureChanged)
    }

    private inline fun withWindowMutation(block: () -> Unit) {
        mutatingWindow = true
        try {
            block()
        } finally {
            mutatingWindow = false
        }
    }

    private fun items(): List<MediaItem> = List(player.mediaItemCount) { player.getMediaItemAt(it) }

    private fun entryOf(item: MediaItem): QueueEntry = QueueEntry(
        trackId = idOf(item),
        trackKey = trackKeyOf(item),
        manual = MediaItemMapper.isManual(item),
    )

    private fun idOf(item: MediaItem): Long = MediaItemMapper.trackId(item.mediaId) ?: -1

    private fun trackKeyOf(item: MediaItem): String =
        item.mediaMetadata.extras?.getString(MediaItemMapper.EXTRA_TRACK_KEY).orEmpty()

    companion object {
        /** 超过该曲目数时启用 ExoPlayer 滑动窗口，小队列保持全量直写。 */
        internal const val DEFAULT_WINDOW_THRESHOLD = 200
        /** 窗口在当前曲目前后各保留的曲目数（窗口总大小约 2*radius + 1）。 */
        internal const val DEFAULT_WINDOW_RADIUS = 60
    }
}

/** 队列来自的列表和显示名称（如文件夹名、艺术家名）。 */
data class QueueContext(val source: QueueSource, val title: String, val anchorTrackId: Long? = null, val pending: Boolean = false)

enum class FilteredPlayResult {
    PLAYED_NEW,
    CURRENT_MATCHED,
    EMPTY,
}
