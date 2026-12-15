package com.tinyfish.jeekmusic.data.scanner

import android.icu.text.Transliterator
import java.util.Locale
import java.util.concurrent.atomic.AtomicReferenceArray

/**
 * 艺术家排序键和字母索引：中文转拼音后按 A–Z 排序（需求 A-1）。
 *
 * [transliterate] 在 Android 上用 ICU 的 "Han-Latin; Latin-ASCII"，单元测试里可以替换成假实现。
 */
class SortKeys private constructor(
    private val transliterate: (String) -> String,
    private val fastSortKey: ((String) -> String)?,
) {
    constructor(transliterate: (String) -> String) : this(transliterate, null)

    fun sortKey(name: String): String {
        fastSortKey?.let { return it(name) }
        return normalize(transliterate(name.trim()))
    }

    fun indexLetter(sortKey: String): String {
        val first = sortKey.firstOrNull()?.uppercaseChar() ?: return "#"
        return if (first in 'A'..'Z') first.toString() else "#"
    }

    companion object {
        private const val HAN_START = 0x4E00
        private const val HAN_END = 0xA000

        internal fun isPureAscii(text: String): Boolean {
            for (i in 0 until text.length) {
                if (text[i].code >= 128) return false
            }
            return true
        }

        private fun isHan(c: Char): Boolean = c.code in HAN_START until HAN_END

        // ICU Han-Latin 仅有 4 条双字上下文规则（见 shared/pinyin/han-latin-context.tsv），含这些字时直接回退整串 ICU。
        private fun isContextHan(c: Char): Boolean = c == '藏' || c == '重' || c == '沈' || c == '秘'

        private fun isAsciiLetter(c: Char): Boolean = (c in 'a'..'z') || (c in 'A'..'Z')

        private fun isLatin1Letter(c: Char): Boolean = c.code in 0x00C0..0x00FF && c.code != 0x00D7 && c.code != 0x00F7

        // ASCII 子集对应 shared/pinyin/sets.tsv 中的 SpacingPrev / SpacingNext。
        private fun isAsciiSpacingPrev(c: Char): Boolean =
            c == '!' || c == ')' || c == ',' || c == '.' || c == ':' || c == ';' || c == '?' || c == ']' || c == '}'

        private fun isAsciiSpacingNext(c: Char): Boolean = c == '(' || c == '[' || c == '{'

        private fun isSupportedFastChar(c: Char): Boolean {
            if (c.code < 128) return true
            if (isHan(c)) return !isContextHan(c)
            if (c.code in 0xFF01..0xFF5E) return true
            if (isLatin1Letter(c)) return true
            return when (c) {
                '\u3000', '。', '、', '《', '》', '【', '】', '“', '”', '‘', '’', '—', '·', '「', '」', '『', '』' -> true
                else -> false
            }
        }

        /** 单遍小写并合并连续空白，等价于 lowercase(Locale.ROOT).replace(Regex("\\s+"), " ").trim()。 */
        internal fun normalize(raw: String): String {
            val len = raw.length
            var start = 0
            while (start < len && raw[start].isWhitespace()) start++
            var end = len
            while (end > start && raw[end - 1].isWhitespace()) end--
            if (start >= end) return ""

            // 快速检查是否已经完全小写且无多余空白
            var clean = true
            var prevSpace = false
            for (i in start until end) {
                val c = raw[i]
                if (c.isWhitespace()) {
                    if (c != ' ' || prevSpace) {
                        clean = false
                        break
                    }
                    prevSpace = true
                } else {
                    prevSpace = false
                    if (c.code in 'A'.code..'Z'.code || c.code >= 128) {
                        clean = false
                        break
                    }
                }
            }
            if (clean) return if (start == 0 && end == len) raw else raw.substring(start, end)

            val sb = StringBuilder(end - start)
            prevSpace = false
            var i = start
            while (i < end) {
                val c = raw[i]
                if (c.isWhitespace()) {
                    if (!prevSpace) {
                        sb.append(' ')
                        prevSpace = true
                    }
                } else {
                    prevSpace = false
                    if (c.code in 'A'.code..'Z'.code) {
                        sb.append((c.code + 32).toChar())
                    } else if (c.code < 128) {
                        sb.append(c)
                    } else {
                        // 非 ASCII 字符（如韩文/假名/俄文等）委托 Locale.ROOT 完整小写语义
                        return raw.substring(start, end).lowercase(Locale.ROOT).let { collapseSpaces(it) }
                    }
                }
                i++
            }
            return sb.toString()
        }

        private fun collapseSpaces(s: String): String {
            val len = s.length
            var start = 0
            while (start < len && s[start].isWhitespace()) start++
            var end = len
            while (end > start && s[end - 1].isWhitespace()) end--
            if (start >= end) return ""
            val sb = StringBuilder(end - start)
            var prevSpace = false
            for (i in start until end) {
                val c = s[i]
                if (c.isWhitespace()) {
                    if (!prevSpace) {
                        sb.append(' ')
                        prevSpace = true
                    }
                } else {
                    sb.append(c)
                    prevSpace = false
                }
            }
            return sb.toString()
        }

        /**
         * 基于单字拼音缓存的快速转写：对常规「ASCII + 常用汉字 + 常见中英文标点 + Latin-1 字母」
         * 直接查锁自由缓存并按 ICU Han-Spacedhan 精确插空格，结果与 ICU "Han-Latin; Latin-ASCII" 逐字节一致；
         * 遇到 4 个上下文多音字或生僻字符时回退到完整 [fallback] 转写。
         */
        internal fun cached(fallback: (String) -> String): SortKeys {
            val hanCache = AtomicReferenceArray<String>(HAN_END - HAN_START)
            val latin1Cache = AtomicReferenceArray<String>(256)

            fun cachedChar(c: Char, table: AtomicReferenceArray<String>, index: Int): String {
                table.get(index)?.let { return it }
                val computed = fallback(c.toString()).lowercase(Locale.ROOT)
                table.lazySet(index, computed)
                return computed
            }

            fun computeFast(name: String): String {
                val s = name.trim()
                if (s.isEmpty()) return ""
                if (isPureAscii(s)) return normalize(s)
                for (i in 0 until s.length) {
                    if (!isSupportedFastChar(s[i])) {
                        return normalize(fallback(s))
                    }
                }
                val sb = StringBuilder(s.length * 3)
                // prevType: 0=none, 1=Han, 2=Letter(non-Han), 3=SpacingPrev, 4=Other
                var prevType = 0
                for (i in 0 until s.length) {
                    var orig = s[i]
                    // ICU Han-Spacedhan 第三轮标点替换先于插空格执行，因此前面不插空格
                    when (orig) {
                        '。' -> { sb.append('.'); prevType = 3; continue }
                        '、' -> { sb.append(','); prevType = 3; continue }
                        '《' -> { sb.append("<<"); prevType = 4; continue }
                        '》' -> { sb.append(">>"); prevType = 3; continue }
                        '「' -> { sb.append('\''); prevType = 4; continue }
                        '」' -> { sb.append('\''); prevType = 3; continue }
                        '『' -> { sb.append('"'); prevType = 4; continue }
                        '』' -> { sb.append('"'); prevType = 3; continue }
                    }
                    if (orig.code in 0xFF01..0xFF5E) orig = (orig.code - 0xFEE0).toChar()
                    else if (orig == '\u3000') orig = ' '

                    val curHan = isHan(orig)
                    val curLatin1 = isLatin1Letter(orig)
                    val curLetter = curHan || isAsciiLetter(orig) || curLatin1
                    val curSpacingNext = isAsciiSpacingNext(orig) || orig == '【' || orig == '“' || orig == '‘'
                    if (prevType != 0) {
                        val needSpace = ((prevType == 1 || prevType == 3) && curLetter) ||
                            ((prevType == 1 || prevType == 2) && (curHan || curSpacingNext))
                        if (needSpace) sb.append(' ')
                    }
                    when {
                        curHan -> {
                            sb.append(cachedChar(orig, hanCache, orig.code - HAN_START))
                            prevType = 1
                        }
                        curLatin1 -> {
                            sb.append(cachedChar(orig, latin1Cache, orig.code))
                            prevType = 2
                        }
                        orig == '“' -> { sb.append('"'); prevType = 4 }
                        orig == '”' -> { sb.append('"'); prevType = 3 }
                        orig == '‘' -> { sb.append('\''); prevType = 4 }
                        orig == '’' -> { sb.append('\''); prevType = 3 }
                        orig == '—' -> { sb.append('-'); prevType = 4 }
                        orig == '·' -> { sb.append('·'); prevType = 4 }
                        orig == '【' -> { sb.append('【'); prevType = 4 }
                        orig == '】' -> { sb.append('】'); prevType = 3 }
                        else -> {
                            sb.append(if (orig.code in 'A'.code..'Z'.code) (orig.code + 32).toChar() else orig)
                            prevType = when {
                                isAsciiLetter(orig) -> 2
                                isAsciiSpacingPrev(orig) -> 3
                                else -> 4
                            }
                        }
                    }
                }
                return normalize(sb.toString())
            }

            return SortKeys(fallback, ::computeFast)
        }

        private val sharedAndroid: SortKeys by lazy {
            val transliterator = Transliterator.getInstance("Han-Latin; Latin-ASCII")
            cached { text ->
                if (isPureAscii(text)) text else synchronized(transliterator) { transliterator.transliterate(text) }
            }
        }

        /** 进程级复用同一个 Transliterator 实例并做无锁单字拼音缓存，避免首进大列表时上千次加锁调用 ICU。 */
        fun android(): SortKeys = sharedAndroid
    }
}
