package com.tinyfish.jeekmusic.data.filter

import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.scanner.SortKeys
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import com.tinyfish.jeekmusic.data.settings.Settings
import com.tinyfish.jeekmusic.util.FileModified
import com.tinyfish.jeekmusic.data.settings.SongSort
import com.tinyfish.jeekmusic.util.NaturalOrderComparator
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import java.util.concurrent.ConcurrentHashMap
import javax.inject.Inject
import javax.inject.Singleton

data class SongOrder(val sort: SongSort, val reversed: Boolean = false) {
    val manualPlaylistOrder: Boolean get() = sort == SongSort.FILE_NAME && !reversed
}

/**
 * 全局的歌曲排序（需求 U-8）：标题栏菜单里选一次，所有歌曲列表都按它排，默认按修改时间倒序
 * （播放列表按文件名时保持手动排的顺序，由调用方处理）。
 * 修改时间新的在前；文件名、歌名、歌手从 A 到 Z，中文按拼音，数字按数值（"2" 在 "10" 前面）。
 */
@Singleton
class SongSorter internal constructor(settings: Flow<Settings>, createSortKeys: () -> SortKeys) {
    @Inject constructor(settings: SettingsRepository) : this(settings.settings, { SortKeys.android() })

    val sort: Flow<SongSort> = settings.map { it.songSort }.distinctUntilChanged()
    val order: Flow<SongOrder> = settings.map { SongOrder(it.songSort, it.sortReversed) }.distinctUntilChanged()
    val orderedViewOrder: Flow<SongOrder> = settings.map {
        SongOrder(if (it.hasSongSortPreference) it.songSort else SongSort.FILE_NAME, it.sortReversed)
    }.distinctUntilChanged()
    val albumOrder: Flow<SongOrder?> = settings.map {
        if (it.hasSongSortPreference) SongOrder(it.songSort, it.sortReversed) else null
    }.distinctUntilChanged()
    /** No saved preference: keep playlist manual order and album track order. */
    val orderedViewSort: Flow<SongSort> = settings.map {
        if (it.hasSongSortPreference) it.songSort else SongSort.FILE_NAME
    }.distinctUntilChanged()
    val albumSort: Flow<SongSort?> = settings.map {
        it.songSort.takeIf { _ -> it.hasSongSortPreference }
    }.distinctUntilChanged()

    private val sortKeys by lazy(createSortKeys)

    /** 后台预热 ICU 转写器，避免用户首次打开含中文目录时在界面等待初始化。 */
    fun warmup() {
        sortKeys
    }

    /** 拼音排序键的缓存：转写比较慢，长列表每次排序都重新算会卡；设上限防止长期运行内存增长。 */
    private val keyCache = ConcurrentHashMap<String, String>()

    /** 中文转拼音后的排序键（"周杰伦" → "zhou jie lun"）。 */
    fun key(text: String): String {
        keyCache[text]?.let { return it }
        if (keyCache.size > MAX_KEY_CACHE_SIZE) keyCache.clear()
        return keyCache.getOrPut(text) { sortKeys.sortKey(text) }
    }

    /** 按文件名（中文按拼音），CUE 整轨里的各首按音轨号。 */
    val byFileName: Comparator<TrackEntity> = Comparator { a, b -> compareByFileName(a, b, key(a.fileName), key(b.fileName)) }

    /** 按歌名（拼音），同名的按文件名。 */
    val byTitle: Comparator<TrackEntity> = Comparator { a, b -> compareByTitle(a, b, key(a.title), key(b.title)) }

    private fun compareByFileName(a: TrackEntity, b: TrackEntity, keyA: String, keyB: String): Int {
        var cmp = NaturalOrderComparator.compare(keyA, keyB)
        if (cmp != 0) return cmp
        cmp = NaturalOrderComparator.compare(a.fileName, b.fileName)
        if (cmp != 0) return cmp
        cmp = a.fileKey.compareTo(b.fileKey)
        if (cmp != 0) return cmp
        cmp = (a.cueTrackNo ?: 0).compareTo(b.cueTrackNo ?: 0)
        if (cmp != 0) return cmp
        return a.id.compareTo(b.id)
    }

    private fun compareByTitle(a: TrackEntity, b: TrackEntity, keyA: String, keyB: String): Int {
        val cmp = NaturalOrderComparator.compare(keyA, keyB)
        return if (cmp != 0) cmp else compareByFileName(a, b, key(a.fileName), key(b.fileName))
    }

    /** 按 [sort] 排序；[track] 为 null 的条目（播放列表里暂时不可用的歌）排在最后。 */
    fun <T> sorted(items: List<T>, sort: SongSort, track: (T) -> TrackEntity?): List<T> =
        sorted(items, SongOrder(sort, reversed = false), track)

    fun albumSorted(tracks: List<TrackEntity>, sort: SongSort?): List<TrackEntity> =
        if (sort == null) tracks.sortedWith(compareBy<TrackEntity> { it.discNo ?: 1 }
            .thenBy { it.trackNo ?: it.cueTrackNo ?: Int.MAX_VALUE }.then(byFileName))
        else sorted(tracks, sort) { it }

    /**
     * 对大列表预先一次性计算主排序键（O(N) 而非 O(N log N) 次查缓存），再按顺序/倒序排列；
     * 无效时间与未知元数据在正序和倒序下都保持在末尾。
     */
    fun <T> sorted(items: List<T>, order: SongOrder, track: (T) -> TrackEntity?): List<T> {
        if (items.size <= 1) return items.toList()
        val present = ArrayList<T>(items.size)
        val tracks = ArrayList<TrackEntity>(items.size)
        var missing: MutableList<T>? = null
        for (item in items) {
            val t = track(item)
            if (t != null) {
                present.add(item)
                tracks.add(t)
            } else {
                if (missing == null) missing = ArrayList()
                missing.add(item)
            }
        }
        val n = present.size
        if (n <= 1) return if (missing == null) present else present + missing

        val indices = Array(n) { it }
        val sign = if (order.reversed) -1 else 1
        when (order.sort) {
            SongSort.FILE_NAME -> {
                val keys = Array(n) { i -> key(tracks[i].fileName) }
                indices.sortWith { i, j ->
                    sign * compareByFileName(tracks[i], tracks[j], keys[i], keys[j])
                }
            }
            SongSort.TITLE -> {
                val keys = Array(n) { i -> key(tracks[i].title) }
                indices.sortWith { i, j ->
                    sign * compareByTitle(tracks[i], tracks[j], keys[i], keys[j])
                }
            }
            SongSort.MODIFIED -> {
                val valid = BooleanArray(n) { i -> FileModified.isValid(tracks[i].dateModified) }
                val nanos = IntArray(n) { i ->
                    if (valid[i]) tracks[i].modifiedNanos?.takeIf { it in 0..999_999_999 } ?: 0 else 0
                }
                indices.sortWith { i, j ->
                    val vi = valid[i]
                    val vj = valid[j]
                    if (vi != vj) return@sortWith if (vi) -1 else 1
                    val a = tracks[i]
                    val b = tracks[j]
                    var cmp = if (vi) b.dateModified.compareTo(a.dateModified) else 0
                    if (cmp == 0 && vi) cmp = nanos[j].compareTo(nanos[i])
                    if (cmp == 0) cmp = compareByFileName(a, b, key(a.fileName), key(b.fileName))
                    sign * cmp
                }
            }
            SongSort.ARTIST -> {
                val blank = BooleanArray(n) { i -> tracks[i].artistDisplay.isBlank() }
                val keys = Array(n) { i -> if (blank[i]) "" else key(tracks[i].artistDisplay) }
                indices.sortWith { i, j ->
                    if (blank[i] != blank[j]) return@sortWith if (blank[i]) 1 else -1
                    val a = tracks[i]
                    val b = tracks[j]
                    var cmp = a.artistDisplay.isEmpty().compareTo(b.artistDisplay.isEmpty())
                    if (cmp == 0) cmp = NaturalOrderComparator.compare(keys[i], keys[j])
                    if (cmp == 0) cmp = compareByTitle(a, b, key(a.title), key(b.title))
                    sign * cmp
                }
            }
            SongSort.ALBUM -> {
                val blank = BooleanArray(n) { i -> tracks[i].album.isNullOrBlank() }
                val keys = Array(n) { i -> if (blank[i]) "" else key(tracks[i].album.orEmpty()) }
                indices.sortWith { i, j ->
                    if (blank[i] != blank[j]) return@sortWith if (blank[i]) 1 else -1
                    val a = tracks[i]
                    val b = tracks[j]
                    var cmp = NaturalOrderComparator.compare(keys[i], keys[j])
                    if (cmp == 0) cmp = compareByTitle(a, b, key(a.title), key(b.title))
                    sign * cmp
                }
            }
            SongSort.DURATION -> {
                indices.sortWith { i, j ->
                    val a = tracks[i]
                    val b = tracks[j]
                    val invalidA = a.durationMs <= 0
                    val invalidB = b.durationMs <= 0
                    if (invalidA != invalidB) return@sortWith if (invalidA) 1 else -1
                    var cmp = a.durationMs.compareTo(b.durationMs)
                    if (cmp == 0) cmp = compareByTitle(a, b, key(a.title), key(b.title))
                    sign * cmp
                }
            }
            SongSort.FORMAT -> {
                val exts = Array(n) { i -> tracks[i].fileName.substringAfterLast('.', "").lowercase(java.util.Locale.ROOT) }
                indices.sortWith { i, j ->
                    var cmp = NaturalOrderComparator.compare(exts[i], exts[j])
                    if (cmp == 0) cmp = compareByTitle(tracks[i], tracks[j], key(tracks[i].title), key(tracks[j].title))
                    sign * cmp
                }
            }
        }

        val out = ArrayList<T>(n + (missing?.size ?: 0))
        for (idx in indices) out.add(present[idx])
        if (missing != null) out.addAll(missing)
        return out
    }

    /** 目录按文件名排序：CUE 虚拟歌曲排在普通歌曲后面，其余与 [sorted] 保持一致且同样 O(N) 预计算排序键。 */
    fun sortedDirectory(tracks: List<TrackEntity>, order: SongOrder): List<TrackEntity> {
        if (order.sort != SongSort.FILE_NAME) return sorted(tracks, order) { it }
        val n = tracks.size
        if (n <= 1) return tracks.toList()
        val keys = Array(n) { i -> key(tracks[i].fileName) }
        val indices = Array(n) { it }
        val sign = if (order.reversed) -1 else 1
        indices.sortWith { i, j ->
            val a = tracks[i]
            val b = tracks[j]
            val cueCmp = (a.cueTrackNo != null).compareTo(b.cueTrackNo != null)
            if (cueCmp != 0) cueCmp else sign * compareByFileName(a, b, keys[i], keys[j])
        }
        return ArrayList<TrackEntity>(n).apply { for (idx in indices) add(tracks[idx]) }
    }

    fun albumOrdered(tracks: List<TrackEntity>, order: SongOrder?): List<TrackEntity> =
        if (order == null) albumSorted(tracks, null) else sorted(tracks, order) { it }

    fun comparator(order: SongOrder): Comparator<TrackEntity> {
        val comparator = comparator(order.sort)
        val directed = if (order.reversed) comparator.reversed() else comparator
        // Invalid dates and unknown metadata remain last in both directions.
        return compareBy<TrackEntity> { when (order.sort) {
            SongSort.MODIFIED -> !FileModified.isValid(it.dateModified)
            SongSort.ARTIST -> it.artistDisplay.isBlank()
            SongSort.ALBUM -> it.album.isNullOrBlank()
            SongSort.DURATION -> it.durationMs <= 0
            else -> false
        } }.then(directed)
    }

    fun comparator(sort: SongSort): Comparator<TrackEntity> = when (sort) {
        SongSort.MODIFIED -> compareBy<TrackEntity> { !FileModified.isValid(it.dateModified) }
            .thenByDescending { if (FileModified.isValid(it.dateModified)) it.dateModified else 0 }
            .thenByDescending { if (FileModified.isValid(it.dateModified)) it.modifiedNanos?.takeIf { n -> n in 0..999_999_999 } ?: 0 else 0 }
            .then(byFileName)
        SongSort.FILE_NAME -> byFileName
        SongSort.TITLE -> byTitle
        // "未知艺术家"排在最后
        SongSort.ARTIST -> compareBy<TrackEntity> { it.artistDisplay.isEmpty() }
            .thenBy(NaturalOrderComparator) { key(it.artistDisplay) }
            .then(byTitle)
        SongSort.ALBUM -> compareBy<TrackEntity> { it.album.isNullOrBlank() }
            .thenBy(NaturalOrderComparator) { key(it.album.orEmpty()) }.then(byTitle)
        SongSort.DURATION -> compareBy<TrackEntity> { it.durationMs <= 0 }.thenBy { it.durationMs }.then(byTitle)
        SongSort.FORMAT -> compareBy<TrackEntity, String>(NaturalOrderComparator) {
            it.fileName.substringAfterLast('.', "").lowercase(java.util.Locale.ROOT)
        }.then(byTitle)
    }

    private companion object {
        const val MAX_KEY_CACHE_SIZE = 50_000
    }
}
