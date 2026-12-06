package com.tinyfish.jeekmusic.update

import android.content.Context
import com.jeektools.update.AppUpdater
import com.jeektools.update.UpdateConfig
import com.jeektools.update.UpdateDownload
import com.jeektools.update.UpdateInstaller
import com.jeektools.update.UpdatePreferencesSnapshot
import com.jeektools.update.UpdatePreferencesStore
import com.jeektools.update.UpdateSources
import com.tinyfish.jeekmusic.BuildConfig
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import dagger.Module
import dagger.Provides
import dagger.hilt.EntryPoint
import dagger.hilt.InstallIn
import dagger.hilt.android.qualifiers.ApplicationContext
import dagger.hilt.components.SingletonComponent
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.map
import javax.inject.Singleton

/** In-process entry point for instrumentation; no Android component or external permission. */
@EntryPoint
@InstallIn(SingletonComponent::class)
interface UpdateInstallerAccess {
    fun updateInstaller(): UpdateInstaller
    fun appUpdater(): AppUpdater
}

@Module
@InstallIn(SingletonComponent::class)
object UpdateModule {
    const val STATUS_ACTION = "com.tinyfish.jeekmusic.UPDATE_STATUS"
    const val CALLBACK_SCHEME = "jeekmusic-update"

    private const val GITHUB_REPO = "tifish/JeekMusic"
    private const val CNB_REPO = "tifish-dev/JeekMusic"
    private const val RELEASE_TAG = "latest"
    private const val MANIFEST_FILE = "android-latest.json"
    private const val APK_FILE = "JeekMusic-android.apk"

    @Provides
    @Singleton
    fun provideUpdateInstaller(@ApplicationContext context: Context): UpdateInstaller =
        UpdateInstaller(
            context = context,
            receiverClass = InstallResultReceiver::class.java,
            statusAction = STATUS_ACTION,
            callbackScheme = CALLBACK_SCHEME,
            failureMessageProvider = { code ->
                val resId = when (code) {
                    "cancelled" -> R.string.update_cancelled
                    "signature_mismatch" -> R.string.update_signature_mismatch
                    "package_mismatch", "version_mismatch", "invalid_apk", "size_mismatch", "digest_mismatch" -> R.string.update_invalid_package
                    "interrupted", "session_lost" -> R.string.update_interrupted
                    else -> R.string.update_install_error
                }
                context.getString(resId) + " ($code)"
            },
        )

    @Provides
    @Singleton
    fun provideUpdateDownload(
        @ApplicationContext context: Context,
        installer: UpdateInstaller,
        pairedBackend: PairedPcUpdateBackend,
    ): UpdateDownload = UpdateDownload(
        context = context,
        installer = installer,
        userAgent = userAgent(),
        customBackend = pairedBackend,
    )

    @Provides
    @Singleton
    fun provideAppUpdater(
        settings: SettingsRepository,
        installer: UpdateInstaller,
        downloads: UpdateDownload,
        pairedBackend: PairedPcUpdateBackend,
    ): AppUpdater {
        val preferences = object : UpdatePreferencesStore {
            override val autoUpdateEnabled: Flow<Boolean> = settings.settings.map { it.autoUpdateCheck }
            override suspend fun current(): UpdatePreferencesSnapshot {
                val s = settings.current()
                return UpdatePreferencesSnapshot(s.autoUpdateCheck, s.lastUpdateCheck, s.skippedUpdateVersion)
            }
            override suspend fun setLastUpdateCheck(epochMillis: Long) { settings.setLastUpdateCheck(epochMillis) }
            override suspend fun setSkippedUpdateVersion(versionCode: Int) { settings.setSkippedUpdateVersion(versionCode) }
        }
        val config = UpdateConfig(
            sources = UpdateSources.forGitHubAndCnb(
                githubRepo = GITHUB_REPO,
                cnbRepo = CNB_REPO,
                releaseTag = RELEASE_TAG,
                manifestFileName = MANIFEST_FILE,
                apkFileName = APK_FILE,
            ),
            currentVersionCode = BuildConfig.VERSION_CODE,
            userAgent = userAgent(),
        )
        return AppUpdater(config, preferences, installer, downloads, customBackend = pairedBackend)
    }

    private fun userAgent(): String =
        "JeekMusic/${BuildConfig.VERSION_NAME} (https://github.com/$GITHUB_REPO)"
}
