package com.tinyfish.jeekmusic.ui.components

import org.junit.Assert.assertEquals
import org.junit.Test

class CoverSearchSampleSizeTest {

    @Test
    fun calculateCoverSampleSize_returnsPowerOfTwoFittingTarget() {
        assertEquals(1, calculateCoverSampleSize(256, 256, 256))
        assertEquals(1, calculateCoverSampleSize(120, 120, 256))
        assertEquals(1, calculateCoverSampleSize(500, 500, 256))
        assertEquals(2, calculateCoverSampleSize(512, 512, 256))
        assertEquals(4, calculateCoverSampleSize(1200, 1200, 256))
        assertEquals(8, calculateCoverSampleSize(3000, 3000, 256))
        assertEquals(16, calculateCoverSampleSize(4096, 2048, 256))
    }

    @Test
    fun calculateCoverSampleSize_handlesInvalidDimensionsSafely() {
        assertEquals(1, calculateCoverSampleSize(0, 1000, 256))
        assertEquals(1, calculateCoverSampleSize(-1, -1, 256))
        assertEquals(1, calculateCoverSampleSize(1024, 1024, 0))
    }
}
