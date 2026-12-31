package com.tinyfish.jeekmusic.data.scanner

import com.tinyfish.jeekmusic.SharedCases
import com.tinyfish.jeekmusic.cases
import com.tinyfish.jeekmusic.data.settings.ScanConfig
import com.tinyfish.jeekmusic.description
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** 用例在 shared/testcases/tag-sanitizer.json（两端共用）。 */
class TagSanitizerTest {

    @Test
    fun sharedCases() {
        for (c in SharedCases.load("tag-sanitizer.json").cases()) {
            val expected = c.getBoolean("expected")
            assertEquals(c.description(), expected, TagSanitizer.isUrlAdTag(c.getString("input")))
        }
    }

    @Test
    fun trackFactoryFallsBackToFileNameForUrlAdTags() {
        val factory = TrackFactory(ScanConfig(inferFromFileName = true, fileNameFormat = FileNameFormat.ARTIST_TITLE))
        val audio = MediaStoreAudio(
            mediaStoreId = 1L,
            volumeName = "external_primary",
            relativePath = "Audiobooks/凡人修仙传/",
            fileName = "凡人修仙传 - 第001集.mp3",
            durationMs = 60_000L,
            dateModified = 100L,
            size = 2048L,
            mimeType = "audio/mpeg",
            bitrate = 128_000,
        )
        val tags = TrackTags(
            title = "www.ting89.com",
            artists = listOf("https://www.ting89.com"),
            album = "http://www.ting89.com",
            albumArtist = "www.ting89.com",
            trackNo = 1,
            discNo = null,
            year = null,
            genre = null,
            durationMs = 60_000L,
            codec = "mp3",
            bitrate = 128,
            sampleRate = 44100,
            hasLyrics = false,
            cueSheet = null,
        )

        val built = factory.build(audio, folderId = 1L, tags = tags)

        assertEquals("凡人修仙传 - 第001集", built.entity.title)
        assertNull(built.entity.album)
        assertNull(built.entity.albumArtist)
        assertNull(built.entity.albumKey)
        assertEquals("", built.entity.artistDisplay)
        assertTrue(built.artists.isEmpty())
        assertFalse(built.entity.artistInferred)
    }

    @Test
    fun trackFactoryRebuildCleansExistingUrlAdTrack() {
        val factory = TrackFactory(ScanConfig(inferFromFileName = true, fileNameFormat = FileNameFormat.ARTIST_TITLE))
        val audio = MediaStoreAudio(
            mediaStoreId = 2L,
            volumeName = "external_primary",
            relativePath = "Audiobooks/",
            fileName = "第002集 拜师.mp3",
            durationMs = 60_000L,
            dateModified = 100L,
            size = 2048L,
            mimeType = "audio/mpeg",
            bitrate = 128_000,
        )
        val dirty = factory.build(audio, folderId = 1L, tags = null).entity.copy(
            titleTag = "幻听网 www.520tingshu.com",
            title = "幻听网 www.520tingshu.com",
            album = "【520tingshu.com】",
            albumArtist = "www.520tingshu.com",
            albumKey = "d:【520tingshu.com】|external_primary:Audiobooks/",
            artistRaw = "艾宝良",
            artistDisplay = "艾宝良",
        )

        val rebuilt = factory.rebuild(dirty)

        assertEquals("第002集 拜师", rebuilt.entity.title)
        assertNull(rebuilt.entity.album)
        assertNull(rebuilt.entity.albumArtist)
        assertNull(rebuilt.entity.albumKey)
        assertEquals("艾宝良", rebuilt.entity.artistDisplay)
        assertEquals(listOf("艾宝良"), rebuilt.artists)
    }
}
