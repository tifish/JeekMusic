package com.tinyfish.jeekmusic.ui.folders

import androidx.compose.runtime.saveable.SaverScope
import com.tinyfish.jeekmusic.data.db.TrackEntity
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class FolderCoverTest {
    private fun song(id: Long, key: String, path: String, album: String? = null) = TrackEntity(
        id = id, trackKey = key, fileKey = key, mediaStoreId = id, volumeName = "test", folderId = 1,
        relativePath = path, fileName = "$key.mp3", titleTag = null, title = key, album = album,
        albumArtist = null, albumKey = album, artistRaw = null, artistDisplay = "", artistInferred = false,
        trackNo = null, discNo = null, year = null, genre = null, durationMs = 1000, mimeType = null,
        bitrate = null, sampleRate = null, dateModified = 1, size = 1, hasEmbeddedLyrics = false,
    )

    @Test fun directSongsPrecedeDescendantsAndSiblingChoiceIsIgnored() {
        val nested = song(1, "a", "Jazz/Live/")
        val sibling = song(2, "b", "Jazz2/")
        val first = song(3, "c", "Jazz/")
        val last = song(4, "Z", "Jazz/")
        val songs = listOf(nested, sibling, last, first)
        assertEquals(listOf(first, last, nested), folderCoverCandidates(songs, "Jazz/", sibling.trackKey))
        assertEquals(emptyList<TrackEntity>(), folderCoverCandidates(songs, "Empty/", null))
    }

    @Test fun manualChoiceSurvivesIdChangeAndClearingRestoresRootOrder() {
        val root = song(1, "root", "", "album")
        val nested = song(2, "nested", "Live/", "album")
        val rescanned = nested.copy(id = 99)
        val songs = listOf(rescanned, root)
        assertEquals(listOf(rescanned), folderCoverCandidates(songs, "", nested.trackKey))
        assertEquals(listOf(root), folderCoverCandidates(songs, "", null))
        assertEquals(listOf(root), folderCoverCandidates(songs, "", "deleted"))
    }

    @Test fun coverPickerTargetSaverRoundTripsAndRejectsMalformedState() {
        val scope = SaverScope { true }
        val target = FolderCoverTarget(id = 42L, path = "Jazz/Live/", name = "Live")
        val saved = with(FolderCoverTargetSaver) { scope.save(target) }!!
        assertEquals(target, FolderCoverTargetSaver.restore(saved))

        assertNull(with(FolderCoverTargetSaver) { scope.save(null) })
        assertNull(FolderCoverTargetSaver.restore(emptyList<Any>()))
        assertEquals(FolderCoverTarget(7L, "", "Root"), FolderCoverTargetSaver.restore(listOf(7, "", "Root")))
        assertNull(FolderCoverTargetSaver.restore(listOf("bad", "", "Root")))
        assertNull(FolderCoverTargetSaver.restore(listOf(1L, "only_two")))
    }
}
