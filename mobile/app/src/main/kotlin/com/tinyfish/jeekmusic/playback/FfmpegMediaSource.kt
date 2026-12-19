package com.tinyfish.jeekmusic.playback

import android.content.Context
import android.net.Uri
import android.os.ParcelFileDescriptor
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MediaItem
import androidx.media3.common.MimeTypes
import androidx.media3.common.TrackGroup
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.TransferListener
import androidx.media3.decoder.DecoderInputBuffer
import androidx.media3.exoplayer.FormatHolder
import androidx.media3.exoplayer.LoadingInfo
import androidx.media3.exoplayer.SeekParameters
import androidx.media3.exoplayer.source.BaseMediaSource
import androidx.media3.exoplayer.source.MediaPeriod
import androidx.media3.exoplayer.source.MediaSource
import androidx.media3.exoplayer.source.SampleStream
import androidx.media3.exoplayer.source.SinglePeriodTimeline
import androidx.media3.exoplayer.source.TrackGroupArray
import androidx.media3.exoplayer.trackselection.ExoTrackSelection
import androidx.media3.exoplayer.upstream.Allocator
import com.tinyfish.jeekmusic.data.scanner.AudioUriResolver
import java.io.File
import java.io.IOException

/**
 * Media3 [BaseMediaSource] backed by [NativeFfmpegAudio] (libavformat + libavcodec).
 * Emits raw lossless PCM ([MimeTypes.AUDIO_RAW], 16-bit or 32-bit float) directly into Media3's
 * AudioSink so container demuxing, decoding, sample-accurate seeking, and ClippingMediaSource (CUE)
 * all work cleanly for APE / WavPack / TAK / WMA / AIFF / Musepack / ALAC.
 */
@UnstableApi
internal class FfmpegMediaSource(
    private val context: Context,
    private val mediaItem: MediaItem,
    private val filenameHint: String?,
    private val uriResolver: AudioUriResolver? = null,
) : BaseMediaSource() {

    private var currentDurationUs: Long =
        mediaItem.mediaMetadata.durationMs?.takeIf { it > 0L }?.times(1000L) ?: C.TIME_UNSET

    override fun getMediaItem(): MediaItem = mediaItem

    override fun prepareSourceInternal(mediaTransferListener: TransferListener?) {
        publishTimeline(currentDurationUs)
    }

    override fun maybeThrowSourceInfoRefreshError() = Unit

    override fun createPeriod(
        id: MediaSource.MediaPeriodId,
        allocator: Allocator,
        startPositionUs: Long,
    ): MediaPeriod {
        val uri = checkNotNull(mediaItem.localConfiguration?.uri) { "Missing URI in MediaItem" }
        return FfmpegMediaPeriod(
            context = context,
            uri = uri,
            filenameHint = filenameHint,
            uriResolver = uriResolver,
            onDurationKnown = { durationUs ->
                if (durationUs > 0L && durationUs != currentDurationUs) {
                    currentDurationUs = durationUs
                    publishTimeline(durationUs)
                }
            },
        )
    }

    override fun releasePeriod(mediaPeriod: MediaPeriod) {
        (mediaPeriod as? FfmpegMediaPeriod)?.release()
    }

    override fun releaseSourceInternal() = Unit

    private fun publishTimeline(durationUs: Long) {
        val timeline = SinglePeriodTimeline(
            /* durationUs = */ durationUs,
            /* isSeekable = */ true,
            /* isDynamic = */ false,
            /* useLiveConfiguration = */ false,
            /* manifest = */ null,
            /* mediaItem = */ mediaItem,
        )
        refreshSourceInfo(timeline)
    }
}

@UnstableApi
private class FfmpegMediaPeriod(
    private val context: Context,
    private val uri: Uri,
    private val filenameHint: String?,
    private val uriResolver: AudioUriResolver?,
    private val onDurationKnown: (Long) -> Unit,
) : MediaPeriod {

    private var session: NativeFfmpegAudio.DecoderSession? = null
    private var audioFormat: Format? = null
    private var trackGroups: TrackGroupArray = TrackGroupArray.EMPTY
    private var prepareError: IOException? = null
    private var sampleStream: FfmpegSampleStream? = null
    private var currentPositionUs: Long = 0L

    override fun prepare(callback: MediaPeriod.Callback, positionUs: Long) {
        currentPositionUs = positionUs.coerceAtLeast(0L)
        try {
            val pfd = openDescriptor()
                ?: throw IOException("Cannot open audio URI for FFmpeg: $uri")
            val opened = pfd.use { descriptor ->
                NativeFfmpegAudio.open(descriptor.dup().detachFd(), filenameHint)
            } ?: throw IOException("FFmpeg failed to open audio stream: ${filenameHint ?: uri}")

            val info = opened.info()
            if (info == null || info.sampleRate <= 0 || info.channelCount <= 0) {
                opened.close()
                throw IOException("FFmpeg returned invalid audio stream info: ${filenameHint ?: uri}")
            }

            if (currentPositionUs > 0L) {
                opened.seekUs(currentPositionUs)
            }

            val format = Format.Builder()
                .setId("0")
                .setSampleMimeType(MimeTypes.AUDIO_RAW)
                .setSampleRate(info.sampleRate)
                .setChannelCount(info.channelCount)
                .setPcmEncoding(info.pcmEncoding)
                .apply {
                    if (info.bitrateBps in 1L..Int.MAX_VALUE.toLong()) {
                        setAverageBitrate(info.bitrateBps.toInt())
                    }
                }
                .build()

            session = opened
            audioFormat = format
            trackGroups = TrackGroupArray(TrackGroup(format))
            if (info.durationUs > 0L) {
                onDurationKnown(info.durationUs)
            }
            callback.onPrepared(this)
        } catch (e: IOException) {
            prepareError = e
            callback.onPrepared(this)
        } catch (e: Throwable) {
            prepareError = IOException("FFmpeg prepare error: ${e.message}", e)
            callback.onPrepared(this)
        }
    }

    override fun maybeThrowPrepareError() {
        prepareError?.let { throw it }
    }

    override fun getTrackGroups(): TrackGroupArray = trackGroups

    override fun selectTracks(
        selections: Array<out ExoTrackSelection?>,
        mayRetainStreamFlags: BooleanArray,
        streams: Array<SampleStream?>,
        streamResetFlags: BooleanArray,
        positionUs: Long,
    ): Long {
        val activeSession = session
        val format = audioFormat
        for (i in selections.indices) {
            if (streams[i] != null && (selections[i] == null || !mayRetainStreamFlags[i])) {
                streams[i] = null
                sampleStream = null
            }
            if (streams[i] == null && selections[i] != null && activeSession != null && format != null) {
                if (positionUs != currentPositionUs) {
                    activeSession.seekUs(positionUs.coerceAtLeast(0L))
                    currentPositionUs = positionUs.coerceAtLeast(0L)
                }
                val created = FfmpegSampleStream(activeSession, format)
                sampleStream = created
                streams[i] = created
                streamResetFlags[i] = true
            }
        }
        return positionUs
    }

    override fun discardBuffer(positionUs: Long, toKeyframe: Boolean) = Unit

    override fun readDiscontinuity(): Long = C.TIME_UNSET

    override fun seekToUs(positionUs: Long): Long {
        val clamped = positionUs.coerceAtLeast(0L)
        currentPositionUs = clamped
        session?.seekUs(clamped)
        sampleStream?.resetAfterSeek()
        return clamped
    }

    override fun getAdjustedSeekPositionUs(positionUs: Long, seekParameters: SeekParameters): Long =
        positionUs.coerceAtLeast(0L)

    override fun getBufferedPositionUs(): Long =
        if (sampleStream?.isEnded == true) C.TIME_END_OF_SOURCE else C.TIME_UNSET

    override fun getNextLoadPositionUs(): Long = getBufferedPositionUs()

    override fun continueLoading(loadingInfo: LoadingInfo): Boolean = false

    override fun isLoading(): Boolean = false

    override fun reevaluateBuffer(positionUs: Long) = Unit

    fun release() {
        sampleStream = null
        session?.close()
        session = null
    }

    private fun openDescriptor(): ParcelFileDescriptor? {
        uriResolver?.openFileDescriptor(uri)?.let { return it }
        if (uri.scheme == "file") {
            val path = uri.path ?: return null
            return runCatching { ParcelFileDescriptor.open(File(path), ParcelFileDescriptor.MODE_READ_ONLY) }.getOrNull()
        }
        return runCatching { context.contentResolver.openFileDescriptor(uri, "r") }.getOrNull()
    }
}

@UnstableApi
private class FfmpegSampleStream(
    private val session: NativeFfmpegAudio.DecoderSession,
    private val format: Format,
) : SampleStream {

    private var formatSent = false
    private var streamError: IOException? = null
    var isEnded: Boolean = false
        private set

    // 2048 frames * up to 8 channels * 4 bytes/sample = 64 KiB
    private val scratch = ByteArray(64 * 1024)
    private val ptsOut = LongArray(1)

    fun resetAfterSeek() {
        isEnded = false
        streamError = null
    }

    override fun isReady(): Boolean = true

    override fun maybeThrowError() {
        streamError?.let { throw it }
    }

    override fun readData(
        formatHolder: FormatHolder,
        buffer: DecoderInputBuffer,
        readFlags: Int,
    ): Int {
        if (!formatSent || (readFlags and SampleStream.FLAG_REQUIRE_FORMAT) != 0) {
            formatHolder.format = format
            formatSent = true
            return C.RESULT_FORMAT_READ
        }
        if ((readFlags and SampleStream.FLAG_PEEK) != 0) {
            return C.RESULT_NOTHING_READ
        }
        if (isEnded) {
            buffer.addFlag(C.BUFFER_FLAG_END_OF_STREAM)
            return C.RESULT_BUFFER_READ
        }

        val bytesRead = session.readPcm(scratch, scratch.size, ptsOut)
        if (bytesRead == 0) {
            isEnded = true
            buffer.addFlag(C.BUFFER_FLAG_END_OF_STREAM)
            return C.RESULT_BUFFER_READ
        }
        if (bytesRead < 0) {
            streamError = IOException("FFmpeg audio decode failed")
            return C.RESULT_NOTHING_READ
        }

        buffer.timeUs = ptsOut[0]
        buffer.addFlag(C.BUFFER_FLAG_KEY_FRAME)
        if ((readFlags and SampleStream.FLAG_OMIT_SAMPLE_DATA) == 0) {
            buffer.ensureSpaceForWrite(bytesRead)
            buffer.data?.put(scratch, 0, bytesRead)
        }
        return C.RESULT_BUFFER_READ
    }

    override fun skipData(positionUs: Long): Int = 0
}
