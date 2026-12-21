using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;

namespace JeekMusic.Core.Tests.Sync;

public sealed class MeshFolderCatalogTests
{
    [Fact]
    public void SharedCrossPlatformVectorsMatch()
    {
        var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "testcases", "mesh-folders.json")))!.AsObject();

        foreach (var item in doc["collectionIds"]!.AsArray().OfType<JsonObject>())
        {
            var name = item["name"]!.GetValue<string>();
            var expected = item["collectionId"]!.GetValue<string>();
            var actual = MeshFolderCatalog.CollectionIdForName(name);
            Assert.Equal(expected, actual);
            Assert.True(MeshFolderCatalog.IsNamedCollectionId(actual));
            // Must be valid GroupSyncContract collection identity
            GroupSyncContract.Validate(new GroupReference(actual, "album/track.flac"));
        }

        foreach (var bad in doc["invalidNames"]!.AsArray().Select(n => n!.GetValue<string>()))
        {
            Assert.False(MeshFolderCatalog.TryNormalizeName(bad, out _), $"Expected invalid: '{bad}'");
            Assert.Throws<GroupSyncException>(() => MeshFolderCatalog.ValidateName(bad));
        }

        foreach (var item in doc["deriveLocalNames"]!.AsArray().OfType<JsonObject>())
        {
            var actual = MeshFolderCatalog.DeriveLocalFolderName(item["path"]!.GetValue<string>());
            Assert.Equal(item["expected"]!.GetValue<string>(), actual);
        }
    }

    [Fact]
    public void MergeCatalogSanitizesPathsPrunesRevokedAndHidesZeroDeviceFolders()
    {
        var now = 1_700_000_000_000L;
        var rootA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var rootB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        var localCatalog = new JsonObject
        {
            ["pc-local-01"] = new JsonObject
            {
                ["updatedAt"] = now,
                ["folders"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = "Classical",
                        ["collectionId"] = "wrong-id-will-be-recomputed",
                        ["rootId"] = rootA,
                        ["available"] = true,
                        ["localPath"] = "D:\\Secret\\Classical",
                    }),
            },
            ["phone-revoked-01"] = new JsonObject
            {
                ["updatedAt"] = now,
                ["folders"] = new JsonArray(
                    new JsonObject { ["name"] = "GhostFolder", ["rootId"] = "", ["available"] = true }),
            },
        };

        var remoteCatalog = new JsonObject
        {
            ["pc-local-01"] = new JsonObject
            {
                ["updatedAt"] = now + 50_000,
                ["folders"] = new JsonArray(), // Must never overwrite local device's own entry
            },
            ["pc-remote-02"] = new JsonObject
            {
                ["updatedAt"] = now + 10_000,
                ["folders"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = "classical",
                        ["rootId"] = rootB,
                        ["available"] = true,
                        ["treeUri"] = "content://secret/uri",
                    },
                    new JsonObject
                    {
                        ["name"] = "Jazz",
                        ["rootId"] = "cccccccccccccccccccccccccccccccc",
                        ["available"] = true,
                    }),
            },
            ["phone-revoked-01"] = new JsonObject
            {
                ["updatedAt"] = now + 20_000,
                ["folders"] = new JsonArray(
                    new JsonObject { ["name"] = "GhostFolder", ["rootId"] = "", ["available"] = true }),
            },
        };

        var revoked = new JsonObject { ["phone-revoked-01"] = now + 5_000 };
        var merged = MeshFolderCatalog.MergeCatalog(localCatalog, remoteCatalog, revoked, "pc-local-01", now);

        Assert.Null(merged["phone-revoked-01"]);
        var rawJson = merged.ToJsonString();
        Assert.DoesNotContain("Secret", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("localPath", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("treeUri", rawJson, StringComparison.OrdinalIgnoreCase);

        // Local entry preserved with deterministic collectionId
        var localFolders = merged["pc-local-01"]!["folders"]!.AsArray();
        Assert.Single(localFolders);
        Assert.Equal(MeshFolderCatalog.CollectionIdForName("Classical"), localFolders[0]!["collectionId"]!.GetValue<string>());

        var directory = new JsonObject
        {
            ["pc-remote-02"] = new JsonObject { ["name"] = "StudioPC", ["platform"] = "windows" },
        };
        var aggregated = MeshFolderCatalog.AggregateFolders(merged, directory, "pc-local-01", "HomePC", "windows");
        Assert.Equal(2, aggregated.Count);

        // Classical merged case-insensitively with local casing preferred
        var classical = Assert.Single(aggregated, f => f.CollectionId == MeshFolderCatalog.CollectionIdForName("Classical"));
        Assert.Equal("Classical", classical.Name);
        Assert.True(classical.LocalBound);
        Assert.Equal(2, classical.Devices.Count);

        // Jazz only on StudioPC
        var jazz = Assert.Single(aggregated, f => f.Name == "Jazz");
        Assert.False(jazz.LocalBound);
        Assert.Single(jazz.Devices);

        // Rule 1: when remote unbinds Jazz (newer updatedAt with empty folders), Jazz disappears completely
        var unbindJazz = new JsonObject
        {
            ["pc-remote-02"] = new JsonObject
            {
                ["updatedAt"] = now + 30_000,
                ["folders"] = new JsonArray(
                    new JsonObject { ["name"] = "classical", ["rootId"] = rootB, ["available"] = true }),
            },
        };
        var afterUnbind = MeshFolderCatalog.MergeCatalog(merged, unbindJazz, revoked, "pc-local-01", now);
        var aggregatedAfter = MeshFolderCatalog.AggregateFolders(afterUnbind, directory, "pc-local-01", "HomePC", "windows");
        Assert.Single(aggregatedAfter);
        Assert.DoesNotContain(aggregatedAfter, f => f.Name == "Jazz");
    }
}
