package com.tinyfish.jeekmusic.playback

import com.tinyfish.jeekmusic.data.db.TrackQueueDisplay
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.withContext

/**
 * 播放队列弹窗的按需展示缓存：仅加载可视区间附近曲目的轻量 [TrackQueueDisplay]，
 * 使用有界 LRU 限制内存上限，关闭队列弹窗后立即清空。
 */
class QueueDisplayCache(
    private val fetchByIds: suspend (List<Long>) -> List<TrackQueueDisplay>,
    private val maxEntries: Int = DEFAULT_MAX_ENTRIES,
    private val prefetchRadius: Int = DEFAULT_PREFETCH_RADIUS,
    private val ioDispatcher: CoroutineDispatcher = Dispatchers.IO,
) {
    private val lock = Any()
    private val lru = object : LinkedHashMap<Long, TrackQueueDisplay>(64, 0.75f, true) {
        override fun removeEldestEntry(eldest: MutableMap.MutableEntry<Long, TrackQueueDisplay>?): Boolean =
            size > maxEntries
    }
    private val _displays = MutableStateFlow<Map<Long, TrackQueueDisplay>>(emptyMap())
    val displays: StateFlow<Map<Long, TrackQueueDisplay>> = _displays.asStateFlow()

    suspend fun ensureLoaded(entries: List<QueueEntry>, visibleRange: IntRange) {
        if (entries.isEmpty() || visibleRange.isEmpty()) return
        val start = (visibleRange.first - prefetchRadius).coerceAtLeast(0)
        val end = (visibleRange.last + prefetchRadius).coerceAtMost(entries.lastIndex)
        if (start > end) return
        val missing = LinkedHashSet<Long>()
        synchronized(lock) {
            for (i in start..end) {
                val id = entries[i].trackId
                if (id >= 0 && lru[id] == null) missing.add(id)
            }
        }
        if (missing.isEmpty()) return
        val loaded = withContext(ioDispatcher) {
            missing.chunked(500).flatMap { fetchByIds(it) }
        }
        if (loaded.isEmpty()) return
        val snapshot = synchronized(lock) {
            for (item in loaded) lru[item.id] = item
            HashMap(lru)
        }
        _displays.value = snapshot
    }

    fun clear() {
        synchronized(lock) { lru.clear() }
        _displays.value = emptyMap()
    }

    internal fun cachedSize(): Int = synchronized(lock) { lru.size }

    companion object {
        internal const val DEFAULT_MAX_ENTRIES = 256
        internal const val DEFAULT_PREFETCH_RADIUS = 40
    }
}
