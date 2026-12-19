package com.tinyfish.jeekmusic.playback

import android.content.Context
import androidx.annotation.OptIn
import androidx.media3.common.AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.util.UnstableApi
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
            .setMediaSourceFactory(JeekMediaSourceFactory(context, uriResolver))
            .setAudioAttributes(audioAttributes, /* handleAudioFocus = */ true)
            .setHandleAudioBecomingNoisy(true)
            .setWakeMode(C.WAKE_MODE_LOCAL)
            .setSkipSilenceEnabled(false)
            .build()
    }
}
