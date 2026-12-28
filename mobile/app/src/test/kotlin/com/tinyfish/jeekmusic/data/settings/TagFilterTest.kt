package com.tinyfish.jeekmusic.data.settings

import com.tinyfish.jeekmusic.analysis.LanguageFilter
import com.tinyfish.jeekmusic.analysis.Tag
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class TagFilterTest {
    @Test
    fun selectingCalmClearsSportWhileKeepingOtherDimensions() {
        val initial = TagFilter(
            mood = Tag.SPORT,
            voice = Tag.VOCAL,
            genre = Tag.CLASSICAL,
            onlyManual = true,
            chinese = LanguageFilter.CHINESE,
        )

        val updated = initial.toggle(Tag.CALM)

        assertNull(updated.mood)
        assertEquals(Tag.CALM, updated.calmness)
        assertEquals(Tag.VOCAL, updated.voice)
        assertEquals(Tag.CLASSICAL, updated.genre)
        assertEquals(true, updated.onlyManual)
        assertEquals(LanguageFilter.CHINESE, updated.chinese)
    }

    @Test
    fun selectingSportClearsCalmWhileKeepingOtherDimensions() {
        val initial = TagFilter(
            voice = Tag.INSTRUMENTAL,
            calmness = Tag.CALM,
            english = LanguageFilter.ENGLISH,
        )

        val updated = initial.toggle(Tag.SPORT)

        assertEquals(Tag.SPORT, updated.mood)
        assertNull(updated.calmness)
        assertEquals(Tag.INSTRUMENTAL, updated.voice)
        assertEquals(LanguageFilter.ENGLISH, updated.english)
    }

    @Test
    fun nonConflictingMoodAndCalmnessPairsArePreserved() {
        val nonSportAndCalm = TagFilter(mood = Tag.NON_SPORT).toggle(Tag.CALM)
        assertEquals(Tag.NON_SPORT, nonSportAndCalm.mood)
        assertEquals(Tag.CALM, nonSportAndCalm.calmness)

        val calmThenNonSport = TagFilter(calmness = Tag.CALM).toggle(Tag.NON_SPORT)
        assertEquals(Tag.NON_SPORT, calmThenNonSport.mood)
        assertEquals(Tag.CALM, calmThenNonSport.calmness)

        val sportAndNonCalm = TagFilter(mood = Tag.SPORT).toggle(Tag.NON_CALM)
        assertEquals(Tag.SPORT, sportAndNonCalm.mood)
        assertEquals(Tag.NON_CALM, sportAndNonCalm.calmness)

        val nonCalmThenSport = TagFilter(calmness = Tag.NON_CALM).toggle(Tag.SPORT)
        assertEquals(Tag.SPORT, nonCalmThenSport.mood)
        assertEquals(Tag.NON_CALM, nonCalmThenSport.calmness)

        val bothNegative = TagFilter(mood = Tag.NON_SPORT).toggle(Tag.NON_CALM)
        assertEquals(Tag.NON_SPORT, bothNegative.mood)
        assertEquals(Tag.NON_CALM, bothNegative.calmness)
    }

    @Test
    fun deselectingTagAndNormalizingMalformedDualState() {
        assertEquals(TagFilter(), TagFilter(mood = Tag.SPORT).toggle(Tag.SPORT))
        assertEquals(TagFilter(), TagFilter(calmness = Tag.CALM).toggle(Tag.CALM))

        val malformed = TagFilter(mood = Tag.SPORT, calmness = Tag.CALM, onlyManual = true, onlyUnannotated = true)
        assertEquals(TagFilter(mood = Tag.SPORT, onlyManual = true), malformed.normalized())
        assertEquals(TagFilter(calmness = Tag.CALM, onlyManual = true, onlyUnannotated = true), malformed.toggle(Tag.SPORT))
    }
}
