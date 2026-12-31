package com.tinyfish.jeekmusic.data.scanner

/**
 * 识别明显为网址/广告的垃圾标签（桌面端 JeekMusic.Core/Library/TagSanitizer.cs，共用用例 shared/testcases/tag-sanitizer.json）。
 * 命中时标题直接回退为文件名，专辑与艺术家中的网址广告被忽略。
 */
object TagSanitizer {

    private val FULLWIDTH_DOT = Regex("""(?<=[A-Za-z0-9])[．。](?=[A-Za-z0-9])""")
    private val SCHEME_URL = Regex("""\b(?:https?|ftp)://\S+""", RegexOption.IGNORE_CASE)
    private val WWW_DOMAIN = Regex(
        """(?<![A-Za-z0-9_])www\.[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?)+(?![A-Za-z0-9_])""",
        RegexOption.IGNORE_CASE,
    )
    private val COMMON_TLD_DOMAIN = Regex(
        """(?<![A-Za-z0-9_])(?:[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\.)*[A-Za-z0-9][A-Za-z0-9-]*[A-Za-z0-9]\.(?:com|net|org|vip|xyz|top|info|biz|mobi|wang|club|site|online|shop|store|icu|fun|live|pro|ltd|xin|ink|pub|work|asia|edu|gov|name|app)(?:\.(?:cn|hk|tw|uk|jp))?(?![A-Za-z0-9_])""",
        RegexOption.IGNORE_CASE,
    )
    private val SHORT_TLD_DOMAIN = Regex(
        """(?<![A-Za-z0-9_])(?:[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\.[A-Za-z0-9][A-Za-z0-9-]*[A-Za-z0-9]|[A-Za-z0-9][A-Za-z0-9-]+[A-Za-z0-9])\.(?:cn|cc|tv|me|co|fm|io|la|hk|tw|pw)(?![A-Za-z0-9_])""",
        RegexOption.IGNORE_CASE,
    )

    fun isUrlAdTag(value: String?): Boolean {
        if (value.isNullOrBlank()) return false
        val normalized = FULLWIDTH_DOT.replace(value.trim().replace('：', ':').replace('／', '/'), ".")
        return SCHEME_URL.containsMatchIn(normalized) ||
            WWW_DOMAIN.containsMatchIn(normalized) ||
            COMMON_TLD_DOMAIN.containsMatchIn(normalized) ||
            SHORT_TLD_DOMAIN.containsMatchIn(normalized)
    }

    fun sanitize(value: String?): String? = if (isUrlAdTag(value)) null else value

    fun needsSanitize(title: String?, album: String?, albumArtist: String?, artistDisplay: String?): Boolean =
        isUrlAdTag(title) || isUrlAdTag(album) || isUrlAdTag(albumArtist) || isUrlAdTag(artistDisplay)
}
