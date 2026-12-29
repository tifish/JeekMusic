package com.tinyfish.jeekmusic.playback

import androidx.annotation.OptIn
import androidx.media3.common.util.UnstableApi
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test

@OptIn(UnstableApi::class)
class PlayerFactoryLoadControlTest {

    @Test
    fun createAudioLoadControl_configuresBoundedAudioBufferTargets() {
        val control = PlayerFactory.createAudioLoadControl()
        assertNotNull(control)
        assertEquals(5_000, PlayerFactory.MIN_BUFFER_MS)
        assertEquals(15_000, PlayerFactory.MAX_BUFFER_MS)
        assertEquals(1_000, PlayerFactory.BUFFER_FOR_PLAYBACK_MS)
        assertEquals(2_000, PlayerFactory.BUFFER_FOR_PLAYBACK_AFTER_REBUFFER_MS)
        assertTrue(PlayerFactory.TARGET_BUFFER_BYTES in (4 * 1024 * 1024)..(8 * 1024 * 1024))
    }
}
