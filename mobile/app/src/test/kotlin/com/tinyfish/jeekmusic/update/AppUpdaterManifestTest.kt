package com.tinyfish.jeekmusic.update

import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test

class AppUpdaterManifestTest {
    @Test
    fun parseManifestExtractsVersionAndFallbacks() {
        val info = AppUpdater.parseManifest(
            """{"version":310,"displayVersion":"v310","file":"JeekMusic-android.apk","size":12345,"sha256":"sha256:abcd","notes":"fix bug"}""",
            primaryApkUrl = AppUpdater.CNB_APK_URL,
            fallbackApkUrls = listOf(AppUpdater.GITHUB_APK_URL),
        )
        assertNotNull(info)
        assertEquals(310, info!!.versionCode)
        assertEquals("v310", info.versionName)
        assertEquals(12345L, info.sizeBytes)
        assertEquals("abcd", info.sha256)
        assertEquals("fix bug", info.notes)
        assertEquals(AppUpdater.CNB_APK_URL, info.apkUrl)
        assertEquals(listOf(AppUpdater.GITHUB_APK_URL), info.fallbackApkUrls)
    }

    @Test
    fun fetchLatestFromSourcesPrefersHigherVersionWithinGraceWindow() = runBlocking {
        val info = AppUpdater.fetchLatestFromSources(AppUpdater.SOURCES, { url ->
            if (url == AppUpdater.CNB_MANIFEST_URL) {
                """{"version":305,"displayVersion":"v305","file":"JeekMusic-android.apk","size":10,"notes":"cnb"}"""
            } else {
                Thread.sleep(30)
                """{"version":306,"displayVersion":"v306","file":"JeekMusic-android.apk","size":20,"notes":"gh"}"""
            }
        }, graceMs = 300)

        assertNotNull(info)
        assertEquals(306, info!!.versionCode)
        assertEquals(AppUpdater.GITHUB_APK_URL, info.apkUrl)
        assertEquals(listOf(AppUpdater.CNB_APK_URL), info.fallbackApkUrls)
    }

    @Test
    fun fetchLatestFromSourcesFallsBackWhenOneFails() = runBlocking {
        val info = AppUpdater.fetchLatestFromSources(AppUpdater.SOURCES, { url ->
            if (url == AppUpdater.GITHUB_MANIFEST_URL) error("network down")
            """{"version":308,"file":"JeekMusic-android.apk","size":99,"notes":"ok"}"""
        }, graceMs = 100)

        assertNotNull(info)
        assertEquals(308, info!!.versionCode)
        assertEquals("v308", info.versionName)
        assertEquals(AppUpdater.CNB_APK_URL, info.apkUrl)
    }

    @Test
    fun fetchLatestReturnsNullWhenAllSourcesFail() = runBlocking {
        val info = AppUpdater.fetchLatestFromSources(AppUpdater.SOURCES, { error("offline") }, graceMs = 50)
        assertNull(info)
    }
}
