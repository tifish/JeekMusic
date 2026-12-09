package com.tinyfish.jeekmusic.ui.components

import com.tinyfish.jeekmusic.analysis.SingingLanguage
import com.tinyfish.jeekmusic.analysis.Tag
import com.tinyfish.jeekmusic.analysis.TagDimension
import com.tinyfish.jeekmusic.analysis.TagInfo
import org.junit.Assert.*
import org.junit.Test

class BatchTagDialogStateTest {

    private fun info(
        tags: Map<TagDimension, Tag> = emptyMap(),
        manual: Set<TagDimension> = emptySet(),
    ) = TagInfo(tags = tags, auto = tags, manual = manual, features = null)

    @Test
    fun singleTrackAutoHighlightsAutoAndRevertsCleanly() {
        val current = listOf(info(tags = mapOf(TagDimension.VOICE to Tag.VOCAL), manual = emptySet()))
        val initial = initialTagChoice(current, TagDimension.VOICE)
        assertEquals(InitialTagChoice.Uniform(null), initial)

        var edits = emptyMap<TagDimension, Tag?>()
        assertTrue(isTagChoiceSelected(initial, edits, TagDimension.VOICE, null))
        assertFalse(isTagChoiceSelected(initial, edits, TagDimension.VOICE, Tag.VOCAL))
        assertFalse(isTagChoiceSelected(initial, edits, TagDimension.VOICE, Tag.INSTRUMENTAL))

        // Clicking already-selected Auto leaves no edit and stays on Auto.
        edits = toggleTagChoice(initial, edits, TagDimension.VOICE, null)
        assertTrue(edits.isEmpty())
        assertTrue(isTagChoiceSelected(initial, edits, TagDimension.VOICE, null))

        // Selecting VOCAL creates an explicit edit even when auto was VOCAL.
        edits = toggleTagChoice(initial, edits, TagDimension.VOICE, Tag.VOCAL)
        assertEquals(mapOf<TagDimension, Tag?>(TagDimension.VOICE to Tag.VOCAL), edits)
        assertFalse(isTagChoiceSelected(initial, edits, TagDimension.VOICE, null))
        assertTrue(isTagChoiceSelected(initial, edits, TagDimension.VOICE, Tag.VOCAL))

        // Clicking Auto returns to initial state and clears the pending edit.
        edits = toggleTagChoice(initial, edits, TagDimension.VOICE, null)
        assertTrue(edits.isEmpty())
        assertTrue(isTagChoiceSelected(initial, edits, TagDimension.VOICE, null))
    }

    @Test
    fun singleTrackManualHighlightsManualValueAndAllowsRestoreAuto() {
        val current = listOf(info(tags = mapOf(TagDimension.VOICE to Tag.VOCAL), manual = setOf(TagDimension.VOICE)))
        val initial = initialTagChoice(current, TagDimension.VOICE)
        assertEquals(InitialTagChoice.Uniform(Tag.VOCAL), initial)

        var edits = emptyMap<TagDimension, Tag?>()
        assertFalse(isTagChoiceSelected(initial, edits, TagDimension.VOICE, null))
        assertTrue(isTagChoiceSelected(initial, edits, TagDimension.VOICE, Tag.VOCAL))
        assertFalse(isTagChoiceSelected(initial, edits, TagDimension.VOICE, Tag.INSTRUMENTAL))

        // Switching to Auto records a null override to clear manual state.
        edits = toggleTagChoice(initial, edits, TagDimension.VOICE, null)
        assertTrue(TagDimension.VOICE in edits)
        assertNull(edits[TagDimension.VOICE])
        assertTrue(isTagChoiceSelected(initial, edits, TagDimension.VOICE, null))
        assertFalse(isTagChoiceSelected(initial, edits, TagDimension.VOICE, Tag.VOCAL))

        // Switching back to the initial manual value clears the edit.
        edits = toggleTagChoice(initial, edits, TagDimension.VOICE, Tag.VOCAL)
        assertTrue(edits.isEmpty())
        assertTrue(isTagChoiceSelected(initial, edits, TagDimension.VOICE, Tag.VOCAL))
    }

    @Test
    fun singleTrackUnanalyzedHighlightsAuto() {
        val current = listOf(info())
        val initial = initialTagChoice(current, TagDimension.CALMNESS)
        assertEquals(InitialTagChoice.Uniform(null), initial)
        assertTrue(isTagChoiceSelected(initial, emptyMap(), TagDimension.CALMNESS, null))
    }

    @Test
    fun mixedMultiTrackStartsUnselectedAndTogglesBackToUnselected() {
        val current = listOf(
            info(tags = mapOf(TagDimension.VOICE to Tag.VOCAL), manual = setOf(TagDimension.VOICE)),
            info(tags = mapOf(TagDimension.VOICE to Tag.VOCAL), manual = emptySet()),
        )
        val initial = initialTagChoice(current, TagDimension.VOICE)
        assertEquals(InitialTagChoice.Mixed, initial)

        var edits = emptyMap<TagDimension, Tag?>()
        assertFalse(isTagChoiceSelected(initial, edits, TagDimension.VOICE, null))
        assertFalse(isTagChoiceSelected(initial, edits, TagDimension.VOICE, Tag.VOCAL))
        assertFalse(isTagChoiceSelected(initial, edits, TagDimension.VOICE, Tag.INSTRUMENTAL))

        // Choosing VOCAL lights it up.
        edits = toggleTagChoice(initial, edits, TagDimension.VOICE, Tag.VOCAL)
        assertEquals(mapOf<TagDimension, Tag?>(TagDimension.VOICE to Tag.VOCAL), edits)
        assertTrue(isTagChoiceSelected(initial, edits, TagDimension.VOICE, Tag.VOCAL))

        // Clicking VOCAL again cancels the edit back to mixed/untouched.
        edits = toggleTagChoice(initial, edits, TagDimension.VOICE, Tag.VOCAL)
        assertTrue(edits.isEmpty())
        assertFalse(isTagChoiceSelected(initial, edits, TagDimension.VOICE, Tag.VOCAL))

        // Choosing Auto on mixed selection sets null override; clicking Auto again cancels.
        edits = toggleTagChoice(initial, edits, TagDimension.VOICE, null)
        assertTrue(TagDimension.VOICE in edits && edits[TagDimension.VOICE] == null)
        assertTrue(isTagChoiceSelected(initial, edits, TagDimension.VOICE, null))
        edits = toggleTagChoice(initial, edits, TagDimension.VOICE, null)
        assertTrue(edits.isEmpty())
        assertFalse(isTagChoiceSelected(initial, edits, TagDimension.VOICE, null))
    }

    @Test
    fun languageAutoAndManualStatesHighlightAndRevertCleanly() {
        val autoLang = listOf(SingingLanguage("known", listOf("zh"), "AUTO"))
        val initialAuto = initialLanguageChoice(autoLang)
        assertEquals(InitialLanguageChoice.Uniform("AUTO"), initialAuto)
        assertTrue(isLanguageChoiceSelected(initialAuto, null, "AUTO"))
        assertFalse(isLanguageChoiceSelected(initialAuto, null, "CHINESE"))

        var edit = toggleLanguageChoice(initialAuto, null, "CHINESE")
        assertEquals("CHINESE", edit)
        assertTrue(isLanguageChoiceSelected(initialAuto, edit, "CHINESE"))
        assertFalse(isLanguageChoiceSelected(initialAuto, edit, "AUTO"))
        edit = toggleLanguageChoice(initialAuto, edit, "AUTO")
        assertNull(edit)
        assertTrue(isLanguageChoiceSelected(initialAuto, edit, "AUTO"))

        val manualLang = listOf(SingingLanguage.manual("CHINESE_ENGLISH"))
        val initialManual = initialLanguageChoice(manualLang)
        assertEquals(InitialLanguageChoice.Uniform("CHINESE_ENGLISH"), initialManual)
        assertTrue(isLanguageChoiceSelected(initialManual, null, "CHINESE_ENGLISH"))
        assertFalse(isLanguageChoiceSelected(initialManual, null, "AUTO"))

        edit = toggleLanguageChoice(initialManual, null, "AUTO")
        assertEquals("AUTO", edit)
        assertTrue(isLanguageChoiceSelected(initialManual, edit, "AUTO"))
        edit = toggleLanguageChoice(initialManual, edit, "CHINESE_ENGLISH")
        assertNull(edit)
        assertTrue(isLanguageChoiceSelected(initialManual, edit, "CHINESE_ENGLISH"))
    }

    @Test
    fun mixedMultiTrackLanguageStartsUnselectedAndTogglesBack() {
        val mixed = listOf(SingingLanguage.manual("CHINESE"), SingingLanguage("known", listOf("zh"), "AUTO"))
        val initial = initialLanguageChoice(mixed)
        assertEquals(InitialLanguageChoice.Mixed, initial)
        assertTrue(LANGUAGE_CHOICES.none { (code, _) -> isLanguageChoiceSelected(initial, null, code) })

        var edit = toggleLanguageChoice(initial, null, "ENGLISH")
        assertEquals("ENGLISH", edit)
        assertTrue(isLanguageChoiceSelected(initial, edit, "ENGLISH"))

        edit = toggleLanguageChoice(initial, edit, "ENGLISH")
        assertNull(edit)
        assertFalse(isLanguageChoiceSelected(initial, edit, "ENGLISH"))
    }
}
