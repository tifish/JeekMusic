package com.tinyfish.jeekmusic.analysis

import com.tinyfish.jeekmusic.SharedCases
import org.junit.Assert.*
import org.junit.Test

class AnalysisEvidenceTest {
    @Test fun sharedAggregationAndSerialization() {
        val calm = ModelScores(-0.15, 0.10, 0.14, -0.08, 0.0)
        val sport = ModelScores(0.12, -0.10, 0.05, 0.11, 0.0)
        val e7 = AnalysisEvidence(
            listOf(
                SegmentEvidence(0, 10000, false, 320000, 1, 1, calm, listOf(calm), null),
                SegmentEvidence(20000, 30000, false, 320000, 1, 1, sport, listOf(sport), null),
            ),
            emptyList(),
            true,
            null,
            42,
            contract = 7,
        )
        assertTrue(e7.complete)
        val a = e7.aggregate()!!
        assertEquals(a, AnalysisEvidence.parse(e7.toJson())!!.aggregate())
        assertTrue("voice_segment_conflict" in e7.reasons())
        assertTrue("mood_segment_conflict" in e7.reasons())
        assertNull(AnalysisEvidence.parse("""{"contract":5,"segments":[],"additional_reasons":[],"feature_complete":true,"elapsed_ms":1}"""))
    }
    @Test fun lowRatesAndSamplingBoundaries() {
        assertArrayEquals(floatArrayOf(0f, .5f, 1f, 1f), PcmContract.resample(floatArrayOf(0f, 1f), 8000, 16000), 0f)
        assertEquals(16000, PcmContract.resample(FloatArray(11025), 11025, 16000).size)
        for (duration in listOf(40000L, 45000L, 100000L, 300000L)) {
            val initial = PcmContract.windows(90000, duration)
            val extra = PcmContract.additional(90000, duration, initial)
            assertTrue(extra.size <= 3 && extra.sumOf { it.last + 1 - it.first } <= 30000)
            if (duration >= 100000L) assertEquals(3, extra.size)
            val all = (initial + extra).sortedBy { it.first }
            assertTrue(all.all { it.first >= 90000 && it.last < 90000 + duration })
            assertTrue(all.zipWithNext().all { it.first.last < it.second.first })
        }
        assertTrue(PcmContract.additional(90000, 30000, PcmContract.windows(90000, 30000)).isEmpty())
    }
}
