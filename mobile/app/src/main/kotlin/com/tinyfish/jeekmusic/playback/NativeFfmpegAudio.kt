package com.tinyfish.jeekmusic.playback

import android.util.Log
import java.io.Closeable

/**
 * JNI bridge to libjeek_ffmpeg.so (LGPL audio-only FFmpeg n8.1.3).
 * Handles container demuxing, decoding, sample-accurate seeking, metadata probing,
 * and embedded artwork extraction for formats not natively demuxed/decoded by Android Media3.
 */
object NativeFfmpegAudio {

    private const val TAG = "NativeFfmpegAudio"

    @Volatile
    private var loaded: Boolean? = null

    fun isAvailable(): Boolean {
        loaded?.let { return it }
        synchronized(this) {
            loaded?.let { return it }
            val ok = try {
                System.loadLibrary("jeek_ffmpeg")
                true
            } catch (e: UnsatisfiedLinkError) {
                runCatching { Log.w(TAG, "libjeek_ffmpeg unavailable", e) }
                false
            }
            loaded = ok
            return ok
        }
    }

    data class StreamInfo(
        val durationUs: Long,
        val sampleRate: Int,
        val channelCount: Int,
        val pcmEncoding: Int,
        val bitrateBps: Long,
    )

    data class ProbedMetadata(
        val durationMs: Long?,
        val bitrateKbps: Int?,
        val sampleRate: Int?,
        val channels: Int?,
        val codec: String?,
        val tags: Map<String, List<String>>,
    )

    class DecoderSession internal constructor(private var handle: Long) : Closeable {
        fun info(): StreamInfo? {
            val h = handle
            if (h == 0L) return null
            val raw = nativeGetInfo(h) ?: return null
            if (raw.size < 5) return null
            return StreamInfo(
                durationUs = raw[0],
                sampleRate = raw[1].toInt(),
                channelCount = raw[2].toInt(),
                pcmEncoding = raw[3].toInt(),
                bitrateBps = raw[4],
            )
        }

        fun seekUs(positionUs: Long): Boolean {
            val h = handle
            if (h == 0L) return false
            return nativeSeekUs(h, positionUs.coerceAtLeast(0L))
        }

        /**
         * Reads the next decoded interleaved PCM slice (at most 2048 frames per call).
         * Returns bytes written (>0), 0 on EOF, or <0 on error.
         */
        fun readPcm(outBytes: ByteArray, maxBytes: Int, outPtsUs: LongArray): Int {
            val h = handle
            if (h == 0L) return -1
            return nativeReadPcm(h, outBytes, maxBytes, outPtsUs)
        }

        override fun close() {
            val h = handle
            if (h != 0L) {
                handle = 0L
                nativeClose(h)
            }
        }
    }

    /** Takes ownership of [fd] (always closed natively). */
    fun open(fd: Int, filenameHint: String?): DecoderSession? {
        if (!isAvailable()) {
            closeRawFd(fd)
            return null
        }
        val handle = nativeOpen(fd, filenameHint)
        return if (handle != 0L) DecoderSession(handle) else null
    }

    /** Takes ownership of [fd] (always closed natively). */
    fun probeMetadata(fd: Int, filenameHint: String?): ProbedMetadata? {
        if (!isAvailable()) {
            closeRawFd(fd)
            return null
        }
        val raw = nativeProbeMetadata(fd, filenameHint) ?: return null
        return parseProbedMetadata(raw)
    }

    /** Takes ownership of [fd] (always closed natively). */
    fun extractCover(fd: Int, filenameHint: String?): ByteArray? {
        if (!isAvailable()) {
            closeRawFd(fd)
            return null
        }
        return nativeExtractCover(fd, filenameHint)?.takeIf { it.isNotEmpty() }
    }

    internal fun parseProbedMetadata(raw: Array<String>): ProbedMetadata? {
        if (raw.size < 5) return null
        val durationMs = raw[0].toLongOrNull()?.takeIf { it > 0L }
        val bitrateKbps = raw[1].toIntOrNull()?.takeIf { it > 0 }
        val sampleRate = raw[2].toIntOrNull()?.takeIf { it > 0 }
        val channels = raw[3].toIntOrNull()?.takeIf { it > 0 }
        val codec = raw[4].takeIf { it.isNotBlank() }
        val tags = LinkedHashMap<String, MutableList<String>>()
        var i = 5
        while (i + 1 < raw.size) {
            val key = raw[i].uppercase(java.util.Locale.ROOT)
            val value = raw[i + 1]
            if (key.isNotEmpty() && value.isNotEmpty()) {
                tags.getOrPut(key) { mutableListOf() }.add(value)
            }
            i += 2
        }
        return ProbedMetadata(durationMs, bitrateKbps, sampleRate, channels, codec, tags)
    }

    private fun closeRawFd(fd: Int) {
        if (fd >= 0) {
            runCatching { android.os.ParcelFileDescriptor.adoptFd(fd).close() }
        }
    }

    private external fun nativeOpen(fd: Int, filenameHint: String?): Long
    private external fun nativeClose(handle: Long)
    private external fun nativeGetInfo(handle: Long): LongArray?
    private external fun nativeSeekUs(handle: Long, positionUs: Long): Boolean
    private external fun nativeReadPcm(handle: Long, outBytes: ByteArray, maxBytes: Int, outPtsUs: LongArray): Int
    private external fun nativeProbeMetadata(fd: Int, filenameHint: String?): Array<String>?
    private external fun nativeExtractCover(fd: Int, filenameHint: String?): ByteArray?
}
