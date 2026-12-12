package com.tinyfish.jeekmusic.ui.theme

import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.compositeOver
import androidx.compose.ui.graphics.luminance
import com.tinyfish.jeekmusic.data.settings.ThemeColor
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class ThemeColorTest {
    @Test fun gradientsKeepTheLibraryBelowTheOriginalSurfaceOnAverage() {
        for (dark in listOf(true, false)) for (color in ThemeColor.entries) {
            val s = themeScheme(color, dark)
            val (start, middle, end) = s.backgroundStops(MusicBackground.Library)
            val mean = (start.luminance() + 2 * middle.luminance() + end.luminance()) / 4
            assertTrue("$color dark=$dark mean=$mean", mean < s.surface.luminance())
            for (background in MusicBackground.entries) {
                val peak = s.backgroundStops(background).maxOf { it.luminance() }
                assertTrue("$color dark=$dark $background peak=$peak", peak < if (dark) 0.02f else 0.91f)
            }
        }
    }

    @Test fun storedNamesAreStableAndMissingValuesUsePine() {
        for (color in ThemeColor.entries) assertEquals(color, ThemeColor.fromName(color.name))
        assertEquals(ThemeColor.PINE, ThemeColor.fromName(null))
        assertEquals(ThemeColor.PINE, ThemeColor.fromName("unknown"))
    }

    @Test fun textIsReadableAcrossAllThemes() {
        fun contrast(a: Color, b: Color): Float {
            val x = a.luminance() + 0.05f
            val y = b.luminance() + 0.05f
            return maxOf(x, y) / minOf(x, y)
        }
        for (dark in listOf(true, false)) for (color in ThemeColor.entries) {
            val s = themeScheme(color, dark)
            for (background in MusicBackground.entries) {
                val stops = s.backgroundStops(background)
                assertTrue(stops.distinct().size > 1)
                for (stop in stops) {
                    assertEquals(1f, stop.alpha, 0f)
                    for (text in listOf(s.onSurface, s.onSurfaceVariant)) {
                        assertTrue("$color dark=$dark: $text on $background $stop", contrast(text, stop) >= 4.5f)
                    }
                }
            }
            for (text in listOf(s.primary, s.onSurfaceVariant)) {
                assertTrue("$color dark=$dark: $text on current row", contrast(text, s.activeSurface) >= 4.5f)
            }
            val active = s.primary.copy(alpha = 0.12f).compositeOver(s.surface)
            for ((text, background) in listOf(s.primary to active, s.onPrimary to s.primary,
                s.onPrimaryContainer to s.primaryContainer, s.onSurfaceVariant to s.surfaceContainerHigh)) {
                assertTrue("$color dark=$dark: $text on $background", contrast(text, background) >= 4.5f)
            }
        }
    }
}
