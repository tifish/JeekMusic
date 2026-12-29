package com.tinyfish.jeekmusic.util

/**
 * 按权重（如曲目条数）限容的线程安全 LRU 缓存：
 * - 总权重严格不超过 [maxWeight]；
 * - 单条权重超过 [maxWeight] 时不缓存（并移除旧键），避免单个超大目录清空整个缓存或突破上限。
 */
internal class WeightedLruCache<K, V>(
    private val maxWeight: Int,
    private val weightOf: (V) -> Int,
) {
    init {
        require(maxWeight > 0) { "maxWeight must be positive" }
    }

    private val map = LinkedHashMap<K, V>(16, 0.75f, true)
    private var totalWeight = 0

    @Synchronized
    fun get(key: K): V? = map[key]

    @Synchronized
    fun put(key: K, value: V): Boolean {
        val weight = weightOf(value).coerceAtLeast(1)
        val previous = map.remove(key)
        if (previous != null) {
            totalWeight -= weightOf(previous).coerceAtLeast(1)
        }
        if (weight > maxWeight) {
            return false
        }
        map[key] = value
        totalWeight += weight
        trimToMax()
        return true
    }

    @Synchronized
    fun remove(key: K): V? {
        val removed = map.remove(key) ?: return null
        totalWeight -= weightOf(removed).coerceAtLeast(1)
        return removed
    }

    @Synchronized
    fun evictAll() {
        map.clear()
        totalWeight = 0
    }

    @Synchronized
    fun currentWeight(): Int = totalWeight

    @Synchronized
    fun size(): Int = map.size

    private fun trimToMax() {
        val iter = map.entries.iterator()
        while (totalWeight > maxWeight && iter.hasNext()) {
            val eldest = iter.next()
            totalWeight -= weightOf(eldest.value).coerceAtLeast(1)
            iter.remove()
        }
    }
}
