package com.tinyfish.jeekmusic.playback

import android.content.Context
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.drm.DrmSessionManagerProvider
import androidx.media3.exoplayer.source.ClippingMediaSource
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory
import androidx.media3.exoplayer.source.MediaSource
import androidx.media3.exoplayer.upstream.LoadErrorHandlingPolicy
import com.tinyfish.jeekmusic.data.scanner.AudioUriResolver
import com.tinyfish.jeekmusic.data.scanner.SupportedFormats

/**
 * 路由播放器数据源：
 * - Media3 原生容器/编码（mp3/flac/m4a-aac/ogg/opus/wav/aac/mka/amr）继续走 [DefaultMediaSourceFactory]（保留硬件 offload）
 * - FFmpeg 托管格式（ape/wv/tak/wma/aif/aiff/mpc 以及 ALAC m4a）走 [FfmpegMediaSource]，并同样支持 [ClippingMediaSource]（CUE 拆轨）
 */
@UnstableApi
class JeekMediaSourceFactory(
    private val context: Context,
    private val uriResolver: AudioUriResolver? = null,
) : MediaSource.Factory {

    private val defaultFactory = DefaultMediaSourceFactory(context)

    override fun setDrmSessionManagerProvider(drmSessionManagerProvider: DrmSessionManagerProvider): MediaSource.Factory {
        defaultFactory.setDrmSessionManagerProvider(drmSessionManagerProvider)
        return this
    }

    override fun setLoadErrorHandlingPolicy(loadErrorHandlingPolicy: LoadErrorHandlingPolicy): MediaSource.Factory {
        defaultFactory.setLoadErrorHandlingPolicy(loadErrorHandlingPolicy)
        return this
    }

    override fun getSupportedTypes(): IntArray = defaultFactory.supportedTypes

    override fun createMediaSource(mediaItem: MediaItem): MediaSource {
        val fileName = fileNameOf(mediaItem)
        val mimeType = mediaItem.localConfiguration?.mimeType
            ?: mediaItem.mediaMetadata.extras?.getString(MediaItemMapper.EXTRA_MIME_TYPE)
        val useFfmpeg = shouldUseFfmpeg(fileName, mimeType)
        if (!useFfmpeg || !NativeFfmpegAudio.isAvailable()) {
            return defaultFactory.createMediaSource(mediaItem)
        }

        val base: MediaSource = FfmpegMediaSource(context, mediaItem, fileName, uriResolver)
        val clip = mediaItem.clippingConfiguration
        if (clip == MediaItem.ClippingConfiguration.UNSET ||
            (clip.startPositionUs == 0L && clip.endPositionUs == C.TIME_END_OF_SOURCE && !clip.relativeToDefaultPosition)
        ) {
            return base
        }
        return ClippingMediaSource.Builder(base)
            .setStartPositionUs(clip.startPositionUs)
            .setEndPositionUs(clip.endPositionUs)
            .setEnableInitialDiscontinuity(!clip.startsAtKeyFrame)
            .setAllowDynamicClippingUpdates(clip.relativeToLiveWindow)
            .setRelativeToDefaultPosition(clip.relativeToDefaultPosition)
            .build()
    }

    private fun shouldUseFfmpeg(fileName: String?, mimeType: String?): Boolean =
        SupportedFormats.requiresFfmpeg(fileName, mimeType)

    companion object {
        fun fileNameOf(mediaItem: MediaItem): String? {
            mediaItem.mediaMetadata.extras?.getString(MediaItemMapper.EXTRA_FILE_NAME)
                ?.takeIf { it.isNotBlank() }
                ?.let { return it }
            val uri = mediaItem.localConfiguration?.uri ?: return null
            val segment = uri.lastPathSegment ?: return null
            return segment.substringAfterLast('/').takeIf { '.' in it }
        }
    }
}
