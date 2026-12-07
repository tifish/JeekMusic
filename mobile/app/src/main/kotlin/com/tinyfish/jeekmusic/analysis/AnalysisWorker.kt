package com.tinyfish.jeekmusic.analysis

import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.os.BatteryManager
import android.os.Process
import android.os.SystemClock
import android.util.Log
import androidx.work.BackoffPolicy
import androidx.work.Constraints
import androidx.work.CoroutineWorker
import androidx.work.Data
import androidx.work.ExistingWorkPolicy
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.WorkInfo
import androidx.work.WorkManager
import androidx.work.WorkerParameters
import androidx.work.workDataOf
import com.tinyfish.jeekmusic.data.db.TagDao
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.db.TrackFeaturesEntity
import com.tinyfish.jeekmusic.data.scanner.MediaStoreSource
import com.tinyfish.jeekmusic.data.settings.AnalysisMode
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import dagger.hilt.EntryPoint
import dagger.hilt.InstallIn
import dagger.hilt.android.EntryPointAccessors
import dagger.hilt.android.qualifiers.ApplicationContext
import dagger.hilt.components.SingletonComponent
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.withContext
import kotlinx.coroutines.guava.await
import java.util.UUID
import java.util.concurrent.TimeUnit
import javax.inject.Inject
import javax.inject.Singleton

/**
 * 后台分析（docs/design.md §6.5）。每次最多处理 300 首或 8 分钟，到上限后提交一个后续任务接着做；
 * 被系统停止时立即退出（已分析的结果都已保存）。
 */
class AnalysisWorker(context: Context, params: WorkerParameters) : CoroutineWorker(context, params) {

    @EntryPoint
    @InstallIn(SingletonComponent::class)
    interface Dependencies {
        fun tagDao(): TagDao
        fun decoder(): PcmDecoder
        fun tagger(): AudioTagger
        fun tags(): TagRepository
        fun scheduler(): AnalysisScheduler
        fun settings(): SettingsRepository
    }

    override suspend fun doWork(): Result = withContext(Dispatchers.IO) {
        Process.setThreadPriority(Process.THREAD_PRIORITY_BACKGROUND)
        val deps = EntryPointAccessors.fromApplication(applicationContext, Dependencies::class.java)
        if (!inputData.getBoolean(KEY_IGNORE_CHARGING, false) && deps.settings().current().analysisMode == AnalysisMode.MANUAL)
            return@withContext Result.success()
        val deadline = SystemClock.elapsedRealtime() + MAX_RUN_MS
        deps.tags().recomputeAll() // promote only verified v5 bases that need no new audio before querying pending work
        val batch = deps.tagDao().pending(TagRepository.ANALYZER_VERSION, MAX_TRACKS)
        var done = 0
        setProgress(workDataOf(KEY_DONE to 0, KEY_TOTAL to batch.size))
        try {
            for (track in batch) {
                if (isStopped || SystemClock.elapsedRealtime() > deadline) break
                val retained = deps.tagDao().currentFeatures(track.trackKey)?.takeIf { it.analyzerVersion == 5 && it.complete() }
                val result = if (retained != null) {
                    val uri = MediaStoreSource.contentUri(track.volumeName,track.mediaStoreId)
                    WorkoutAnalysis.complete(track,retained,{ w,check -> deps.decoder().decode(uri,listOf(w),checkCancelled=check) },reuseBase=true)
                } else analyze(deps.decoder(),deps.tagger(),track)
                deps.tagDao().saveFeatures(result)
                done++
                setProgress(workDataOf(KEY_DONE to done, KEY_TOTAL to batch.size))
                if (done % 25 == 0) deps.tags().recomputeAll()
            }
        } finally {
            deps.tagger().close()
        }
        deps.tags().recomputeAll()
        Log.i(TAG, "analyzed $done tracks")
        // 被系统停止（比如拔掉了充电器）：交给 WorkManager 在条件满足时重试
        if (isStopped) return@withContext Result.retry()
        // 达到单次上限还有剩余：提交后续任务接着做
        if (batch.size == MAX_TRACKS || done < batch.size) {
            deps.scheduler().continueLater(inputData.getBoolean(KEY_IGNORE_CHARGING, false))
        }
        Result.success()
    }

    private suspend fun analyze(decoder: PcmDecoder, tagger: AudioTagger, track: TrackEntity): TrackFeaturesEntity {
        val uri = MediaStoreSource.contentUri(track.volumeName, track.mediaStoreId)
        return TrackAnalyzer.analyze(track,
            { window, check -> decoder.decode(uri, listOf(window), checkCancelled = check) },
            { pcm, check -> tagger.analyzeWindows(pcm, check).let { it.first?.let(AudioTagger::scores) to it.second } })
    }

    companion object {
        const val TAG = "AnalysisWorker"
        const val KEY_IGNORE_CHARGING = "ignore_charging"
        const val KEY_DONE = "done"
        const val KEY_TOTAL = "total"
        const val TAG_REQUIRES_CHARGING = "requires_charging"
        const val TAG_IGNORE_CHARGING = "ignore_charging"
        private const val MAX_TRACKS = 300
        private const val MAX_RUN_MS = 8 * 60_000L
    }
}

enum class AnalysisState { IDLE, WAITING_CHARGING, WAITING_BATTERY, STARTING, RUNNING }

enum class AnalysisStartResult { STARTED, WAITING_BATTERY, ALREADY_RUNNING }

data class AnalysisStatus(
    val state: AnalysisState = AnalysisState.IDLE,
    val done: Int = 0,
    val total: Int = 0,
) {
    val active: Boolean get() = state == AnalysisState.STARTING || state == AnalysisState.RUNNING
    val cancellable: Boolean get() = active || state == AnalysisState.WAITING_BATTERY
}

internal data class AnalysisWorkSnapshot(
    val id: UUID,
    val state: WorkInfo.State,
    val tags: Set<String>,
    val done: Int = 0,
    val total: Int = 0,
)

internal fun resolveAnalysisStatus(
    infos: List<AnalysisWorkSnapshot>,
    pendingManualId: UUID?,
    batteryLow: Boolean,
): AnalysisStatus {
    val running = infos.firstOrNull { it.state == WorkInfo.State.RUNNING }
    if (running != null) return AnalysisStatus(AnalysisState.RUNNING, running.done, running.total)
    if (pendingManualId != null && infos.none { it.id == pendingManualId }) {
        return AnalysisStatus(if (batteryLow) AnalysisState.WAITING_BATTERY else AnalysisState.STARTING)
    }
    val queued = infos.firstOrNull { it.state == WorkInfo.State.ENQUEUED || it.state == WorkInfo.State.BLOCKED }
    if (queued != null) {
        return when {
            AnalysisWorker.TAG_REQUIRES_CHARGING in queued.tags -> AnalysisStatus(AnalysisState.WAITING_CHARGING)
            batteryLow -> AnalysisStatus(AnalysisState.WAITING_BATTERY)
            else -> AnalysisStatus(AnalysisState.STARTING)
        }
    }
    return AnalysisStatus(AnalysisState.IDLE)
}

/** 调度分析任务（需求 M-5）：默认要求充电且电量不低；设置为"随时"时只要求电量不低。 */
@Singleton
class AnalysisScheduler @Inject constructor(
    @param:ApplicationContext private val context: Context,
    private val settings: SettingsRepository,
) {
    private val pendingManualId = MutableStateFlow<UUID?>(null)

    fun status(): Flow<AnalysisStatus> = combine(
        WorkManager.getInstance(context).getWorkInfosForUniqueWorkFlow(WORK_NAME),
        pendingManualId,
    ) { infos, pendingId ->
        resolveAnalysisStatus(
            infos = infos.map { info ->
                AnalysisWorkSnapshot(
                    id = info.id,
                    state = info.state,
                    tags = info.tags,
                    done = info.progress.getInt(AnalysisWorker.KEY_DONE, 0),
                    total = info.progress.getInt(AnalysisWorker.KEY_TOTAL, 0),
                )
            },
            pendingManualId = pendingId,
            batteryLow = isBatteryLow(),
        )
    }.distinctUntilChanged()

    /** 扫描发现新歌、App 启动后调用；已有排队的任务时保持不变。 */
    suspend fun schedule() {
        enqueue(ignoreCharging = false, policy = ExistingWorkPolicy.KEEP)
    }

    /** "立即分析"：不要求充电，替换掉正在等待充电的任务；已经在运行时不重复重启。 */
    suspend fun runNow(): AnalysisStartResult {
        val manager = WorkManager.getInstance(context)
        val running = manager.getWorkInfosForUniqueWork(WORK_NAME).await().any { it.state == WorkInfo.State.RUNNING }
        if (running) return AnalysisStartResult.ALREADY_RUNNING
        val id = enqueue(ignoreCharging = true, policy = ExistingWorkPolicy.REPLACE, trackManual = true)
        return if (id != null && isBatteryLow()) AnalysisStartResult.WAITING_BATTERY else AnalysisStartResult.STARTED
    }

    /** 停止当前正在运行或排队的分析任务。 */
    suspend fun cancel() {
        pendingManualId.value = null
        WorkManager.getInstance(context).cancelUniqueWork(WORK_NAME).result.await()
    }

    /** An explicit preference change cancels old automatic work; normal scans never cancel a manual run. */
    suspend fun modeChanged() {
        pendingManualId.value = null
        WorkManager.getInstance(context).cancelUniqueWork(WORK_NAME).result.await()
        schedule()
    }

    suspend fun continueLater(ignoreCharging: Boolean) {
        enqueue(ignoreCharging, ExistingWorkPolicy.APPEND_OR_REPLACE)
    }

    private suspend fun enqueue(
        ignoreCharging: Boolean,
        policy: ExistingWorkPolicy,
        trackManual: Boolean = false,
    ): UUID? {
        val mode = settings.current().analysisMode
        if (!ignoreCharging && mode == AnalysisMode.MANUAL) return null
        val anytime = ignoreCharging || mode == AnalysisMode.ANYTIME
        val constraints = Constraints.Builder()
            .setRequiresBatteryNotLow(true)
            .setRequiresCharging(!anytime)
            .build()
        val request = OneTimeWorkRequestBuilder<AnalysisWorker>()
            .setConstraints(constraints)
            .setBackoffCriteria(BackoffPolicy.EXPONENTIAL, 1, TimeUnit.MINUTES)
            .setInputData(Data.Builder().putBoolean(AnalysisWorker.KEY_IGNORE_CHARGING, ignoreCharging).build())
            .apply {
                if (!anytime) addTag(AnalysisWorker.TAG_REQUIRES_CHARGING)
                if (ignoreCharging) addTag(AnalysisWorker.TAG_IGNORE_CHARGING)
            }
            .build()
        if (trackManual) pendingManualId.value = request.id
        WorkManager.getInstance(context).enqueueUniqueWork(WORK_NAME, policy, request).result.await()
        return request.id
    }

    private fun isBatteryLow(): Boolean {
        val intent = context.registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED)) ?: return false
        return intent.getBooleanExtra(BatteryManager.EXTRA_BATTERY_LOW, false)
    }

    companion object {
        const val WORK_NAME = "mood-analysis"
    }
}
