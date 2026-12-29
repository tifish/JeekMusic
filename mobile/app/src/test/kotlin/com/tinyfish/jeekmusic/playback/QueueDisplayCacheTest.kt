package com.tinyfish.jeekmusic.playback

import com.tinyfish.jeekmusic.data.db.TrackQueueDisplay
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class QueueDisplayCacheTest {

    @Test
    fun loadsOnlyVisiblePrefetchWindow_andEvictsOldEntriesWithinBound() = runBlocking {
        val entries = (1L..250L).map { QueueEntry(trackId = it, trackKey = "k:$it") }
        val fetchedBatches = mutableListOf<List<Long>>()
        val cache = QueueDisplayCache(
            fetchByIds = { ids ->
                fetchedBatches += ids
                ids.map { id -> TrackQueueDisplay(id = id, title = "Song $id", artistDisplay = "Artist $id") }
            },
            maxEntries = 100,
            prefetchRadius = 20,
            ioDispatcher = Dispatchers.Unconfined,
        )

        // 打开队列在 126 首（索引 125）附近：只加载可视 + 预取区，不拉取全量 250 首
        cache.ensureLoaded(entries, 120..130)
        assertEquals(1, fetchedBatches.size)
        assertEquals((101L..151L).toList(), fetchedBatches.first())
        assertEquals("Song 126", cache.displays.value[126L]?.title)
        assertNull(cache.displays.value[1L])
        assertNull(cache.displays.value[240L])

        // 滚到队首（第 1 首）：按需加载第 1 首附近
        cache.ensureLoaded(entries, 0..10)
        assertNotNull(cache.displays.value[1L])
        assertEquals("Song 1", cache.displays.value[1L]?.title)
        assertTrue(cache.cachedSize() <= 100)

        // 滚到队尾（第 240 首）：按需加载第 240 首附近，且 LRU 严格受限于 maxEntries=100
        cache.ensureLoaded(entries, 235..245)
        assertNotNull(cache.displays.value[240L])
        assertEquals("Song 240", cache.displays.value[240L]?.title)
        assertTrue(cache.cachedSize() <= 100)
        assertEquals(cache.cachedSize(), cache.displays.value.size)

        // 关闭队列弹窗后清空缓存
        cache.clear()
        assertEquals(0, cache.cachedSize())
        assertTrue(cache.displays.value.isEmpty())
    }
}
