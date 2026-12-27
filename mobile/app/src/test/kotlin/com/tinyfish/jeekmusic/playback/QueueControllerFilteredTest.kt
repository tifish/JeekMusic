package com.tinyfish.jeekmusic.playback

import androidx.annotation.OptIn
import androidx.media3.common.MediaItem
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.ExoPlayer
import com.tinyfish.jeekmusic.data.db.TrackEntity
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.emptyFlow
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.lang.reflect.Proxy

@OptIn(UnstableApi::class)
class QueueControllerFilteredTest {

    private val source = QueueSource.Folder(folderId = 1L, relativePath = "", recursive = false)
    private val otherSource = QueueSource.Folder(folderId = 2L, relativePath = "", recursive = false)

    @Test
    fun nonMatchingCurrentTrackSwitchesImmediatelyToFilteredListAndRemovesOldTrack() {
        val harness = Harness()
        try {
            val initial = listOf(track(1), track(2), track(3))
            harness.controller.play(source, "Music", initial, startIndex = 0, shuffle = false)
            harness.playing = false

            val filtered = listOf(track(2), track(3))
            val result = harness.controller.applyFiltered(source, "Music", filtered)

            assertEquals(FilteredPlayResult.PLAYED_NEW, result)
            assertEquals(listOf(2L, 3L), harness.queueIds())
            assertEquals(0, harness.currentIndex)
            assertTrue(harness.playing)
            assertEquals(source, harness.controller.context?.source)
        } finally {
            harness.close()
        }
    }

    @Test
    fun matchingCurrentTrackKeepsCurrentAndSyncsSurroundingQueue() {
        val harness = Harness()
        try {
            val initial = listOf(track(1), track(2), track(3), track(4))
            harness.controller.play(source, "Music", initial, startIndex = 1, shuffle = false)
            harness.playing = false

            val filtered = listOf(track(2), track(4))
            val result = harness.controller.applyFiltered(source, "Music", filtered)

            assertEquals(FilteredPlayResult.CURRENT_MATCHED, result)
            assertEquals(listOf(2L, 4L), harness.queueIds())
            assertEquals(0, harness.currentIndex)
            assertFalse(harness.playing)
        } finally {
            harness.close()
        }
    }

    @Test
    fun emptyFilteredListReturnsEmptyWithoutStartingPlayback() {
        val harness = Harness()
        try {
            harness.controller.play(source, "Music", listOf(track(1), track(2)), startIndex = 0, shuffle = false)
            harness.playing = false

            val result = harness.controller.applyFiltered(source, "Music", emptyList())

            assertEquals(FilteredPlayResult.EMPTY, result)
            assertFalse(harness.playing)
            assertEquals(listOf(1L, 2L), harness.queueIds())
        } finally {
            harness.close()
        }
    }

    @Test
    fun nonMatchingTrackInShuffleModePlaysOnlyFilteredTracksAndPreservesShuffle() {
        val harness = Harness()
        try {
            harness.controller.play(source, "Music", listOf(track(1), track(2), track(3), track(4)), startIndex = 0, shuffle = true)
            harness.playing = false

            val filtered = listOf(track(3), track(4))
            val result = harness.controller.applyFiltered(source, "Music", filtered)

            assertEquals(FilteredPlayResult.PLAYED_NEW, result)
            assertEquals(setOf(3L, 4L), harness.queueIds().toSet())
            assertTrue(harness.shuffle)
            assertTrue(harness.playing)
        } finally {
            harness.close()
        }
    }

    @Test
    fun pendingFollowContextIsClearedWhenCurrentMatchesFilteredList() {
        val harness = Harness()
        try {
            harness.controller.play(source, "Music", listOf(track(1), track(2)), startIndex = 0, shuffle = false)
            harness.controller.follow(otherSource, "Other")
            assertTrue(harness.controller.context?.pending == true)

            val result = harness.controller.applyFiltered(otherSource, "Other", listOf(track(1), track(5)))

            assertEquals(FilteredPlayResult.CURRENT_MATCHED, result)
            assertFalse(harness.controller.context?.pending == true)
            assertNull(harness.controller.context?.anchorTrackId)
            assertEquals(listOf(1L, 5L), harness.queueIds())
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

    private class Harness {
        val items = mutableListOf<MediaItem>()
        var currentIndex = 0
        var playing = false
        var shuffle = false
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)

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
                "setMediaItems" -> {
                    @Suppress("UNCHECKED_CAST")
                    val list = args!![0] as List<MediaItem>
                    items.clear()
                    items.addAll(list)
                    currentIndex = if (args.size >= 2) args[1] as Int else 0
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
                "prepare" -> Unit
                "play" -> { playing = true; Unit }
                "pause" -> { playing = false; Unit }
                "setShuffleOrder", "addListener", "removeListener" -> Unit
                "getPlaybackState" -> Player.STATE_READY
                "equals" -> false
                "hashCode" -> 0
                "toString" -> "FakeExoPlayer"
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
            mediaItemOf = { track, _ -> MediaItem.Builder().setMediaId(MediaItemMapper.mediaId(track.id)).build() },
            onContextChanged = {},
        )

        fun queueIds(): List<Long> = items.map { MediaItemMapper.trackId(it.mediaId)!! }

        fun close() = scope.cancel()
    }
}
