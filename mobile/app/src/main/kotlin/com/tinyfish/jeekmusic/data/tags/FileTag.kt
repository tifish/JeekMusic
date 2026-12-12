package com.tinyfish.jeekmusic.data.tags

/** Only explicitly changed fields are targeted. An empty string removes the native value. */
enum class FileTag(val id3: String, val vorbis: String, val mp4: String, val limit: Int? = null) {
    TITLE("TIT2", "TITLE", "©nam"),
    ARTIST("TPE1", "ARTIST", "©ART"),
    ALBUM("TALB", "ALBUM", "©alb"),
    ALBUM_ARTIST("TPE2", "ALBUMARTIST", "aART"),
    GENRE("TCON", "GENRE", "©gen"),
    YEAR("TDRC", "DATE", "©day", 9999),
    TRACK("TRCK", "TRACKNUMBER", "trkn", 65535),
    DISC("TPOS", "DISCNUMBER", "disk", 65535);

    fun valid(value: String): Boolean = value.isEmpty() || when (limit) {
        null -> value.length <= 4096 && value.none { it == '\u0000' || it == '\r' || it == '\n' }
        else -> value.all { it in '0'..'9' } && (value.toIntOrNull() ?: 0) in (if (this == YEAR) 1000 else 1)..limit
    }

    fun withSuffix(value: String, old: String): String {
        if (value.isEmpty()) return ""
        return when (this) {
            TRACK, DISC -> value + old.substringAfter('/', "").takeIf { it.isNotEmpty() }?.let { "/$it" }.orEmpty()
            YEAR -> value + if (old.length > 4 && old[4] == '-') old.substring(4) else ""
            else -> value
        }
    }

    companion object {
        fun supports(name: String) = name.substringAfterLast('.').lowercase() in setOf("mp3", "flac", "ogg", "oga", "opus", "m4a", "mp4")
    }
}
