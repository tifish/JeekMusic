package com.tinyfish.jeekmusic.data.scanner

import android.content.Context
import android.net.Uri
import android.os.ParcelFileDescriptor
import com.kyant.taglib.TagLib
import com.tinyfish.jeekmusic.data.tags.FileTag
import com.tinyfish.jeekmusic.playback.NativeFfmpegAudio
import dagger.hilt.android.qualifiers.ApplicationContext
import java.io.File
import java.nio.charset.Charset
import javax.inject.Inject

data class TrackTags(
    val title: String?,
    val artists: List<String>,
    val album: String?,
    val albumArtist: String?,
    val trackNo: Int?,
    val discNo: Int?,
    val year: Int?,
    val genre: String?,
    val hasLyrics: Boolean,
    val cueSheet: String?,
    val durationMs: Long?,
    val bitrate: Int?,
    val sampleRate: Int?,
    val codec: String? = null,
)

/**
 * 用 TagLib 读取标签（docs/design.md §4.3）；遇到 TagLib 不支持的容器（如 .tak）或缺失音频属性/ALAC 时，
 * 回退调用 libjeek_ffmpeg.so 探针读取时长、采样率、编码与容器标签。全部失败时返回 null，调用方退回到文件名信息。
 */
class TagReader @Inject constructor(
    @param:ApplicationContext private val context: Context,
) {
    fun read(uri: Uri, legacyCharset: Charset? = null, fileNameHint: String? = null): TrackTags? = runCatching {
        openReadFd(uri)?.use { pfd ->
            val tagLibTags = readWithTagLib(pfd, legacyCharset)
            val ext = fileNameHint?.let(SupportedFormats::extension)
            val needsFfmpegFallback = tagLibTags == null ||
                tagLibTags.durationMs == null ||
                tagLibTags.sampleRate == null ||
                (ext == "m4a" && (tagLibTags.bitrate == null || tagLibTags.bitrate > 450))
            if (!needsFfmpegFallback) return@use tagLibTags

            val probed = NativeFfmpegAudio.probeMetadata(pfd.dup().detachFd(), fileNameHint)
            mergeTags(tagLibTags, probed, legacyCharset)
        }
    }.getOrNull()

    private fun openReadFd(uri: Uri): ParcelFileDescriptor? =
        if (uri.scheme == "file") {
            uri.path?.let { path -> runCatching { ParcelFileDescriptor.open(File(path), ParcelFileDescriptor.MODE_READ_ONLY) }.getOrNull() }
        } else {
            context.contentResolver.openFileDescriptor(uri, "r")
        }

    private fun readWithTagLib(pfd: ParcelFileDescriptor, legacyCharset: Charset?): TrackTags? = runCatching {
        // TagLib 的 FileStream 会关闭传入的 fd，所以每次调用都传一个 dup 出来的副本
        val metadata = TagLib.getMetadata(pfd.dup().detachFd(), readPictures = false) ?: return null
        val properties = TagLib.getAudioProperties(pfd.dup().detachFd())
        val map = metadata.propertyMap

        fun first(key: String) = map[key]?.firstOrNull()?.let { CharsetFixer.fix(it, legacyCharset) }?.trim()?.takeIf { it.isNotEmpty() }
        fun all(key: String) = map[key]?.map { CharsetFixer.fix(it, legacyCharset).trim() }?.filter { it.isNotEmpty() }.orEmpty()

        TrackTags(
            title = first("TITLE"),
            artists = all("ARTIST"),
            album = first("ALBUM"),
            albumArtist = first("ALBUMARTIST"),
            trackNo = parseNumber(first("TRACKNUMBER")),
            discNo = parseNumber(first("DISCNUMBER")),
            year = first("DATE")?.let { YEAR.find(it)?.value?.toIntOrNull() },
            genre = first("GENRE"),
            hasLyrics = lyricsKeys(map.keys).any { !map[it].isNullOrEmpty() },
            cueSheet = map["CUESHEET"]?.firstOrNull(),
            durationMs = properties?.length?.toLong()?.takeIf { it > 0 },
            bitrate = properties?.bitrate?.takeIf { it > 0 },
            sampleRate = properties?.sampleRate?.takeIf { it > 0 },
        )
    }.getOrNull()

    /** Verify the edited copy through the same JNI reader as a subsequent library scan. */
    internal fun verifyFields(file: java.io.File, fields: Map<FileTag, String>) {
        val tags = checkNotNull(read(Uri.fromFile(file))) { "Cannot read edited tags" }
        for ((field, expected) in fields) {
            val actual = when (field) {
                FileTag.TITLE -> tags.title
                FileTag.ARTIST -> tags.artists.joinToString(" / ")
                FileTag.ALBUM -> tags.album
                FileTag.ALBUM_ARTIST -> tags.albumArtist
                FileTag.GENRE -> tags.genre
                FileTag.YEAR -> tags.year?.toString()
                FileTag.TRACK -> tags.trackNo?.takeIf { it > 0 }?.toString()
                FileTag.DISC -> tags.discNo?.takeIf { it > 0 }?.toString()
            }
            val normalized = if (field.limit != null) expected.toIntOrNull()?.toString().orEmpty() else expected
            require(actual.orEmpty() == normalized) { "Readback failed for $field" }
        }
    }

    private fun parseNumber(value: String?): Int? = value?.substringBefore('/')?.trim()?.toIntOrNull()

    companion object {
        private val YEAR = Regex("""\d{4}""")

        /** 标准的是 LYRICS（ID3 USLT、Vorbis LYRICS、MP4 ©lyr）；有些工具写成自定义字段。 */
        val LYRICS_KEYS = listOf("LYRICS", "UNSYNCEDLYRICS", "UNSYNCED LYRICS", "USLT")

        /**
         * 标签里的歌词字段，按 [LYRICS_KEYS] 的顺序。带描述的 ID3 USLT 帧在属性表里是 "LYRICS:<描述>"
         * （TagLib 自己写入时描述就是 "LYRICS"），排在最后。
         */
        fun lyricsKeys(keys: Collection<String>): List<String> =
            LYRICS_KEYS.filter { it in keys } + keys.filter { it.startsWith("LYRICS:") || it.startsWith("LYRICS-") }.sorted()

        internal fun mergeTags(
            primary: TrackTags?,
            probed: NativeFfmpegAudio.ProbedMetadata?,
            legacyCharset: Charset? = null,
        ): TrackTags? {
            if (probed == null) return primary
            val map = probed.tags
            fun firstOf(vararg keys: String): String? = keys.firstNotNullOfOrNull { key ->
                map[key]?.firstOrNull()?.let { CharsetFixer.fix(it, legacyCharset) }?.trim()?.takeIf { it.isNotEmpty() }
            }
            fun allOf(vararg keys: String): List<String> = keys.flatMap { key ->
                map[key].orEmpty().map { CharsetFixer.fix(it, legacyCharset).trim() }.filter { it.isNotEmpty() }
            }
            val ffmpegArtists = allOf("ARTIST", "AUTHOR")
            val ffmpegYear = firstOf("DATE", "YEAR", "WM/YEAR")?.let { YEAR.find(it)?.value?.toIntOrNull() }
            val ffmpegHasLyrics = lyricsKeys(map.keys).any { key -> map[key]?.any { it.isNotBlank() } == true }
            val ffmpegCue = map["CUESHEET"]?.firstOrNull()?.takeIf { it.isNotBlank() }
            val ffmpegTrackNo = firstOf("TRACK", "TRACKNUMBER", "WM/TRACKNUMBER")?.substringBefore('/')?.trim()?.toIntOrNull()
            val ffmpegDiscNo = firstOf("DISC", "DISCNUMBER", "TPA", "TPOS")?.substringBefore('/')?.trim()?.toIntOrNull()

            if (primary == null) {
                return TrackTags(
                    title = firstOf("TITLE"),
                    artists = ffmpegArtists,
                    album = firstOf("ALBUM"),
                    albumArtist = firstOf("ALBUM_ARTIST", "ALBUMARTIST", "WM/ALBUMARTIST"),
                    trackNo = ffmpegTrackNo,
                    discNo = ffmpegDiscNo,
                    year = ffmpegYear,
                    genre = firstOf("GENRE"),
                    hasLyrics = ffmpegHasLyrics,
                    cueSheet = ffmpegCue,
                    durationMs = probed.durationMs,
                    bitrate = probed.bitrateKbps,
                    sampleRate = probed.sampleRate,
                    codec = probed.codec,
                )
            }
            return primary.copy(
                title = primary.title ?: firstOf("TITLE"),
                artists = primary.artists.ifEmpty { ffmpegArtists },
                album = primary.album ?: firstOf("ALBUM"),
                albumArtist = primary.albumArtist ?: firstOf("ALBUM_ARTIST", "ALBUMARTIST", "WM/ALBUMARTIST"),
                trackNo = primary.trackNo ?: ffmpegTrackNo,
                discNo = primary.discNo ?: ffmpegDiscNo,
                year = primary.year ?: ffmpegYear,
                genre = primary.genre ?: firstOf("GENRE"),
                hasLyrics = primary.hasLyrics || ffmpegHasLyrics,
                cueSheet = primary.cueSheet ?: ffmpegCue,
                durationMs = primary.durationMs ?: probed.durationMs,
                bitrate = primary.bitrate ?: probed.bitrateKbps,
                sampleRate = primary.sampleRate ?: probed.sampleRate,
                codec = primary.codec ?: probed.codec,
            )
        }
    }
}
