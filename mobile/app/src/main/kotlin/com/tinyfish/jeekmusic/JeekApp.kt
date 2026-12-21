package com.tinyfish.jeekmusic

import android.app.Application
import android.util.Log
import androidx.room.InvalidationTracker
import androidx.work.Configuration
import coil3.ImageLoader
import coil3.PlatformContext
import coil3.SingletonImageLoader
import com.tinyfish.jeekmusic.data.cover.ArtworkFetcher
import com.tinyfish.jeekmusic.data.cover.ArtworkKeyer
import com.tinyfish.jeekmusic.data.cover.CoverStore
import com.tinyfish.jeekmusic.data.db.JeekDatabase
import com.tinyfish.jeekmusic.data.filter.SongSorter
import com.tinyfish.jeekmusic.startup.StartupSnapshot
import dagger.Lazy
import dagger.hilt.android.HiltAndroidApp
import javax.inject.Inject

/**
 * 启动关键路径上的类：onCreate 里不要做任何同步的重活（见 docs/design.md §9）。
 * WorkManager 按需初始化（第一次调度分析任务时），不在启动时初始化（§9.3）。
 */
@HiltAndroidApp
class JeekApp : Application(), Configuration.Provider, SingletonImageLoader.Factory {

    @Inject lateinit var snapshot: StartupSnapshot
    @Inject lateinit var database: Lazy<JeekDatabase>
    @Inject lateinit var lanSync: Lazy<com.tinyfish.jeekmusic.data.sync.LanSyncService>
    @Inject lateinit var songSorter: Lazy<SongSorter>
    @Inject lateinit var coverStore: Lazy<CoverStore>

    override fun newImageLoader(context: PlatformContext): ImageLoader =
        ImageLoader.Builder(context)
            .components {
                add(ArtworkKeyer())
                add(ArtworkFetcher.Factory { coverStore.get() })
            }
            .build()

    /**
     * 主线程上只发起两个后台任务，都不等待（docs/design.md §9.2）：
     * 读启动快照（冷启动时 DataStore 初始化要 100ms 以上）、打开数据库（模拟器上要几百毫秒）。
     * 界面需要它们时通常已经准备好了。
     */
    override fun onCreate() {
        super.onCreate()
        snapshot.preload()
        Thread({
            runCatching {
                val db = database.get()
                db.openHelper.writableDatabase
                // 预同步核心表 Room 触发器：避免首次切换到文件夹/固定艺术家时，
                // 新订阅的 Room Flow 在 syncTriggers() 里被后台同步写事务卡住。
                db.invalidationTracker.addObserver(
                    object : InvalidationTracker.Observer(CORE_OBSERVED_TABLES) {
                        override fun onInvalidated(tables: Set<String>) = Unit
                    },
                )
                songSorter.get().warmup()
                lanSync.get().startRecovery()
                lanSync.get().initializeAutomation()
            }
        }, "db-warmup").start()
    }

    override val workManagerConfiguration: Configuration
        get() = Configuration.Builder().setMinimumLoggingLevel(Log.INFO).build()

    private companion object {
        val CORE_OBSERVED_TABLES = arrayOf(
            "library_folder",
            "track",
            "artist",
            "track_artist",
            "pinned_tab",
            "playlist",
            "playlist_item",
            "track_tag",
            "track_language",
            "sync_group_row",
        )
    }
}
