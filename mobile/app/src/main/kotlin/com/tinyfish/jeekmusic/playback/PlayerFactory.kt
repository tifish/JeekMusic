package com.tinyfish.jeekmusic.playback

import android.content.Context
import androidx.annotation.OptIn
import androidx.media3.common.AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.DefaultLoadControl
import androidx.media3.exoplayer.DefaultRenderersFactory
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.audio.AudioSink
import androidx.media3.exoplayer.audio.DefaultAudioSink
import com.tinyfish.jeekmusic.data.scanner.AudioUriResolver
import dagger.hilt.android.qualifiers.ApplicationContext
import javax.inject.Inject

/**
 * 按"不做任何有损处理"的原则配置播放器（docs/design.md §7.1）：
 * - 浮点输出：高位深音源不截断到 16-bit，同时旁路 ExoPlayer 的音频处理链
 * - 不改变速度、音调，不跳过静音，不挂任何 AudioProcessor
 * - 对 Media3 无内置解封装/解码器的格式（APE / WavPack / TAK / WMA / AIFF / Musepack / ALAC）路由到 FFmpeg 软解输出无损 PCM
 */
class PlayerFactory @Inject constructor(
    @param:ApplicationContext private val context: Context,
    private val uriResolver: AudioUriResolver,
) {
    @OptIn(UnstableApi::class)
    @Suppress("DEPRECATION") // 见 AudioTrackProbe 类注释
    fun create(audioTrackProbe: AudioTrackProbe? = null): ExoPlayer {
        val renderersFactory = object : DefaultRenderersFactory(context) {
            override fun buildAudioSink(
                context: Context,
                enableFloatOutput: Boolean,
                enableAudioTrackPlaybackParams: Boolean,
            ): AudioSink = DefaultAudioSink.Builder(context)
                .setEnableFloatOutput(enableFloatOutput)
                .setEnableAudioOutputPlaybackParameters(enableAudioTrackPlaybackParams)
                .apply { if (audioTrackProbe != null) setAudioTrackProvider(audioTrackProbe) }
                .build()
        }.setEnableAudioFloatOutput(true)

        val audioAttributes = AudioAttributes.Builder()
            .setUsage(C.USAGE_MEDIA)
            .setContentType(C.AUDIO_CONTENT_TYPE_MUSIC)
            .build()

        return ExoPlayer.Builder(context, renderersFactory)
            .setLoadControl(createAudioLoadControl())
            .setMediaSourceFactory(JeekMediaSourceFactory(context, uriResolver))
            .setAudioAttributes(audioAttributes, /* handleAudioFocus = */ true)
            .setHandleAudioBecomingNoisy(true)
            .setWakeMode(C.WAKE_MODE_LOCAL)
            .setSkipSilenceEnabled(false)
            .build()
    }

    internal companion object {
        const val MIN_BUFFER_MS = 5_000
        const val MAX_BUFFER_MS = 15_000
        const val BUFFER_FOR_PLAYBACK_MS = 1_000
        const val BUFFER_FOR_PLAYBACK_AFTER_REBUFFER_MS = 2_000
        const val TARGET_BUFFER_BYTES = 6 * 1024 * 1024

        /** 面向本地纯音频的缓冲控制，收紧默认视频向 50s / 131MB 内存占用。 */
        @OptIn(UnstableApi::class)
        fun createAudioLoadControl(): DefaultLoadControl =
            DefaultLoadControl.Builder()
                .setBufferDurationsMs(
                    MIN_BUFFER_MS,
                    MAX_BUFFER_MS,
                    BUFFER_FOR_PLAYBACK_MS,
                    BUFFER_FOR_PLAYBACK_AFTER_REBUFFER_MS,
                )
                .setTargetBufferBytes(TARGET_BUFFER_BYTES)
                .setPrioritizeTimeOverSizeThresholds(false)
                .build()
    }
}
