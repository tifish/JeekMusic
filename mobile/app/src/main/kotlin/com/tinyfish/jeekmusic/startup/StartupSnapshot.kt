package com.tinyfish.jeekmusic.startup

import android.content.Context
import androidx.datastore.core.DataStore
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.longPreferencesKey
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import com.tinyfish.jeekmusic.data.settings.Appearance
import com.tinyfish.jeekmusic.data.settings.ThemeColor
import com.tinyfish.jeekmusic.data.settings.ThemeMode
import com.tinyfish.jeekmusic.ui.navigation.Tab
import com.tinyfish.jeekmusic.ui.navigation.TabRoute
import dagger.hilt.android.qualifiers.ApplicationContext
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import javax.inject.Inject
import javax.inject.Singleton

/**
 * 启动快照（docs/design.md §9.2）：首帧需要的少量数据，放在一个很小的 DataStore 里，
 * 不用等数据库打开、也不用等播放服务连接。
 */
data class Snapshot(
    val tabs: List<Tab> = emptyList(),
    val lastTabKey: String? = null,
    val appearance: Appearance = Appearance(),
    val nowPlayingTrackId: Long = -1,
    val nowPlayingTitle: String? = null,
    val nowPlayingArtist: String? = null,
    /** "文件夹"标签里打开的子文件夹（不含根页面），从外到内。 */
    val folderStack: List<TabRoute.Folder> = emptyList(),
)

private val Context.snapshotStore: DataStore<Preferences> by preferencesDataStore(name = "startup")

@Singleton
class StartupSnapshot @Inject constructor(
    @param:ApplicationContext private val context: Context,
) {
    private object Keys {
        val TABS = stringPreferencesKey("tabs")
        val LAST_TAB = stringPreferencesKey("last_tab")
        val THEME = stringPreferencesKey("theme")
        val THEME_COLOR = stringPreferencesKey("theme_color")
        val TRACK_ID = longPreferencesKey("now_playing_id")
        val TITLE = stringPreferencesKey("now_playing_title")
        val ARTIST = stringPreferencesKey("now_playing_artist")
        val FOLDER_STACK = stringPreferencesKey("folder_stack")
        val FOLDER_SCROLL = stringPreferencesKey("folder_scroll")
    }

    /**
     * "文件夹"标签里每个打开的文件夹的滚动位置（首个可见条目、偏移），键见 [scrollKey]。
     * 只保留当前返回栈里的文件夹：退出某个文件夹后，下次进入从头开始。
     */
    private val folderScroll = java.util.concurrent.ConcurrentHashMap<String, Pair<Int, Int>>()

    @Volatile private var preloaded: CompletableDeferred<Snapshot>? = null

    /** 在 Application.onCreate 中调用：在后台线程预读，不阻塞主线程。 */
    fun preload() {
        val deferred = CompletableDeferred<Snapshot>().also { preloaded = it }
        Thread({
            deferred.complete(runCatching { runBlocking { load() } }.getOrDefault(Snapshot()))
        }, "snapshot-preload").start()
    }

    /** 预读过就等预读的结果，否则现读。 */
    suspend fun read(): Snapshot = preloaded?.await() ?: load()

    private suspend fun load(): Snapshot {
        val p = context.snapshotStore.data.first()
        return Snapshot(
            tabs = p[Keys.TABS]?.lines()?.mapNotNull(::decodeTab).orEmpty(),
            lastTabKey = p[Keys.LAST_TAB],
            appearance = Appearance(
                mode = p[Keys.THEME]?.let { runCatching { ThemeMode.valueOf(it) }.getOrNull() } ?: ThemeMode.SYSTEM,
                color = ThemeColor.fromName(p[Keys.THEME_COLOR]),
            ),
            nowPlayingTrackId = p[Keys.TRACK_ID] ?: -1,
            nowPlayingTitle = p[Keys.TITLE],
            nowPlayingArtist = p[Keys.ARTIST],
            folderStack = p[Keys.FOLDER_STACK]?.lines()?.mapNotNull(::decodeFolder).orEmpty(),
        ).also {
            folderScroll.clear()
            p[Keys.FOLDER_SCROLL]?.lines()?.forEach { line ->
                val parts = line.split('\t')
                val index = parts.getOrNull(1)?.toIntOrNull() ?: return@forEach
                folderScroll[parts[0]] = index to (parts.getOrNull(2)?.toIntOrNull() ?: 0)
            }
        }
    }

    suspend fun saveTabs(tabs: List<Tab>) {
        val encoded = tabs.joinToString("\n", transform = ::encodeTab)
        context.snapshotStore.edit { if (it[Keys.TABS] != encoded) it[Keys.TABS] = encoded }
    }

    suspend fun saveLastTab(key: String) {
        context.snapshotStore.edit { if (it[Keys.LAST_TAB] != key) it[Keys.LAST_TAB] = key }
    }

    suspend fun saveTheme(appearance: Appearance) {
        val mode = appearance.mode.name
        val color = appearance.color.name
        context.snapshotStore.edit {
            if (it[Keys.THEME] != mode) it[Keys.THEME] = mode
            if (it[Keys.THEME_COLOR] != color) it[Keys.THEME_COLOR] = color
        }
    }

    suspend fun saveNowPlaying(trackId: Long, title: String?, artist: String?) {
        context.snapshotStore.edit {
            if (it[Keys.TRACK_ID] != trackId) it[Keys.TRACK_ID] = trackId
            if (title == null) it.remove(Keys.TITLE) else if (it[Keys.TITLE] != title) it[Keys.TITLE] = title
            if (artist == null) it.remove(Keys.ARTIST) else if (it[Keys.ARTIST] != artist) it[Keys.ARTIST] = artist
        }
    }

    /** 文件夹的滚动位置；没有记录时为 (0, 0)。 */
    fun folderScroll(route: TabRoute.Folder): Pair<Int, Int> = folderScroll[scrollKey(route)] ?: (0 to 0)

    suspend fun saveFolderScroll(route: TabRoute.Folder, index: Int, offset: Int) {
        val key = scrollKey(route)
        val next = index to offset
        if (folderScroll[key] == next) return
        folderScroll[key] = next
        writeFolderScroll()
    }

    /** 保存返回栈，同时丢掉已经不在栈里的文件夹的滚动位置。 */
    suspend fun saveFolderStack(stack: List<TabRoute.Folder>) {
        val keys = stack.mapTo(HashSet(), ::scrollKey)
        folderScroll.keys.retainAll(keys)
        val encodedStack = stack.joinToString("\n", transform = ::encodeFolder)
        val encodedScroll = encodeFolderScroll()
        context.snapshotStore.edit { prefs ->
            if (prefs[Keys.FOLDER_STACK] != encodedStack) prefs[Keys.FOLDER_STACK] = encodedStack
            if (prefs[Keys.FOLDER_SCROLL] != encodedScroll) prefs[Keys.FOLDER_SCROLL] = encodedScroll
        }
    }

    private fun encodeFolderScroll(): String =
        folderScroll.entries.sortedBy { it.key }.joinToString("\n") { (key, pos) -> "$key\t${pos.first}\t${pos.second}" }

    private suspend fun writeFolderScroll() {
        val encoded = encodeFolderScroll()
        context.snapshotStore.edit { prefs ->
            if (prefs[Keys.FOLDER_SCROLL] != encoded) prefs[Keys.FOLDER_SCROLL] = encoded
        }
    }

    private fun scrollKey(route: TabRoute.Folder) = "${route.folderId}:${route.relativePath}"

    // 路径和标题里不会有制表符和换行（文件名不允许）
    private fun encodeFolder(route: TabRoute.Folder) = "${route.folderId}\t${route.relativePath}\t${route.title}"

    private fun decodeFolder(line: String): TabRoute.Folder? {
        val parts = line.split('\t')
        if (parts.size < 3) return null
        return TabRoute.Folder(parts[0].toLongOrNull() ?: return null, parts[1], parts[2])
    }

    private fun encodeTab(tab: Tab): String = when (tab) {
        is Tab.PinnedArtist -> "ARTIST\t${tab.nameKey}\t${tab.name}"
        else -> tab.key
    }

    private fun decodeTab(line: String): Tab? {
        val parts = line.split('\t')
        return when (parts[0]) {
            Tab.Folders.key -> Tab.Folders
            Tab.Artists.key -> Tab.Artists
            Tab.Playlists.key -> Tab.Playlists
            "ARTIST" -> parts.getOrNull(1)?.let { Tab.PinnedArtist(it, parts.getOrNull(2) ?: it) }
            else -> null
        }
    }
}
