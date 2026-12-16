package com.tinyfish.jeekmusic.data.scanner

import java.nio.ByteBuffer
import java.nio.charset.CharacterCodingException
import java.nio.charset.Charset
import java.nio.charset.CodingErrorAction

/**
 * 文本文件（.cue、.lrc）的编码识别（docs/design.md §8.3）：
 * BOM → 严格 UTF-8 → GBK / Big5 → Shift-JIS → UTF-8 替换模式。
 *
 * Big5 的字节序列往往也是合法的 GBK，所以不能只看能否解码：
 * 所有双字节都落在 GB2312 区（两个字节都 ≥ 0xA1）时按 GBK；否则先试 Big5（它的第二个字节常小于 0xA1），再试 GBK。
 */
object CharsetDetector {

    private val GBK = Charset.forName("GBK")
    private val BIG5 = Charset.forName("Big5")
    private val SHIFT_JIS = Charset.forName("Shift_JIS")

    fun decode(bytes: ByteArray): String {
        when {
            bytes.startsWith(0xEF, 0xBB, 0xBF) -> return String(bytes, 3, bytes.size - 3, Charsets.UTF_8)
            bytes.startsWith(0xFF, 0xFE) -> return String(bytes, 2, bytes.size - 2, Charsets.UTF_16LE)
            bytes.startsWith(0xFE, 0xFF) -> return String(bytes, 2, bytes.size - 2, Charsets.UTF_16BE)
        }
        decodeStrict(bytes, 0, Charsets.UTF_8)?.let { return it }
        for (charset in legacyCandidateOrder(bytes)) decodeStrict(bytes, 0, charset)?.let { return it }
        return String(bytes, Charsets.UTF_8)
    }

    /** 严格解码文本 sidecar（同步校验用）：支持 BOM / UTF-8 / GBK / Big5 / Shift-JIS，拒绝含 NUL 或不可解码二进制。 */
    fun decodeStrictOrNull(bytes: ByteArray): String? {
        val decoded = when {
            bytes.startsWith(0xEF, 0xBB, 0xBF) -> decodeStrict(bytes, 3, Charsets.UTF_8)
            bytes.startsWith(0xFF, 0xFE) -> decodeStrict(bytes, 2, Charsets.UTF_16LE)
            bytes.startsWith(0xFE, 0xFF) -> decodeStrict(bytes, 2, Charsets.UTF_16BE)
            else -> {
                decodeStrict(bytes, 0, Charsets.UTF_8)
                    ?: legacyCandidateOrder(bytes).firstNotNullOfOrNull { decodeStrict(bytes, 0, it) }
            }
        } ?: return null
        return decoded.takeUnless { '\u0000' in it || '\uFFFD' in it }
    }

    private fun legacyCandidateOrder(bytes: ByteArray): List<Charset> = when {
        looksLikeShiftJis(bytes) -> listOf(SHIFT_JIS, GBK, BIG5)
        allPairsInGb2312(bytes) -> listOf(GBK, BIG5, SHIFT_JIS)
        else -> listOf(BIG5, GBK, SHIFT_JIS)
    }

    /**
     * Shift-JIS 的双字节区间被 GBK 覆盖；若整段字节满足合法 Shift-JIS 结构且含全角平假名/片假名
     * （首字节 0x82/0x83，GB2312 与 Big5 首字节均 >= 0xA1），优先按 Shift-JIS 解码。
     */
    private fun looksLikeShiftJis(bytes: ByteArray): Boolean {
        var i = 0
        var hasKana = false
        while (i < bytes.size) {
            val b = bytes[i].toInt() and 0xFF
            when {
                b < 0x80 -> i++
                b in 0xA1..0xDF -> i++
                b in 0x81..0x9F || b in 0xE0..0xFC -> {
                    if (i + 1 >= bytes.size) return false
                    val b2 = bytes[i + 1].toInt() and 0xFF
                    if (b2 !in 0x40..0xFC || b2 == 0x7F) return false
                    if ((b == 0x82 && b2 in 0x9F..0xF1) || (b == 0x83 && b2 in 0x40..0x96)) hasKana = true
                    i += 2
                }
                else -> return false
            }
        }
        return hasKana
    }

    private fun allPairsInGb2312(bytes: ByteArray): Boolean {
        var i = 0
        while (i < bytes.size) {
            val b = bytes[i].toInt() and 0xFF
            if (b < 0x80) {
                i++
                continue
            }
            if (b !in 0xA1..0xF7 || i + 1 >= bytes.size) return false
            if ((bytes[i + 1].toInt() and 0xFF) !in 0xA1..0xFE) return false
            i += 2
        }
        return true
    }

    private fun ByteArray.startsWith(vararg prefix: Int): Boolean =
        size >= prefix.size && prefix.indices.all { (this[it].toInt() and 0xFF) == prefix[it] }

    private fun decodeStrict(bytes: ByteArray, offset: Int, charset: Charset): String? = try {
        charset.newDecoder()
            .onMalformedInput(CodingErrorAction.REPORT)
            .onUnmappableCharacter(CodingErrorAction.REPORT)
            .decode(ByteBuffer.wrap(bytes, offset, bytes.size - offset))
            .toString()
    } catch (_: CharacterCodingException) {
        null
    }
}
