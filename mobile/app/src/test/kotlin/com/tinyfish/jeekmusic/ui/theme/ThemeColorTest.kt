package com.tinyfish.jeekmusic.ui.theme

import com.tinyfish.jeekmusic.data.settings.ThemeColor
import org.junit.Assert.assertEquals
import org.junit.Test

class ThemeColorTest {
    @Test fun storedNamesAreStableAndMissingValuesUsePine() {
        for (color in ThemeColor.entries) assertEquals(color, ThemeColor.fromName(color.name))
        assertEquals(ThemeColor.PINE, ThemeColor.fromName(null))
        assertEquals(ThemeColor.PINE, ThemeColor.fromName("unknown"))
    }
}
