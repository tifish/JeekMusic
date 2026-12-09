package com.tinyfish.jeekmusic.data.sync

import com.tinyfish.jeekmusic.data.backup.BackupRefs
import org.junit.Assert.*
import org.junit.Test
import org.json.JSONObject
import org.json.JSONArray

class LanProtocolTest {
    @Test fun retriesBusyForBackgroundPollingAndDurableConflictOperations() {
        for(op in listOf("file_revision","file_schedule","file_conflict","file_conflict_choose","file_conflict_clear","file_conflict_status","app_release","app_apk_read"))
            assertTrue(op, LanProtocol.retriesBusy(op))
        for(op in listOf("pair","preference_training","unknown")) assertFalse(op, LanProtocol.retriesBusy(op))
        assertEquals(800L, LanProtocol.busyRetryDelayMs("app_apk_read", 0))
        assertEquals(1_600L, LanProtocol.busyRetryDelayMs("app_apk_read", 1))
        assertEquals(800L, LanProtocol.busyRetryDelayMs("app_release", 0))
        assertEquals(500L, LanProtocol.busyRetryDelayMs("group_pull", 0))
        assertEquals(1_500L, LanProtocol.busyRetryDelayMs("read", 0))
    }
    @Test fun pairedCapabilitiesRejectOldRestrictedServersRatherThanSilentlySkipSync() {
        val grants=JSONObject()
        val keys=listOf("readMusic","writeSync","writeFiles","deleteFiles","manageLearning","downloadLearning")
        keys.forEach { grants.put(it,true) }
        LanProtocol.requirePairedCapabilities(JSONObject().put("permissions",grants))
        for(key in keys) {
            val old=JSONObject(grants.toString()).put(key,false)
            val failure=runCatching { LanProtocol.requirePairedCapabilities(JSONObject().put("permissions",old)) }.exceptionOrNull()
            assertTrue(failure is LanRemoteException)
            assertEquals("upgrade_required",(failure as LanRemoteException).code)
        }
    }

    @Test fun versionFourUsesSmallAuthenticationAndOperationBudgets() {
        assertEquals(4096, LanProtocol.requestLimit("auth"))
        assertEquals(4096, LanProtocol.requestLimit("pair"))
        assertEquals(32_000_000, LanProtocol.requestLimit("state"))
        assertEquals(4_000_000, LanProtocol.requestLimit("preference_delta"))
        assertEquals(64 * 1024, LanProtocol.requestLimit("read"))
    }

    @Test fun replacingCueBindingsRefreshesOldAndNewAudioAndRetainsOtherCueOwners() {
        val bindings = JSONObject().put("Shared/A.wav", JSONArray(listOf("Selected/Album.cue", "Other/Keep.cue")))
        val affected = LanBindings.replace(bindings, "Selected/Album.cue", listOf("Shared/B.wav"))
        assertEquals(setOf("Shared/A.wav", "Shared/B.wav"), affected)
        assertEquals("[\"Other/Keep.cue\"]", bindings.getJSONArray("Shared/A.wav").toString())
        assertEquals("[\"Selected/Album.cue\"]", bindings.getJSONArray("Shared/B.wav").toString())
        LanBindings.replace(bindings, "Selected/Album.cue", listOf("Shared/B.wav"))
        assertEquals(1, bindings.getJSONArray("Shared/B.wav").length())
        LanBindings.replace(bindings, "Other/Keep.cue", emptyList())
        assertFalse(bindings.has("Shared/A.wav"))
    }
    @Test fun rejectsUnsafePortablePathsBeforeAnyDocumentAccess() {
        for (path in listOf("../secret", "/absolute", "C:/disk", "a\\b", "a//b", "a/../b", "NUL.wav", "CON.x", "x./a", ".jeekmusic/sync", "x /a")) {
            assertTrue(path, runCatching { LanProtocol.relative(path) }.isFailure)
        }
        assertEquals("艺术家/Album/song.flac", LanProtocol.relative("艺术家/Album/song.flac"))
        assertEquals("", LanProtocol.relative("", root = true))
    }
    @Test fun rootIdentityNeverFallsBackToUnrelatedPartialDownload() {
        val matcher = BackupRefs.Matcher(mapOf("root:one/Karajan/song.wav" to "one", "ordinary/song.wav" to "ordinary"))
        assertNull(matcher.match("root:two/Karajan/song.wav"))
        assertEquals("one", matcher.match("root:one/Karajan/song.wav"))
        assertEquals("ordinary", matcher.match("song.wav"))
        assertNull(BackupRefs.Matcher(mapOf("root:one/A/song.wav" to "one")).match("song.wav"))
    }

    @Test fun transientTlsErrorAllowsFallbackWhileCertificateMismatchIsFatal() {
        val transientTls = javax.net.ssl.SSLHandshakeException("Connection reset during handshake")
        assertFalse(LanProtocol.isCertificateMismatch(transientTls))
        assertFalse(LanProtocol.isFatalConnectError(transientTls, cancelled = false))

        val certMismatch = javax.net.ssl.SSLHandshakeException("Pin mismatch").apply {
            initCause(java.security.cert.CertificateException("PC certificate changed; pair again on the PC"))
        }
        assertTrue(LanProtocol.isCertificateMismatch(certMismatch))
        assertTrue(LanProtocol.isFatalConnectError(certMismatch, cancelled = false))
        assertTrue(LanProtocol.isFatalConnectError(SyncWifiRequiredException("wifi"), cancelled = false))
        assertTrue(LanProtocol.isFatalConnectError(transientTls, cancelled = true))
    }
}
