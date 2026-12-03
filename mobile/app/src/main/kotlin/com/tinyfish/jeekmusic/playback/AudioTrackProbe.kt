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
import java.util.concurrent.atomic.AtomicLong
import java.util.concurrent.atomic.AtomicReference

/**
 * 观测底层 [AudioTrack] 的真实状态（docs/design.md §7.2），只读不干预播放。
 *
 * 通过 [DefaultAudioSink.Builder.setAudioTrackProvider] 拿到 Media3 创建的 [AudioTrack] 弱引用，
 * 既用于在 offload 异常时把音频路由、`getPlaybackHeadPosition()` 与 `getTimestamp()` 原始读数写入
 * `playback-log.txt`，也供 [PlaybackDiagnostics] 及时发现 offload 停流或播放头归零。
 */
@OptIn(UnstableApi::class)
@Suppress("DEPRECATION") // AudioTrackAudioOutputProvider 为 final 且 DefaultAudioSink 会做 instanceof 检查，AudioTrackProvider 是唯一能拿到已构建 AudioTrack 又不破坏该检查的入口
class AudioTrackProbe(
    private val delegate: DefaultAudioSink.AudioTrackProvider = DefaultAudioSink.AudioTrackProvider.DEFAULT,
    private val nanoClock: () -> Long = System::nanoTime,
) : DefaultAudioSink.AudioTrackProvider {

    private data class TrackedTrack(
        val id: Long,
        val ref: WeakReference<AudioTrack>,
        val config: AudioSink.AudioTrackConfig,
    )

    internal data class TrackProgress(
        val trackId: Long,
        val offload: Boolean,
        val playState: Int,
        val headFrames: Long,
        val hasTimestamp: Boolean,
        val timestampFrames: Long,
        val sampleRate: Int,
    )

    private val nextTrackId = AtomicLong(0L)
    private val active = AtomicReference<TrackedTrack?>()

    override fun getAudioTrack(
        audioTrackConfig: AudioSink.AudioTrackConfig,
        audioAttributes: AudioAttributes,
        audioSessionId: Int,
        context: Context?,
    ): AudioTrack {
        val track = delegate.getAudioTrack(audioTrackConfig, audioAttributes, audioSessionId, context)
        active.set(TrackedTrack(nextTrackId.incrementAndGet(), WeakReference(track), audioTrackConfig))
        return track
    }

    override fun getAudioTrackChannelConfig(channelConfig: Int): Int =
        delegate.getAudioTrackChannelConfig(channelConfig)

    fun activeTrackId(): Long = active.get()?.id ?: -1L

    fun activeSampleRate(): Int {
        val tracked = active.get() ?: return 0
        val track = tracked.ref.get() ?: return tracked.config.sampleRate
        return runCatching {
            if (track.state == AudioTrack.STATE_UNINITIALIZED) tracked.config.sampleRate
            else track.sampleRate.takeIf { it > 0 } ?: tracked.config.sampleRate
        }.getOrDefault(tracked.config.sampleRate)
    }

    /** 轻量采样当前 [AudioTrack] 的播放头和时间戳帧位，供每秒巡检判断停流/归零。 */
    internal fun sample(): TrackProgress? {
        val tracked = active.get() ?: return null
        val track = tracked.ref.get() ?: return null
        return runCatching {
            if (track.state == AudioTrack.STATE_UNINITIALIZED) return@runCatching null
            val sampleRate = track.sampleRate.takeIf { it > 0 } ?: tracked.config.sampleRate
            val headFrames = track.playbackHeadPosition.toLong() and 0xFFFFFFFFL
            val ts = AudioTimestamp()
            val hasTs = track.getTimestamp(ts)
            TrackProgress(
                trackId = tracked.id,
                offload = tracked.config.offload,
                playState = track.playState,
                headFrames = headFrames,
                hasTimestamp = hasTs,
                timestampFrames = if (hasTs) ts.framePosition else -1L,
                sampleRate = sampleRate,
            )
        }.getOrNull()
    }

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
 * 镜像 Media3 音频输出层的告警（如 `Spurious audio timestamp (frame position mismatch)`）到 `playback-log.txt`，
 * 并在识别到 `AudioTrackPositionTracker` 32 位播放头回绕误判（`playbackPositionUs` 凭空跳增 $2^{32}$ 帧）时
 * 立即触发 [onWraparoundDetected] 以便重建被污染的 `AudioTrack`。
 */
@OptIn(UnstableApi::class)
internal class Media3AudioLogBridge(
    private val delegate: Media3Log.Logger = Media3Log.Logger.DEFAULT,
    private val snapshotProvider: () -> String,
    private val sampleRateProvider: () -> Int = { 0 },
    private val onRecord: (String) -> Unit,
    private val onWraparoundDetected: ((String) -> Unit)? = null,
    private val clockMs: () -> Long = SystemClock::elapsedRealtime,
    private val throttleMs: Long = DEFAULT_THROTTLE_MS,
) : Media3Log.Logger {

    internal data class FramePositionMismatch(
        val timestampPositionFrames: Long,
        val timestampSystemTimeUs: Long,
        val systemTimeUs: Long,
        val playbackPositionUs: Long,
        val writtenFrames: Long,
    )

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
        if (allowed) {
            val errSuffix = throwable?.let { " (${it.javaClass.simpleName}: ${it.message})" }.orEmpty()
            onRecord("media3 $tag: $message$errSuffix | ${snapshotProvider()}")
        }
        if (onWraparoundDetected != null && isWraparoundMismatch(message, sampleRateProvider())) {
            onWraparoundDetected.invoke(message)
        }
    }

    companion object {
        private const val DEFAULT_THROTTLE_MS = 5_000L
        private const val FRAME_MISMATCH_PREFIX = "Spurious audio timestamp (frame position mismatch):"
        /** 单条 AudioTrack 的播放位置不可能比已写入总帧数多出 1 小时以上；出现即 32 位回绕误判。 */
        private const val WRAPAROUND_EXCESS_US = 3_600_000_000L
        /** 即使采样率未知，2^32 帧在 192 kHz 下也超过 22,369 秒（约 6.2 小时）。 */
        private const val WRAPAROUND_MIN_POSITION_US = 20_000_000_000L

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

        internal fun parseFramePositionMismatch(message: String): FramePositionMismatch? {
            val idx = message.indexOf(FRAME_MISMATCH_PREFIX)
            if (idx < 0) return null
            val parts = message.substring(idx + FRAME_MISMATCH_PREFIX.length)
                .split(',')
                .map { it.trim().toLongOrNull() ?: return null }
            if (parts.size < 5) return null
            return FramePositionMismatch(
                timestampPositionFrames = parts[0],
                timestampSystemTimeUs = parts[1],
                systemTimeUs = parts[2],
                playbackPositionUs = parts[3],
                writtenFrames = parts[4],
            )
        }

        internal fun isWraparoundMismatch(message: String, sampleRate: Int): Boolean {
            val parsed = parseFramePositionMismatch(message) ?: return false
            if (parsed.playbackPositionUs >= WRAPAROUND_MIN_POSITION_US) return true
            if (sampleRate <= 0 || parsed.writtenFrames < 0) return false
            val writtenUs = parsed.writtenFrames * 1_000_000L / sampleRate
            return parsed.playbackPositionUs - writtenUs > WRAPAROUND_EXCESS_US
        }

        fun install(
            probe: AudioTrackProbe,
            log: PlaybackLog,
            onWraparoundDetected: ((String) -> Unit)? = null,
        ): Media3AudioLogBridge =
            synchronized(lock) {
                val bridge = Media3AudioLogBridge(
                    delegate = Media3Log.Logger.DEFAULT,
                    snapshotProvider = probe::snapshot,
                    sampleRateProvider = probe::activeSampleRate,
                    onRecord = log::add,
                    onWraparoundDetected = onWraparoundDetected,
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
