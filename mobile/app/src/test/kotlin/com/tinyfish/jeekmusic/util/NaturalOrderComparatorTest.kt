package com.tinyfish.jeekmusic.util

import com.tinyfish.jeekmusic.SharedCases
import com.tinyfish.jeekmusic.cases
import com.tinyfish.jeekmusic.data.scanner.SortKeys
import com.tinyfish.jeekmusic.description
import com.tinyfish.jeekmusic.str
import com.tinyfish.jeekmusic.strings
import com.ibm.icu.text.Transliterator
import org.junit.Assert.assertEquals
import org.junit.Test

/** 用例在 shared/testcases/natural-order.json、sort-keys.json（两端共用）。 */
class NaturalOrderComparatorTest {

    @Test
    fun naturalOrder() {
        for (c in SharedCases.load("natural-order.json").cases()) {
            val sorted = c.getJSONArray("input").strings().sortedWith(NaturalOrderComparator)
            assertEquals(c.description(), c.getJSONArray("expected").strings(), sorted)
        }
    }

    @Test
    fun indexLetter() {
        val keys = SortKeys { it }
        for (c in SharedCases.load("sort-keys.json").cases("indexLetter")) {
            assertEquals(c.description(), c.str("expected"), keys.indexLetter(keys.sortKey(c.getString("input"))))
        }
    }

    /** 手机上用 android.icu；JVM 上用同源的 ICU4J，转写结果一样。 */
    @Test
    fun sortKey() {
        val transliterator = Transliterator.getInstance("Han-Latin; Latin-ASCII")
        val keys = SortKeys { transliterator.transliterate(it) }
        for (c in SharedCases.load("sort-keys.json").cases("sortKey")) {
            assertEquals(c.description(), c.str("expected"), keys.sortKey(c.getString("input")))
        }
    }

    /** 拼音、繁简的期望值由 shared/pinyin/build-testcases.py 用 ICU4J 生成；这里核对 ICU4J 本身（升级 ICU 时会发现结果变了）。 */
    @Test
    fun pinyinAndChineseText() {
        val pinyin = Transliterator.getInstance("Han-Latin; Latin-ASCII")
        for (c in SharedCases.load("pinyin.json").cases()) {
            assertEquals(c.getString("input"), c.getString("expected"), pinyin.transliterate(c.getString("input")))
        }
        val simplified = Transliterator.getInstance("Traditional-Simplified")
        val traditional = Transliterator.getInstance("Simplified-Traditional")
        for (c in SharedCases.load("chinese-text.json").cases()) {
            assertEquals(c.getString("input"), c.getString("simplified"), simplified.transliterate(c.getString("input")))
            assertEquals(c.getString("input"), c.getString("traditional"), traditional.transliterate(c.getString("input")))
        }
    }

    @Test
    fun cachedSortKeysMatchesIcuBitForBitAndAvoidsRedundantCalls() {
        val icu = Transliterator.getInstance("Han-Latin; Latin-ASCII")
        var icuCalls = 0
        val reference = SortKeys { text -> if (SortKeys.isPureAscii(text)) text else icu.transliterate(text) }
        val fast = SortKeys.cached { text ->
            icuCalls++
            if (SortKeys.isPureAscii(text)) text else icu.transliterate(text)
        }

        // 1. All shared sort-keys.json + pinyin.json + CJK punctuation, fullwidth ASCII, Latin-1, context Han, Kana/Hangul
        val samples = mutableListOf<String>()
        for (c in SharedCases.load("sort-keys.json").cases("sortKey")) samples += c.getString("input")
        for (c in SharedCases.load("pinyin.json").cases()) samples += c.getString("input")
        samples += listOf(
            "周深 - 大鱼（电影《大鱼海棠》印象曲）.flac",
            "G.E.M.邓紫棋 - 光年之外（Live）.mp3",
            "重庆森林",
            "沈阳故宫",
            "秘鲁之旅",
            "藏文经典",
            "“晴天”——周杰伦【演唱会】.flac",
            "「花海」『稻香』·七里香。、.mp3",
            "Beyoncé - Halo.mp3",
            "Adrián Berenguer - Aware.mp3",
            "Ærø - Sérgio.flac",
            "1-01 意味 - 無 - ジュニーク.flac",
            "IU (아이유) - Blueming.flac",
            "  The   Beatles  02.mp3 ",
            "001.flac",
            "",
        )
        for (sample in samples) {
            assertEquals("Mismatch for [$sample]", reference.sortKey(sample), fast.sortKey(sample))
        }

        // 2. Across 2,000 Chinese filenames sharing 12 distinct Han chars, ICU should be called at most once per distinct Han char.
        icuCalls = 0
        val freshFast = SortKeys.cached { text ->
            icuCalls++
            if (SortKeys.isPureAscii(text)) text else icu.transliterate(text)
        }
        val pool = arrayOf("周", "深", "大", "鱼", "晴", "天", "夜", "曲", "光", "亮", "风", "起")
        for (i in 0 until 2_000) {
            val name = "${pool[i % pool.size]}${pool[(i * 3 + 1) % pool.size]} - ${pool[(i * 5 + 2) % pool.size]} 第${i}首.flac"
            assertEquals(reference.sortKey(name), freshFast.sortKey(name))
        }
        // 12 pool chars + '第' + '首' = 14 distinct Han chars total!
        org.junit.Assert.assertTrue("Expected <= 16 ICU calls for 2,000 strings, got $icuCalls", icuCalls <= 16)
    }
}
