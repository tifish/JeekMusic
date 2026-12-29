package com.tinyfish.jeekmusic.ui.theme

import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import org.junit.Assert.assertEquals
import org.junit.Test

class MusicBackgroundTest {

    @Test
    fun nowPlayingColorAt_matchesStopsAtEndpointsAndMidpoint() {
        for (scheme in listOf(lightColorScheme(), darkColorScheme())) {
            val stops = scheme.backgroundStops(MusicBackground.NowPlaying)
            assertEquals(stops[0], scheme.nowPlayingColorAt(0f))
            assertEquals(stops[1], scheme.nowPlayingColorAt(0.5f))
            assertEquals(stops[2], scheme.nowPlayingColorAt(1f))
            assertEquals(stops[0], scheme.nowPlayingColorAt(-0.5f))
            assertEquals(stops[2], scheme.nowPlayingColorAt(1.5f))
        }
    }
}
