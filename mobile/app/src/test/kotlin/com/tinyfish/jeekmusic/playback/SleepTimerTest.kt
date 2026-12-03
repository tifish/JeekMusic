package com.tinyfish.jeekmusic.playback

import androidx.media3.common.Player
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceTimeBy
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.lang.reflect.Proxy

@OptIn(ExperimentalCoroutinesApi::class)
class SleepTimerTest {
    @Test
    fun enablingDuringFadeRestoresVolumeAndWaitsForNaturalCompletion() = runTest {
        val h = Harness(this)
        h.timer.startMinutes(1, false)
        val deadline = h.status.endElapsedMs
        advanceTimeBy(45_000)
        runCurrent()
        assertEquals(0.5f, h.volume, 0.001f)

        h.timer.setFinishSong(true)
        assertEquals(1f, h.volume, 0f)
        assertEquals(deadline, h.status.endElapsedMs)
        advanceTimeBy(15_000)
        runCurrent()
        assertEquals(1, h.status.songsLeft)
        assertEquals(0, h.pauses)

        h.listener.onMediaItemTransition(null, Player.MEDIA_ITEM_TRANSITION_REASON_SEEK)
        assertEquals(1, h.status.songsLeft)
        h.listener.onMediaItemTransition(null, Player.MEDIA_ITEM_TRANSITION_REASON_AUTO)
        assertEquals(1, h.pauses)
        assertEquals(SleepTimer.Status(), h.status)
    }

    @Test
    fun disablingDuringCountdownFadesAndStopsAtOriginalDeadline() = runTest {
        val h = Harness(this)
        h.timer.startMinutes(1, true)
        val deadline = h.status.endElapsedMs
        advanceTimeBy(45_000)
        h.timer.setFinishSong(false)
        runCurrent()
        assertEquals(deadline, h.status.endElapsedMs)
        assertFalse(h.status.finishSong)
        assertEquals(0.5f, h.volume, 0.001f)

        advanceTimeBy(15_000)
        runCurrent()
        assertEquals(1, h.pauses)
        assertEquals(1f, h.volume, 0f)
        assertEquals(SleepTimer.Status(), h.status)
    }

    @Test
    fun disablingAfterDeadlineStopsImmediately() = runTest {
        val h = Harness(this)
        h.timer.startMinutes(1, true)
        advanceTimeBy(60_000)
        runCurrent()
        assertTrue(h.status.finishSong)
        assertEquals(1, h.status.songsLeft)

        h.timer.setFinishSong(false)
        assertEquals(1, h.pauses)
        assertEquals(SleepTimer.Status(), h.status)
    }

    @Test
    fun repeatedChangesKeepDeadlineAndCancelPreviousCountdown() = runTest {
        val h = Harness(this)
        h.timer.startMinutes(1, false)
        val deadline = h.status.endElapsedMs
        repeat(3) {
            advanceTimeBy(10_000)
            h.timer.setFinishSong(true)
            h.timer.setFinishSong(false)
            assertEquals(deadline, h.status.endElapsedMs)
        }
        h.timer.setFinishSong(true)
        advanceTimeBy(60_000)
        runCurrent()
        assertEquals(0, h.pauses)
        assertEquals(1, h.status.songsLeft)
        h.listener.onMediaItemTransition(null, Player.MEDIA_ITEM_TRANSITION_REASON_REPEAT)
        assertEquals(1, h.pauses)
    }

    @Test
    fun changesDoNotStartAnInactiveTimerOrReplaceSongCount() = runTest {
        val h = Harness(this)
        h.timer.setFinishSong(true)
        assertEquals(SleepTimer.Status(), h.status)
        h.timer.startSongs(3)
        h.timer.setFinishSong(true)
        h.timer.setFinishSong(false)
        assertEquals(SleepTimer.Status(songsLeft = 3), h.status)
        advanceTimeBy(120_000)
        runCurrent()
        assertEquals(0, h.pauses)
    }

    @Test
    fun cancellingAfterChangingModeLeavesNoCountdownRunning() = runTest {
        val h = Harness(this)
        h.timer.startMinutes(1, true)
        h.timer.setFinishSong(false)
        h.timer.cancel()
        advanceTimeBy(120_000)
        runCurrent()
        assertEquals(SleepTimer.Status(), h.status)
        assertEquals(0, h.pauses)
        assertEquals(1f, h.volume, 0f)
        assertTrue(h.wakeupCancelled)
    }

    @Test
    fun finishSongWhenPausedAtDeadlineCancelsInsteadOfStayingLit() = runTest {
        val h = Harness(this)
        h.playWhenReady = false
        h.timer.startMinutes(1, true)
        advanceTimeBy(60_000)
        runCurrent()
        assertEquals(SleepTimer.Status(), h.status)
        assertFalse(h.status.active)
        assertEquals(1, h.pauses)
    }

    @Test
    fun queueEndedCancelsTimeBasedTimer() = runTest {
        val h = Harness(this)
        h.timer.startMinutes(15, true)
        assertTrue(h.status.active)
        h.playbackState = Player.STATE_ENDED
        h.listener.onPlaybackStateChanged(Player.STATE_ENDED)
        assertEquals(SleepTimer.Status(), h.status)
        assertFalse(h.status.active)
        assertTrue(h.wakeupCancelled)
    }

    @Test
    fun checkNowAndWakeupExpireTimeTimerAfterDeepSleepDrift() = runTest {
        val h = Harness(this)
        h.timer.startMinutes(1, false)
        assertEquals(30_001L, h.lastWakeupAt)
        // 模拟熄屏 / offload 期间 elapsedRealtime 越过截止时间，而协程 delay 仍因 uptime 暂停未醒来
        h.clockOffsetMs = 65_000L
        h.triggerWakeup()
        assertEquals(1, h.pauses)
        assertEquals(SleepTimer.Status(), h.status)
        assertFalse(h.status.active)
    }

    @Test
    fun autoTransitionAfterDeepSleepDeadlineStopsWithoutExtraSong() = runTest {
        val h = Harness(this)
        h.timer.startMinutes(1, true)
        h.clockOffsetMs = 70_000L
        h.listener.onMediaItemTransition(null, Player.MEDIA_ITEM_TRANSITION_REASON_AUTO)
        assertEquals(1, h.pauses)
        assertEquals(SleepTimer.Status(), h.status)
        assertFalse(h.status.active)
    }

    private class Harness(scope: TestScope) {
        var status = SleepTimer.Status()
        var volume = 1f
        var pauses = 0
        var playWhenReady = true
        var playbackState = Player.STATE_READY
        var clockOffsetMs = 0L
        var lastWakeupAt = 0L
        var wakeupCancelled = false
        private var wakeupCallback: (() -> Unit)? = null
        lateinit var listener: Player.Listener
        private val player = Proxy.newProxyInstance(Player::class.java.classLoader, arrayOf(Player::class.java)) { _, method, args ->
            when (method.name) {
                "addListener" -> { listener = args!![0] as Player.Listener; null }
                "removeListener" -> null
                "setVolume" -> { volume = args!![0] as Float; null }
                "pause" -> { pauses++; playWhenReady = false; null }
                "getPlayWhenReady" -> playWhenReady
                "getPlaybackState" -> playbackState
                else -> error("Unexpected player call: ${method.name}")
            }
        } as Player
        private val wakeupScheduler = WakeupScheduler { triggerAt, onTrigger ->
            lastWakeupAt = triggerAt
            wakeupCancelled = false
            wakeupCallback = onTrigger
            return@WakeupScheduler {
                wakeupCancelled = true
                if (wakeupCallback === onTrigger) wakeupCallback = null
            }
        }
        val timer = SleepTimer(
            player = player,
            scope = scope.backgroundScope,
            nowMs = { scope.testScheduler.currentTime + 1 + clockOffsetMs },
            wakeupScheduler = wakeupScheduler,
        ) { status = it }

        fun triggerWakeup() {
            wakeupCallback?.invoke()
        }
    }
}
