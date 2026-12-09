package com.tinyfish.jeekmusic.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class PairedPcUpdateBackendTest {
    @Test
    fun parseApkUrlExtractsPeerIdAndVersion() {
        val parsed = PairedPcUpdateBackend.parseApkUrl("jeeklan-update://peer-abc-123/42")
        assertEquals("peer-abc-123" to 42L, parsed)
    }

    @Test
    fun parseApkUrlRejectsInvalidUrls() {
        assertNull(PairedPcUpdateBackend.parseApkUrl("https://github.com/tifish/JeekMusic/releases/download/latest/JeekMusic-android.apk"))
        assertNull(PairedPcUpdateBackend.parseApkUrl("jeeklan-update:///42"))
        assertNull(PairedPcUpdateBackend.parseApkUrl("jeeklan-update://peer/notanumber"))
        assertNull(PairedPcUpdateBackend.parseApkUrl("jeeklan-update://peer/"))
    }

    @Test
    fun automaticUpdateDownloadRespectsWifiOnlyWhileManualBypassesIt() {
        assertEquals(true, PairedPcUpdateBackend.shouldEnforceWifiOnlyForDownload(automatic = true))
        assertEquals(false, PairedPcUpdateBackend.shouldEnforceWifiOnlyForDownload(automatic = false))
    }
}
