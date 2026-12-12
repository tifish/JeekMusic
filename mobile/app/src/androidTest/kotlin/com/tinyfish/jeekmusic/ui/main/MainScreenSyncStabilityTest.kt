package com.tinyfish.jeekmusic.ui.main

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
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test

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
    fun scanProgressIsDebouncedAndSyncMessageSurvivesCompletion() = runBlocking {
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

        ActivityScenario.launch(MainActivity::class.java).use {
            try {
                awaitNode("main_pager")
                delay(400)
                scanState.value = ScanState.Idle
                delay(200)

                // Ignore short post-sync scans (< 150ms).
                scanState.value = ScanState.Running(0, 1)
                delay(60)
                assertNull("Short scan pulse must not flash progress indicator", find("scan_progress"))
                scanState.value = ScanState.Idle
                delay(200)
                assertNull(find("scan_progress"))

                // Track sustained scans until completion.
                scanState.value = ScanState.Running(3, 10)
                awaitNode("scan_progress")

                scanState.value = ScanState.Idle
                withTimeout(5_000) { while (find("scan_progress") != null) delay(50) }

                // Sync status snackbar must not be cancelled when status transitions to sync_done.
                val message = context.getString(R.string.sync_changes, "TestPC", 2)
                syncStatus.value = ""
                delay(100)
                syncStatus.value = message
                awaitNode(message)
                syncStatus.value = context.getString(R.string.sync_done)
                delay(500)
                assertNotNull("Snackbar must stay visible after status transitions to sync_done", find(message))
            } finally {
                scanState.value = ScanState.Idle
                syncStatus.value = ""
            }
        }
    }
}
