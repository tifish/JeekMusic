package com.tinyfish.jeekmusic.ui.artists

import androidx.compose.runtime.saveable.SaverScope
import com.tinyfish.jeekmusic.data.db.TrackEntity
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class ArtistCoverTest {
    private fun song(id: Long, key: String, album: String?) = TrackEntity(
        id = id, trackKey = key, fileKey = key, mediaStoreId = id, volumeName = "test", folderId = 1,
        relativePath = "", fileName = "$key.mp3", titleTag = null, title = key, album = album,
        albumArtist = null, albumKey = album, artistRaw = null, artistDisplay = "Amber", artistInferred = false,
        trackNo = null, discNo = null, year = null, genre = null, durationMs = 1000, mimeType = null,
        bitrate = null, sampleRate = null, dateModified = 1, size = 1, hasEmbeddedLyrics = false,
    )

    @Test fun choiceWinsBeforeDeduplicationAndSurvivesNewIds() {
        val songs = listOf(song(30, "c", "album"), song(10, "a", null), song(20, "b", "album"))
        val auto = artistCoverCandidates(songs, null, emptyMap())
        assertEquals(listOf("a", "b"), auto.tracks.map { it.trackKey })
        val chosen = artistCoverCandidates(songs, "c", mapOf(30L to 2))
        assertEquals(listOf("c", "a"), chosen.tracks.map { it.trackKey })
        assertEquals(listOf(2, null), chosen.versions)
        assertEquals(99L, artistCoverCandidates(songs.map { it.copy(id = it.id + 69) }, "c", emptyMap()).tracks.first().id)
    }

    @Test fun missingChoiceFallsBackWithoutLosingPreferenceOrMergingSingles() {
        val songs = listOf(song(1, "a", null), song(2, "b", null))
        val result = artistCoverCandidates(songs, "gone", emptyMap())
        assertEquals(songs, result.tracks)
        assertEquals("gone", result.choice)
    }

    @Test fun coverPickerTargetSaverRoundTripsAndRejectsMalformedState() {
        val scope = SaverScope { true }
        val target = ArtistCoverTarget(nameKey = "amber", name = "Amber")
        val saved = with(ArtistCoverTargetSaver) { scope.save(target) }!!
        assertEquals(target, ArtistCoverTargetSaver.restore(saved))

        assertNull(with(ArtistCoverTargetSaver) { scope.save(null) })
        assertNull(ArtistCoverTargetSaver.restore(emptyList<Any>()))
        assertNull(ArtistCoverTargetSaver.restore(listOf(123, "Amber")))
        assertNull(ArtistCoverTargetSaver.restore(listOf("only_one")))
    }
}
