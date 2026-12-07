package com.tinyfish.jeekmusic.ui.main

import android.graphics.Bitmap
import android.graphics.Rect
import android.os.SystemClock
import android.view.accessibility.AccessibilityNodeInfo
import androidx.test.core.app.ActivityScenario
import androidx.test.platform.app.InstrumentationRegistry
import com.tinyfish.jeekmusic.MainActivity
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.scanner.LibraryScanner
import com.tinyfish.jeekmusic.data.scanner.ScanState
import com.tinyfish.jeekmusic.data.sync.LanSyncService
import com.tinyfish.jeekmusic.data.sync.LanSyncWorker
import com.tinyfish.jeekmusic.data.sync.SyncService
import dagger.hilt.android.EntryPointAccessors
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test
import java.io.File

/** Emulator regressions for main-screen stability during file sync. */
class MainScreenSyncStabilityTest {
    private val instrumentation = InstrumentationRegistry.getInstrumentation()
    private val context = instrumentation.targetContext

    private fun lan(): LanSyncService {
        check(android.os.Build.HARDWARE in setOf("ranchu", "goldfish"))
        check(context.packageName.endsWith(".debug"))
        return EntryPointAccessors.fromApplication(context, LanSyncWorker.Dependencies::class.java).lan()
    }

    @Suppress("UNCHECKED_CAST")
    private fun scanStateFlow(lan: LanSyncService): MutableStateFlow<ScanState> {
        val scanner = LanSyncService::class.java.getDeclaredField("scanner").apply { isAccessible = true }.get(lan) as LibraryScanner
        return LibraryScanner::class.java.getDeclaredField("_state").apply { isAccessible = true }.get(scanner) as MutableStateFlow<ScanState>
    }

    @Suppress("UNCHECKED_CAST")
    private fun syncStatusFlow(lan: LanSyncService): MutableStateFlow<String> {
        return SyncService::class.java.getDeclaredField("_status").apply { isAccessible = true }.get(lan.sync) as MutableStateFlow<String>
    }

    @Test
    fun scanOverlayAndSyncStatusSnackbarStayStable() = runBlocking {
        val lan = lan()
        val scanState = scanStateFlow(lan)
        val syncStatus = syncStatusFlow(lan)
        val ui = instrumentation.uiAutomation

        fun find(predicate: (AccessibilityNodeInfo) -> Boolean): AccessibilityNodeInfo? {
            fun visit(node: AccessibilityNodeInfo): AccessibilityNodeInfo? {
                if (predicate(node)) return node
                for (i in 0 until node.childCount) node.getChild(i)?.let { child -> visit(child)?.let { return it } }
                return null
            }
            return ui.rootInActiveWindow?.let(::visit)
        }

        fun find(value: String) = find {
            it.viewIdResourceName == value || it.text?.toString() == value || it.contentDescription?.toString() == value
        }

        suspend fun awaitNode(value: String): AccessibilityNodeInfo = withTimeout(12_000) {
            var result = find(value)
            while (result == null) {
                delay(50)
                result = find(value)
            }
            result
        }

        fun boundsOf(tag: String): Rect = Rect().also { find(tag)!!.getBoundsInScreen(it) }

        fun shot(name: String) {
            SystemClock.sleep(250)
            val dir = File(context.cacheDir, "main-sync-stability").apply { mkdirs() }
            val bitmap = ui.takeScreenshot() ?: error("Screenshot unavailable")
            File(dir, "$name.png").outputStream().use { bitmap.compress(Bitmap.CompressFormat.PNG, 100, it) }
            bitmap.recycle()
        }

        ActivityScenario.launch(MainActivity::class.java).use {
            try {
                awaitNode("main_pager")
                delay(400)
                scanState.value = ScanState.Idle
                delay(200)
                val initialBounds = boundsOf("main_pager")
                shot("01-idle")

                // 1. Short post-sync scan pulse (< 150ms) must neither flash scan_progress nor shift main_pager.
                scanState.value = ScanState.Running(0, 1)
                delay(60)
                assertNull("Short scan pulse must not flash progress indicator", find("scan_progress"))
                assertEquals("Short scan pulse must not shift main_pager", initialBounds.top, boundsOf("main_pager").top)
                scanState.value = ScanState.Idle
                delay(200)
                assertNull(find("scan_progress"))

                // 2. Sustained scan shows scan_progress overlaid on top of main_pager with zero vertical shift.
                scanState.value = ScanState.Running(3, 10)
                awaitNode("scan_progress")
                val duringScanBounds = boundsOf("main_pager")
                assertEquals("Sustained scan overlay must not shift main_pager", initialBounds.top, duringScanBounds.top)
                shot("02-scan-overlay")

                scanState.value = ScanState.Idle
                withTimeout(5_000) { while (find("scan_progress") != null) delay(50) }
                assertEquals(initialBounds.top, boundsOf("main_pager").top)

                // 3. Sync status snackbar must not be cancelled when status transitions to sync_done.
                val message = context.getString(R.string.sync_changes, "TestPC", 2)
                syncStatus.value = ""
                delay(100)
                syncStatus.value = message
                awaitNode(message)
                syncStatus.value = context.getString(R.string.sync_done)
                delay(500)
                assertNotNull("Snackbar must stay visible after status transitions to sync_done", find(message))
                assertEquals("Snackbar must not shift main_pager", initialBounds.top, boundsOf("main_pager").top)
                shot("03-snackbar-persisted")
            } finally {
                scanState.value = ScanState.Idle
                syncStatus.value = ""
            }
        }
    }
}
