package com.tinyfish.jeekmusic.playback

import androidx.compose.runtime.Immutable
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.util.concurrent.atomic.AtomicLong
import javax.inject.Inject
import javax.inject.Singleton

/** 完整逻辑播放队列的轻量不可变快照：仅保存逻辑顺序与最小索引信息，不持有 title/artist/TrackEntity。 */
@Immutable
data class LogicalQueueSnapshot(
    val version: Long = 0L,
    val entries: List<QueueEntry> = emptyList(),
    val currentIndex: Int = -1,
) {
    val size: Int get() = entries.size
    val currentUid: Long? get() = entries.getOrNull(currentIndex)?.uid
}

/**
 * 进程内共享的逻辑队列快照存储，将 [QueueController] 维护的完整逻辑队列与 ExoPlayer 滑动窗口解耦，
 * 避免通过 MediaSession Bundle 序列化大队列，也不在 [PlayerUiState] 中常驻重型展示对象。
 */
@Singleton
class LogicalQueueStore @Inject constructor() {
    private val versionSeq = AtomicLong(0L)
    private val _snapshot = MutableStateFlow(LogicalQueueSnapshot())
    val snapshot: StateFlow<LogicalQueueSnapshot> = _snapshot.asStateFlow()

    /** 队列结构发生变化（增删、重排、切源、恢复、随机切换等）时发布新快照。 */
    fun updateStructure(entries: List<QueueEntry>, currentIndex: Int) {
        val clamped = if (entries.isEmpty()) -1 else currentIndex.coerceIn(0, entries.lastIndex)
        _snapshot.value = LogicalQueueSnapshot(
            version = versionSeq.incrementAndGet(),
            entries = entries,
            currentIndex = clamped,
        )
    }

    /** 仅当前播放曲目索引变化（正常切歌、跳转等）时复用现有列表引用，零拷贝更新。 */
    fun updateCurrentIndex(currentIndex: Int) {
        val prev = _snapshot.value
        val clamped = if (prev.entries.isEmpty()) -1 else currentIndex.coerceIn(0, prev.entries.lastIndex)
        if (prev.currentIndex == clamped) return
        _snapshot.value = prev.copy(currentIndex = clamped)
    }

    fun clear() {
        val prev = _snapshot.value
        if (prev.entries.isEmpty() && prev.currentIndex == -1) return
        _snapshot.value = LogicalQueueSnapshot(version = versionSeq.incrementAndGet())
    }
}
