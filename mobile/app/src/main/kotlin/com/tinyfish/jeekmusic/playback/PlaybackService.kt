package com.tinyfish.jeekmusic.playback

import android.app.AlarmManager
import android.content.Intent
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import androidx.lifecycle.DefaultLifecycleObserver
import androidx.lifecycle.LifecycleOwner
import androidx.lifecycle.ProcessLifecycleOwner
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.MediaMetadata
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.Timeline
import androidx.media3.session.LibraryResult
import androidx.media3.session.MediaLibraryService
import androidx.media3.session.MediaSession
import androidx.media3.session.MediaController
import androidx.annotation.OptIn
import androidx.media3.common.util.UnstableApi
import androidx.media3.session.CommandButton
import androidx.media3.session.SessionCommand
import androidx.media3.session.SessionError
import androidx.media3.session.SessionResult
import com.google.common.util.concurrent.Futures
import com.google.common.util.concurrent.ListenableFuture
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.online.AutoFetcher
import com.tinyfish.jeekmusic.data.db.TrackDao
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.library.QueueSourceRepository
import com.tinyfish.jeekmusic.data.library.LibraryRepository
import com.tinyfish.jeekmusic.data.library.EmbedDownloadedScheduler
import com.tinyfish.jeekmusic.data.library.PlayingFiles
import com.tinyfish.jeekmusic.data.settings.LowPowerMode
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import dagger.hilt.android.AndroidEntryPoint
import kotlinx.coroutines.CoroutineExceptionHandler
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.guava.future
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import kotlinx.coroutines.guava.await
import javax.inject.Inject

@AndroidEntryPoint
class PlaybackService : MediaLibraryService() {

    @Inject lateinit var playerFactory: PlayerFactory
    @Inject lateinit var library: LibraryRepository
    @Inject lateinit var persistence: QueuePersistence
    @Inject lateinit var settings: SettingsRepository
    @Inject lateinit var trackDao: TrackDao
    @Inject lateinit var autoFetcher: AutoFetcher
    @Inject lateinit var sources: QueueSourceRepository
    @Inject lateinit var playingFiles: PlayingFiles
    @Inject lateinit var embedDownloaded: EmbedDownloadedScheduler
    @Inject lateinit var playbackLog: PlaybackLog
    @Inject lateinit var uriResolver: com.tinyfish.jeekmusic.data.scanner.AudioUriResolver
    @Inject lateinit var logicalQueueStore: LogicalQueueStore
    @Inject lateinit var folderPlayback: FolderPlaybackStore
    @Inject lateinit var lanSync: com.tinyfish.jeekmusic.data.sync.LanSyncService

    private val scope = CoroutineScope(
        SupervisorJob() + Dispatchers.Main.immediate + CoroutineExceptionHandler { _, error ->
            if (::playbackLog.isInitialized) playbackLog.add("playback coroutine failed: ${error.javaClass.simpleName}: ${error.message}")
        },
    )
    private val mainHandler = Handler(Looper.getMainLooper())
    private var session: MediaLibrarySession? = null
    private var navigationController: ListenableFuture<MediaController>? = null
    private lateinit var sleepTimer: SleepTimer
    private lateinit var offload: OffloadController
    private lateinit var diagnostics: PlaybackDiagnostics
    private lateinit var queue: QueueController
    private var sleepStatus = SleepTimer.Status()
    private val foregroundObserver = object : DefaultLifecycleObserver {
        override fun onStart(owner: LifecycleOwner) {
            sleepTimer.checkNow()
            publishExtras()
        }
    }

    /** 上一次出错的歌和时间：同一首歌短时间内再出错才跳到下一首（需求 P-14）。 */
    private var lastErrorIndex = -1
    private var lastErrorAt = 0L

    /** 用户已经设置过队列时，不再用恢复的队列覆盖。 */
    private var queueTouched = false
    private var modeTouched = false
    private var modeRestored = false
    private var restoring = false
    private var saveQueueJob: Job? = null
    private var progressJob: Job? = null
    private var fetchJob: Job? = null
    private var playingFilesJob: Job? = null
    private var modesRestoreJob: Job? = null
    private var restoreJob: Job? = null
    private var filterPlaySeq = 0L

    override fun onCreate() {
        super.onCreate()
        val audioTrackProbe = AudioTrackProbe()
        val player = playerFactory.create(audioTrackProbe)
        // 显式上一首/下一首共享跳转后播放的行为；自动曲尾、错误恢复和队列管理仍使用原播放器。
        val sessionPlayer = NextAlwaysPlayer(player,
            beforeNavigation = { queue.navigate(it) }, cancelNavigation = { queue.cancelNavigation() },
            nextTarget = { queue.nextTarget() }, afterNavigation = { queue.removeDepartedAnchor() }, requestPlay = ::playAfterNavigation)
        val session = MediaLibrarySession.Builder(this, sessionPlayer, LibraryCallback()).build()
        this.session = session

        sleepTimer = SleepTimer(player, scope, wakeupScheduler = sleepWakeupScheduler()) { status ->
            val previous = sleepStatus
            sleepStatus = status
            if (status != previous) {
                playbackLog.add(
                    when {
                        status.endElapsedMs > 0 -> "sleep timer: until ${status.endElapsedMs}ms (finishSong=${status.finishSong})"
                        status.songsLeft > 0 -> "sleep timer: ${status.songsLeft} song(s) left (finishSong=${status.finishSong})"
                        else -> "sleep timer: off"
                    },
                )
            }
            publishExtras()
        }
        queue = QueueController(player, scope, sources::tracks, sources::title,
            mediaItemOf = { track, manual -> MediaItemMapper.toMediaItem(track, manual, uriResolver.resolveSync(track)) },
            onEndedWhileLoading = { sessionPlayer.seekToNextMediaItem() },
            tracksByIds = library::tracksByIds,
            onQueueChanged = { structureChanged -> syncLogicalQueue(player, structureChanged) }) { context ->
            publishExtras()
            scope.launch { persistence.saveContext(context) }
        }
        ProcessLifecycleOwner.get().lifecycle.addObserver(foregroundObserver)
        offload = OffloadController(this, player, playbackLog).also { it.start() }
        // 这台设备的 offload 不可靠：马上改用普通播放，并把"低功耗播放"设为关闭（需求 P-14）
        diagnostics = PlaybackDiagnostics(player, playbackLog, scope, audioTrackProbe) {
            offload.disableForSession()
            scope.launch { settings.setLowPowerMode(LowPowerMode.OFF) }
        }.also { it.start() }
        scope.launch { settings.settings.collect { offload.mode = it.lowPowerMode } }

        player.addListener(PersistenceListener(player))
        player.addListener(FetchListener(player))
        player.addListener(object : Player.Listener {
            override fun onEvents(player: Player, events: Player.Events) {
                if (events.containsAny(
                        Player.EVENT_MEDIA_ITEM_TRANSITION, Player.EVENT_TIMELINE_CHANGED, Player.EVENT_PLAYBACK_STATE_CHANGED,
                        Player.EVENT_SHUFFLE_MODE_ENABLED_CHANGED, Player.EVENT_REPEAT_MODE_CHANGED,
                    )
                ) {
                    updatePlayingFiles(player)
                }
            }
        })
        // 通知栏、锁屏上的随机播放开关跟着当前状态换图标（需求 P-13）
        player.addListener(object : Player.Listener {
            @OptIn(UnstableApi::class)
            override fun onShuffleModeEnabledChanged(shuffleModeEnabled: Boolean) {
                session.setMediaButtonPreferences(listOf(shuffleButton(shuffleModeEnabled)))
            }
        })
        // 当前歌曲的封面换了（播放时获取、批量获取、手动选择都会）：通知栏、锁屏按地址缓存图片，换个带版本号的地址才会重新加载
        scope.launch { ArtworkVersions.versions.collect { refreshArtwork(player) } }
        modesRestoreJob = scope.launch { restoreModes(player) }
        restoreJob = scope.launch {
            modesRestoreJob?.join()
            uriResolver.warmUp()
            restoreQueue(player)
        }
    }

    override fun onGetSession(controllerInfo: MediaSession.ControllerInfo): MediaLibrarySession? = session

    /** 不能直接 player.play()：MediaSession 在 Android 12/12L 会先检查能否启动前台服务。 */
    private fun playAfterNavigation(isStillValid: () -> Boolean) {
        val currentSession = session ?: return
        val controller = navigationController ?: MediaController.Builder(this, currentSession.token).buildAsync()
            .also { navigationController = it }
        scope.launch {
            try {
                val connected = controller.await()
                if (isStillValid() && connected.isCommandAvailable(Player.COMMAND_PLAY_PAUSE)) connected.play()
            } catch (error: CancellationException) {
                throw error
            } catch (error: Exception) {
                if (navigationController === controller) {
                    MediaController.releaseFuture(controller)
                    navigationController = null
                }
                playbackLog.add("navigation play controller failed: ${error.javaClass.simpleName}")
            }
        }
    }

    override fun onTaskRemoved(rootIntent: Intent?) {
        val player = session?.player
        savePositionBlocking()
        if (player == null || !player.playWhenReady || player.mediaItemCount == 0 ||
            player.playbackState == Player.STATE_ENDED
        ) {
            stopSelf()
        }
    }

    override fun onDestroy() {
        savePositionBlocking()
        ProcessLifecycleOwner.get().lifecycle.removeObserver(foregroundObserver)
        sleepTimer.release()
        offload.stop()
        diagnostics.stop()
        embedDownloaded.scheduleFor(playingFiles.update(emptySet()))
        scope.cancel()
        navigationController?.let(MediaController::releaseFuture)
        navigationController = null
        session?.run {
            if (player.mediaItemCount == 0) logicalQueueStore.clear()
            player.release()
            release()
        }
        session = null
        super.onDestroy()
    }

    private suspend fun restoreModes(player: Player) {
        val modes = persistence.restoreModes()
        if (!modeTouched) {
            restoring = true
            try {
                queue.restoreShuffle(modes.shuffle)
                player.repeatMode = modes.repeatMode
            } finally {
                restoring = false
            }
        }
        modeRestored = true
    }

    /** 恢复上次的队列，但不开始播放、也不准备，用户点播放时再准备（省电，docs/design.md §7.5）。 */
    private suspend fun restoreQueue(player: Player) {
        val restored = persistence.restoreEntries() ?: return
        if (queueTouched || player.mediaItemCount > 0) return
        val range = queue.computeWindowRange(restored.entries.size, restored.index)
        val windowEntries = restored.entries.subList(range.first, range.last + 1)
        val byId = withContext(Dispatchers.IO) {
            library.tracksByIds(windowEntries.map { it.trackId }.distinct()).associateBy { it.id }
        }
        val windowItems = withContext(Dispatchers.Default) {
            windowEntries.mapNotNull { entry ->
                byId[entry.trackId]?.let { track ->
                    MediaItemMapper.toMediaItem(track, manual = entry.manual, uri = uriResolver.resolve(track))
                }
            }
        }
        if (windowItems.isEmpty() || queueTouched || player.mediaItemCount > 0) return
        // 若窗口内个别曲目在恢复瞬间被删除，对齐逻辑队列与窗口范围避免索引错位
        val validEntries: List<QueueEntry>
        val validIndex: Int
        val validOffset: Int
        if (windowItems.size == windowEntries.size) {
            validEntries = restored.entries
            validIndex = restored.index
            validOffset = range.first
        } else {
            val missingWindowIds = windowEntries.mapNotNull { if (it.trackId !in byId) it.trackId else null }.toSet()
            var adjustedIndex = 0
            val filtered = ArrayList<QueueEntry>(restored.entries.size)
            restored.entries.forEachIndexed { idx, entry ->
                if (entry.trackId in missingWindowIds) return@forEachIndexed
                if (idx == restored.index) adjustedIndex = filtered.size
                filtered += entry
            }
            validEntries = filtered
            validIndex = adjustedIndex.coerceIn(0, (filtered.size - 1).coerceAtLeast(0))
            validOffset = range.first.coerceAtMost((filtered.size - windowItems.size).coerceAtLeast(0))
        }
        restoring = true
        try {
            queue.restoreWindowed(
                entries = validEntries,
                logicalStartIndex = validIndex,
                windowItems = windowItems,
                startOffset = validOffset,
                positionMs = restored.positionMs,
                shuffle = restored.shuffle,
                repeatMode = restored.repeatMode,
                context = restored.context,
                applyModes = !modeTouched,
            )
        } finally {
            restoring = false
        }
        queueTouched = false
    }

    private suspend fun RestoredQueue.mediaItems(): List<MediaItem> = tracks.mapIndexed { i, track ->
        MediaItemMapper.toMediaItem(track, manual = i in manual, uri = uriResolver.resolve(track))
    }

    /** 按 elapsedRealtime 预约系统唤醒，避免熄屏 / offload 休眠期间睡眠定时延迟或漏触发。 */
    private fun sleepWakeupScheduler(): WakeupScheduler {
        val alarmManager = getSystemService(AlarmManager::class.java)
        return WakeupScheduler { triggerAtElapsedMs, onTrigger ->
            if (alarmManager == null) return@WakeupScheduler {}
            val listener = AlarmManager.OnAlarmListener { onTrigger() }
            runCatching {
                alarmManager.set(AlarmManager.ELAPSED_REALTIME_WAKEUP, triggerAtElapsedMs, "jeek_sleep_timer", listener, mainHandler)
            }
            return@WakeupScheduler { runCatching { alarmManager.cancel(listener) } }
        }
    }

    /** 同步完整逻辑队列快照到进程内存储；窗口外逻辑变更也触发防抖持久化，避免漏保存。 */
    private fun syncLogicalQueue(player: Player, structureChanged: Boolean) {
        if (!::queue.isInitialized) return
        if (structureChanged) {
            logicalQueueStore.updateStructure(queue.logicalSnapshot(), queue.logicalIndex())
            scheduleSaveQueue(player)
        } else {
            logicalQueueStore.updateCurrentIndex(queue.logicalIndex())
        }
    }

    private fun scheduleSaveQueue(player: Player) {
        if (restoring) return
        queueTouched = true
        saveQueueJob?.cancel()
        saveQueueJob = scope.launch {
            delay(1_000)
            persistence.saveQueue(savedItemsOf(player))
            saveState(player)
        }
    }

    /** 睡眠定时状态和队列来自的列表名称，界面通过会话的 extras 读取。 */
    private fun publishExtras() {
        val status = sleepStatus
        session?.sessionExtras = Bundle().apply {
            putLong(PlaybackCommands.EXTRA_SLEEP_END, status.endElapsedMs)
            putInt(PlaybackCommands.EXTRA_SLEEP_SONGS, status.songsLeft)
            putBoolean(PlaybackCommands.EXTRA_SLEEP_FINISH_SONG, status.finishSong)
            if (::queue.isInitialized) {
                queue.context?.let { putString(PlaybackCommands.EXTRA_SOURCE_TITLE, it.title) }
            }
        }
    }

    /** 当前歌曲的封面地址加上版本号；只改元数据，Media3 不会打断播放。 */
    /**
     * 播放器正在用的文件：准备好（或正在缓冲）时的当前这首和下一首（无缝播放会提前加载）。
     * 不再用的文件如果有推迟的写入，现在写进去（需求 P-14，[PlayingFiles]）。
     */
    private fun updatePlayingFiles(player: Player) {
        val active = player.playbackState == Player.STATE_READY || player.playbackState == Player.STATE_BUFFERING
        val ids = if (!active) emptyList() else listOf(player.currentMediaItemIndex, player.nextMediaItemIndex)
            .filter { it in 0 until player.mediaItemCount }
            .mapNotNull { MediaItemMapper.trackId(player.getMediaItemAt(it).mediaId) }
        playingFilesJob?.cancel()
        playingFilesJob = scope.launch {
            val keys = ids.mapNotNull { trackDao.fileKeyById(it) }.toSet()
            embedDownloaded.scheduleFor(playingFiles.update(keys))
        }
    }

    private fun refreshArtwork(player: Player) {
        val index = player.currentMediaItemIndex
        if (index !in 0 until player.mediaItemCount) return
        val item = player.getMediaItemAt(index)
        val trackId = MediaItemMapper.trackId(item.mediaId) ?: return
        val uri = ArtworkVersions.withVersion(MediaItemMapper.artworkUri(trackId, large = true), ArtworkVersions.versions.value)
        if (item.mediaMetadata.artworkUri == uri) return
        player.replaceMediaItem(index, item.buildUpon().setMediaMetadata(item.mediaMetadata.buildUpon().setArtworkUri(uri).build()).build())
    }

    /**
     * 换歌时：先确保封面地址是最新的；自动获取打开时，为这首歌获取缺少的封面和歌词（需求 C-3、LY-8，[AutoFetcher]）。
     * 稍等一下再查，快速连续切歌时只查最后停下的那首；已经开始的获取不因切歌而中断（另起一个协程）。
     */
    private inner class FetchListener(private val player: Player) : Player.Listener {
        override fun onMediaItemTransition(mediaItem: MediaItem?, reason: Int) {
            refreshArtwork(player)
            val trackId = mediaItem?.mediaId?.let(MediaItemMapper::trackId)
            fetchJob?.cancel()
            if (trackId == null) return
            fetchJob = scope.launch {
                delay(FETCH_DELAY_MS)
                val track = trackDao.byId(trackId) ?: return@launch
                scope.launch { autoFetcher.fetchFor(track) }
            }
        }
    }

    /**
     * 通知栏、锁屏上的随机播放开关（需求 P-13）：图标表示当前的播放模式，点一下切换。
     * 系统把图标染成单色，只能靠形状区分：随机播放是交叉箭头，顺序播放是平行箭头（Media3 自带的关闭图标是灰的，像不能点）。
     */
    @OptIn(UnstableApi::class)
    private fun shuffleButton(enabled: Boolean): CommandButton =
        CommandButton.Builder(if (enabled) CommandButton.ICON_SHUFFLE_ON else CommandButton.ICON_SHUFFLE_OFF)
            .setCustomIconResId(if (enabled) R.drawable.ic_shuffle else R.drawable.ic_sequential)
            .setDisplayName(getString(if (enabled) R.string.shuffle_on else R.string.shuffle_off))
            .setSessionCommand(SessionCommand(PlaybackCommands.TOGGLE_SHUFFLE, Bundle.EMPTY))
            .setSlots(CommandButton.SLOT_OVERFLOW)
            .build()

    private fun savedItemsOf(player: Player): List<SavedQueueItem> =
        if (::queue.isInitialized) queue.savedItems()
        else List(player.mediaItemCount) { i ->
            val item = player.getMediaItemAt(i)
            SavedQueueItem(item.mediaMetadata.extras?.getString(MediaItemMapper.EXTRA_TRACK_KEY).orEmpty(), MediaItemMapper.isManual(item))
        }.filter { it.trackKey.isNotEmpty() }

    private fun saveModes(player: Player) {
        val shuffle = player.shuffleModeEnabled
        val repeat = player.repeatMode
        scope.launch { persistence.saveModes(shuffle, repeat) }
    }

    private fun saveState(player: Player) {
        val index = if (::queue.isInitialized) queue.logicalIndex() else player.currentMediaItemIndex
        val position = player.currentPosition
        if (!modeRestored && !modeTouched) {
            scope.launch { persistence.savePosition(index, position) }
            return
        }
        val shuffle = player.shuffleModeEnabled
        val repeat = player.repeatMode
        scope.launch { persistence.saveState(index, position, shuffle, repeat) }
    }

    private fun captureFolderPlaybackSnapshot(player: Player): Triple<QueueSource.Folder, Long, Long>? {
        if (restoring || !::queue.isInitialized) return null
        val source = queue.context?.source as? QueueSource.Folder ?: return null
        val current = player.currentMediaItem ?: return null
        if (MediaItemMapper.isManual(current)) return null
        val trackId = MediaItemMapper.trackId(current.mediaId) ?: return null
        val posMs = player.currentPosition.coerceAtLeast(0L)
        return Triple(source, trackId, posMs)
    }

    private suspend fun persistFolderPlaybackSnapshot(
        snapshot: Triple<QueueSource.Folder, Long, Long>,
        notifySync: Boolean,
    ) {
        val (source, trackId, posMs) = snapshot
        val track = trackDao.byId(trackId) ?: return
        if (folderPlayback.record(source, track, posMs) && notifySync) {
            lanSync.notifyFolderPlaybackChanged()
        }
    }

    private fun recordFolderPlayback(player: Player, notifySync: Boolean) {
        val snapshot = captureFolderPlaybackSnapshot(player) ?: return
        scope.launch(Dispatchers.IO) { persistFolderPlaybackSnapshot(snapshot, notifySync) }
    }

    private fun savePositionBlocking() {
        val player = session?.player ?: return
        val pendingQueue = saveQueueJob?.isActive == true
        if (pendingQueue) {
            saveQueueJob?.cancel()
            saveQueueJob = null
        }
        val items = if (pendingQueue) savedItemsOf(player) else null
        if (items == null && player.mediaItemCount == 0) return
        val index = if (::queue.isInitialized) queue.logicalIndex() else player.currentMediaItemIndex
        val position = player.currentPosition
        val saveModes = modeRestored || modeTouched
        val shuffle = player.shuffleModeEnabled
        val repeat = player.repeatMode
        val folderSnapshot = captureFolderPlaybackSnapshot(player)
        runCatching {
            runBlocking(Dispatchers.IO) {
                if (items != null) persistence.saveQueue(items)
                if (player.mediaItemCount > 0) {
                    if (saveModes) persistence.saveState(index, position, shuffle, repeat)
                    else persistence.savePosition(index, position)
                }
                if (folderSnapshot != null) {
                    val (source, trackId, posMs) = folderSnapshot
                    trackDao.byId(trackId)?.let { track ->
                        folderPlayback.record(source, track, posMs)
                    }
                }
            }
        }
    }

    /** 队列变化（防抖 1 秒）、暂停、模式变化时保存；播放中每 10 秒保存一次进度。 */
    private inner class PersistenceListener(private val player: Player) : Player.Listener {
        override fun onTimelineChanged(timeline: Timeline, reason: Int) {
            if (restoring || reason != Player.TIMELINE_CHANGE_REASON_PLAYLIST_CHANGED) return
            scheduleSaveQueue(player)
        }

        override fun onMediaItemTransition(mediaItem: MediaItem?, reason: Int) {
            if (!restoring) {
                saveState(player)
                recordFolderPlayback(player, notifySync = true)
            }
        }

        override fun onPositionDiscontinuity(
            oldPosition: Player.PositionInfo,
            newPosition: Player.PositionInfo,
            reason: Int,
        ) {
            if (!restoring && reason == Player.DISCONTINUITY_REASON_SEEK) {
                saveState(player)
                recordFolderPlayback(player, notifySync = true)
            }
        }

        override fun onShuffleModeEnabledChanged(shuffleModeEnabled: Boolean) {
            if (restoring) return
            modeTouched = true
            saveModes(player)
        }

        override fun onRepeatModeChanged(repeatMode: Int) {
            if (restoring) return
            modeTouched = true
            saveModes(player)
        }

        override fun onIsPlayingChanged(isPlaying: Boolean) {
            progressJob?.cancel()
            if (isPlaying) {
                progressJob = scope.launch {
                    while (isActive) {
                        delay(10_000)
                        saveState(player)
                        recordFolderPlayback(player, notifySync = false)
                    }
                }
            } else if (!restoring) {
                saveState(player)
                recordFolderPlayback(player, notifySync = true)
            }
        }

        /**
         * 出错时（需求 P-14）：先从出错的位置重试这首歌，并暂时不用 offload——低功耗播放的音频输出偶尔会出错，
         * 以前一出错就跳到下一首，听起来就是"歌没放完就换了"。同一首歌 30 秒内再出错（文件坏了、格式不支持等）
         * 才跳到下一首，并通知界面（需求 §4.2 健壮性）。
         */
        override fun onPlayerError(error: PlaybackException) {
            val title = player.currentMediaItem?.mediaMetadata?.title?.toString().orEmpty()
            val index = player.currentMediaItemIndex
            val position = player.currentPosition
            val now = android.os.SystemClock.elapsedRealtime()
            val repeated = index == lastErrorIndex && now - lastErrorAt < ERROR_RETRY_WINDOW_MS
            lastErrorIndex = index
            lastErrorAt = now
            playbackLog.add("error ${error.errorCodeName}: $title at ${position / 1000}s, offload=${diagnostics.offloaded}, ${if (repeated) "skip" else "retry"}")
            if (!repeated && index != C.INDEX_UNSET) {
                offload.suspendUntilNextItem()
                player.seekTo(index, position)
                player.prepare()
                player.play()
                return
            }
            session?.broadcastCustomCommand(
                SessionCommand(PlaybackCommands.EVENT_PLAYBACK_ERROR, Bundle.EMPTY),
                Bundle().apply { putString(PlaybackCommands.EXTRA_TITLE, title) },
            )
            if (player.hasNextMediaItem()) {
                player.seekToNextMediaItem()
                player.prepare()
                player.play()
            }
        }
    }

    @OptIn(UnstableApi::class)
    private inner class LibraryCallback : MediaLibrarySession.Callback {
        /**
         * 自定义命令：睡眠定时只开放给本 App 的界面；随机播放开关开放给本 App 和通知栏（锁屏、系统媒体控件跟着通知栏）。
         * 其他 App 使用 Media3 的默认命令集。
         */
        override fun onConnect(session: MediaSession, controller: MediaSession.ControllerInfo): MediaSession.ConnectionResult {
            val builder = MediaSession.ConnectionResult.AcceptedResultBuilder(session, controller)
            val own = controller.packageName == packageName
            val notification = session.isMediaNotificationController(controller)
            if (own || notification) {
                val commands = MediaSession.ConnectionResult.DEFAULT_SESSION_AND_LIBRARY_COMMANDS.buildUpon()
                    .add(SessionCommand(PlaybackCommands.TOGGLE_SHUFFLE, Bundle.EMPTY))
                if (own) {
                    commands.add(SessionCommand(PlaybackCommands.SLEEP_MINUTES, Bundle.EMPTY))
                        .add(SessionCommand(PlaybackCommands.SLEEP_SONGS, Bundle.EMPTY))
                        .add(SessionCommand(PlaybackCommands.SLEEP_CANCEL, Bundle.EMPTY))
                        .add(SessionCommand(PlaybackCommands.SLEEP_FINISH_SONG, Bundle.EMPTY))
                        .add(SessionCommand(PlaybackCommands.SLEEP_SYNC, Bundle.EMPTY))
                        .add(SessionCommand(PlaybackCommands.PLAY_SOURCE, Bundle.EMPTY))
                        .add(SessionCommand(PlaybackCommands.FOLLOW_SOURCE, Bundle.EMPTY))
                        .add(SessionCommand(PlaybackCommands.PLAY_FILTERED, Bundle.EMPTY))
                        .add(SessionCommand(PlaybackCommands.PLAY_NEXT, Bundle.EMPTY))
                        .add(SessionCommand(PlaybackCommands.ADD_TO_QUEUE, Bundle.EMPTY))
                        .add(SessionCommand(PlaybackCommands.QUEUE_SKIP_TO, Bundle.EMPTY))
                        .add(SessionCommand(PlaybackCommands.QUEUE_REMOVE, Bundle.EMPTY))
                        .add(SessionCommand(PlaybackCommands.QUEUE_MOVE, Bundle.EMPTY))
                        .add(SessionCommand(PlaybackCommands.QUEUE_REMOVE_TRACKS, Bundle.EMPTY))
                }
                builder.setAvailableSessionCommands(commands.build())
            }
            if (notification) builder.setMediaButtonPreferences(listOf(shuffleButton(session.player.shuffleModeEnabled)))
            return builder.build()
        }

        override fun onCustomCommand(
            session: MediaSession,
            controller: MediaSession.ControllerInfo,
            customCommand: SessionCommand,
            args: Bundle,
        ): ListenableFuture<SessionResult> {
            when (customCommand.customAction) {
                PlaybackCommands.SLEEP_MINUTES -> sleepTimer.startMinutes(
                    args.getInt(PlaybackCommands.EXTRA_MINUTES),
                    args.getBoolean(PlaybackCommands.EXTRA_FINISH_SONG),
                )
                PlaybackCommands.SLEEP_SONGS -> sleepTimer.startSongs(args.getInt(PlaybackCommands.EXTRA_COUNT))
                PlaybackCommands.SLEEP_CANCEL -> sleepTimer.cancel()
                PlaybackCommands.SLEEP_FINISH_SONG -> sleepTimer.setFinishSong(args.getBoolean(PlaybackCommands.EXTRA_FINISH_SONG))
                PlaybackCommands.SLEEP_SYNC -> {
                    sleepTimer.checkNow()
                    publishExtras()
                }
                PlaybackCommands.TOGGLE_SHUFFLE -> session.player.shuffleModeEnabled = !session.player.shuffleModeEnabled
                PlaybackCommands.FOLLOW_SOURCE -> {
                    val source = QueueSource.decode(args.getString(PlaybackCommands.EXTRA_SOURCE))
                        ?: return Futures.immediateFuture(SessionResult(SessionError.ERROR_BAD_VALUE))
                    recordFolderPlayback(session.player, notifySync = true)
                    queue.follow(source, args.getString(PlaybackCommands.EXTRA_SOURCE_TITLE).orEmpty())
                }
                PlaybackCommands.PLAY_FILTERED -> return handlePlayFiltered(session.player, args)
                PlaybackCommands.PLAY_SOURCE -> {
                    val source = QueueSource.decode(args.getString(PlaybackCommands.EXTRA_SOURCE))
                        ?: return Futures.immediateFuture(SessionResult(SessionError.ERROR_BAD_VALUE))
                    val title = args.getString(PlaybackCommands.EXTRA_SOURCE_TITLE).orEmpty()
                    val start = args.getInt(PlaybackCommands.EXTRA_START, -1).takeIf { it >= 0 }
                    val shuffle = if (args.containsKey(PlaybackCommands.EXTRA_SHUFFLE)) args.getBoolean(PlaybackCommands.EXTRA_SHUFFLE) else null
                    val currentMedia = session.player.currentMediaItem
                    val currentTrackId = currentMedia?.let { MediaItemMapper.trackId(it.mediaId) }
                    val currentIsManual = currentMedia?.let { MediaItemMapper.isManual(it) } == true
                    val currentEnded = session.player.playbackState == Player.STATE_ENDED
                    val currentSource = queue.context?.source
                    if (source is QueueSource.Folder && start != null) {
                        val clickedId = args.getLongArray(PlaybackCommands.EXTRA_TRACK_IDS)?.getOrNull(start)
                        if (clickedId != null && !currentEnded && !currentIsManual && currentTrackId == clickedId && currentSource == source) {
                            if (shuffle != null && shuffle != session.player.shuffleModeEnabled) {
                                session.player.shuffleModeEnabled = shuffle
                            }
                            if (!session.player.isPlaying) {
                                if (session.player.playbackState == Player.STATE_IDLE) session.player.prepare()
                                session.player.play()
                            }
                            return Futures.immediateFuture(SessionResult(SessionResult.RESULT_SUCCESS))
                        }
                    }
                    val prevSnapshot = captureFolderPlaybackSnapshot(session.player)
                    val version = queue.beginPlay()
                    withTracks(args) { tracks ->
                        if (!queue.isCurrentRequest(version)) return@withTracks
                        if (source is QueueSource.Folder) {
                            scope.launch {
                                val decision = withContext(Dispatchers.IO) {
                                    if (prevSnapshot != null) persistFolderPlaybackSnapshot(prevSnapshot, notifySync = true)
                                    folderPlayback.resolvePlayDecision(
                                        source = source,
                                        tracks = tracks,
                                        startIndex = start,
                                        shuffle = shuffle,
                                        currentSource = currentSource,
                                        currentTrackId = currentTrackId,
                                        currentIsManual = currentIsManual,
                                        currentEnded = currentEnded,
                                    )
                                }
                                if (!queue.isCurrentRequest(version)) return@launch
                                when (decision) {
                                    FolderPlayDecision.KeepOrResumeCurrent -> {
                                        if (!session.player.isPlaying) {
                                            if (session.player.playbackState == Player.STATE_IDLE) session.player.prepare()
                                            session.player.play()
                                        }
                                    }
                                    is FolderPlayDecision.Play -> {
                                        queue.play(source, title, tracks, decision.startIndex, shuffle, startPositionMs = decision.startPositionMs)
                                    }
                                }
                            }
                        } else {
                            if (prevSnapshot != null) {
                                scope.launch(Dispatchers.IO) { persistFolderPlaybackSnapshot(prevSnapshot, notifySync = true) }
                            }
                            queue.play(source, title, tracks, start, shuffle)
                        }
                    }
                }
                PlaybackCommands.PLAY_NEXT -> withTracks(args) { queue.playNext(it) }
                PlaybackCommands.ADD_TO_QUEUE -> withTracks(args) { queue.addToQueue(it) }
                PlaybackCommands.QUEUE_SKIP_TO -> queue.skipTo(args.getInt(PlaybackCommands.EXTRA_INDEX, -1))
                PlaybackCommands.QUEUE_REMOVE -> queue.removeAt(args.getInt(PlaybackCommands.EXTRA_INDEX, -1))
                PlaybackCommands.QUEUE_MOVE -> queue.move(
                    args.getInt(PlaybackCommands.EXTRA_FROM_INDEX, -1),
                    args.getInt(PlaybackCommands.EXTRA_TO_INDEX, -1),
                )
                PlaybackCommands.QUEUE_REMOVE_TRACKS -> {
                    val ids = args.getLongArray(PlaybackCommands.EXTRA_TRACK_IDS)?.toSet().orEmpty()
                    queue.removeTracks(ids)
                }
                else -> return Futures.immediateFuture(SessionResult(SessionError.ERROR_NOT_SUPPORTED))
            }
            return Futures.immediateFuture(SessionResult(SessionResult.RESULT_SUCCESS))
        }

        override fun onGetLibraryRoot(
            session: MediaLibrarySession,
            browser: MediaSession.ControllerInfo,
            params: LibraryParams?,
        ): ListenableFuture<LibraryResult<MediaItem>> {
            val root = MediaItem.Builder()
                .setMediaId(ROOT_ID)
                .setMediaMetadata(MediaMetadata.Builder().setIsBrowsable(true).setIsPlayable(false).build())
                .build()
            return Futures.immediateFuture(LibraryResult.ofItem(root, params))
        }

        /**
         * Controller 只传 mediaId（"track:<id>"），这里从数据库补全播放 URI 和元数据。
         * 找不到的歌曲（已被删除）直接丢弃。
         */
        override fun onAddMediaItems(
            mediaSession: MediaSession,
            controller: MediaSession.ControllerInfo,
            mediaItems: List<MediaItem>,
        ): ListenableFuture<List<MediaItem>> = scope.future {
            queueTouched = true
            uriResolver.warmUp()
            val ids = mediaItems.mapNotNull { MediaItemMapper.trackId(it.mediaId) }
            library.tracksByIds(ids).map { track -> MediaItemMapper.toMediaItem(track, uri = uriResolver.resolve(track)) }
        }

        /** 系统媒体控件的"恢复播放"（需求 P-7）。 */
        override fun onPlaybackResumption(
            mediaSession: MediaSession,
            controller: MediaSession.ControllerInfo,
            isForPlayback: Boolean,
        ): ListenableFuture<MediaSession.MediaItemsWithStartPosition> = scope.future {
            uriResolver.warmUp()
            val restored = persistence.restore() ?: throw UnsupportedOperationException("nothing to resume")
            restoring = true
            try {
                if (!modeTouched) {
                    queue.restoreShuffle(restored.shuffle)
                    mediaSession.player.repeatMode = restored.repeatMode
                }
                queue.restoreContext(restored.context)
            } finally {
                restoring = false
            }
            modeRestored = true
            MediaSession.MediaItemsWithStartPosition(
                restored.mediaItems(),
                restored.index,
                restored.positionMs,
            )
        }
    }

    /** 筛选窗口点播放/下一首时，等队列恢复与最新筛选完成后立即按新筛选结果播放。 */
    private fun handlePlayFiltered(sessionPlayer: Player, args: Bundle): ListenableFuture<SessionResult> {
        val skipCurrent = args.getBoolean(PlaybackCommands.EXTRA_SKIP_CURRENT, false)
        val fallbackSource = QueueSource.decode(args.getString(PlaybackCommands.EXTRA_SOURCE))
        val fallbackTitle = args.getString(PlaybackCommands.EXTRA_SOURCE_TITLE).orEmpty()
        val token = ++filterPlaySeq
        return scope.future {
            try {
                restoreJob?.join()
                if (token != filterPlaySeq) return@future SessionResult(SessionResult.RESULT_SUCCESS)
                val version = queue.currentGeneration()
                val activeContext = queue.context
                val source = activeContext?.source ?: fallbackSource
                val title = activeContext?.title ?: fallbackTitle
                if (source == null) {
                    resumeOrSkip(sessionPlayer, skipCurrent)
                    return@future SessionResult(SessionResult.RESULT_SUCCESS)
                }
                val tracks = sources.currentTracks(source)
                val resolvedTitle = sources.title(source, title)
                if (token != filterPlaySeq || !queue.isCurrentRequest(version)) {
                    return@future SessionResult(SessionResult.RESULT_SUCCESS)
                }
                queueTouched = true
                when (queue.applyFiltered(source, resolvedTitle, tracks)) {
                    FilteredPlayResult.EMPTY -> SessionResult(
                        SessionResult.RESULT_SUCCESS,
                        Bundle().apply { putBoolean(PlaybackCommands.EXTRA_EMPTY, true) },
                    )
                    FilteredPlayResult.PLAYED_NEW -> SessionResult(SessionResult.RESULT_SUCCESS)
                    FilteredPlayResult.CURRENT_MATCHED -> {
                        resumeOrSkip(sessionPlayer, skipCurrent)
                        SessionResult(SessionResult.RESULT_SUCCESS)
                    }
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                playbackLog.add("playFiltered failed: ${e.javaClass.simpleName}: ${e.message}")
                SessionResult(SessionError.ERROR_UNKNOWN)
            }
        }
    }

    private fun resumeOrSkip(sessionPlayer: Player, skipCurrent: Boolean) {
        if (skipCurrent) {
            sessionPlayer.seekToNextMediaItem()
        } else {
            if (sessionPlayer.playbackState == Player.STATE_IDLE) sessionPlayer.prepare()
            if (sessionPlayer.playbackState == Player.STATE_ENDED) sessionPlayer.seekToDefaultPosition()
            sessionPlayer.play()
        }
    }

    /** 命令参数里的歌曲 id 换成歌曲（按原来的顺序，找不到的跳过）再交给 [block]。 */
    private fun withTracks(args: Bundle, block: (List<TrackEntity>) -> Unit) {
        val ids = args.getLongArray(PlaybackCommands.EXTRA_TRACK_IDS)?.toList().orEmpty()
        queueTouched = true
        scope.launch {
            modesRestoreJob?.join()
            block(library.tracksByIds(ids))
        }
    }

    private companion object {
        const val ROOT_ID = "root"
    }
}

/** 界面与播放服务之间的自定义命令和事件。 */
object PlaybackCommands {
    const val SLEEP_MINUTES = "jeek.sleep.minutes"
    const val SLEEP_SONGS = "jeek.sleep.songs"
    const val SLEEP_CANCEL = "jeek.sleep.cancel"
    const val SLEEP_FINISH_SONG = "jeek.sleep.finish_song"
    const val SLEEP_SYNC = "jeek.sleep.sync"
    const val TOGGLE_SHUFFLE = "jeek.shuffle.toggle"
    const val PLAY_SOURCE = "jeek.queue.play_source"
    const val FOLLOW_SOURCE = "jeek.queue.follow_source"
    const val PLAY_FILTERED = "jeek.queue.play_filtered"
    const val PLAY_NEXT = "jeek.queue.play_next"
    const val ADD_TO_QUEUE = "jeek.queue.add"
    const val QUEUE_SKIP_TO = "jeek.queue.skip_to"
    const val QUEUE_REMOVE = "jeek.queue.remove"
    const val QUEUE_MOVE = "jeek.queue.move"
    const val QUEUE_REMOVE_TRACKS = "jeek.queue.remove_tracks"
    const val EVENT_PLAYBACK_ERROR = "jeek.event.playback_error"

    const val EXTRA_MINUTES = "minutes"
    const val EXTRA_FINISH_SONG = "finish_song"
    const val EXTRA_COUNT = "count"
    const val EXTRA_TITLE = "title"
    const val EXTRA_SLEEP_END = "sleep_end_elapsed"
    const val EXTRA_SLEEP_SONGS = "sleep_songs_left"
    const val EXTRA_SLEEP_FINISH_SONG = "sleep_finish_song"
    const val EXTRA_SOURCE = "source"
    const val EXTRA_SOURCE_TITLE = "source_title"
    const val EXTRA_TRACK_IDS = "track_ids"
    const val EXTRA_START = "start"
    const val EXTRA_SHUFFLE = "shuffle"
    const val EXTRA_SKIP_CURRENT = "skip_current"
    const val EXTRA_EMPTY = "empty"
    const val EXTRA_INDEX = "index"
    const val EXTRA_FROM_INDEX = "from_index"
    const val EXTRA_TO_INDEX = "to_index"
}

/** 换歌后等这么久再获取封面和歌词：快速连续切歌时只查最后停下的那首。 */
private const val FETCH_DELAY_MS = 2_000L

/** 同一首歌在这段时间内第二次出错才跳到下一首。 */
private const val ERROR_RETRY_WINDOW_MS = 30_000L
