package com.tinyfish.jeekmusic.playback

import android.media.AudioTrack
import android.os.SystemClock
import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.Player
import androidx.media3.common.Timeline
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.analytics.AnalyticsListener
import androidx.media3.exoplayer.audio.AudioSink
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlin.math.abs

/**
 * 发现并恢复低功耗播放（offload）异常（需求 P-14，docs/design.md §7.2）。
 *
 * 真机（如 vivo X200 Ultra + 蓝牙 LDAC）上 offload 存在两类问题：
 * 1. **停流 / 播放头归零 + Media3 32 位回绕误判**：蓝牙 A2DP offload 起播后可能停流并把播放头归零，
 *    Media3 的 `AudioTimestampPoller` 处于 10 秒慢轮询不会立刻察觉，到期后再把 `>0 -> 0` 误判成
 *    $2^{32}$ 帧回绕（约 27 小时），永久污染当前 `AudioTrack` 并把进度钳制到已写入的几十秒压缩缓冲。
 *    这里在每秒巡检中直接观测 `AudioTrack` 的播放头与时间戳（发现 2 秒停流或回退到 0），并监听 Media3
 *    的 32 位回绕告警：首次触发通过 `seekTo` 刷新并重建干净的 offload `AudioTrack`；同曲再次异常或
 *    短时间内连续异常时，才调用 [onOffloadUnreliable] 切回普通播放并关闭低功耗。
 * 2. **进度超前 / 提前换歌**：按真实流逝时间核对实际听到的位置（[heardMs]），进度超前 [AHEAD_MS]
 *    以上退回听到的位置（每首最多一次），自动换歌提前 [AHEAD_MS] 以上记为 EARLY，并调用 [onOffloadUnreliable]。
 */
@OptIn(UnstableApi::class)
class PlaybackDiagnostics(
    private val player: ExoPlayer,
    private val log: PlaybackLog,
    private val scope: CoroutineScope,
    private val audioTrackProbe: AudioTrackProbe? = null,
    private val onOffloadUnreliable: () -> Unit,
) : Player.Listener, AnalyticsListener {

    /**
     * 当前的音频输出是否是 offload。来自 [AnalyticsListener.onAudioTrackInitialized]；
     * `ExoPlayer.AudioOffloadListener.onOffloadedPlayback` 不会通过 `addAudioOffloadListener` 回调，不能用。
     */
    var offloaded = false
        private set

    private var anchorPositionMs = 0L
    private var playedMs = 0L
    private var playingSince = -1L
    private var rewoundThisItem = false
    private var checkJob: Job? = null
    private var media3LogBridge: Media3AudioLogBridge? = null
    private var lastAudioTrackKey: String? = null
    private val offloadHealth = OffloadHealthTracker()
    private val window = Timeline.Window()

    fun start() {
        player.addListener(this)
        player.addAnalyticsListener(this)
        media3LogBridge = audioTrackProbe?.let { probe ->
            Media3AudioLogBridge.install(probe, log) {
                scope.launch { onWraparoundDetected() }
            }
        }
        reanchor(player.currentPosition)
    }

    fun stop() {
        checkJob?.cancel()
        Media3AudioLogBridge.uninstall(media3LogBridge)
        media3LogBridge = null
        player.removeListener(this)
        player.removeAnalyticsListener(this)
    }

    override fun onAudioTrackInitialized(eventTime: AnalyticsListener.EventTime, audioTrackConfig: AudioSink.AudioTrackConfig) {
        val dev = audioTrackProbe?.routedDeviceSummary()
        val key = "${audioTrackConfig.offload}:${audioTrackConfig.encoding}:${audioTrackConfig.sampleRate}:${audioTrackConfig.bufferSize}:${dev ?: ""}"
        val changedOffload = offloaded != audioTrackConfig.offload
        offloaded = audioTrackConfig.offload
        if (!changedOffload && (!offloaded || key == lastAudioTrackKey)) return
        lastAudioTrackKey = key
        val extra = buildString {
            append(", buf ").append(audioTrackConfig.bufferSize).append('B')
            if (dev != null) append(", dev ").append(dev)
        }
        log.add("offload ${if (offloaded) "on" else "off"}: ${title()} (encoding ${audioTrackConfig.encoding}, ${audioTrackConfig.sampleRate} Hz$extra)")
    }

    override fun onIsPlayingChanged(isPlaying: Boolean) {
        val bufferingOffloadDetail = if (!isPlaying && offloaded && player.playbackState == Player.STATE_BUFFERING && player.playWhenReady) {
            audioTrackProbe?.snapshot()?.let { " | $it" }.orEmpty()
        } else {
            ""
        }
        log.add(
            "${if (isPlaying) "playing" else "stopped"} at ${player.currentPosition / 1000}s: ${title()}" +
                (if (isPlaying) "" else " (state ${player.playbackState}, playWhenReady ${player.playWhenReady}, suppressed ${player.playbackSuppressionReason})") +
                bufferingOffloadDetail,
        )
        val now = SystemClock.elapsedRealtime()
        checkJob?.cancel()
        offloadHealth.resetTrackState()
        if (isPlaying) {
            playingSince = now
            checkJob = scope.launch {
                while (isActive) {
                    delay(CHECK_INTERVAL_MS)
                    checkAhead()
                    checkOffloadHealth()
                }
            }
        } else if (playingSince >= 0) {
            playedMs += now - playingSince
            playingSince = -1
        }
    }

    override fun onPositionDiscontinuity(oldPosition: Player.PositionInfo, newPosition: Player.PositionInfo, reason: Int) {
        if (reason == Player.DISCONTINUITY_REASON_AUTO_TRANSITION) {
            checkEnded(oldPosition)
        } else {
            log.add("jump (reason $reason): ${oldPosition.mediaItem?.mediaMetadata?.title ?: "?"} ${oldPosition.positionMs / 1000}s -> ${newPosition.mediaItem?.mediaMetadata?.title ?: "?"} ${newPosition.positionMs / 1000}s")
        }
        offloadHealth.resetTrackState()
        reanchor(newPosition.positionMs)
    }

    override fun onMediaItemTransition(mediaItem: MediaItem?, reason: Int) {
        rewoundThisItem = false
        offloadHealth.onMediaItemTransition()
        // 换了队列（比如启动时恢复到上次的位置）：不一定有位置跳变的回调，按现在的位置重新开始计
        if (reason == Player.MEDIA_ITEM_TRANSITION_REASON_PLAYLIST_CHANGED) {
            log.add("queue changed at ${player.currentPosition / 1000}s: ${title()}")
            reanchor(player.currentPosition)
        }
    }

    /** 从这首开始（或上次拖动）起实际听到的位置。 */
    private fun heardMs(): Long =
        anchorPositionMs + playedMs + (if (playingSince >= 0) SystemClock.elapsedRealtime() - playingSince else 0)

    /** 播放中：进度超前于听到的位置，说明有一段数据被取走了却没放出来。 */
    private fun checkAhead() {
        val position = player.currentPosition
        val heard = heardMs()
        val ahead = position - heard
        // 进度落后于真实时间（开始出声的延迟、卡顿）是正常的：听到的不会比进度多，以进度为准
        if (ahead < 0) {
            reanchor(position)
            return
        }
        if (ahead < AHEAD_MS) return
        val rewind = !rewoundThisItem
        val detail = audioTrackProbe?.snapshot()?.let { " | $it" }.orEmpty()
        log.add("AHEAD: ${title()} pos ${position / 1000}s, heard ${heard / 1000}s (${ahead / 1000}s ahead), offload=$offloaded${if (rewind) ", rewind" else ""}$detail")
        if (offloaded) onOffloadUnreliable()
        if (rewind) {
            rewoundThisItem = true
            player.seekTo(heard)
        } else {
            reanchor(position)
        }
    }

    /** 播放中巡检底层 offload AudioTrack：在 Media3 10 秒慢轮询之前发现停流或播放头归零。 */
    private fun checkOffloadHealth() {
        if (!offloaded || !player.isPlaying) return
        val sample = audioTrackProbe?.sample() ?: return
        val now = SystemClock.elapsedRealtime()
        val issue = offloadHealth.observe(sample, heardMs(), now) ?: return
        recoverOffload(issue.reason, issue.targetMs, sample.trackId, now)
    }

    /** Media3 触发 32 位播放头回绕误判时立即重建被污染的 AudioTrack，不等进度飙升几十秒。 */
    private fun onWraparoundDetected() {
        if (!offloaded || !player.isPlaying) return
        val now = SystemClock.elapsedRealtime()
        val trackId = audioTrackProbe?.activeTrackId() ?: -1L
        val targetMs = offloadHealth.preferredTargetMs(heardMs())
        recoverOffload("wraparound", targetMs, trackId, now)
    }

    private fun recoverOffload(reason: String, targetMs: Long, trackId: Long, nowMs: Long) {
        val action = offloadHealth.decideRecovery(trackId, nowMs)
        if (action == OffloadHealthTracker.RecoveryAction.IGNORE) return
        val currentPos = player.currentPosition
        val durationMs = currentDurationMs()
        val clampedTarget = targetMs.coerceAtLeast(0L).let { t ->
            if (durationMs != C.TIME_UNSET) t.coerceAtMost(durationMs) else t
        }
        val seekTarget = OffloadHealthTracker.safeSeekTargetMs(clampedTarget, currentPos, durationMs)
        val detail = audioTrackProbe?.snapshot()?.let { " | $it" }.orEmpty()
        val modeLabel = if (action == OffloadHealthTracker.RecoveryAction.DISABLE_OFFLOAD) "disable offload" else "recreate offload"
        log.add("OFFLOAD RECOVER ($reason): ${title()} pos ${currentPos / 1000}s -> ${clampedTarget / 1000}s ($modeLabel)$detail")
        offloadHealth.resetTrackState()
        if (action == OffloadHealthTracker.RecoveryAction.DISABLE_OFFLOAD) {
            onOffloadUnreliable()
        }
        player.seekTo(seekTarget)
    }

    private fun currentDurationMs(): Long {
        val timeline = player.currentTimeline
        val index = player.currentMediaItemIndex
        if (index !in 0 until timeline.windowCount) return C.TIME_UNSET
        return timeline.getWindow(index, window).durationMs
    }

    private fun checkEnded(old: Player.PositionInfo) {
        val timeline = player.currentTimeline
        if (old.mediaItemIndex !in 0 until timeline.windowCount) return
        val durationMs = timeline.getWindow(old.mediaItemIndex, window).durationMs
        if (durationMs == C.TIME_UNSET) return
        val heard = heardMs()
        val missing = durationMs - heard
        val name = old.mediaItem?.mediaMetadata?.title ?: "?"
        if (missing > AHEAD_MS) {
            // 播放器自己的进度（pos）也到了结尾：进度比实际出声跑得快；没到结尾：数据提前读完了
            val detail = audioTrackProbe?.snapshot()?.let { " | $it" }.orEmpty()
            log.add("EARLY next: $name heard ${heard / 1000}s of ${durationMs / 1000}s (${missing / 1000}s short), pos ${old.positionMs / 1000}s, offload=$offloaded$detail")
            if (offloaded) onOffloadUnreliable()
        } else {
            log.add("next: $name ended (${durationMs / 1000}s), offload=$offloaded")
        }
    }

    private fun reanchor(positionMs: Long) {
        anchorPositionMs = positionMs
        playedMs = 0
        playingSince = if (player.isPlaying) SystemClock.elapsedRealtime() else -1
    }

    private fun title() = player.currentMediaItem?.mediaMetadata?.title ?: "?"

    private companion object {
        /** 真实时间的误差（开始出声的延迟、计时误差）远小于这个值。 */
        const val AHEAD_MS = 4_000L

        /** 用 delay（不唤醒 CPU）：熄屏 offload 时 CPU 休眠就不检查，醒着时照常核对。 */
        const val CHECK_INTERVAL_MS = 1_000L
    }
}

/**
 * 纯状态机：监测 offload [AudioTrack] 停流、播放头回退归零，并决定是重建 offload 音轨还是升级为关闭 offload。
 */
internal class OffloadHealthTracker(
    private val stallChecksRequired: Int = DEFAULT_STALL_CHECKS,
    private val stallThresholdMs: Long = DEFAULT_STALL_THRESHOLD_MS,
    private val escalationWindowMs: Long = DEFAULT_ESCALATION_WINDOW_MS,
) {
    data class Issue(val reason: String, val targetMs: Long)

    enum class RecoveryAction { IGNORE, RECREATE_OFFLOAD, DISABLE_OFFLOAD }

    private var lastTrackId = -1L
    private var lastHeadFrames = -1L
    private var lastTsFrames = -1L
    private var lastProgressAtMs = -1L
    private var lastProgressHeardMs = -1L
    private var stalledChecks = 0

    private var recoveredThisItem = false
    private var lastRecoveredTrackId = -1L
    private var lastRecoveryAtMs = -1L

    fun resetTrackState() {
        lastTrackId = -1L
        lastHeadFrames = -1L
        lastTsFrames = -1L
        lastProgressAtMs = -1L
        lastProgressHeardMs = -1L
        stalledChecks = 0
    }

    fun onMediaItemTransition() {
        recoveredThisItem = false
        resetTrackState()
    }

    fun preferredTargetMs(fallbackHeardMs: Long): Long =
        if (stalledChecks > 0 && lastProgressHeardMs >= 0L) lastProgressHeardMs else fallbackHeardMs

    fun observe(sample: AudioTrackProbe.TrackProgress, heardMs: Long, nowMs: Long): Issue? {
        if (!sample.offload || sample.playState != AudioTrack.PLAYSTATE_PLAYING) {
            resetTrackState()
            return null
        }
        if (sample.trackId != lastTrackId) {
            lastTrackId = sample.trackId
            lastHeadFrames = sample.headFrames
            lastTsFrames = if (sample.hasTimestamp) sample.timestampFrames else -1L
            lastProgressAtMs = nowMs
            lastProgressHeardMs = heardMs
            stalledChecks = 0
            return null
        }
        // 播放中 playbackHeadPosition 从 >0 突然回退到 0：蓝牙/HAL 休眠重置，再等就会踩中 Media3 32 位回绕 Bug
        if (lastHeadFrames > 0L && sample.headFrames == 0L) {
            val target = preferredTargetMs(heardMs)
            return Issue("retrograde head ${lastHeadFrames}->0", target)
        }
        val headFrozen = sample.headFrames == lastHeadFrames
        val tsFrozen = !sample.hasTimestamp || sample.timestampFrames == lastTsFrames
        if (headFrozen && tsFrozen) {
            stalledChecks++
            if (stalledChecks >= stallChecksRequired && lastProgressAtMs >= 0L && nowMs - lastProgressAtMs >= stallThresholdMs) {
                return Issue("stalled at ${sample.headFrames}f", lastProgressHeardMs.coerceAtLeast(0L))
            }
            return null
        }
        lastHeadFrames = sample.headFrames
        if (sample.hasTimestamp) lastTsFrames = sample.timestampFrames
        lastProgressAtMs = nowMs
        lastProgressHeardMs = heardMs
        stalledChecks = 0
        return null
    }

    fun decideRecovery(trackId: Long, nowMs: Long): RecoveryAction {
        if (trackId >= 0L && trackId == lastRecoveredTrackId) return RecoveryAction.IGNORE
        val escalate = recoveredThisItem ||
            (lastRecoveryAtMs >= 0L && nowMs - lastRecoveryAtMs < escalationWindowMs)
        recoveredThisItem = true
        lastRecoveryAtMs = nowMs
        if (trackId >= 0L) lastRecoveredTrackId = trackId
        return if (escalate) RecoveryAction.DISABLE_OFFLOAD else RecoveryAction.RECREATE_OFFLOAD
    }

    companion object {
        private const val DEFAULT_STALL_CHECKS = 2
        private const val DEFAULT_STALL_THRESHOLD_MS = 2_000L
        private const val DEFAULT_ESCALATION_WINDOW_MS = 60_000L
        /** ExoPlayerImplInternal.seekToInternal 在目标与当前位置毫秒相等时会跳过 flush，留出足够跨过 MP3 帧边界的偏移。 */
        private const val MIN_SEEK_DELTA_MS = 100L

        internal fun safeSeekTargetMs(targetMs: Long, currentPositionMs: Long, durationMs: Long = C.TIME_UNSET): Long {
            val base = targetMs.coerceAtLeast(0L)
            if (abs(base - currentPositionMs) >= MIN_SEEK_DELTA_MS) return base
            if (base >= MIN_SEEK_DELTA_MS) return base - MIN_SEEK_DELTA_MS
            val forward = base + MIN_SEEK_DELTA_MS
            return if (durationMs != C.TIME_UNSET && durationMs > 0L) forward.coerceAtMost(durationMs - 1L).coerceAtLeast(0L) else forward
        }
    }
}
