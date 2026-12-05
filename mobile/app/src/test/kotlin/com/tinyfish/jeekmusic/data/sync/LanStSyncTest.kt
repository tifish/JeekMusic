package com.tinyfish.jeekmusic.data.sync

import java.io.File
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.nio.file.Files
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class LanStSyncTest {
    @Test fun stIgnoreSupportsSyncthingSyntaxAndBuiltIns() {
        val dir = Files.createTempDirectory("jeekmusic-stignore-").toFile()
        try {
            File(dir, "extra.ignore").writeText("*.tmp\n")
            File(dir, ".stignore").writeText(
                """
                // Syncthing comment
                #include extra.ignore
                !keep.flac
                *.flac
                (?i)Drafts/
                /RootOnly.mp3
                """.trimIndent(),
            )
            val matcher = StIgnoreMatcher.loadFromDirectory(dir)
            assertFalse(matcher.isIgnored("keep.flac"))
            assertTrue(matcher.isIgnored("other.flac"))
            assertTrue(matcher.isIgnored("drafts", isDirectory = true))
            assertTrue(matcher.isIgnored("Drafts/song.mp3"))
            assertTrue(matcher.isIgnored("RootOnly.mp3"))
            assertFalse(matcher.isIgnored("Album/RootOnly.mp3"))
            assertTrue(matcher.isIgnored("sub/x.tmp"))
            assertTrue(matcher.isIgnored(".stfolder", isDirectory = true))
            assertTrue(matcher.isIgnored(".stignore"))
            assertTrue(matcher.isIgnored(".jeek-sync-directory-id"))
            assertTrue(matcher.isIgnored("~syncthing~track.mp3.tmp"))
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test fun fileReconciliationDirectionsPreserveLastEditTieBreaker() {
        val base = FileReconciliation.Baseline("m2:1000:5000", "v1", "m2:1000:5000", metadata = true)
        val localEdited = FileReconciliation.State(known = true, hash = "m2:1200:5000", editedAtMs = 9000L)
        val remoteSameMtime = FileReconciliation.State(known = true, hash = "m2:1000:5000", editedAtMs = 4000L)
        val remoteNewerEdit = FileReconciliation.State(known = true, hash = "m2:1300:5000", editedAtMs = 12000L)
        val absent = FileReconciliation.State(known = true, hash = null)

        // SendOnly uploads preserved-mtime lyric/cover edit, never downloads or deletes remote
        assertEquals("upload", FileReconciliation.decide(base, localEdited, remoteSameMtime, newestWins = true, direction = FileReconciliation.DIRECTION_SEND_ONLY).action)
        assertEquals("none", FileReconciliation.decide(base, absent, remoteSameMtime, newestWins = true, direction = FileReconciliation.DIRECTION_SEND_ONLY).action)
        assertEquals("none", FileReconciliation.decide(base, FileReconciliation.State(true, "m2:1000:5000"), remoteNewerEdit, newestWins = true, direction = FileReconciliation.DIRECTION_SEND_ONLY).action)

        // ReceiveOnly downloads preserved-mtime PC lyric/cover edit, never uploads or deletes PC
        assertEquals("download", FileReconciliation.decide(base, localEdited, remoteNewerEdit, newestWins = true, direction = FileReconciliation.DIRECTION_RECEIVE_ONLY).action)
        assertEquals("none", FileReconciliation.decide(base, localEdited, absent, newestWins = true, direction = FileReconciliation.DIRECTION_RECEIVE_ONLY).action)
        assertEquals("delete_local", FileReconciliation.decide(base, FileReconciliation.State(true, "m2:1000:5000"), absent, newestWins = true, direction = FileReconciliation.DIRECTION_RECEIVE_ONLY).action)
        assertEquals("none", FileReconciliation.decide(base, localEdited, remoteSameMtime, newestWins = true, direction = FileReconciliation.DIRECTION_RECEIVE_ONLY).action)
    }

    @Test fun syncFingerprintDetectsHeaderEditWithPreservedMtime() {
        val dir = Files.createTempDirectory("jeekmusic-fp-").toFile()
        try {
            val file = File(dir, "track.mp3")
            val data = ByteArray(256 * 1024) { (it % 251).toByte() }
            file.writeBytes(data)
            val mtime = 1_700_000_000_000L
            file.setLastModified(mtime)
            val fp1 = SyncFingerprint.compute(file)
            assertNotNull(fp1)

            // Modify embedded ID3 header while keeping exact file size and mtime
            data[32] = (data[32].toInt() xor 0x5A).toByte()
            file.writeBytes(data)
            file.setLastModified(mtime)
            val fp2 = SyncFingerprint.compute(file)
            assertNotNull(fp2)
            assertNotEquals(fp1, fp2)
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test fun lanDiscoveryRoundTripsWithMatchingFingerprint() {
        val expectedFp = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
        val responder = DatagramSocket(null).apply {
            reuseAddress = true
            bind(InetSocketAddress(InetAddress.getLoopbackAddress(), 0))
            soTimeout = 3000
        }
        val port = responder.localPort
        val thread = Thread {
            val buf = ByteArray(1024)
            val req = DatagramPacket(buf, buf.size)
            try {
                responder.receive(req)
                val probe = JSONObject(String(req.data, req.offset, req.length, Charsets.UTF_8))
                assertEquals("jeekmusic", probe.getString("service"))
                val reply = JSONObject()
                    .put("type", "reply")
                    .put("service", "jeekmusic")
                    .put("fp", expectedFp)
                    .put("port", 41234)
                    .put("nonce", probe.getString("nonce"))
                    .put("hosts", JSONArray().put("192.168.1.42:41234").put("8.8.8.8:41234"))
                    .toString()
                    .toByteArray(Charsets.UTF_8)
                responder.send(DatagramPacket(reply, reply.size, req.address, req.port))
            } catch (_: Exception) {
            } finally {
                responder.close()
            }
        }.apply { isDaemon = true; start() }

        val discovered = LanDiscovery.discoverLanEndpoints(
            fingerprint = expectedFp,
            timeoutMs = 1500,
            discoveryPort = port,
            targetAddress = InetAddress.getLoopbackAddress(),
        )
        thread.join(2000)

        assertTrue(discovered.contains(LanDiscovery.Endpoint("127.0.0.1", 41234)))
        assertTrue(discovered.contains(LanDiscovery.Endpoint("192.168.1.42", 41234)))
        // Public IP must be rejected
        assertFalse(discovered.any { it.host == "8.8.8.8" })
    }
}
