package com.tinyfish.jeekmusic.data.filter

import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.scanner.SortKeys
import com.tinyfish.jeekmusic.data.settings.Settings
import com.tinyfish.jeekmusic.data.settings.SongSort
import com.tinyfish.jeekmusic.util.FileModified
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.time.ZoneId
import java.util.Locale

class SongSorterTest {
    @Test fun addedSortsReverseAndKeepUnknownOrMissingItemsLast() = runBlocking {
        val a = song(1,"a.flac",date).copy(album="Z",durationMs=2000)
        val b = song(2,"b.mp3",date+1).copy(album="A",durationMs=1000)
        val unknown = song(3,"c.wav",0).copy(album=null,durationMs=0)
        val all = listOf(a,b,unknown)
        assertEquals(listOf(2L,1L,3L),sorter.sorted(all,SongOrder(SongSort.ALBUM)) { it }.map { it.id })
        assertEquals(listOf(1L,2L,3L),sorter.sorted(all,SongOrder(SongSort.ALBUM,true)) { it }.map { it.id })
        assertEquals(listOf(2L,1L,3L),sorter.sorted(all,SongOrder(SongSort.DURATION)) { it }.map { it.id })
        assertEquals(listOf(1L,2L,3L),sorter.sorted(all,SongOrder(SongSort.DURATION,true)) { it }.map { it.id })
        assertEquals(listOf(1L,2L,3L),sorter.sorted(all,SongOrder(SongSort.FORMAT)) { it }.map { it.id })
        assertEquals(listOf(1L,2L,3L),sorter.sorted(all,SongOrder(SongSort.MODIFIED,true)) { it }.map { it.id })
        assertNull(sorter.sorted(listOf(null,a,b),SongOrder(SongSort.TITLE,true)) { it }.last())
        preferences.value=Settings(songSort=SongSort.FILE_NAME,hasSongSortPreference=true,sortReversed=true)
        assertFalse(sorter.orderedViewOrder.first().manualPlaylistOrder)
    }
    private val preferences = MutableStateFlow(Settings())
    private val sorter = SongSorter(preferences) { SortKeys { it } }
    private val date = 1792828800L // Unix seconds, 2026-10-24 08:00 UTC

    private fun song(id: Long, name: String, modified: Long, cue: Int? = null, track: Int? = null, disc: Int? = null) = TrackEntity(
        id = id, trackKey = "$name#$id", fileKey = name, mediaStoreId = id, volumeName = "mock", folderId = 1,
        relativePath = "Music/", fileName = name, titleTag = null, title = name, album = null, albumArtist = null,
        albumKey = null, artistRaw = null, artistDisplay = "", artistInferred = false, trackNo = track, discNo = disc,
        year = null, genre = null, durationMs = 1000, mimeType = null, bitrate = null, sampleRate = null,
        dateModified = modified, size = 1, hasEmbeddedLyrics = false, cueTrackNo = cue,
    )

    @Test fun missingDefaultsAndSavedChoicesDriveLibraryAndOrderedViews() = runBlocking {
        assertEquals(SongSort.MODIFIED, sorter.sort.first())
        assertEquals(SongSort.FILE_NAME, sorter.orderedViewSort.first())
        assertNull(sorter.albumSort.first())
        for (raw in listOf(null, "DEFAULT", "FILE_NAME", "MODIFIED", "TITLE", "ARTIST", "bad")) {
            val hasPreference = SongSort.hasPreference(raw)
            val value = SongSort.fromSaved(raw)
            preferences.value = Settings(songSort = value, hasSongSortPreference = hasPreference)
            assertEquals(value, sorter.sort.first())
            assertEquals(if (hasPreference) value else SongSort.FILE_NAME, sorter.orderedViewSort.first())
            assertEquals(if (hasPreference) value else null, sorter.albumSort.first())
            if (raw == null || raw == "bad") { assertFalse(hasPreference); assertEquals(SongSort.MODIFIED, value) }
            else { assertTrue(hasPreference); assertEquals(if (raw == "DEFAULT") SongSort.FILE_NAME else SongSort.valueOf(raw), value) }
        }
    }

    @Test fun datesUseSecondsAndUnknownDatesStayLastWithStableFileAndCueTies() {
        val tracks = listOf(song(9, "9.flac", Long.MAX_VALUE), song(8, "8.flac", -1), song(7, "7.flac", 0),
            song(3, "album.flac", date, cue = 2), song(2, "album.flac", date, cue = 1),
            song(1, "old.flac", date - 1), song(4, "new.flac", date + 1))
        val expected = listOf(4L, 2L, 3L, 1L, 7L, 8L, 9L)
        assertEquals(expected, sorter.sorted(tracks, SongSort.MODIFIED) { it }.map { it.id })
        assertEquals(expected, sorter.sorted(tracks.reversed(), SongSort.MODIFIED) { it }.map { it.id })
        val missing: List<TrackEntity?> = listOf(null) + tracks
        assertNull(sorter.sorted(missing, SongSort.MODIFIED) { it }.last())
        assertEquals("2026-10-24 16:00", FileModified.format(date, ZoneId.of("Asia/Singapore"), Locale.US))
        assertEquals("2026-10-24 08:00", FileModified.format(date, ZoneId.of("UTC"), Locale.US))
        assertEquals(FileModified.format(date), FileModified.format(date + 1)) // display minutes, sort real seconds
        for (invalid in listOf(0, -1, Long.MIN_VALUE, Long.MAX_VALUE, date * 1000)) {
            assertEquals("—", FileModified.format(invalid))
        }
    }

    @Test fun albumDefaultKeepsDiscAndTrackOrderWhileExplicitChoiceRemainsGlobal() {
        val tracks = listOf(song(3, "a.flac", date + 2, track = 1, disc = 2),
            song(2, "b.flac", date + 1, track = 2), song(1, "z.flac", date, track = 1))
        assertEquals(listOf(1L, 2L, 3L), sorter.albumSorted(tracks, null).map { it.id })
        assertEquals(listOf(3L, 2L, 1L), sorter.albumSorted(tracks, SongSort.MODIFIED).map { it.id })
        assertEquals(listOf(3L, 2L, 1L), sorter.albumSorted(tracks, SongSort.FILE_NAME).map { it.id })
    }

    @Test fun fractionalSecondsOverrideFilenameAndFallbackKeepsCueOrder() {
        val tracks = listOf(song(1, "a.mp3", date).copy(modifiedNanos = 188764700),
            song(2, "z.mp3", date).copy(modifiedNanos = 318915800),
            song(3, "album.flac", date, cue = 2), song(4, "album.flac", date, cue = 1),
            song(5, "older.mp3", date - 1).copy(modifiedNanos = 999999999),
            song(6, "invalid.mp3", 0).copy(modifiedNanos = 999999999))
        assertEquals(listOf(2L, 1L, 4L, 3L, 5L, 6L), sorter.sorted(tracks.reversed(), SongSort.MODIFIED) { it }.map { it.id })
    }

    @Test fun pureAsciiDetectionSkipsTransliterationOnlyForAscii() {
        assertTrue(SortKeys.isPureAscii(""))
        assertTrue(SortKeys.isPureAscii("Track 01 - Hello_World.flac"))
        assertFalse(SortKeys.isPureAscii("周杰伦"))
        assertFalse(SortKeys.isPureAscii("Café"))
    }

    @Test fun precomputedSortAndSortedDirectoryMatchComparatorAcrossAllModes() {
        val icu = com.ibm.icu.text.Transliterator.getInstance("Han-Latin; Latin-ASCII")
        val realSorter = SongSorter(preferences) { SortKeys.cached { if (SortKeys.isPureAscii(it)) it else icu.transliterate(it) } }
        val tracks = listOf(
            song(1, "周深 - 大鱼.flac", date).copy(title = "大鱼", artistDisplay = "周深", album = "大鱼海棠", durationMs = 310_000, modifiedNanos = 500),
            song(2, "周深 - 达拉崩吧.mp3", date).copy(title = "达拉崩吧", artistDisplay = "周深", album = null, durationMs = 280_000, modifiedNanos = 500),
            song(3, "A-Lin - 给我一个理由忘记.flac", date + 10).copy(title = "给我一个理由忘记", artistDisplay = "A-Lin", album = "寂寞不痛", durationMs = 290_000),
            song(4, "02. Track.wav", 0).copy(title = "Track 2", artistDisplay = "", album = "", durationMs = 0),
            song(5, "10. Track.mp3", date).copy(title = "Track 10", artistDisplay = "   ", album = "   ", durationMs = -1),
            song(6, "album.flac", date, cue = 2).copy(title = "第2轨", artistDisplay = "周杰伦", album = "叶惠美", durationMs = 200_000),
            song(7, "album.flac", date, cue = 1).copy(title = "第1轨", artistDisplay = "周杰伦", album = "叶惠美", durationMs = 210_000),
            song(8, "2.mp3", date - 5).copy(title = "2", artistDisplay = "周深", album = "单曲", durationMs = 180_000, modifiedNanos = 999),
            song(9, "02.mp3", date - 5).copy(title = "02", artistDisplay = "周深", album = "单曲", durationMs = 180_000, modifiedNanos = 100),
        )
        for (mode in SongSort.entries) {
            for (reversed in listOf(false, true)) {
                val order = SongOrder(mode, reversed)
                val expectedIds = tracks.sortedWith(realSorter.comparator(order)).map { it.id }
                val actualIds = realSorter.sorted(tracks, order) { it }.map { it.id }
                assertEquals("Mismatch for $order", expectedIds, actualIds)

                val expectedDirIds = if (mode == SongSort.FILE_NAME) {
                    tracks.sortedWith(compareBy<TrackEntity> { it.cueTrackNo != null }.then(realSorter.comparator(order))).map { it.id }
                } else {
                    expectedIds
                }
                assertEquals("Directory mismatch for $order", expectedDirIds, realSorter.sortedDirectory(tracks, order).map { it.id })
            }
        }
    }
}
