package com.tinyfish.jeekmusic.data.filter

import com.tinyfish.jeekmusic.data.cover.CoverStore
import com.tinyfish.jeekmusic.data.scanner.SortKeys
import com.ibm.icu.text.Transliterator
import org.junit.Assert.*
import org.junit.Test
import java.security.MessageDigest
import java.util.concurrent.atomic.AtomicInteger

class InitialsMatcherTest {
    private val matcher = InitialsMatcher(SortKeys { Transliterator.getInstance("Han-Latin; Latin-ASCII").transliterate(it) })
    @Test fun initialsMatchHanAcrossAllFieldsAndKeepLiteralSearch() {
        assertEquals("zjl", matcher.initials("周杰伦 Jay"))
        assertTrue(matcher.matches("ZJL", "晴天", "周杰伦", "叶惠美"))
        assertTrue(matcher.matches("qtx", "晴天雪"))
        assertTrue(matcher.matches("yhm", "晴天", "周杰伦", "叶惠美"))
        assertTrue(matcher.matches("Jay", "周杰伦 Jay"))
        assertTrue(matcher.matches("100%_", "track 100%_final.flac"))
        assertFalse(matcher.matches("jay", "Just A Year"))
        assertFalse(matcher.matches(" ", "anything"))
    }

    @Test fun preparedQueryMatchesIdenticallyAndCachesPerHanCharacter() {
        val calls = AtomicInteger(0)
        val icu = Transliterator.getInstance("Han-Latin; Latin-ASCII")
        val countingMatcher = InitialsMatcher(SortKeys { text ->
            calls.incrementAndGet()
            icu.transliterate(text)
        })

        // Pure ASCII skips transliterator completely.
        assertEquals("", countingMatcher.initials("Jay Chou - Fantasy 2001"))
        assertEquals(0, calls.get())

        // 2,000 unique titles sharing 12 distinct Han characters: transliterator invoked at most once per distinct char!
        val pool = arrayOf("周", "杰", "伦", "晴", "天", "夜", "曲", "稻", "香", "七", "里", "青")
        val titles = List(2_000) { i ->
            "${pool[i % pool.size]}${pool[(i * 3 + 1) % pool.size]}${pool[(i * 7 + 2) % pool.size]} #$i"
        }
        val prepared = countingMatcher.prepare("zjl")!!
        var hits = 0
        for (title in titles) {
            val viaPrepared = countingMatcher.matchesField(prepared, title)
            assertEquals(countingMatcher.matches("zjl", title), viaPrepared)
            if (viaPrepared) hits++
        }
        assertTrue("Expected at least one match", hits > 0)
        assertTrue("Expected <= 12 ICU calls for 12 distinct Han chars across 2,000 strings, got ${calls.get()}", calls.get() <= pool.size)
    }

    @Test fun coverStoreSha1MatchesStandardHexDigest() {
        val samples = listOf("", "album:周杰伦:叶惠美", "external_primary:Music/01.flac")
        for (sample in samples) {
            val expected = MessageDigest.getInstance("SHA-1").digest(sample.toByteArray())
                .joinToString("") { "%02x".format(it) }
            assertEquals(expected, CoverStore.sha1(sample))
            assertEquals(expected, CoverStore.sha1(sample)) // cache hit path
        }
    }
}
