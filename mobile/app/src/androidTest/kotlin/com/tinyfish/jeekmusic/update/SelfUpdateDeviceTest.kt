package com.tinyfish.jeekmusic.update

import android.content.Context
import android.content.ContextWrapper
import android.content.Intent
import android.content.pm.PackageInstaller
import android.content.pm.PackageManager
import android.os.Bundle
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.core.app.ActivityScenario
import androidx.test.platform.app.InstrumentationRegistry
import com.jeektools.update.UpdateFailure
import com.jeektools.update.UpdateInfo
import com.jeektools.update.UpdateInstaller
import dagger.hilt.android.EntryPointAccessors
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import org.json.JSONObject
import kotlinx.coroutines.runBlocking
import java.io.FilterInputStream
import java.net.HttpURLConnection
import java.net.URL

/** Host-driven bridge, installed only as a signed instrumentation APK. All installs invoke the
 * production singleton inside the target package UID. It does not grant shell identity and never
 * clicks a system install button. See docs/android-update.md for the host protocol/evidence rules.
 */
@RunWith(AndroidJUnit4::class)
class SelfUpdateDeviceTest {
    private val instrumentation get() = InstrumentationRegistry.getInstrumentation()
    private val context get() = instrumentation.targetContext
    private val arguments get() = InstrumentationRegistry.getArguments()
    private val installer get() = EntryPointAccessors.fromApplication(context, UpdateInstallerAccess::class.java).updateInstaller()

    /** Host captures the real Compose prompt while this deterministic transfer runs, then clicks
     * its real Update button. No release URL override or production component is exposed. */
    @Test
    fun prefetchForUi() = runBlocking {
        ActivityScenario.launch(com.tinyfish.jeekmusic.MainActivity::class.java).use {
            val source = File(requireNotNull(arguments.getString("updateApk")))
            val info = info(source).copy(notes = "WiFi update preparation fixture")
            val updater = EntryPointAccessors.fromApplication(context, UpdateInstallerAccess::class.java).appUpdater()
            installer.apkFile.delete()
            installer.offer(info)
            updater.downloads.obtain(info, true) { _, network ->
                assertNotNull(network)
                object : HttpURLConnection(URL(info.apkUrl)) {
                    override fun connect() = Unit
                    override fun disconnect() = Unit
                    override fun usingProxy() = false
                    override fun getResponseCode() = 200
                    override fun getInputStream() = object : FilterInputStream(source.inputStream()) {
                        override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
                            val count = super.read(buffer, offset, length)
                            if (count > 0) Thread.sleep((count * 60_000L / source.length()).coerceAtLeast(1))
                            return count
                        }
                    }
                }
            }
            assertTrue(updater.downloads.status.value.ready)
            assertEquals("available", installer.diagnostics().getString("stage"))
            assertEquals(-1, installer.diagnostics().getInt("sessionId"))
        }
    }

    @Test
    fun bridge() {
        when (arguments.getString("updateAction", "diagnostics")) {
            "install" -> {
                // Host supplies a fixture APK readable by this app, never a production URL/token.
                val source = File(requireNotNull(arguments.getString("updateApk")))
                val info = info(source)
                installer.apkFile.parentFile!!.mkdirs()
                source.copyTo(installer.apkFile, overwrite = true)
                File(context.noBackupFilesDir, "update-regression-marker.txt").writeText("preserve-self-update-data-v1")
                installer.install(info)
            }
            "cancel" -> installer.cancel()
            "recover" -> installer.reconcile()
            "diagnostics" -> Unit
            else -> error("Unsupported updateAction")
        }
        instrumentation.sendStatus(0, Bundle().apply {
            putString("updateDiagnostics", installer.diagnostics().toString())
            putBoolean("updateRegressionDataPreserved", File(context.noBackupFilesDir, "update-regression-marker.txt")
                .takeIf { it.isFile }?.readText() == "preserve-self-update-data-v1")
        })
    }

    @Test
    fun validatesArchiveAndRejectsForgedResults() {
        val source = File(requireNotNull(arguments.getString("updateApk")))
        val info = info(source)
        val isolated = UpdateInstaller(object : ContextWrapper(context) {
            override fun getNoBackupFilesDir() = File(context.cacheDir, "update-test-journal").apply { mkdirs() }
        })
        isolated.validate(info, source)
        for ((invalid, expected) in listOf(
            info.copy(sizeBytes = info.sizeBytes + 1) to "size_mismatch",
            info.copy(sha256 = "0".repeat(64)) to "digest_mismatch",
            info.copy(versionCode = info.versionCode + 1) to "version_mismatch",
        )) {
            try { isolated.validate(invalid, source); fail("Expected $expected") }
            catch (failure: UpdateFailure) { assertEquals(expected, failure.code) }
        }
        arguments.getString("updateWrongSignerApk")?.let { path ->
            val wrong = File(path)
            try { isolated.validate(info(wrong), wrong); fail("Expected signature mismatch") }
            catch (failure: UpdateFailure) { assertEquals("signature_mismatch", failure.code) }
        }
        arguments.getString("updateWrongPackageApk")?.let { path ->
            val wrong = File(path)
            try { isolated.validate(info(wrong), wrong); fail("Expected package mismatch") }
            catch (failure: UpdateFailure) { assertEquals("package_mismatch", failure.code) }
        }
        val before = isolated.diagnostics().toString()
        isolated.result(Intent("com.tinyfish.jeekmusic.UPDATE_STATUS")
            .putExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_SUCCESS)
            .putExtra(PackageInstaller.EXTRA_SESSION_ID, 42))
        assertEquals(before, isolated.diagnostics().toString())
        @Suppress("DEPRECATION")
        val receiver = context.packageManager.getReceiverInfo(
            android.content.ComponentName(context, InstallResultReceiver::class.java), 0)
        assertFalse(receiver.exported)
        assertFalse(before.contains("apkUrl"))
        assertFalse(before.contains("capability"))
        assertFalse(before.contains(source.absolutePath))
    }

    @Test
    fun coldTerminalCallbackRetainsCancellationAndMissingSessionIsNotSuccess() {
        val source = File(requireNotNull(arguments.getString("updateApk")))
        @Suppress("DEPRECATION")
        val nextVersion = context.packageManager.getPackageInfo(context.packageName, 0).longVersionCode.toInt() + 1
        val info = info(source).copy(versionCode = nextVersion)
        val directory = File(context.cacheDir, "update-cold-result-test").apply { mkdirs() }
        val isolatedContext = object : ContextWrapper(context) {
            override fun getNoBackupFilesDir() = directory
        }
        val id = Int.MAX_VALUE
        File(directory, "update-install.json").writeText(JSONObject()
            .put("info", JSONObject().put("versionCode", info.versionCode).put("versionName", info.versionName)
                .put("notes", "").put("apkUrl", info.apkUrl).put("sizeBytes", info.sizeBytes).put("sha256", info.sha256))
            .put("sessionId", id).put("capability", "fixture-capability").put("stage", "submitted").toString())
        val cold = UpdateInstaller(isolatedContext, statusAction = UpdateModule.STATUS_ACTION, callbackScheme = UpdateModule.CALLBACK_SCHEME)
        assertEquals("session_lost", cold.diagnostics().getString("error"))
        assertEquals("failed", cold.diagnostics().getString("stage"))
        cold.result(Intent(UpdateModule.STATUS_ACTION)
            .setData(android.net.Uri.parse("jeekmusic-update://result/$id/fixture-capability"))
            .putExtra(PackageInstaller.EXTRA_SESSION_ID, id)
            .putExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE_ABORTED))
        assertEquals("cancelled", cold.diagnostics().getString("error"))
        assertEquals(PackageInstaller.STATUS_FAILURE_ABORTED, cold.diagnostics().getInt("status"))
        assertEquals("cancelled", UpdateInstaller(isolatedContext, statusAction = UpdateModule.STATUS_ACTION, callbackScheme = UpdateModule.CALLBACK_SCHEME).diagnostics().getString("error"))
    }

    private fun info(source: File): UpdateInfo {
        @Suppress("DEPRECATION")
        val archive = requireNotNull(context.packageManager.getPackageArchiveInfo(source.absolutePath,
            PackageManager.GET_SIGNING_CERTIFICATES))
        return UpdateInfo(archive.longVersionCode.toInt(), archive.versionName.orEmpty(), "",
            "https://example.invalid/private-fixture?token=never-in-diagnostics", source.length(), UpdateInstaller.sha256(source))
    }
}
