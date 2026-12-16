package com.tinyfish.jeekmusic.data.scanner

data class CueTrack(val number: Int, val title: String?, val performer: String?, val startMs: Long)

data class CueFile(val name: String, val tracks: List<CueTrack>)

data class CueSheet(
    val title: String?,
    val performer: String?,
    val year: Int?,
    val genre: String?,
    val files: List<CueFile>,
) {
    /**
     * 每个文件只有一首歌的"分轨 CUE"（需求 CUE-8）：这些文件本身就是单曲，忽略这个 CUE。
     */
    val isPerTrack: Boolean get() = files.size > 1 && files.all { it.tracks.size <= 1 }
}

/**
 * CUE 解析（docs/design.md §4.6）：
 * - 顶层 TITLE / PERFORMER → 专辑名 / 专辑艺术家，REM DATE / REM GENRE
 * - TRACK nn AUDIO 下的 TITLE、PERFORMER（缺省继承顶层）、INDEX 01 mm:ss:ff（每秒 75 帧）
 * - 忽略 INDEX 00：曲间间隙归入上一首，连续播放时不丢音频
 */
object CueParser {

    private val LINE = Regex("""^\s*(\S+)\s*(.*?)\s*$""")
    private val TIME = Regex("""^(\d+):(\d{1,2}):(\d{1,2})$""")
    private val WHITESPACE = Regex("""\s+""")

    fun parse(text: String): CueSheet {
        var title: String? = null
        var performer: String? = null
        var year: Int? = null
        var genre: String? = null
        val files = mutableListOf<CueFile>()

        var fileName: String? = null
        var tracks = mutableListOf<CueTrack>()
        var fallbackTracks = mutableListOf<CueTrack>()
        var inTrack = false
        var trackNumber: Int? = null
        var trackTitle: String? = null
        var trackPerformer: String? = null
        var trackStart: Long? = null
        var trackIndex00: Long? = null

        fun endTrack() {
            val number = trackNumber
            if (number != null) {
                val start = trackStart
                if (start != null) {
                    tracks += CueTrack(number, trackTitle, trackPerformer ?: performer, start)
                } else {
                    val index00 = trackIndex00
                    if (index00 != null) fallbackTracks += CueTrack(number, trackTitle, trackPerformer ?: performer, index00)
                }
            }
            trackNumber = null
            trackTitle = null
            trackPerformer = null
            trackStart = null
            trackIndex00 = null
        }

        fun endFile() {
            endTrack()
            // 仅当整个 FILE 段没有任何轨具备 INDEX 01 时，才兜底使用 INDEX 00
            val resolved = if (tracks.isNotEmpty()) tracks else fallbackTracks
            fileName?.let { files += CueFile(it, resolved) }
            fileName = null
            inTrack = false
            tracks = mutableListOf()
            fallbackTracks = mutableListOf()
        }

        val normalized = text.removePrefix("\uFEFF")
        for (raw in normalized.lineSequence()) {
            val match = LINE.find(raw.removePrefix("\uFEFF")) ?: continue
            val command = match.groupValues[1].uppercase()
            val args = match.groupValues[2]
            when (command) {
                "FILE" -> {
                    endFile()
                    fileName = parseFileName(args)
                }
                "TRACK" -> {
                    endTrack()
                    inTrack = true
                    val parts = args.trim().split(WHITESPACE)
                    val number = parts.firstOrNull()?.toIntOrNull()
                    val mode = parts.getOrNull(1)
                    // 跳过混合模式 CD 的非 AUDIO 数据轨（如 MODE1/2352），且保留 inTrack=true 防止污染专辑 TITLE/PERFORMER
                    trackNumber = if (number != null && (mode == null || mode.equals("AUDIO", ignoreCase = true))) number else null
                }
                "TITLE" -> if (inTrack) {
                    if (trackNumber != null) trackTitle = unquote(args)
                } else {
                    title = unquote(args)
                }
                "PERFORMER" -> if (inTrack) {
                    if (trackNumber != null) trackPerformer = unquote(args)
                } else {
                    performer = unquote(args)
                }
                "INDEX" -> if (trackNumber != null) {
                    val parts = args.trim().split(WHITESPACE)
                    if (parts.size >= 2) {
                        when (parts[0].toIntOrNull()) {
                            1 -> trackStart = parseTime(parts[1])
                            0 -> if (trackIndex00 == null) trackIndex00 = parseTime(parts[1])
                        }
                    }
                }
                "REM" -> {
                    val trimmed = args.trim()
                    val splitIdx = trimmed.indexOfFirst { it.isWhitespace() }
                    val key = (if (splitIdx >= 0) trimmed.substring(0, splitIdx) else trimmed).uppercase()
                    val value = unquote(if (splitIdx >= 0) trimmed.substring(splitIdx + 1) else "")
                    when (key) {
                        "DATE" -> year = Regex("""\d{4}""").find(value)?.value?.toIntOrNull()
                        "GENRE" -> genre = value.ifEmpty { null }
                    }
                }
            }
        }
        endFile()
        return CueSheet(title?.ifEmpty { null }, performer?.ifEmpty { null }, year, genre, files)
    }

    /** "mm:ss:ff" → 毫秒，ff 是 1/75 秒的帧。 */
    internal fun parseTime(value: String): Long? {
        val m = TIME.find(value) ?: return null
        val (min, sec, frames) = m.destructured
        return min.toLong() * 60_000 + sec.toLong() * 1_000 + frames.toLong() * 1_000 / 75
    }

    /** FILE "name with spaces.wav" WAVE → name with spaces.wav */
    private fun parseFileName(args: String): String {
        val trimmed = args.trim()
        return if (trimmed.startsWith('"')) {
            trimmed.substring(1).substringBefore('"')
        } else {
            val splitIdx = trimmed.lastIndexOfAny(charArrayOf(' ', '\t'))
            if (splitIdx > 0) trimmed.substring(0, splitIdx).trimEnd() else trimmed
        }
    }

    private fun unquote(value: String): String = value.trim().removeSurrounding("\"").trim()
}
