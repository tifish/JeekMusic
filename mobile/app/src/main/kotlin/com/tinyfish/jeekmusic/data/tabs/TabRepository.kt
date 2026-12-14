package com.tinyfish.jeekmusic.data.tabs

import androidx.room.withTransaction
import com.tinyfish.jeekmusic.data.db.ArtistDao
import com.tinyfish.jeekmusic.data.db.JeekDatabase
import com.tinyfish.jeekmusic.data.db.PinnedTabEntity
import com.tinyfish.jeekmusic.data.db.TabDao
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import com.tinyfish.jeekmusic.ui.navigation.Tab
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.flatMapLatest
import kotlinx.coroutines.flow.flowOf
import kotlinx.coroutines.flow.flowOn
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.onStart
import javax.inject.Inject
import javax.inject.Singleton

/** 标签栏（docs/design.md §5.1）。 */
@OptIn(ExperimentalCoroutinesApi::class)
@Singleton
class TabRepository @Inject constructor(
    private val db: JeekDatabase,
    private val tabDao: TabDao,
    private val artistDao: ArtistDao,
    private val settings: SettingsRepository,
) {
    val tabs: Flow<List<Tab>> = tabDao.observeAll().onStart { ensureDefaults() }.flatMapLatest { entities ->
        val pinnedKeys = entities.mapNotNull { if (it.type == TYPE_ARTIST) it.ref else null }.distinct()
        if (pinnedKeys.isEmpty()) {
            flowOf(entities.mapNotNull { it.toTab(emptyMap()) })
        } else {
            artistDao.observeByNameKeys(pinnedKeys).map { artists ->
                val names = artists.associate { it.nameKey to it.name }
                entities.mapNotNull { it.toTab(names) }
            }
        }
    }.distinctUntilChanged().flowOn(Dispatchers.Default)

    val pinnedArtistKeys: Flow<Set<String>> = tabDao.observeAll().map { tabs ->
        tabs.filter { it.type == TYPE_ARTIST }.map { it.ref }.toSet()
    }

    /** 新固定的艺术家放在"文件夹"标签之后（不是追加到末尾），保证在标签栏里一眼能看到。 */
    suspend fun pinArtist(nameKey: String) {
        pinArtists(listOf(nameKey))
    }

    /**
     * 按给定顺序把一组艺术家固定到"文件夹"标签之后（需求 T-3）；已经固定的跳过。
     * 从备份恢复时也走这里，恢复的艺术家同样排在"文件夹"后面。返回新固定的个数。
     */
    suspend fun pinArtists(nameKeys: List<String>): Int = db.withTransaction {
        val tabs = tabDao.all()
        val pinned = tabs.filter { it.type == TYPE_ARTIST }.mapTo(HashSet()) { it.ref }
        val added = nameKeys.distinct().filter { it !in pinned }
        if (added.isEmpty()) return@withTransaction 0
        val at = tabs.indexOfFirst { it.type == TYPE_FOLDERS } + 1
        tabs.forEachIndexed { i, tab ->
            val position = if (i < at) i else i + added.size
            if (tab.position != position) tabDao.setPosition(tab.id, position)
        }
        tabDao.insert(added.mapIndexed { i, key -> PinnedTabEntity(type = TYPE_ARTIST, ref = key, position = at + i) })
        added.size
    }

    /** 内置标签不能取消固定（需求 T-2）。 */
    suspend fun unpin(tab: Tab) {
        when (tab) {
            is Tab.PinnedArtist -> tabDao.delete(TYPE_ARTIST, tab.nameKey)
            else -> Unit
        }
    }

    suspend fun move(from: Int, to: Int) = db.withTransaction {
        val tabs = tabDao.all().toMutableList()
        if (from !in tabs.indices || to !in tabs.indices) return@withTransaction
        tabs.add(to, tabs.removeAt(from))
        tabs.forEachIndexed { i, tab -> if (tab.position != i) tabDao.setPosition(tab.id, i) }
    }

    private suspend fun ensureDefaults() {
        // "运动 / 安静"从标签改成了全局筛选（需求 M-6），去掉旧版本固定的这两个标签
        tabDao.deleteType(TYPE_MOOD)
        if (tabDao.all().isEmpty()) {
            tabDao.insert(DEFAULTS.mapIndexed { i, (type, ref) -> PinnedTabEntity(type = type, ref = ref, position = i) })
        } else if (settings.current().tabLayoutVersion < TAB_LAYOUT_VERSION) {
            // 1.0.27 及以前从备份恢复的固定艺术家被追加到了最后；升级后一次性挪回"文件夹"之后（需求 T-3）。
            // 只做一次，之后用户自己调整的顺序不会被改回来
            groupPinnedArtists()
        }
        if (settings.current().tabLayoutVersion < TAB_LAYOUT_VERSION) settings.setTabLayoutVersion(TAB_LAYOUT_VERSION)
    }

    /** 把所有固定的艺术家挪到"文件夹"标签之后，保持它们之间的相对顺序；其他标签的顺序不变。 */
    private suspend fun groupPinnedArtists() = db.withTransaction {
        val tabs = tabDao.all()
        val artists = tabs.filter { it.type == TYPE_ARTIST }
        val others = tabs.filter { it.type != TYPE_ARTIST }
        val at = others.indexOfFirst { it.type == TYPE_FOLDERS } + 1
        (others.take(at) + artists + others.drop(at)).forEachIndexed { i, tab ->
            if (tab.position != i) tabDao.setPosition(tab.id, i)
        }
    }

    private fun PinnedTabEntity.toTab(names: Map<String, String>): Tab? = when (type) {
        TYPE_FOLDERS -> Tab.Folders
        TYPE_ARTISTS -> Tab.Artists
        TYPE_PLAYLISTS -> Tab.Playlists
        TYPE_ARTIST -> Tab.PinnedArtist(ref, names[ref] ?: ref)
        else -> null
    }

    companion object {
        const val TYPE_FOLDERS = "FOLDERS"
        const val TYPE_ARTISTS = "ARTISTS"
        const val TYPE_PLAYLISTS = "PLAYLISTS"
        const val TYPE_ARTIST = "ARTIST"
        /** 升级时需要整理标签数据就加一，见 [ensureDefaults]。 */
        private const val TAB_LAYOUT_VERSION = 1

        /** 旧版本的"运动 / 安静"标签，现在只用于清理。 */
        private const val TYPE_MOOD = "MOOD"

        /** 首次安装时的标签：文件夹、艺术家、播放列表（需求 T-2）。 */
        val DEFAULTS = listOf(
            TYPE_FOLDERS to "",
            TYPE_ARTISTS to "",
            TYPE_PLAYLISTS to "",
        )
    }
}
