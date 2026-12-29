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
                    @Suppress("UNCHECKED_CAST")
                    val list = args!![0] as List<MediaItem>
                    items.clear()
                    items.addAll(list)
                    currentIndex = if (args.size >= 2) args[1] as Int else 0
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

        val controller = QueueController(
            player = player,
            scope = scope,
            tracksFor = { emptyFlow() },
            mediaItemOf = ::mediaItemOf,
            tracksByIds = { ids -> ids.mapNotNull { byId[it] } },
            windowRadius = windowRadius,
            windowThreshold = windowThreshold,
            mainDispatcher = Dispatchers.Unconfined,
            ioDispatcher = Dispatchers.Unconfined,
            defaultDispatcher = Dispatchers.Unconfined,
            onContextChanged = {},
        )

        fun windowIds(): List<Long> = items.map { MediaItemMapper.trackId(it.mediaId)!! }

        fun close() = scope.cancel()
    }
}
