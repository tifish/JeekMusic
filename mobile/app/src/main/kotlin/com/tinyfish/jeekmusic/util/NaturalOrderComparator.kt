package com.tinyfish.jeekmusic.util

/**
 * 自然排序："2.mp3" 排在 "10.mp3" 前面（需求 F-4）。数字段按数值比较，其余部分忽略大小写逐字比较。
 */
object NaturalOrderComparator : Comparator<String> {

    override fun compare(a: String, b: String): Int {
        var i = 0
        var j = 0
        val lenA = a.length
        val lenB = b.length
        while (i < lenA && j < lenB) {
            val ca = a[i]
            val cb = b[j]
            if (ca.isAsciiDigit() && cb.isAsciiDigit()) {
                val endA = digitRunEnd(a, i, lenA)
                val endB = digitRunEnd(b, j, lenB)
                val cmp = compareDigitRuns(a, i, endA, b, j, endB)
                if (cmp != 0) return cmp
                i = endA
                j = endB
            } else {
                val cmp = fastLower(ca).compareTo(fastLower(cb))
                if (cmp != 0) return cmp
                i++
                j++
            }
        }
        val remaining = (lenA - i).compareTo(lenB - j)
        return if (remaining != 0) remaining else a.compareTo(b)
    }

    private fun fastLower(c: Char): Char =
        if (c.code in 'A'.code..'Z'.code) (c.code + 32).toChar()
        else if (c.code < 128) c
        else c.lowercaseChar()

    private fun Char.isAsciiDigit() = this in '0'..'9'

    private fun digitRunEnd(s: String, start: Int, len: Int): Int {
        var k = start
        while (k < len && s[k].isAsciiDigit()) k++
        return k
    }

    private fun compareDigitRuns(a: String, startA: Int, endA: Int, b: String, startB: Int, endB: Int): Int {
        var nzA = startA
        while (nzA < endA && a[nzA] == '0') nzA++
        var nzB = startB
        while (nzB < endB && b[nzB] == '0') nzB++
        val sigLenA = endA - nzA
        val sigLenB = endB - nzB
        if (sigLenA != sigLenB) return sigLenA.compareTo(sigLenB)
        var k = 0
        while (k < sigLenA) {
            val cmp = a[nzA + k].compareTo(b[nzB + k])
            if (cmp != 0) return cmp
            k++
        }
        // 数值相同时，前导零少的排前面（"2" < "02"），保证结果稳定
        return (endA - startA).compareTo(endB - startB)
    }
}
