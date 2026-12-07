package com.tinyfish.jeekmusic.analysis

import androidx.work.WorkInfo
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.UUID

class AnalysisStatusTest {
    @Test
    fun emptyWorkIsIdle() {
        val status = resolveAnalysisStatus(emptyList(), pendingManualId = null, batteryLow = false)
        assertEquals(AnalysisStatus(AnalysisState.IDLE), status)
        assertFalse(status.active)
        assertFalse(status.cancellable)
    }

    @Test
    fun pendingManualRunShowsStartingImmediatelyEvenBeforeReplacePropagates() {
        val oldChargingWork = AnalysisWorkSnapshot(
            id = UUID.randomUUID(),
            state = WorkInfo.State.ENQUEUED,
            tags = setOf(AnalysisWorker.TAG_REQUIRES_CHARGING),
        )
        val newManualId = UUID.randomUUID()

        val status = resolveAnalysisStatus(listOf(oldChargingWork), pendingManualId = newManualId, batteryLow = false)
        assertEquals(AnalysisStatus(AnalysisState.STARTING), status)
        assertTrue(status.active)
        assertTrue(status.cancellable)
    }

    @Test
    fun pendingManualRunWithLowBatteryShowsWaitingBattery() {
        val newManualId = UUID.randomUUID()
        val status = resolveAnalysisStatus(emptyList(), pendingManualId = newManualId, batteryLow = true)
        assertEquals(AnalysisStatus(AnalysisState.WAITING_BATTERY), status)
        assertFalse(status.active)
        assertTrue(status.cancellable)
    }

    @Test
    fun finishedManualRunReturnsToIdleEvenIfIdStillTracked() {
        val id = UUID.randomUUID()
        val finished = AnalysisWorkSnapshot(id = id, state = WorkInfo.State.SUCCEEDED, tags = setOf(AnalysisWorker.TAG_IGNORE_CHARGING))

        val status = resolveAnalysisStatus(listOf(finished), pendingManualId = id, batteryLow = false)
        assertEquals(AnalysisStatus(AnalysisState.IDLE), status)
    }

    @Test
    fun runningWorkReportsLiveProgressOverQueuedContinuation() {
        val running = AnalysisWorkSnapshot(
            id = UUID.randomUUID(),
            state = WorkInfo.State.RUNNING,
            tags = setOf(AnalysisWorker.TAG_IGNORE_CHARGING),
            done = 7,
            total = 42,
        )
        val continuation = AnalysisWorkSnapshot(
            id = UUID.randomUUID(),
            state = WorkInfo.State.BLOCKED,
            tags = setOf(AnalysisWorker.TAG_IGNORE_CHARGING),
        )

        val status = resolveAnalysisStatus(listOf(continuation, running), pendingManualId = null, batteryLow = false)
        assertEquals(AnalysisStatus(AnalysisState.RUNNING, done = 7, total = 42), status)
        assertTrue(status.active)
        assertTrue(status.cancellable)
    }

    @Test
    fun enqueuedChargingWorkReportsWaitingCharging() {
        val charging = AnalysisWorkSnapshot(
            id = UUID.randomUUID(),
            state = WorkInfo.State.ENQUEUED,
            tags = setOf(AnalysisWorker.TAG_REQUIRES_CHARGING),
        )

        val status = resolveAnalysisStatus(listOf(charging), pendingManualId = null, batteryLow = false)
        assertEquals(AnalysisStatus(AnalysisState.WAITING_CHARGING), status)
        assertFalse(status.active)
        assertFalse(status.cancellable)
    }

    @Test
    fun enqueuedManualWorkWithNormalBatteryReportsStarting() {
        val manual = AnalysisWorkSnapshot(
            id = UUID.randomUUID(),
            state = WorkInfo.State.ENQUEUED,
            tags = setOf(AnalysisWorker.TAG_IGNORE_CHARGING),
        )

        val status = resolveAnalysisStatus(listOf(manual), pendingManualId = manual.id, batteryLow = false)
        assertEquals(AnalysisStatus(AnalysisState.STARTING), status)
        assertTrue(status.active)
        assertTrue(status.cancellable)
    }

    @Test
    fun enqueuedManualWorkWithLowBatteryReportsWaitingBattery() {
        val manual = AnalysisWorkSnapshot(
            id = UUID.randomUUID(),
            state = WorkInfo.State.ENQUEUED,
            tags = setOf(AnalysisWorker.TAG_IGNORE_CHARGING),
        )

        val status = resolveAnalysisStatus(listOf(manual), pendingManualId = manual.id, batteryLow = true)
        assertEquals(AnalysisStatus(AnalysisState.WAITING_BATTERY), status)
        assertFalse(status.active)
        assertTrue(status.cancellable)
    }
}
