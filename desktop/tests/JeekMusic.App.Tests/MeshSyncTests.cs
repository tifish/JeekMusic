using System.Text.Json.Nodes;
using JeekMusic.Automation;
using JeekMusic.Core.Sync;
using JeekTools.Sync;
using JeekMusic.Sync;

namespace JeekMusic.App.Tests;

public sealed class MeshSyncTests
{
    [Fact]
    public void MeshTrustAuthProofMatchesSharedCrossPlatformVector()
    {
        var meshKey = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var nonce = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        var serverPin = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var proof = MeshTrust.ComputeAuthProof(meshKey, nonce, "phone-alpha-01", serverPin, service: "jeekmusic");
        Assert.Equal(64, proof.Length);
        Assert.True(MeshTrust.VerifyAuthProof([meshKey], nonce, "phone-alpha-01", serverPin, proof, service: "jeekmusic"));
        Assert.False(MeshTrust.VerifyAuthProof([meshKey], nonce, "phone-other", serverPin, proof, service: "jeekmusic"));
        Assert.False(MeshTrust.VerifyAuthProof(["1111111111111111111111111111111111111111111111111111111111111111"], nonce, "phone-alpha-01", serverPin, proof, service: "jeekmusic"));
    }

    [Fact]
    public void PeerStoreProtectsMeshKeyAutoEnablesMeshPeersMergesFolderCatalogAndPropagatesRevocation()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jeek-mesh-store-" + Guid.NewGuid().ToString("N"));
        var storePath = Path.Combine(dir, "sync-peers.json");
        try
        {
            var store = new LanPeerStore(storePath);
            var (meshId, meshKey, _) = store.MeshIdentity();
            Assert.True(MeshTrust.IsValidHex32(meshId));
            Assert.True(MeshTrust.IsValidHex64(meshKey));

            // Raw file on disk must never store plaintext meshKey.
            var rawJson = File.ReadAllText(storePath);
            Assert.DoesNotContain(meshKey, rawJson, StringComparison.OrdinalIgnoreCase);

            // Direct pair defaults to syncEnabled=true.
            var pinB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            var peerB = store.SavePaired(new JsonObject
            {
                ["host"] = "192.168.1.20",
                ["port"] = 39843,
                ["pin"] = pinB,
                ["deviceId"] = "pc-a-000000000000",
                ["remoteDeviceId"] = "pc-b-000000000000",
                ["name"] = "OfficePC",
                ["token"] = "2222222222222222222222222222222222222222222222222222222222222222",
            });
            Assert.Contains(peerB, store.SyncEnabledPeerIds());

            // Mesh gossip introduces PC-C: Rule 2 auto-enables sync and merges folderCatalog without leaking paths.
            var pinC = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
            var remoteDir = new JsonObject
            {
                ["pc-c-000000000000"] = new JsonObject
                {
                    ["deviceId"] = "pc-c-000000000000",
                    ["name"] = "StudioPC",
                    ["platform"] = "windows",
                    ["pin"] = pinC,
                    ["lanEndpoints"] = new JsonArray(new JsonObject { ["host"] = "192.168.1.30", ["port"] = 39843 }),
                    ["updatedAt"] = 1_700_000_000_000L,
                },
            };
            var remoteCatalog = new JsonObject
            {
                ["pc-c-000000000000"] = new JsonObject
                {
                    ["updatedAt"] = 1_700_000_000_000L,
                    ["folders"] = new JsonArray(new JsonObject
                    {
                        ["name"] = "Classical",
                        ["rootId"] = "11111111111111111111111111111111",
                        ["available"] = true,
                        ["localPath"] = "D:\\Private\\Classical",
                    }),
                },
            };
            store.MergeMeshDirectory(remoteDir, null, "pc-a-000000000000", "OfficePC", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", remoteCatalog);

            var list = store.List().OfType<JsonObject>().ToArray();
            var entryC = Assert.Single(list, p => p["remoteDeviceId"]?.GetValue<string>() == "pc-c-000000000000");
            Assert.Equal("mesh", entryC["source"]!.GetValue<string>());
            Assert.Equal("OfficePC", entryC["introducedBy"]!.GetValue<string>());
            Assert.True(entryC["authorized"]!.GetValue<bool>());
            Assert.True(entryC["syncEnabled"]!.GetValue<bool>());
            Assert.False(entryC["hasToken"]!.GetValue<bool>());
            Assert.Contains(entryC["peerId"]!.GetValue<string>(), store.SyncEnabledPeerIds());

            var cat = store.MeshFolderCatalogSnapshot();
            Assert.NotNull(cat["pc-c-000000000000"]);
            Assert.DoesNotContain("Private", cat.ToJsonString(), StringComparison.OrdinalIgnoreCase);

            // Explicit disable still works for MCP/tests.
            store.SetSyncEnabled(entryC["peerId"]!.GetValue<string>(), false);
            Assert.DoesNotContain(entryC["peerId"]!.GetValue<string>(), store.SyncEnabledPeerIds());

            // Revocation propagates and removes PC-C from peers, directory, AND folderCatalog.
            var remoteRevoked = new JsonObject { ["pc-c-000000000000"] = 1_700_000_500_000L };
            var newlyRevoked = store.MergeMeshDirectory(null, remoteRevoked, "pc-a-000000000000", "OfficePC", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
            Assert.Contains("pc-c-000000000000", newlyRevoked);
            Assert.True(store.IsRevoked("pc-c-000000000000"));
            Assert.DoesNotContain(store.List().OfType<JsonObject>(), p => p["remoteDeviceId"]?.GetValue<string>() == "pc-c-000000000000");
            Assert.Null(store.MeshFolderCatalogSnapshot()["pc-c-000000000000"]);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void McpCatalogExposesMeshToolsWithStrictSchemas()
    {
        var catalog = McpTools.BuildCatalog();
        var mesh = Assert.Single(catalog, t => t!["name"]!.GetValue<string>() == "sync_mesh")!;
        foreach (var field in new[] { "maxBytes", "cacheSoftLimitBytes", "cacheBytes", "cacheEvictions", "cacheWritesPaused", "cacheWriteRetries" })
            Assert.Contains(field, mesh["description"]!.GetValue<string>());
        Assert.False(mesh["inputSchema"]!["additionalProperties"]!.GetValue<bool>());
        Assert.Equal(new[] { "status", "sync" }, mesh["inputSchema"]!["properties"]!["action"]!["enum"]!.AsArray().Select(v => v!.GetValue<string>()));
        Assert.DoesNotContain(catalog, t => t!["name"]!.GetValue<string>() == "sync_groups");

        var peers = Assert.Single(catalog, t => t!["name"]!.GetValue<string>() == "sync_peers")!;
        var peerActions = peers["inputSchema"]!["properties"]!["action"]!["enum"]!.AsArray().Select(v => v!.GetValue<string>()).ToArray();
        Assert.Contains("set_sync", peerActions);
        Assert.Contains("revoke", peerActions);

        var collections = Assert.Single(catalog, t => t!["name"]!.GetValue<string>() == "sync_collections")!;
        var collectionActions = collections["inputSchema"]!["properties"]!["action"]!["enum"]!.AsArray().Select(v => v!.GetValue<string>()).ToArray();
        Assert.Contains("bind_folder", collectionActions);
        Assert.Contains("clear_folder", collectionActions);
        Assert.Contains("set_folder_sync", collectionActions);
        Assert.Equal("boolean", collections["inputSchema"]!["properties"]!["enabled"]!["type"]!.GetValue<string>());
        Assert.Equal(64, collections["inputSchema"]!["properties"]!["collectionId"]!["maxLength"]!.GetValue<int>());
    }

    [Fact]
    public void PeerStoreMigratesLegacyMeshPeersToAutoSyncAndRevocationBeatsFutureClockSkew()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jeek-mesh-mig-" + Guid.NewGuid().ToString("N"));
        var storePath = Path.Combine(dir, "sync-peers.json");
        try
        {
            Directory.CreateDirectory(dir);
            var pinB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            var futureTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 120_000L;
            File.WriteAllText(storePath, new JsonObject
            {
                ["peers"] = new JsonObject
                {
                    [pinB] = new JsonObject
                    {
                        ["pin"] = pinB,
                        ["remoteDeviceId"] = "pc-b-000000000000",
                        ["name"] = "LegacyMeshPC",
                        ["source"] = "mesh",
                        ["syncEnabled"] = false,
                    },
                },
                ["mesh"] = new JsonObject
                {
                    ["directory"] = new JsonObject
                    {
                        ["vm-phone-dup-001"] = new JsonObject
                        {
                            ["deviceId"] = "vm-phone-dup-001",
                            ["name"] = "TestPhone",
                            ["platform"] = "android",
                            ["updatedAt"] = futureTs,
                        },
                    },
                    ["revoked"] = new JsonObject(),
                },
            }.ToJsonString());

            var store = new LanPeerStore(storePath);
            // Rule 2 migration: legacy mesh peer with syncEnabled=false auto-upgrades to true.
            Assert.Contains(pinB, store.SyncEnabledPeerIds());

            // Revocation must exceed future-skewed updatedAt so gossip cannot resurrect the device.
            store.RecordRevocation("vm-phone-dup-001", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var (dirAfter, revAfter) = store.MeshDirectorySnapshot();
            Assert.Null(dirAfter["vm-phone-dup-001"]);
            Assert.True(revAfter["vm-phone-dup-001"]!.GetValue<long>() > futureTs);

            // Incoming gossip carrying the old futureTs entry cannot resurrect it.
            store.MergeMeshDirectory(
                new JsonObject
                {
                    ["vm-phone-dup-001"] = new JsonObject
                    {
                        ["deviceId"] = "vm-phone-dup-001",
                        ["name"] = "TestPhone",
                        ["platform"] = "android",
                        ["updatedAt"] = futureTs,
                    },
                },
                null,
                "pc-a-000000000000",
                "LegacyMeshPC",
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
            Assert.Null(store.MeshDirectorySnapshot().Directory["vm-phone-dup-001"]);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void CacheTrackMatchesIgnoresVbrDurationDriftForWholeFilesButEnforcesCueBounds()
    {
        // Whole file: exact size matches even when TagLib vs Android MediaStore diverge by 67s
        Assert.True(SyncFeature.CacheTrackMatches(8_078_104, 403_805, 0, isCue: false, 8_078_104, 336_509, 0));
        Assert.False(SyncFeature.CacheTrackMatches(8_078_104, 403_805, 0, isCue: false, 8_078_105, 403_805, 0));
        Assert.False(SyncFeature.CacheTrackMatches(8_078_104, 403_805, 0, isCue: false, 8_078_104, 403_805, 426));

        // CUE sub-tracks share one parent file size and must still match start_ms and <=1s duration
        Assert.True(SyncFeature.CacheTrackMatches(334_579_648, 542_000, 34_426, isCue: true, 334_579_648, 542_500, 34_426));
        Assert.False(SyncFeature.CacheTrackMatches(334_579_648, 542_000, 34_426, isCue: true, 334_579_648, 544_000, 34_426));
        Assert.False(SyncFeature.CacheTrackMatches(334_579_648, 542_000, 34_426, isCue: true, 334_579_648, 542_000, 34_500));
    }
}
