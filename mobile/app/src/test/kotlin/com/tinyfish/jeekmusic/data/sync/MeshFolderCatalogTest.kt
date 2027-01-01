package com.tinyfish.jeekmusic.data.sync

import com.tinyfish.jeekmusic.SharedCases
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class MeshFolderCatalogTest {
    @Test
    fun sharedCrossPlatformVectorsMatch() {
        val doc = SharedCases.load("mesh-folders.json")

        val ids = doc.getJSONArray("collectionIds")
        for (i in 0 until ids.length()) {
            val item = ids.getJSONObject(i)
            val name = item.getString("name")
            val expected = item.getString("collectionId")
            val actual = MeshFolderCatalog.collectionIdForName(name)
            assertEquals("Mismatch for '$name'", expected, actual)
            assertTrue(MeshFolderCatalog.isNamedCollectionId(actual))
            GroupSyncContract.validate(GroupReference(actual, "album/track.flac"))
        }

        val bads = doc.getJSONArray("invalidNames")
        for (i in 0 until bads.length()) {
            val bad = bads.getString(i)
            assertNull("Expected invalid: '$bad'", MeshFolderCatalog.tryNormalizeName(bad))
            assertThrows(GroupSyncException::class.java) { MeshFolderCatalog.validateName(bad) }
        }

        val derived = doc.getJSONArray("deriveLocalNames")
        for (i in 0 until derived.length()) {
            val item = derived.getJSONObject(i)
            assertEquals(item.getString("expected"), MeshFolderCatalog.deriveLocalFolderName(item.getString("path")))
        }
    }

    @Test
    fun mergeCatalogSanitizesPathsPrunesRevokedAndHidesZeroDeviceFolders() {
        val now = 1_700_000_000_000L
        val rootPc = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"

        val localCatalog = JSONObject()
            .put(
                "phone-local-01",
                JSONObject()
                    .put("updatedAt", now)
                    .put(
                        "folders",
                        JSONArray().put(
                            JSONObject()
                                .put("name", "Classical")
                                .put("rootId", "")
                                .put("available", true)
                                .put("treeUri", "content://should/never/leak"),
                        ),
                    ),
            )
            .put(
                "vm-revoked-01",
                JSONObject()
                    .put("updatedAt", now)
                    .put("folders", JSONArray().put(JSONObject().put("name", "Ghost"))),
            )

        val remoteCatalog = JSONObject()
            .put(
                "phone-local-01",
                JSONObject().put("updatedAt", now + 99_000).put("folders", JSONArray()),
            )
            .put(
                "pc-home-01",
                JSONObject()
                    .put("updatedAt", now + 5_000)
                    .put(
                        "folders",
                        JSONArray()
                            .put(JSONObject().put("name", "classical").put("rootId", rootPc).put("available", true).put("localPath", "D:\\Music"))
                            .put(JSONObject().put("name", "Jazz").put("rootId", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb").put("available", true)),
                    ),
            )

        val revoked = JSONObject().put("vm-revoked-01", now + 1000)
        val merged = MeshFolderCatalog.mergeCatalog(localCatalog, remoteCatalog, revoked, "phone-local-01", now)

        assertFalse(merged.has("vm-revoked-01"))
        val raw = merged.toString()
        assertFalse(raw.contains("treeUri"))
        assertFalse(raw.contains("localPath"))

        val directory = JSONObject()
            .put("pc-home-01", JSONObject().put("name", "HomePC").put("platform", "windows"))
        val agg = MeshFolderCatalog.aggregateFolders(merged, directory, "phone-local-01", "Pixel", "android")
        assertEquals(2, agg.size)

        val classical = agg.single { it.collectionId == MeshFolderCatalog.collectionIdForName("Classical") }
        assertEquals("Classical", classical.name)
        assertTrue(classical.localBound)
        assertEquals(2, classical.devices.size)

        // Rule 1: unbinding Jazz removes it with no ghost entry
        val remoteUnbound = JSONObject().put(
            "pc-home-01",
            JSONObject()
                .put("updatedAt", now + 20_000)
                .put("folders", JSONArray().put(JSONObject().put("name", "classical").put("rootId", rootPc).put("available", true))),
        )
        val after = MeshFolderCatalog.mergeCatalog(merged, remoteUnbound, revoked, "phone-local-01", now)
        val aggAfter = MeshFolderCatalog.aggregateFolders(after, directory, "phone-local-01", "Pixel", "android")
        assertEquals(1, aggAfter.size)
        assertTrue(aggAfter.none { it.name == "Jazz" })
    }

    @Test
    fun migrationUpgradesMeshPeersToAutoSyncAndCreatesWholeDirectoryLocalFolders() {
        val legacy = JSONObject()
            .put("schemaVersion", 2)
            .put(
                "peers",
                JSONArray().put(
                    JSONObject()
                        .put("peerId", "a".repeat(64))
                        .put("pin", "a".repeat(64))
                        .put("host", "192.168.1.10")
                        .put("port", 39843)
                        .put("source", "mesh")
                        .put("syncEnabled", false),
                ),
            )
            .put(
                "mesh",
                JSONObject().put("directory", JSONObject()).put("revoked", JSONObject()),
            )
            .put(
                "mappings",
                JSONArray().put(
                    JSONObject()
                        .put("layoutVersion", 2)
                        .put("peerId", "a".repeat(64))
                        .put("rootId", "1".repeat(32))
                        .put("name", "Classical")
                        .put("selection", JSONArray().put("Bach").put("Mozart"))
                        .put("treeUri", "content://com.android.externalstorage.documents/tree/primary%3AMusic%2FClassical")
                        .put("documentId", "primary:Music/Classical")
                        .put("volume", "external_primary")
                        .put("relative", "Music/Classical/")
                        .put("key", "keep-this-key")
                        .put("enabled", true),
                ),
            )

        val migrated = LanPeerSettings.migrate(legacy)
        val peer = LanPeerSettings.rows(migrated).single()
        assertTrue("Rule 2: legacy mesh peer auto-upgraded to syncEnabled=true", LanPeerSettings.isSyncEnabled(peer))

        val expectedCid = MeshFolderCatalog.collectionIdForName("Classical")
        val mapping = migrated.getJSONArray("mappings").getJSONObject(0)
        assertEquals("keep-this-key", mapping.getString("key"))
        assertEquals(expectedCid, mapping.getString("collectionId"))
        assertEquals(1, mapping.getJSONArray("selection").length())
        assertEquals("", mapping.getJSONArray("selection").getString(0))

        val localFolders = migrated.getJSONObject("localFolders")
        assertTrue(localFolders.has(expectedCid))
        assertEquals("Classical", localFolders.getJSONObject(expectedCid).getString("name"))
    }

    @Test
    fun disabledUniqueFolderOmittedFromMeshAndDisabledSharedFolderRemainsRemoteOnly() {
        val now = 1_750_000_000_000L
        val rockCid = MeshFolderCatalog.collectionIdForName("Rock")
        val privateCid = MeshFolderCatalog.collectionIdForName("PhonePrivate")
        val pcRootRock = "11111111111111111111111111111111"

        // Phone has both Rock (shared) and PhonePrivate (unique), both disabled locally -> empty folders array in catalog.
        val phoneCatalog = JSONObject().put(
            "phone-local-01",
            JSONObject()
                .put("updatedAt", now)
                .put("folders", JSONArray()),
        )
        val pcCatalog = JSONObject().put(
            "pc-peer-01",
            JSONObject()
                .put("updatedAt", now + 1000)
                .put(
                    "folders",
                    JSONArray().put(
                        JSONObject()
                            .put("name", "Rock")
                            .put("collectionId", rockCid)
                            .put("rootId", pcRootRock)
                            .put("available", true),
                    ),
                ),
        )
        val merged = MeshFolderCatalog.mergeCatalog(phoneCatalog, pcCatalog, JSONObject(), "phone-local-01", now)
        val directory = JSONObject().put("pc-peer-01", JSONObject().put("name", "HomePC").put("platform", "windows"))
        val aggregated = MeshFolderCatalog.aggregateFolders(merged, directory, "phone-local-01", "Pixel", "android")

        // Unique disabled folder does NOT appear in Mesh at all.
        assertTrue(aggregated.none { it.collectionId == privateCid })
        // Shared folder appears from peer only, with localBound = false.
        val rock = aggregated.single { it.collectionId == rockCid }
        assertFalse(rock.localBound)
        assertEquals(1, rock.devices.size)
        assertEquals("pc-peer-01", rock.devices.single().deviceId)
    }
}
