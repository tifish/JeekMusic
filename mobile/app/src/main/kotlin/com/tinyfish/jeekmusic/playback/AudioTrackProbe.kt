package com.tinyfish.jeekmusic.playback

import android.content.Context
import android.media.AudioDeviceInfo
import android.media.AudioTimestamp
import android.media.AudioTrack
import android.os.SystemClock
import androidx.annotation.OptIn
import androidx.media3.common.AudioAttributes
import androidx.media3.common.util.Log as Media3Log
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.audio.AudioSink
import androidx.media3.exoplayer.audio.DefaultAudioSink
import java.lang.ref.WeakReference
import java.util.concurrent.atomic.AtomicReference

/**
 * 观测底层 [AudioTrack] 的真实状态（docs/design.md §7.2），只读不干预播放。
 *
 * 通过 [DefaultAudioSink.Builder.setAudioTrackProvider] 拿到 Media3 创建的 [AudioTrack] 弱引用，
 * 在 offload 异常（进度超前、提前换歌、播放中意外缓冲、Media3 时间戳告警）时，把音频路由、
 * `getPlaybackHeadPosition()` 与 `getTimestamp()` 原始读数写入 `playback-log.txt`，
 * 用来区分“Media3 误杀准确的 getTimestamp”与“HAL/DSP 本身报飞进度”。
 */
@OptIn(UnstableApi::class)
@Suppress("DEPRECATION") // AudioTrackAudioOutputProvider 为 final 且 DefaultAudioSink 会做 instanceof 检查，AudioTrackProvider 是唯一能拿到已构建 AudioTrack 又不破坏该检查的入口
class AudioTrackProbe(
    private val delegate: DefaultAudioSink.AudioTrackProvider = DefaultAudioSink.AudioTrackProvider.DEFAULT,
    private val nanoClock: () -> Long = System::nanoTime,
) : DefaultAudioSink.AudioTrackProvider {

    private data class TrackedTrack(
        val ref: WeakReference<AudioTrack>,
        val config: AudioSink.AudioTrackConfig,
    )

    private val active = AtomicReference<TrackedTrack?>()

    override fun getAudioTrack(
        audioTrackConfig: AudioSink.AudioTrackConfig,
        audioAttributes: AudioAttributes,
        audioSessionId: Int,
        context: Context?,
    ): AudioTrack {
        val track = delegate.getAudioTrack(audioTrackConfig, audioAttributes, audioSessionId, context)
        active.set(TrackedTrack(WeakReference(track), audioTrackConfig))
        return track
    }

    override fun getAudioTrackChannelConfig(channelConfig: Int): Int =
        delegate.getAudioTrackChannelConfig(channelConfig)

    /** 当前 [AudioTrack] 的路由设备简称（如 `SPEAKER`、`BT_A2DP`）。 */
    fun routedDeviceSummary(): String {
        val track = active.get()?.ref?.get() ?: return "none"
        return runCatching {
            if (track.state == AudioTrack.STATE_UNINITIALIZED) "uninitialized" else formatDevice(track.routedDevice)
        }.getOrElse { "err(${it.javaClass.simpleName})" }
    }

    /** 读取当前 [AudioTrack] 的完整诊断快照；并发释放时只返回安全降级描述，绝不抛异常。 */
    fun snapshot(): String {
        val tracked = active.get() ?: return "track=none"
        val config = tracked.config
        val track = tracked.ref.get()
            ?: return "track=gc enc=${config.encoding} sr=${config.sampleRate} offload=${config.offload} buf=${config.bufferSize}B"
        return runCatching {
            if (track.state == AudioTrack.STATE_UNINITIALIZED) {
                return@runCatching "track=uninitialized enc=${config.encoding} sr=${config.sampleRate} offload=${config.offload} buf=${config.bufferSize}B"
            }
            val sampleRate = track.sampleRate.takeIf { it > 0 } ?: config.sampleRate
            val headFrames = track.playbackHeadPosition.toLong() and 0xFFFFFFFFL
            val ts = AudioTimestamp()
            val nowNs = nanoClock()
            val hasTs = track.getTimestamp(ts)
            formatSnapshot(
                AudioTrackSnapshot(
                    device = formatDevice(track.routedDevice),
                    encoding = config.encoding,
                    sampleRate = sampleRate,
                    offload = config.offload,
                    playState = track.playState,
                    headFrames = headFrames,
                    hasTimestamp = hasTs,
                    timestampFrames = if (hasTs) ts.framePosition else -1L,
                    timestampNanoTime = if (hasTs) ts.nanoTime else -1L,
                    nowNanoTime = nowNs,
                    underrunCount = track.underrunCount,
                    configBufferBytes = config.bufferSize,
                    bufferSizeFrames = track.bufferSizeInFrames,
                    bufferCapacityFrames = track.bufferCapacityInFrames,
                ),
            )
        }.getOrElse {
            "track=err(${it.javaClass.simpleName}) enc=${config.encoding} sr=${config.sampleRate} offload=${config.offload} buf=${config.bufferSize}B"
        }
    }

    internal data class AudioTrackSnapshot(
        val device: String,
        val encoding: Int,
        val sampleRate: Int,
        val offload: Boolean,
        val playState: Int,
        val headFrames: Long,
        val hasTimestamp: Boolean,
        val timestampFrames: Long,
        val timestampNanoTime: Long,
        val nowNanoTime: Long,
        val underrunCount: Int,
        val configBufferBytes: Int,
        val bufferSizeFrames: Int,
        val bufferCapacityFrames: Int,
    )

    companion object {
        internal fun framesToMs(frames: Long, sampleRate: Int): Long =
            if (sampleRate > 0) frames * 1_000L / sampleRate else -1L

        internal fun formatPlayState(playState: Int): String = when (playState) {
            AudioTrack.PLAYSTATE_STOPPED -> "stopped"
            AudioTrack.PLAYSTATE_PAUSED -> "paused"
            AudioTrack.PLAYSTATE_PLAYING -> "playing"
            else -> playState.toString()
        }

        internal fun formatDeviceType(type: Int): String = when (type) {
            AudioDeviceInfo.TYPE_BUILTIN_SPEAKER -> "SPEAKER"
            AudioDeviceInfo.TYPE_BUILTIN_EARPIECE -> "EARPIECE"
            AudioDeviceInfo.TYPE_WIRED_HEADSET -> "WIRED_HEADSET"
            AudioDeviceInfo.TYPE_WIRED_HEADPHONES -> "WIRED_HEADPHONES"
            AudioDeviceInfo.TYPE_BLUETOOTH_A2DP -> "BT_A2DP"
            AudioDeviceInfo.TYPE_BLUETOOTH_SCO -> "BT_SCO"
            AudioDeviceInfo.TYPE_BLE_HEADSET -> "BLE_HEADSET"
            AudioDeviceInfo.TYPE_BLE_SPEAKER -> "BLE_SPEAKER"
            AudioDeviceInfo.TYPE_BLE_BROADCAST -> "BLE_BROADCAST"
            AudioDeviceInfo.TYPE_USB_DEVICE -> "USB_DEVICE"
            AudioDeviceInfo.TYPE_USB_HEADSET -> "USB_HEADSET"
            AudioDeviceInfo.TYPE_HDMI -> "HDMI"
            AudioDeviceInfo.TYPE_LINE_ANALOG -> "LINE_ANALOG"
            AudioDeviceInfo.TYPE_LINE_DIGITAL -> "LINE_DIGITAL"
            else -> "TYPE_$type"
        }

        private fun formatDevice(device: AudioDeviceInfo?): String =
            if (device == null) "none" else formatDeviceType(device.type)

        internal fun formatSnapshot(s: AudioTrackSnapshot): String {
            val headMs = framesToMs(s.headFrames, s.sampleRate)
            val tsSummary = if (s.hasTimestamp) {
                val tsMs = framesToMs(s.timestampFrames, s.sampleRate)
                val ageMs = (s.nowNanoTime - s.timestampNanoTime) / 1_000_000L
                val estMs = if (tsMs >= 0) tsMs + ageMs else -1L
                "ts=${tsMs}ms(frame=${s.timestampFrames},age=${ageMs}ms,est=${estMs}ms)"
            } else {
                "ts=none"
            }
            return "dev=${s.device} enc=${s.encoding} sr=${s.sampleRate} offload=${s.offload} " +
                "play=${formatPlayState(s.playState)} head=${headMs}ms(${s.headFrames}) $tsSummary " +
                "underrun=${s.underrunCount} buf=${s.configBufferBytes}B(${s.bufferSizeFrames}/${s.bufferCapacityFrames}f)"
        }
    }
}

/**
 * 镜像 Media3 音频输出层的告警（如 `Spurious audio timestamp (frame position mismatch)`）到 `playback-log.txt`。
 * 所有日志照常转发给默认 Logger，只在命中音频时间戳/延迟告警时节流追加一条带 [AudioTrackProbe] 快照的记录。
 */
@OptIn(UnstableApi::class)
internal class Media3AudioLogBridge(
    private val delegate: Media3Log.Logger = Media3Log.Logger.DEFAULT,
    private val snapshotProvider: () -> String,
    private val onRecord: (String) -> Unit,
    private val clockMs: () -> Long = SystemClock::elapsedRealtime,
    private val throttleMs: Long = DEFAULT_THROTTLE_MS,
) : Media3Log.Logger {

    private val lastRecordedAt = HashMap<String, Long>()

    override fun d(tag: String, message: String, throwable: Throwable?) = delegate.d(tag, message, throwable)

    override fun i(tag: String, message: String, throwable: Throwable?) = delegate.i(tag, message, throwable)

    override fun w(tag: String, message: String, throwable: Throwable?) {
        delegate.w(tag, message, throwable)
        maybeRecord(tag, message, throwable)
    }

    override fun e(tag: String, message: String, throwable: Throwable?) {
        delegate.e(tag, message, throwable)
        maybeRecord(tag, message, throwable)
    }

    private fun maybeRecord(tag: String, message: String, throwable: Throwable?) {
        if (!shouldRecord(tag, message)) return
        val key = throttleKey(tag, message)
        val now = clockMs()
        val allowed = synchronized(lastRecordedAt) {
            val prev = lastRecordedAt[key]
            if (prev == null || now - prev >= throttleMs) {
                lastRecordedAt[key] = now
                true
            } else {
                false
            }
        }
        if (!allowed) return
        val errSuffix = throwable?.let { " (${it.javaClass.simpleName}: ${it.message})" }.orEmpty()
        onRecord("media3 $tag: $message$errSuffix | ${snapshotProvider()}")
    }

    companion object {
        private const val DEFAULT_THROTTLE_MS = 5_000L

        private val AUDIO_TAGS = setOf(
            "AudioTrackAudioOutput",
            "DefaultAudioSink",
            "AudioTrackPositionTracker",
        )

        private val lock = Any()
        private var activeBridge: Media3AudioLogBridge? = null

        internal fun shouldRecord(tag: String, message: String): Boolean =
            tag in AUDIO_TAGS ||
                message.contains("Spurious audio timestamp", ignoreCase = true) ||
                message.contains("audio latency", ignoreCase = true)

        internal fun throttleKey(tag: String, message: String): String =
            "$tag:${message.substringBefore(':')}"

        fun install(probe: AudioTrackProbe, log: PlaybackLog): Media3AudioLogBridge =
            synchronized(lock) {
                val bridge = Media3AudioLogBridge(
                    delegate = Media3Log.Logger.DEFAULT,
                    snapshotProvider = probe::snapshot,
                    onRecord = log::add,
                )
                activeBridge = bridge
                Media3Log.setLogger(bridge)
                bridge
            }

        fun uninstall(bridge: Media3AudioLogBridge?) =
            synchronized(lock) {
                if (bridge != null && activeBridge === bridge) {
                    activeBridge = null
                    Media3Log.setLogger(Media3Log.Logger.DEFAULT)
                }
            }
    }
}
