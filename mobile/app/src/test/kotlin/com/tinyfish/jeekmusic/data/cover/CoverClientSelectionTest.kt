package com.tinyfish.jeekmusic.data.cover

import com.tinyfish.jeekmusic.data.lyrics.OnlineLyricsClient
import com.tinyfish.jeekmusic.data.online.OnlineSong
import com.tinyfish.jeekmusic.data.settings.OnlineSource
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class CoverClientSelectionTest {

    private val foldMap = mapOf('夢' to '梦', '歸' to '归', '蘭' to '兰', '劇' to '剧', '電' to '电', '視' to '视', '題' to '题')
    private val matcher = CoverMatcher { text -> text.map { foldMap[it] ?: it }.joinToString("") }

    @Test
    fun durationClose_rejectsShortFakeClipsAndAllowsMinorDifferences() {
        assertFalse(CoverClient.durationClose(candidateMs = 31_616L, expectedMs = 229_001L))
        assertTrue(CoverClient.durationClose(candidateMs = 229_001L, expectedMs = 229_001L))
        assertTrue(CoverClient.durationClose(candidateMs = 249_000L, expectedMs = 229_001L))
        assertTrue(CoverClient.durationClose(candidateMs = null, expectedMs = 229_001L))
        assertTrue(CoverClient.durationClose(candidateMs = 31_616L, expectedMs = 0L))
        assertFalse(CoverClient.durationClose(candidateMs = 15_000L, expectedMs = 45_000L))
    }

    @Test
    fun selectBestCandidates_rejectsShortClipAndPrefersExactArtistAndOfficialSingle() {
        val neteaseCandidates = listOf(
            CoverCandidate(OnlineSource.NETEASE, "大梦归", "于奕", "大梦归", "https://t/1", listOf("https://i/1"), durationMs = 219_559L),
            CoverCandidate(OnlineSource.NETEASE, "大梦归", "周深-, 拾夕.", "大梦归", "https://t/2", listOf("https://i/2"), durationMs = 31_616L),
        )
        assertTrue(CoverClient.selectBestCandidates(neteaseCandidates, "大梦归", "周深", "大梦归", 229_001L, matcher).isEmpty())

        val itunesCandidates = listOf(
            CoverCandidate(OnlineSource.ITUNES, "大夢歸 (伴奏版)", "周深", "大夢歸(電視劇《蘭香如故》主題曲) - Single", "https://t/inst", listOf("https://i/inst"), durationMs = 229_001L),
            CoverCandidate(OnlineSource.ITUNES, "大夢歸", "周深, 拾夕", "大夢歸", "https://t/collab", listOf("https://i/collab"), durationMs = 229_001L),
            CoverCandidate(OnlineSource.ITUNES, "大夢歸", "周深", "大夢歸(電視劇《蘭香如故》主題曲) - Single", "https://t/official", listOf("https://i/official"), durationMs = 229_001L),
        )
        val selected = CoverClient.selectBestCandidates(itunesCandidates, "大梦归", "周深", "大梦归", 229_001L, matcher)
        assertEquals("https://t/official", selected.first().thumbUrl)

        val mbCandidates = listOf(
            CoverCandidate(OnlineSource.MUSICBRAINZ, "大梦归", "周深", "大梦归", "https://t/mb", listOf("https://i/mb"), durationMs = null),
        )
        assertEquals(1, CoverClient.selectBestCandidates(mbCandidates, "大梦归", "周深", "大梦归", 229_001L, matcher).size)
    }

    @Test
    fun onlineLyricsSelection_prefersExactArtistAndClosestDuration() {
        val songs = listOf(
            OnlineSong(OnlineSource.NETEASE, "short", "大梦归", "周深-, 拾夕.", "大梦归", 31_616L, null, null),
            OnlineSong(OnlineSource.QQ, "collab", "大梦归", "周深, 其他人", "大梦归", 229_000L, null, null),
            OnlineSong(OnlineSource.QQ, "exact-far", "大梦归", "周深", "大梦归", 232_000L, null, null),
            OnlineSong(OnlineSource.QQ, "exact-close", "大梦归", "周深", "大梦归", 229_001L, null, null),
        )
        val selected = OnlineLyricsClient.selectBestSongs(songs, "大梦归", "周深", durationSec = 229L, matcher = matcher)
        assertEquals(listOf("exact-close", "exact-far", "collab"), selected.map { it.id })
    }
}
