package com.tinyfish.jeekmusic.update

import android.util.Log
import com.tinyfish.jeekmusic.BuildConfig
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import kotlinx.coroutines.selects.select
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import javax.inject.Inject
import javax.inject.Singleton

/** 固定下载源（CNB 或 GitHub）上的一个版本。 */
data class UpdateInfo(
    val versionCode: Int,
    val versionName: String,
    val notes: String,
    val apkUrl: String,
    val sizeBytes: Long,
    /** 清单给出的 SHA-256（十六进制）；没有时不校验。 */
    val sha256: String?,
    /** 备选下载源（如 CNB 失败时自动回退 GitHub，或反之）。 */
    val fallbackApkUrls: List<String> = emptyList(),
)

sealed interface UpdateState {
    data object Idle : UpdateState
    data class Available(val info: UpdateInfo) : UpdateState
    data class Downloading(val info: UpdateInfo, val progress: Float) : UpdateState
    data class Installing(val info: UpdateInfo) : UpdateState
    data class PermissionRequired(val info: UpdateInfo) : UpdateState
    data class ConfirmationRequired(val info: UpdateInfo) : UpdateState
    data class Failed(val info: UpdateInfo, val message: String?) : UpdateState
}

enum class CheckResult { UPDATE_AVAILABLE, UP_TO_DATE, FAILED }

/**
 * 从 CNB + GitHub 固定 latest Release 的 android-latest.json 自动更新：
 * - 每天最多自动检查一次（设置里可以关闭），也可以在设置里手动检查
 * - 版本号是单一递增整数（Git 提交数），与展示名解耦
 * - 并行请求 CNB 和 GitHub 清单；下载 APK 时测速择优并自动回退
 * - 下载后校验大小、SHA-256 与签名，用 PackageInstaller 安装
 */
@Singleton
class AppUpdater @Inject constructor(
    private val settings: SettingsRepository,
    val installer: UpdateInstaller,
    val downloads: UpdateDownload,
) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val _state = installer.state
    val state: StateFlow<UpdateState> = _state.asStateFlow()

    private val checking = Mutex()
    private var lastAutomaticAttempt = 0L
    private var delayedCheck: Job? = null
    private var prefetch: Job? = null

    init {
        scope.launch { downloads.wifi.collect { if (it != null) scheduleCheck() } }
        scope.launch {
            settings.settings.map { it.autoUpdateCheck }.distinctUntilChanged().collect {
                downloads.automaticEnabled = it
                if (it) scheduleCheck()
            }
        }
    }

    @Synchronized
    private fun scheduleCheck() {
        if (delayedCheck?.isActive == true) return
        delayedCheck = scope.launch { delay(5_000); checkIfDue() }
    }

    /** Startup, foreground and Wi-Fi return share the daily check and short failure backoff. */
    suspend fun checkIfDue() = checking.withLock {
        installer.reconcile()
        val current = settings.current()
        downloads.automaticEnabled = current.autoUpdateCheck
        installer.pendingDownload()?.takeIf { it.versionCode != current.skippedUpdateVersion }?.let { prepareDownload(it) }
        if (!current.autoUpdateCheck) return@withLock
        if (state.value != UpdateState.Idle) return@withLock
        val now = System.currentTimeMillis()
        if (now - current.lastUpdateCheck in 0 until CHECK_INTERVAL_MS ||
            now - lastAutomaticAttempt in 0 until RETRY_INTERVAL_MS) return@withLock
        lastAutomaticAttempt = now
        val info = latestOrNull() ?: return@withLock
        settings.setLastUpdateCheck(System.currentTimeMillis())
        if (state.value == UpdateState.Idle && info.versionCode > BuildConfig.VERSION_CODE && info.versionCode != current.skippedUpdateVersion) {
            if (installer.offer(info)) prepareDownload(info)
        }
    }

    /** 设置里的"检查更新"：忽略检查间隔和"跳过此版本"。 */
    suspend fun checkNow(): CheckResult = checking.withLock {
        val info = latestOrNull() ?: return@withLock CheckResult.FAILED
        settings.setLastUpdateCheck(System.currentTimeMillis())
        if (info.versionCode <= BuildConfig.VERSION_CODE) return@withLock CheckResult.UP_TO_DATE
        if (state.value is UpdateState.Installing || state.value is UpdateState.Downloading ||
            state.value is UpdateState.ConfirmationRequired || state.value is UpdateState.PermissionRequired) return@withLock CheckResult.UPDATE_AVAILABLE
        if (!installer.offer(info)) return@withLock CheckResult.UP_TO_DATE
        downloads.automaticEnabled = settings.current().autoUpdateCheck
        prepareDownload(info) // A verified cache can be shown even when automatic downloads are off.
        CheckResult.UPDATE_AVAILABLE
    }

    private suspend fun latestOrNull(): UpdateInfo? = try { fetchLatest() }
        catch (cancelled: CancellationException) { throw cancelled }
        catch (error: Exception) { Log.i(TAG, "update check failed: ${error.javaClass.simpleName}"); null }

    @Synchronized
    private fun prepareDownload(info: UpdateInfo) {
        if (prefetch?.isActive == true) return
        prefetch = scope.launch {
            try { downloads.obtain(info, automatic = true) }
            catch (cancelled: CancellationException) { throw cancelled }
            catch (error: Exception) { Log.i(TAG, "update preparation paused: ${error.javaClass.simpleName}") }
        }
    }

    /** 关闭更新提示；[skip] 为 true 时以后不再自动提示这个版本。 */
    fun dismiss(skip: Boolean) {
        val info = (state.value as? UpdateState.Available)?.info ?: (state.value as? UpdateState.Failed)?.info
        installer.dismiss()
        if (skip && info != null) {
            prefetch?.cancel()
            downloads.stopAutomatic()
            scope.launch { settings.setSkippedUpdateVersion(info.versionCode) }
        }
    }

    @Synchronized
    fun downloadAndInstall(info: UpdateInfo) {
        if (state.value is UpdateState.Downloading || state.value is UpdateState.Installing || state.value is UpdateState.ConfirmationRequired) return
        if (!installer.downloading(info)) return
        scope.launch {
            try {
                val apk = downloads.obtain(info, automatic = false)
                installer.install(info, apk)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (e: Exception) {
                installer.fail(info, (e as? UpdateFailure)?.code ?: "download_or_install_error")
            }
        }
    }

    /** Permission is checked before creating a session, so granting it does not leave an old
     * confirmation session waiting for a second system button press. */
    fun onForeground() {
        scope.launch {
            installer.reconcile()
            val pending = state.value as? UpdateState.PermissionRequired
            if (pending != null && installer.canInstall()) downloadAndInstall(pending.info)
            scheduleCheck()
        }
    }

    fun retryConfirmation() {
        val pending = state.value as? UpdateState.ConfirmationRequired ?: return
        installer.cancel()
        downloadAndInstall(pending.info)
    }

    fun diagnostics(): JSONObject = installer.diagnostics().put("download", JSONObject()
        .put("wifiConnected", downloads.wifi.value != null).put("automaticEnabled", downloads.automaticEnabled)
        .put("versionCode", downloads.status.value.versionCode).put("ready", downloads.status.value.ready)
        .put("progress", downloads.status.value.progress ?: JSONObject.NULL))

    private suspend fun fetchLatest(): UpdateInfo? = fetchLatestFromSources(SOURCES, ::get)

    private fun get(url: String): String {
        val connection = open(url)
        try {
            connection.setRequestProperty("Accept", "application/json")
            if (connection.responseCode !in 200..299) error("HTTP ${connection.responseCode}")
            return connection.inputStream.bufferedReader().use { it.readText() }
        } finally {
            connection.disconnect()
        }
    }

    private fun open(url: String): HttpURLConnection = (URL(url).openConnection() as HttpURLConnection).apply {
        connectTimeout = TIMEOUT_MS
        readTimeout = TIMEOUT_MS
        setRequestProperty("User-Agent", "JeekMusic/${BuildConfig.VERSION_NAME} (https://github.com/tifish/JeekMusic)")
    }

    internal data class ReleaseSource(val name: String, val manifestUrl: String, val apkUrl: String)

    internal companion object {
        const val TAG = "AppUpdater"
        const val RELEASE_TAG = "latest"
        const val MANIFEST_FILE = "android-latest.json"
        const val APK_FILE = "JeekMusic-android.apk"
        const val CNB_MANIFEST_URL = "https://cnb.cool/tifish-dev/JeekMusic/-/releases/download/$RELEASE_TAG/$MANIFEST_FILE"
        const val CNB_APK_URL = "https://cnb.cool/tifish-dev/JeekMusic/-/releases/download/$RELEASE_TAG/$APK_FILE"
        const val GITHUB_MANIFEST_URL = "https://github.com/tifish/JeekMusic/releases/download/$RELEASE_TAG/$MANIFEST_FILE"
        const val GITHUB_APK_URL = "https://github.com/tifish/JeekMusic/releases/download/$RELEASE_TAG/$APK_FILE"
        val SOURCES = listOf(
            ReleaseSource("CNB", CNB_MANIFEST_URL, CNB_APK_URL),
            ReleaseSource("GitHub", GITHUB_MANIFEST_URL, GITHUB_APK_URL),
        )
        const val CHECK_INTERVAL_MS = 24 * 60 * 60 * 1000L
        const val RETRY_INTERVAL_MS = 5 * 60 * 1000L
        const val TIMEOUT_MS = 5_000
        const val NEWER_GRACE_MS = 400L

        internal fun parseManifest(jsonText: String, primaryApkUrl: String, fallbackApkUrls: List<String>): UpdateInfo? {
            val json = JSONObject(jsonText)
            val versionCode = json.optInt("version", 0)
            if (versionCode <= 0) return null
            val displayVersion = json.optString("displayVersion").trim().ifEmpty { "v$versionCode" }
            val notes = json.optString("notes").trim()
            val size = json.optLong("size", 0L)
            val rawSha = json.optString("sha256").trim().removePrefix("sha256:").trim()
            return UpdateInfo(
                versionCode = versionCode,
                versionName = displayVersion,
                notes = notes,
                apkUrl = primaryApkUrl,
                sizeBytes = size,
                sha256 = rawSha.ifEmpty { null },
                fallbackApkUrls = fallbackApkUrls,
            )
        }

        internal suspend fun fetchLatestFromSources(
            sources: List<ReleaseSource>,
            fetcher: (String) -> String,
            graceMs: Long = NEWER_GRACE_MS,
        ): UpdateInfo? = withContext(Dispatchers.IO) {
            coroutineScope {
                val pending = sources.map { source ->
                    source to async {
                        runCatching {
                            val others = sources.filter { it != source }.map { it.apkUrl }
                            parseManifest(fetcher(source.manifestUrl), source.apkUrl, others)
                        }.getOrNull()
                    }
                }.toMutableList()

                var best: UpdateInfo? = null
                var graceJob: Job? = null
                try {
                    while (pending.isNotEmpty()) {
                        val winner = select<Pair<ReleaseSource, UpdateInfo?>?> {
                            for (entry in pending) {
                                entry.second.onAwait { info ->
                                    pending.remove(entry)
                                    entry.first to info
                                }
                            }
                            graceJob?.onJoin { null }
                        } ?: break

                        val info = winner.second
                        if (info != null) {
                            if (best == null || info.versionCode > best.versionCode) best = info
                            if (graceJob == null && pending.isNotEmpty()) {
                                if (graceMs <= 0L) break
                                graceJob = launch { delay(graceMs) }
                            }
                        }
                    }
                } finally {
                    graceJob?.cancel()
                    pending.forEach { it.second.cancel() }
                }
                best
            }
        }
    }
}
