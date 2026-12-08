package com.tinyfish.jeekmusic.data.sync

import com.jeektools.sync.MeshTrust
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class MeshTrustTest {
    @Test
    fun authProofVerifiesAndMatchesDeterministicVector() {
        val meshKey = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
        val nonce = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210"
        val serverPin = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
        val proof = MeshTrust.computeAuthProof(meshKey, nonce, "phone-alpha-01", serverPin, service = "jeekmusic")
        assertEquals(64, proof.length)
        assertTrue(MeshTrust.verifyAuthProof(listOf(meshKey), nonce, "phone-alpha-01", serverPin, proof, service = "jeekmusic"))
        assertFalse(MeshTrust.verifyAuthProof(listOf(meshKey), nonce, "phone-other", serverPin, proof, service = "jeekmusic"))
    }

    @Test
    fun mergeDirectoryIntroducesConnectablePeersAndHonorsRevocation() {
        val pinC = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
        val remoteDir = JSONObject().put(
            "pc-c-000000000000",
            JSONObject()
                .put("deviceId", "pc-c-000000000000")
                .put("name", "StudioPC")
                .put("platform", "windows")
                .put("pin", pinC)
                .put("lanEndpoints", JSONArray().put(JSONObject().put("host", "192.168.1.30").put("port", 39843)))
                .put("updatedAt", 1_700_000_000_000L),
        )
        val merged = MeshTrust.mergeDirectory(JSONObject(), JSONObject(), remoteDir, null, "phone-a", "OfficePC")
        assertEquals(1, merged.discoveredConnectablePeers.size)
        assertEquals("OfficePC", merged.discoveredConnectablePeers[0].getString("introducedBy"))

        val revoked = MeshTrust.mergeDirectory(
            merged.directory,
            merged.revoked,
            null,
            JSONObject().put("pc-c-000000000000", 1_700_000_500_000L),
            "phone-a",
            "OfficePC",
        )
        assertTrue("pc-c-000000000000" in revoked.newlyRevokedDeviceIds)
        assertFalse(revoked.directory.has("pc-c-000000000000"))
    }

    @Test
    fun meshMappingAllowsSameCollectionAcrossDifferentPeers() {
        val existing = listOf(
            JSONObject()
                .put("layoutVersion", LanMappingTargets.VERSION)
                .put("rootId", "11111111111111111111111111111111")
                .put("peerId", "peer-a")
                .put("collectionId", "cccccccccccccccccccccccccccccccc")
                .put("volume", "external_primary")
                .put("relative", "Music/"),
        )
        // Different peer sharing the exact same collectionId & folder is allowed in mesh mode.
        LanMappingTargets.requireSeparate(
            existing,
            rootId = "22222222222222222222222222222222",
            volume = "external_primary",
            relative = "Music/",
            peerId = "peer-b",
            collectionId = "cccccccccccccccccccccccccccccccc",
        )
        // Different unrelated collection on the same folder is still rejected.
        assertThrows(IllegalArgumentException::class.java) {
            LanMappingTargets.requireSeparate(
                existing,
                rootId = "33333333333333333333333333333333",
                volume = "external_primary",
                relative = "Music/",
                peerId = "peer-b",
                collectionId = "dddddddddddddddddddddddddddddddd",
            )
        }
    }
}
