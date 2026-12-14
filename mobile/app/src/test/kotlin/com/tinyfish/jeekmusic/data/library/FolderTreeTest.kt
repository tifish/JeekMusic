package com.tinyfish.jeekmusic.data.library

import com.tinyfish.jeekmusic.SharedCases
import com.tinyfish.jeekmusic.cases
import com.tinyfish.jeekmusic.data.db.DirectoryCount
import com.tinyfish.jeekmusic.description
import com.tinyfish.jeekmusic.objects
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** 用例在 shared/testcases/folder-tree.json（两端共用）。 */
class FolderTreeTest {

    @Test
    fun children() {
        val file = SharedCases.load("folder-tree.json")
        val counts = file.getJSONArray("counts").let { a ->
            (0 until a.length()).map { DirectoryCount(a.getJSONArray(it).getString(0), a.getJSONArray(it).getInt(1)) }
        }
        for (c in file.cases()) {
            val expected = c.getJSONArray("expected").objects().map {
                FolderNode(it.getString("name"), it.getString("relativePath"), it.getInt("trackCount"))
            }
            assertEquals(c.description(), expected, FolderTree.children(c.getString("path"), counts))
        }
    }

    @Test
    fun childrenComputesSortKeyOncePerDirectChild() {
        val counts = (1..20).map { DirectoryCount("Music/Dir$it/Sub/", it) }
        val calls = mutableListOf<String>()
        val result = FolderTree.children("Music/", counts) { name ->
            calls += name
            name.lowercase()
        }
        assertEquals(20, result.size)
        assertEquals(20, calls.size)
    }

    @Test
    fun pathPrefixRangeMatchesExactBinaryPrefixSemantics() {
        assertNull(PathPrefixRange.upperBound(""))
        assertEquals("Music0", PathPrefixRange.upperBound("Music/"))
        assertEquals("Music/流行0", PathPrefixRange.upperBound("Music/流行/"))
        assertEquals("Music/100%_Hits0", PathPrefixRange.upperBound("Music/100%_Hits/"))
        assertEquals("b", PathPrefixRange.upperBound("a\uFFFF"))
        assertNull(PathPrefixRange.upperBound("\uFFFF"))

        val prefix = "Music/Pop/"
        val upper = PathPrefixRange.upperBound(prefix)!!
        val samples = listOf(
            "Music/",
            "Music/Pop",
            "Music/Pop/",
            "Music/Pop/Live/",
            "Music/Pop/Live/2026/",
            "Music/Pop-Rock/",
            "Music/Pop.old/",
            "Music/Pop2/",
            "Music/pop/",
            "Music/100%_Hits/",
        )
        for (s in samples) {
            assertEquals("path=$s", s.startsWith(prefix), s >= prefix && s < upper)
        }
        assertTrue("Music/Pop/中文/" >= prefix && "Music/Pop/中文/" < upper)
    }
}
