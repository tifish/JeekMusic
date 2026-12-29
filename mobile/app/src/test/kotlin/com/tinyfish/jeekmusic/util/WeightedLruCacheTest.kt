package com.tinyfish.jeekmusic.util

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class WeightedLruCacheTest {

    @Test
    fun put_enforcesTotalWeightLimitAndEvictsLeastRecentlyUsed() {
        val cache = WeightedLruCache<String, List<Int>>(maxWeight = 10) { it.size }
        assertTrue(cache.put("a", List(4) { it }))
        assertTrue(cache.put("b", List(4) { it }))
        assertEquals(8, cache.currentWeight())

        // 访问 "a" 刷新 LRU 顺序，使 "b" 成为最旧项
        assertEquals(4, cache.get("a")?.size)

        // 插入权重 4 的 "c"（8+4=12 > 10），应淘汰 "b" 保留 "a" 与 "c"
        assertTrue(cache.put("c", List(4) { it }))
        assertNull(cache.get("b"))
        assertEquals(4, cache.get("a")?.size)
        assertEquals(4, cache.get("c")?.size)
        assertEquals(8, cache.currentWeight())
    }

    @Test
    fun put_skipsOversizedEntryWithoutClearingExistingEntries() {
        val cache = WeightedLruCache<String, Int>(maxWeight = 4_000) { it }
        assertTrue(cache.put("small", 1_500))
        assertFalse(cache.put("huge", 4_500))
        assertEquals(1_500, cache.get("small"))
        assertNull(cache.get("huge"))
        assertEquals(1_500, cache.currentWeight())
    }

    @Test
    fun evictAll_resetsWeightAndSize() {
        val cache = WeightedLruCache<String, Int>(maxWeight = 100) { it }
        cache.put("x", 40)
        cache.put("y", 50)
        assertEquals(90, cache.currentWeight())
        cache.evictAll()
        assertEquals(0, cache.currentWeight())
        assertEquals(0, cache.size())
    }
}
