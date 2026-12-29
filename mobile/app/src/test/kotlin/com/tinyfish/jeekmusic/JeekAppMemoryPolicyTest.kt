package com.tinyfish.jeekmusic

import com.tinyfish.jeekmusic.util.MemoryTrimRegistry
import org.junit.Assert.assertEquals
import org.junit.Test

class JeekAppMemoryPolicyTest {

    @Test
    fun coilMemoryCacheBytes_clampsBetween16MbAnd32MbAtTenPercent() {
        val mb = 1024L * 1024L
        assertEquals(16L * mb, JeekApp.coilMemoryCacheBytes(64L * mb))
        assertEquals(25L * mb, JeekApp.coilMemoryCacheBytes(250L * mb))
        assertEquals(32L * mb, JeekApp.coilMemoryCacheBytes(512L * mb))
        assertEquals(32L * mb, JeekApp.coilMemoryCacheBytes(1024L * mb))
    }

    @Test
    fun memoryTrimRegistry_dispatchesAllListenersAndIsolatesFailures() {
        val registry = MemoryTrimRegistry()
        val levels = mutableListOf<Int>()
        registry.register { levels += it }
        registry.register { error("boom") }
        registry.register { levels += it * 2 }

        registry.dispatch(20)

        assertEquals(listOf(20, 40), levels)
    }
}
