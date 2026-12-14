package com.tinyfish.jeekmusic.data.scanner

import android.icu.text.Transliterator
import java.util.Locale

/**
 * 艺术家排序键和字母索引：中文转拼音后按 A–Z 排序（需求 A-1）。
 *
 * [transliterate] 在 Android 上用 ICU 的 "Han-Latin; Latin-ASCII"，单元测试里可以替换成假实现。
 */
class SortKeys(private val transliterate: (String) -> String) {

    fun sortKey(name: String): String =
        transliterate(name.trim()).lowercase(Locale.ROOT).replace(WHITESPACE, " ").trim()

    fun indexLetter(sortKey: String): String {
        val first = sortKey.firstOrNull()?.uppercaseChar() ?: return "#"
        return if (first in 'A'..'Z') first.toString() else "#"
    }

    companion object {
        private val WHITESPACE = Regex("\\s+")

        internal fun isPureAscii(text: String): Boolean {
            for (i in 0 until text.length) {
                if (text[i].code >= 128) return false
            }
            return true
        }

        private val sharedAndroid: SortKeys by lazy {
            val transliterator = Transliterator.getInstance("Han-Latin; Latin-ASCII")
            SortKeys { text ->
                if (isPureAscii(text)) text else synchronized(transliterator) { transliterator.transliterate(text) }
            }
        }

        /** 进程级复用同一个 Transliterator 实例并加锁；纯 ASCII 跳过转写避免锁竞争，避免排序/搜索/扫描重复初始化 ICU。 */
        fun android(): SortKeys = sharedAndroid
    }
}
