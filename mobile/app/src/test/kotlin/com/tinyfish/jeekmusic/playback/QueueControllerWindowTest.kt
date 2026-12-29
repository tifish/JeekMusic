package com.tinyfish.jeekmusic.playback

import androidx.annotation.OptIn
import androidx.media3.common.MediaItem
import androidx.media3.common.Player
import androidx.media3.common.Timeline
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.ExoPlayer
import com.tinyfish.jeekmusic.data.db.TrackEntity
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.emptyFlow
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.lang.reflect.Proxy

@OptIn(UnstableApi::class)
class QueueControllerWindowTest {

    private val source = QueueSource.Folder(folderId = 1L, relativePath = "", recursive = true)

    @Test
    fun largeQueue_populatesSlidingWindowIntoPlayer_whilePreservingFullSavedItems() {
        val tracks = (1L..50L).map { track(it) }
        val harness = WindowHarness(tracks, windowThreshold = 10, windowRadius = 4)
        try {
            harness.controller.play(source, "All", tracks, startIndex = 20, shuffle = false)

            assertEquals(50, harness.controller.totalCount)
            assertEquals(50, harness.controller.savedItems().size)
            assertEquals(20, harness.controller.logicalIndex())
            // 窗口 [16..24] 共 9 首，而非全量 50 首
            assertEquals(16, harness.controller.windowStart)
            assertEquals((17L..25L).toList(), harness.windowIds())
            assertEquals(4, harness.currentIndex)
        } finally {
            harness.close()
        }
    }

    @Test
    fun largeQueue_slidesForwardAndBackwardAsPlaybackMoves() {
        val tracks = (1L..50L).map { track(it) }
        val harness = WindowHarness(tracks, windowThreshold = 10, windowRadius = 4)
        try {
            harness.controller.play(source, "All", tracks, startIndex = 0, shuffle = false)
            assertEquals(0, harness.controller.windowStart)
            assertEquals((1L..5L).toList(), harness.windowIds())

            // 前进到接近窗口右边界（idx = 3, remainingAhead = 1 < margin=2）触发向后加载
            harness.currentIndex = 3
            harness.controller.handleMediaItemTransition()
            assertEquals((1L..9L).toList(), harness.windowIds())

            // 继续推进到右侧深处（先扩展到 1..13，再推进到 idx=9 > 2*radius=8），验证远端前部被裁剪且窗口继续前移
            harness.currentIndex = 8
            harness.controller.handleMediaItemTransition()
            assertEquals((1L..13L).toList(), harness.windowIds())

            harness.currentIndex = 12
            harness.controller.handleMediaItemTransition()
            assertTrue(harness.controller.windowStart > 0)
            assertTrue(harness.windowIds().last() > 13L)
            assertEquals(50, harness.controller.totalCount)

            // 回退到接近当前窗口左边界触发向左回填
            val prevStart = harness.controller.windowStart
            harness.currentIndex = 0
            harness.controller.handleMediaItemTransition()
            assertTrue(harness.controller.windowStart < prevStart)
        } finally {
            harness.close()
        }
    }

    @Test
    fun largeQueue_wrapsToLogicalHeadWhenAdvancingPastLastTrack() {
        val tracks = (1L..30L).map { track(it) }
        val harness = WindowHarness(tracks, windowThreshold = 10, windowRadius = 4)
        try {
            harness.controller.play(source, "All", tracks, startIndex = 29, shuffle = false)
            assertEquals(29, harness.controller.logicalIndex())
            assertTrue(harness.controller.windowStart > 0)

            // 模拟 REPEAT_MODE_ALL 或 NextAlwaysPlayer 在队尾回绕到 player index 0
            harness.currentIndex = 0
            harness.controller.handleMediaItemTransition()

            assertEquals(0, harness.controller.windowStart)
            assertEquals(0, harness.controller.logicalIndex())
            assertEquals(1L, harness.windowIds().first())
        } finally {
            harness.close()
        }
    }

    @Test
    fun largeQueue_shuffleAndUnshufflePreserveAllLogicalTracks() {
        val tracks = (1L..40L).map { track(it) }
        val harness = WindowHarness(tracks, windowThreshold = 10, windowRadius = 4)
        try {
            harness.controller.play(source, "All", tracks, startIndex = 10, shuffle = false)
            val currentTrackId = harness.windowIds()[harness.currentIndex]

            // 开启随机：逻辑队列应包含全部 40 首且窗口保持紧凑
            harness.shuffle = true
            harness.listeners.forEach { it.onShuffleModeEnabledChanged(true) }
            assertEquals(40, harness.controller.totalCount)
            assertEquals((1L..40L).toSet(), harness.controller.logicalTrackIds().toSet())
            assertEquals(currentTrackId, harness.windowIds()[harness.currentIndex])
            assertTrue(harness.windowIds().size <= 12)

            // 关闭随机：恢复原始 1..40 顺序
            harness.shuffle = false
            harness.listeners.forEach { it.onShuffleModeEnabledChanged(false) }
            assertEquals((1L..40L).toList(), harness.controller.logicalTrackIds())
            assertEquals(currentTrackId, harness.windowIds()[harness.currentIndex])
        } finally {
            harness.close()
        }
    }

    @Test
    fun largeQueue_externalRemoveReconcilesBackToLogicalQueue() {
        val tracks = (1L..30L).map { track(it) }
        val harness = WindowHarness(tracks, windowThreshold = 10, windowRadius = 4)
        try {
            harness.controller.play(source, "All", tracks, startIndex = 15, shuffle = false)
            val removedId = harness.windowIds()[5] // current+1

            // 模拟 QueueSheet 删除窗口内一首歌曲
            harness.items.removeAt(5)
            harness.listeners.forEach { it.onTimelineChanged(Timeline.EMPTY, Player.TIMELINE_CHANGE_REASON_PLAYLIST_CHANGED) }

            assertEquals(29, harness.controller.totalCount)
            assertTrue(removedId !in harness.controller.logicalTrackIds())
        } finally {
            harness.close()
        }
    }

    @Test
    fun restoreWindowed_restoresFullLogicalQueueWithCompactPlayerWindow() {
        val tracks = (1L..50L).map { track(it) }
        val entries = tracks.map { QueueEntry(it.id, it.trackKey, manual = false) }
        val harness = WindowHarness(tracks, windowThreshold = 10, windowRadius = 4)
        try {
            val range = harness.controller.computeWindowRange(entries.size, 25)
            val windowItems = range.map { harness.mediaItemOf(tracks[it], false) }
            harness.controller.restoreWindowed(
                entries = entries,
                logicalStartIndex = 25,
                windowItems = windowItems,
                startOffset = range.first,
                positionMs = 12_345L,
                shuffle = true,
                repeatMode = Player.REPEAT_MODE_ALL,
                context = QueueContext(source, "All"),
            )

            assertEquals(50, harness.controller.totalCount)
            assertEquals(25, harness.controller.logicalIndex())
            assertEquals(range.first, harness.controller.windowStart)
            assertEquals(windowItems.size, harness.items.size)
            assertEquals(50, harness.controller.savedItems().size)
            assertTrue(harness.shuffle)
            harness.assertWindowAligned()
        } finally {
            harness.close()
        }
    }

    @Test
    fun queue250_playFrom126_exposesFullLogicalQueueWhileKeepingSlidingWindow() {
        val tracks = (1L..250L).map { track(it) }
        val harness = WindowHarness(
            tracks,
            windowThreshold = QueueController.DEFAULT_WINDOW_THRESHOLD,
            windowRadius = QueueController.DEFAULT_WINDOW_RADIUS,
        )
        try {
            harness.controller.play(source, "All", tracks, startIndex = 125, shuffle = false)

            val snap = harness.store.snapshot.value
            assertEquals(250, snap.size)
            assertEquals(125, snap.currentIndex)
            assertEquals(1L, snap.entries.first().trackId)
            assertEquals(126L, snap.entries[125].trackId)
            assertEquals(240L, snap.entries[239].trackId)
            assertEquals(250L, snap.entries.last().trackId)

            // ExoPlayer 仅保留当前曲目 ±60 的滑动窗口（65..185，共 121 首）
            assertEquals(65, harness.controller.windowStart)
            assertEquals(121, harness.windowIds().size)
            assertEquals((66L..186L).toList(), harness.windowIds())
            assertEquals(60, harness.currentIndex)
            assertEquals(126L, harness.currentTrackId())
            harness.assertWindowAligned()
        } finally {
            harness.close()
        }
    }

    @Test
    fun queue250_skipToOffWindowAndInWindow_relocatesWindowAndPlaysTarget() {
        val tracks = (1L..250L).map { track(it) }
        val harness = WindowHarness(
            tracks,
            windowThreshold = QueueController.DEFAULT_WINDOW_THRESHOLD,
            windowRadius = QueueController.DEFAULT_WINDOW_RADIUS,
        )
        try {
            harness.controller.play(source, "All", tracks, startIndex = 125, shuffle = false)
            val versionAfterPlay = harness.store.snapshot.value.version

            // 直接点击窗口外第 240 首（逻辑索引 239）
            harness.controller.skipTo(239)
            assertEquals(239, harness.controller.logicalIndex())
            assertEquals(240L, harness.currentTrackId())
            assertTrue(harness.playing)
            assertEquals(179, harness.controller.windowStart)
            assertEquals((180L..250L).toList(), harness.windowIds())
            assertEquals(239, harness.store.snapshot.value.currentIndex)
            assertEquals(versionAfterPlay, harness.store.snapshot.value.version)
            harness.assertWindowAligned()

            // 再直接点击窗口外第 1 首（逻辑索引 0）
            harness.controller.skipTo(0)
            assertEquals(0, harness.controller.logicalIndex())
            assertEquals(1L, harness.currentTrackId())
            assertEquals(0, harness.controller.windowStart)
            assertEquals((1L..61L).toList(), harness.windowIds())
            assertEquals(0, harness.store.snapshot.value.currentIndex)
            harness.assertWindowAligned()

            // 点击窗口内第 20 首（逻辑索引 19）：不重建窗口，直接 seek
            val setCallsBefore = harness.setMediaItemsCalls
            harness.controller.skipTo(19)
            assertEquals(setCallsBefore, harness.setMediaItemsCalls)
            assertEquals(19, harness.controller.logicalIndex())
            assertEquals(20L, harness.currentTrackId())
            assertEquals(19, harness.store.snapshot.value.currentIndex)
            harness.assertWindowAligned()
        } finally {
            harness.close()
        }
    }

    @Test
    fun queue250_removeOffWindowAndInWindow_keepsLogicalQueueAndWindowSynced() {
        val tracks = (1L..250L).map { track(it) }
        val harness = WindowHarness(
            tracks,
            windowThreshold = QueueController.DEFAULT_WINDOW_THRESHOLD,
            windowRadius = QueueController.DEFAULT_WINDOW_RADIUS,
        )
        try {
            harness.controller.play(source, "All", tracks, startIndex = 125, shuffle = false)
            assertEquals(126L, harness.currentTrackId())

            // 1) 删除窗口前（第 1 首，逻辑索引 0）：不触碰 ExoPlayer，windowStart 与 logicalIndex 同步减 1
            harness.controller.removeAt(0)
            assertEquals(249, harness.controller.totalCount)
            assertEquals(64, harness.controller.windowStart)
            assertEquals(124, harness.controller.logicalIndex())
            assertEquals(126L, harness.currentTrackId())
            assertEquals(249, harness.store.snapshot.value.size)
            assertEquals(124, harness.store.snapshot.value.currentIndex)
            assertTrue(1L !in harness.controller.logicalTrackIds())
            harness.assertWindowAligned()

            // 2) 删除窗口后（原第 240 首，现逻辑索引 238）：不触碰 ExoPlayer
            assertEquals(240L, harness.controller.logicalTrackIds()[238])
            harness.controller.removeAt(238)
            assertEquals(248, harness.controller.totalCount)
            assertEquals(64, harness.controller.windowStart)
            assertEquals(124, harness.controller.logicalIndex())
            assertTrue(240L !in harness.controller.logicalTrackIds())
            harness.assertWindowAligned()

            // 3) 删除窗口内非当前曲目（当前曲目后一首，逻辑索引 125）
            val nextId = harness.controller.logicalTrackIds()[125]
            harness.controller.removeAt(125)
            assertEquals(247, harness.controller.totalCount)
            assertEquals(124, harness.controller.logicalIndex())
            assertEquals(126L, harness.currentTrackId())
            assertTrue(nextId !in harness.controller.logicalTrackIds())
            harness.assertWindowAligned()

            // 4) 批量 removeTracks 同时覆盖窗口前、窗口内、窗口后
            val beforeId = harness.controller.logicalTrackIds()[5]
            val inWindowId = harness.controller.logicalTrackIds()[130]
            val afterId = harness.controller.logicalTrackIds()[240]
            harness.controller.removeTracks(setOf(beforeId, inWindowId, afterId))
            assertEquals(244, harness.controller.totalCount)
            assertTrue(beforeId !in harness.controller.logicalTrackIds())
            assertTrue(inWindowId !in harness.controller.logicalTrackIds())
            assertTrue(afterId !in harness.controller.logicalTrackIds())
            assertEquals(126L, harness.currentTrackId())
            harness.assertWindowAligned()
        } finally {
            harness.close()
        }
    }

    @Test
    fun removeBelowThreshold_whileStillWindowed_continuesSliding() {
        val tracks = (1L..11L).map { track(it) }
        val harness = WindowHarness(tracks, windowThreshold = 10, windowRadius = 3)
        try {
            harness.controller.play(source, "All", tracks, startIndex = 0, shuffle = false)
            assertEquals((1L..4L).toList(), harness.windowIds())

            // 删除队尾 1 首使总长降为 10（== windowThreshold），但 ExoPlayer 仍只加载了前 4 首
            harness.controller.removeAt(10)
            assertEquals(10, harness.controller.totalCount)
            assertEquals((1L..4L).toList(), harness.windowIds())

            // 推进到窗口右边界附近，仍应继续向后滑动加载剩余曲目
            harness.currentIndex = 3
            harness.controller.handleMediaItemTransition()
            assertTrue(harness.windowIds().size > 4)
            harness.assertWindowAligned()
        } finally {
            harness.close()
        }
    }

    @Test
    fun queue250_moveOffWindowInWindowAndCrossWindow_preservesSyncAndPlayback() {
        val tracks = (1L..250L).map { track(it) }
        val harness = WindowHarness(
            tracks,
            windowThreshold = QueueController.DEFAULT_WINDOW_THRESHOLD,
            windowRadius = QueueController.DEFAULT_WINDOW_RADIUS,
        )
        try {
            harness.controller.play(source, "All", tracks, startIndex = 125, shuffle = false)
            val setCallsStart = harness.setMediaItemsCalls

            // 1) 同侧窗口外（窗口前）：0 -> 10
            harness.controller.move(0, 10)
            assertEquals(1L, harness.controller.logicalTrackIds()[10])
            assertEquals(126L, harness.currentTrackId())
            harness.assertWindowAligned()

            // 2) 同侧窗口外（窗口后）：249 -> 200
            harness.controller.move(249, 200)
            assertEquals(250L, harness.controller.logicalTrackIds()[200])
            assertEquals(126L, harness.currentTrackId())
            harness.assertWindowAligned()

            // 3) 窗口前越过窗口移到窗口后：0 -> 240
            val movedBeforeToAfter = harness.controller.logicalTrackIds()[0]
            harness.controller.move(0, 240)
            assertEquals(movedBeforeToAfter, harness.controller.logicalTrackIds()[240])
            assertEquals(126L, harness.currentTrackId())
            harness.assertWindowAligned()

            // 4) 窗口后越过窗口移到窗口前：245 -> 5
            val movedAfterToBefore = harness.controller.logicalTrackIds()[245]
            harness.controller.move(245, 5)
            assertEquals(movedAfterToBefore, harness.controller.logicalTrackIds()[5])
            assertEquals(126L, harness.currentTrackId())
            harness.assertWindowAligned()

            // 5) 窗口前拖入窗口内：2 -> windowStart + 10
            val targetInsideFromBefore = harness.controller.windowStart + 10
            val movedIntoFromBefore = harness.controller.logicalTrackIds()[2]
            harness.controller.move(2, targetInsideFromBefore)
            assertEquals(movedIntoFromBefore, harness.controller.logicalTrackIds()[targetInsideFromBefore])
            assertEquals(126L, harness.currentTrackId())
            harness.assertWindowAligned()

            // 6) 窗口后拖入窗口内：230 -> logicalIndex + 5
            val targetInsideFromAfter = harness.controller.logicalIndex() + 5
            val movedIntoFromAfter = harness.controller.logicalTrackIds()[230]
            harness.controller.move(230, targetInsideFromAfter)
            assertEquals(movedIntoFromAfter, harness.controller.logicalTrackIds()[targetInsideFromAfter])
            assertEquals(126L, harness.currentTrackId())
            harness.assertWindowAligned()

            // 7) 窗口内移动：current+1 -> current+4
            val cur = harness.controller.logicalIndex()
            val movedInWindow = harness.controller.logicalTrackIds()[cur + 1]
            harness.controller.move(cur + 1, cur + 4)
            assertEquals(movedInWindow, harness.controller.logicalTrackIds()[cur + 4])
            assertEquals(126L, harness.currentTrackId())
            harness.assertWindowAligned()

            // 8) 窗口内非当前曲目拖到窗口外（拖到队尾 249 和队首 0）
            val nonCurInWindow1 = harness.controller.logicalIndex() + 2
            val nonCurId1 = harness.controller.logicalTrackIds()[nonCurInWindow1]
            harness.controller.move(nonCurInWindow1, 249)
            assertEquals(nonCurId1, harness.controller.logicalTrackIds()[249])
            assertEquals(126L, harness.currentTrackId())
            harness.assertWindowAligned()

            val nonCurInWindow2 = harness.controller.logicalIndex() - 2
            val nonCurId2 = harness.controller.logicalTrackIds()[nonCurInWindow2]
            harness.controller.move(nonCurInWindow2, 0)
            assertEquals(nonCurId2, harness.controller.logicalTrackIds()[0])
            assertEquals(126L, harness.currentTrackId())
            harness.assertWindowAligned()

            // 9) 拖动正在播放的当前曲目到窗口外（240）：不打断播放（不调用 setMediaItems），窗口围绕新位置重建
            val currentBeforeDrag = harness.controller.logicalIndex()
            harness.controller.move(currentBeforeDrag, 240)
            assertEquals(setCallsStart, harness.setMediaItemsCalls)
            assertEquals(240, harness.controller.logicalIndex())
            assertEquals(126L, harness.currentTrackId())
            assertEquals(240, harness.store.snapshot.value.currentIndex)
            assertTrue(harness.windowIds().size <= QueueController.DEFAULT_WINDOW_RADIUS * 2 + 1)
            harness.assertWindowAligned()
        } finally {
            harness.close()
        }
    }

    @Test
    fun queue250_shuffleJumpOffWindowAndUnshuffle_keepsLogicalAndWindowConsistent() {
        val tracks = (1L..250L).map { track(it) }
        val harness = WindowHarness(
            tracks,
            windowThreshold = QueueController.DEFAULT_WINDOW_THRESHOLD,
            windowRadius = QueueController.DEFAULT_WINDOW_RADIUS,
        )
        try {
            harness.controller.play(source, "All", tracks, startIndex = 125, shuffle = false)

            // 开启随机
            harness.shuffle = true
            harness.listeners.forEach { it.onShuffleModeEnabledChanged(true) }
            assertEquals(250, harness.controller.totalCount)
            assertEquals(0, harness.controller.logicalIndex())
            assertEquals(126L, harness.currentTrackId())
            assertEquals((1L..250L).toSet(), harness.controller.logicalTrackIds().toSet())
            assertEquals(61, harness.windowIds().size)
            assertEquals(250, harness.store.snapshot.value.size)
            assertEquals(0, harness.store.snapshot.value.currentIndex)
            harness.assertWindowAligned()

            // 随机状态下点击窗口外第 240 首（逻辑索引 239）
            val shuffledTargetId = harness.controller.logicalTrackIds()[239]
            harness.controller.skipTo(239)
            assertEquals(239, harness.controller.logicalIndex())
            assertEquals(shuffledTargetId, harness.currentTrackId())
            assertEquals(239, harness.store.snapshot.value.currentIndex)
            assertEquals(71, harness.windowIds().size)
            harness.assertWindowAligned()

            // 关闭随机：恢复原始 1..250 顺序，当前曲目保持为 shuffledTargetId
            harness.shuffle = false
            harness.listeners.forEach { it.onShuffleModeEnabledChanged(false) }
            assertEquals((1L..250L).toList(), harness.controller.logicalTrackIds())
            val expectedOriginalIndex = (shuffledTargetId - 1L).toInt()
            assertEquals(expectedOriginalIndex, harness.controller.logicalIndex())
            assertEquals(shuffledTargetId, harness.currentTrackId())
            assertEquals(expectedOriginalIndex, harness.store.snapshot.value.currentIndex)
            assertTrue(harness.windowIds().size <= QueueController.DEFAULT_WINDOW_RADIUS * 2 + 1)
            harness.assertWindowAligned()
        } finally {
            harness.close()
        }
    }

    @Test
    fun externalClearMediaItems_clearsLogicalQueueAndSnapshot() {
        val tracks = (1L..30L).map { track(it) }
        val harness = WindowHarness(tracks, windowThreshold = 10, windowRadius = 4)
        try {
            harness.controller.play(source, "All", tracks, startIndex = 15, shuffle = false)
            assertEquals(30, harness.store.snapshot.value.size)

            harness.items.clear()
            harness.currentIndex = 0
            harness.listeners.forEach { it.onTimelineChanged(Timeline.EMPTY, Player.TIMELINE_CHANGE_REASON_PLAYLIST_CHANGED) }

            assertEquals(0, harness.controller.totalCount)
            assertEquals(0, harness.store.snapshot.value.size)
            assertEquals(-1, harness.store.snapshot.value.currentIndex)
        } finally {
            harness.close()
        }
    }

    private fun track(id: Long) = TrackEntity(
        id = id,
        trackKey = "k:$id",
        fileKey = "f:$id",
        mediaStoreId = id,
        volumeName = "external",
        folderId = 1L,
        relativePath = "",
        fileName = "song_$id.mp3",
        titleTag = "Song $id",
        title = "Song $id",
        album = null,
        albumArtist = null,
        albumKey = null,
        artistRaw = null,
        artistDisplay = "",
        artistInferred = false,
        trackNo = null,
        discNo = null,
        year = null,
        genre = null,
        durationMs = 180_000L,
        mimeType = "audio/mpeg",
        bitrate = null,
        sampleRate = null,
        dateModified = 1000L,
        size = 1024L,
        hasEmbeddedLyrics = false,
    )

    private class WindowHarness(
        tracks: List<TrackEntity>,
        windowThreshold: Int,
        windowRadius: Int,
    ) {
        private val byId = tracks.associateBy { it.id }
        val items = mutableListOf<MediaItem>()
        val listeners = mutableListOf<Player.Listener>()
        var currentIndex = 0
        var playing = false
        var shuffle = false
        var repeatMode = Player.REPEAT_MODE_OFF
        var setMediaItemsCalls = 0
        val store = LogicalQueueStore()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)

        fun mediaItemOf(track: TrackEntity, manual: Boolean): MediaItem =
            MediaItem.Builder().setMediaId(MediaItemMapper.mediaId(track.id)).build()

        val player: ExoPlayer = Proxy.newProxyInstance(
            ExoPlayer::class.java.classLoader,
            arrayOf(ExoPlayer::class.java),
        ) { _, method, args ->
            when (method.name) {
                "getMediaItemCount" -> items.size
                "getMediaItemAt" -> items[args!![0] as Int]
                "getCurrentMediaItemIndex" -> currentIndex
                "getCurrentMediaItem" -> items.getOrNull(currentIndex)
                "getShuffleModeEnabled" -> shuffle
                "setShuffleModeEnabled" -> { shuffle = args!![0] as Boolean; Unit }
                "getRepeatMode" -> repeatMode
                "setRepeatMode" -> { repeatMode = args!![0] as Int; Unit }
                "getPlayWhenReady" -> playing
                "setMediaItems" -> {
                    setMediaItemsCalls++
                    @Suppress("UNCHECKED_CAST")
                    val list = args!![0] as List<MediaItem>
                    items.clear()
                    items.addAll(list)
                    currentIndex = if (args.size >= 2) args[1] as Int else 0
                    Unit
                }
                "clearMediaItems" -> {
                    items.clear()
                    currentIndex = 0
                    Unit
                }
                "seekToDefaultPosition" -> {
                    if (args != null && args.size == 1) {
                        currentIndex = args[0] as Int
                    }
                    Unit
                }
                "moveMediaItem" -> {
                    val from = args!![0] as Int
                    val to = args[1] as Int
                    val moved = items.removeAt(from)
                    items.add(to, moved)
                    currentIndex = when {
                        currentIndex == from -> to
                        from < currentIndex && to >= currentIndex -> currentIndex - 1
                        from > currentIndex && to <= currentIndex -> currentIndex + 1
                        else -> currentIndex
                    }
                    Unit
                }
                "addMediaItems" -> {
                    if (args!!.size == 1) {
                        @Suppress("UNCHECKED_CAST")
                        items.addAll(args[0] as List<MediaItem>)
                    } else {
                        val idx = args[0] as Int
                        @Suppress("UNCHECKED_CAST")
                        val list = args[1] as List<MediaItem>
                        items.addAll(idx, list)
                        if (currentIndex >= idx) currentIndex += list.size
                    }
                    Unit
                }
                "replaceMediaItems" -> {
                    val from = args!![0] as Int
                    val to = args[1] as Int
                    @Suppress("UNCHECKED_CAST")
                    val replacement = args[2] as List<MediaItem>
                    val delta = replacement.size - (to - from)
                    items.subList(from, to).clear()
                    items.addAll(from, replacement)
                    if (currentIndex >= to) currentIndex += delta
                    Unit
                }
                "removeMediaItems" -> {
                    val from = args!![0] as Int
                    val to = args[1] as Int
                    items.subList(from, to).clear()
                    if (currentIndex >= to) currentIndex -= (to - from)
                    Unit
                }
                "removeMediaItem" -> {
                    val index = args!![0] as Int
                    items.removeAt(index)
                    if (currentIndex > index) currentIndex--
                    else if (currentIndex >= items.size && items.isNotEmpty()) currentIndex = items.lastIndex
                    Unit
                }
                "addListener" -> { listeners += args!![0] as Player.Listener; Unit }
                "removeListener" -> { listeners -= args!![0] as Player.Listener; Unit }
                "prepare" -> Unit
                "play" -> { playing = true; Unit }
                "pause" -> { playing = false; Unit }
                "setShuffleOrder" -> Unit
                "getPlaybackState" -> Player.STATE_READY
                "equals" -> false
                "hashCode" -> 0
                "toString" -> "WindowFakeExoPlayer"
                else -> when (method.returnType) {
                    Boolean::class.javaPrimitiveType -> false
                    Int::class.javaPrimitiveType -> 0
                    Long::class.javaPrimitiveType -> 0L
                    Float::class.javaPrimitiveType -> 0f
                    else -> null
                }
            }
        } as ExoPlayer

        val controller: QueueController

        init {
            controller = QueueController(
                player = player,
                scope = scope,
                tracksFor = { emptyFlow() },
                mediaItemOf = ::mediaItemOf,
                tracksByIds = { ids -> ids.mapNotNull { byId[it] } },
                windowRadius = windowRadius,
                windowThreshold = windowThreshold,
                onQueueChanged = { structureChanged ->
                    if (structureChanged) {
                        store.updateStructure(controller.logicalSnapshot(), controller.logicalIndex())
                    } else {
                        store.updateCurrentIndex(controller.logicalIndex())
                    }
                },
                mainDispatcher = Dispatchers.Unconfined,
                ioDispatcher = Dispatchers.Unconfined,
                defaultDispatcher = Dispatchers.Unconfined,
                onContextChanged = {},
            )
        }

        fun windowIds(): List<Long> = items.map { MediaItemMapper.trackId(it.mediaId)!! }

        fun currentTrackId(): Long = MediaItemMapper.trackId(items[currentIndex].mediaId)!!

        fun assertWindowAligned() {
            val logical = controller.logicalTrackIds()
            val window = windowIds()
            val start = controller.windowStart
            assertEquals(logical.size, store.snapshot.value.size)
            assertEquals(logical, store.snapshot.value.entries.map { it.trackId })
            if (logical.isEmpty()) {
                assertTrue(window.isEmpty())
                assertEquals(-1, store.snapshot.value.currentIndex)
                return
            }
            assertTrue("windowStart=$start out of bounds for size=${logical.size}", start in 0..logical.size)
            assertTrue("windowEnd=${start + window.size} exceeds size=${logical.size}", start + window.size <= logical.size)
            assertEquals(logical.subList(start, start + window.size), window)
            assertEquals(controller.logicalIndex(), store.snapshot.value.currentIndex)
            assertEquals(logical[controller.logicalIndex()], currentTrackId())
        }

        fun close() = scope.cancel()
    }
}
