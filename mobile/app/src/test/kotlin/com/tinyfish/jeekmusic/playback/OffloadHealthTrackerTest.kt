package com.tinyfish.jeekmusic.playback

import android.media.AudioTrack
import androidx.media3.common.C
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class OffloadHealthTrackerTest {

    private fun progress(
        trackId: Long = 1L,
        offload: Boolean = true,
        playState: Int = AudioTrack.PLAYSTATE_PLAYING,
        headFrames: Long,
        tsFrames: Long = headFrames,
        hasTimestamp: Boolean = true,
    ) = AudioTrackProbe.TrackProgress(
        trackId = trackId,
        offload = offload,
        playState = playState,
        headFrames = headFrames,
        hasTimestamp = hasTimestamp,
        timestampFrames = tsFrames,
        sampleRate = 44_100,
    )

    @Test
    fun normalAdvancingAndScreenOffSleepNeverTrigger() {
        val tracker = OffloadHealthTracker()
        assertNull(tracker.observe(progress(headFrames = 44_100), heardMs = 1_000, nowMs = 1_000))
        assertNull(tracker.observe(progress(headFrames = 88_200), heardMs = 2_000, nowMs = 2_000))
        // 熄屏休眠 30 秒后醒来，播放头正常推进，不误报
        assertNull(tracker.observe(progress(headFrames = 44_100L * 32), heardMs = 32_000, nowMs = 32_000))
    }

    @Test
    fun detectsStallAfterTwoSecondsAndTargetsPreStallHeardPosition() {
        val tracker = OffloadHealthTracker()
        // 19:30:08 场景：起播后只走了 6570 帧（148ms）就停流
        assertNull(tracker.observe(progress(headFrames = 6_570), heardMs = 139_000, nowMs = 1_000))
        assertNull(tracker.observe(progress(headFrames = 6_570), heardMs = 140_000, nowMs = 2_000))
        val issue = tracker.observe(progress(headFrames = 6_570), heardMs = 141_000, nowMs = 3_000)
        assertNotNull(issue)
        assertTrue(issue!!.reason.startsWith("stalled"))
        assertEquals(139_000L, issue.targetMs)
    }

    @Test
    fun detectsRetrogradeZeroImmediately() {
        val tracker = OffloadHealthTracker()
        assertNull(tracker.observe(progress(headFrames = 6_570), heardMs = 139_000, nowMs = 1_000))
        val issue = tracker.observe(progress(headFrames = 0, tsFrames = 6_570), heardMs = 140_000, nowMs = 2_000)
        assertNotNull(issue)
        assertEquals("retrograde head 6570->0", issue!!.reason)
    }

    @Test
    fun recoveryRetriesOffloadOnceThenEscalatesToDisable() {
        val tracker = OffloadHealthTracker()
        // 同曲首次异常：重建 offload AudioTrack
        assertEquals(OffloadHealthTracker.RecoveryAction.RECREATE_OFFLOAD, tracker.decideRecovery(trackId = 10L, nowMs = 10_000))
        // 同一条已触发恢复的 AudioTrack 再次触发（如连续 5 条 Spurious 告警）：忽略去重
        assertEquals(OffloadHealthTracker.RecoveryAction.IGNORE, tracker.decideRecovery(trackId = 10L, nowMs = 10_050))
        // 同曲重建后的新 AudioTrack 仍然异常：升级为关闭 offload
        assertEquals(OffloadHealthTracker.RecoveryAction.DISABLE_OFFLOAD, tracker.decideRecovery(trackId = 11L, nowMs = 15_000))

        // 换到下一首，但距离上次恢复不到 60 秒：同样升级为关闭 offload
        tracker.onMediaItemTransition()
        assertEquals(OffloadHealthTracker.RecoveryAction.DISABLE_OFFLOAD, tracker.decideRecovery(trackId = 12L, nowMs = 40_000))

        // 超过 60 秒冷静期后换歌再遇偶发：允许重新尝试重建 offload
        tracker.onMediaItemTransition()
        assertEquals(OffloadHealthTracker.RecoveryAction.RECREATE_OFFLOAD, tracker.decideRecovery(trackId = 13L, nowMs = 110_000))
    }

    @Test
    fun safeSeekTargetAlwaysLeavesEnoughDeltaForExoPlayerFlush() {
        assertEquals(138_000L, OffloadHealthTracker.safeSeekTargetMs(138_000L, currentPositionMs = 155_000L))
        assertEquals(137_900L, OffloadHealthTracker.safeSeekTargetMs(138_000L, currentPositionMs = 138_000L))
        assertEquals(137_900L, OffloadHealthTracker.safeSeekTargetMs(138_000L, currentPositionMs = 138_050L))
        assertEquals(100L, OffloadHealthTracker.safeSeekTargetMs(0L, currentPositionMs = 0L, durationMs = 200_000L))
        assertEquals(49L, OffloadHealthTracker.safeSeekTargetMs(0L, currentPositionMs = 0L, durationMs = 50L))
        assertEquals(100L, OffloadHealthTracker.safeSeekTargetMs(0L, currentPositionMs = 0L, durationMs = C.TIME_UNSET))
    }
}
