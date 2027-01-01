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

    sealed class MemoryGroupRows : IGroupRows
    {
        readonly Dictionary<(string Kind, string Key), GroupRow> rows = new();
        public string? Read(string kind, string key) => rows.TryGetValue((kind, key), out var r) ? r.Value : null;
        public void Put(string kind, string key, string value, long cursor = 0) => rows[(kind, key)] = new(key, value, cursor);
        public void Delete(string kind, string key) => rows.Remove((kind, key));
        public void DeleteThrough(string kind, long cursor) { foreach (var k in rows.Where(p => p.Key.Kind == kind && p.Value.Cursor <= cursor).Select(p => p.Key).ToArray()) rows.Remove(k); }
        public void DeletePrefixThrough(string prefix, long cursor) { foreach (var k in rows.Where(p => p.Key.Kind.StartsWith(prefix, StringComparison.Ordinal) && p.Value.Cursor <= cursor).Select(p => p.Key).ToArray()) rows.Remove(k); }
        public IReadOnlyList<GroupRow> Page(string kind, long after, long through, int limit = 200) => rows.Where(p => p.Key.Kind == kind && p.Value.Cursor > after && p.Value.Cursor <= through).Select(p => p.Value).OrderBy(r => r.Cursor).ThenBy(r => r.Key, StringComparer.Ordinal).Take(limit).ToArray();
        public IReadOnlyList<GroupRow> Scan(string kind, string afterKey = "", int limit = 200) => rows.Where(p => p.Key.Kind == kind && string.CompareOrdinal(p.Key.Key, afterKey) > 0).Select(p => p.Value).OrderBy(r => r.Key, StringComparer.Ordinal).Take(limit).ToArray();
        public long Count(string kind) => rows.Count(p => p.Key.Kind == kind);
    }

    [Fact]
    public void ForgetCollectionProjectionPreventsTombstonesWhenDisablingFolderSync()
    {
        var cidRock = MeshFolderCatalog.CollectionIdForName("Rock");
        var cidJazz = MeshFolderCatalog.CollectionIdForName("Jazz");
        var refRock = $"collection:{cidRock}/song.flac";
        var refJazz = $"collection:{cidJazz}/tune.flac";
        var tagRock = GroupUserData.TupleKey("tag", refRock, "MOOD");
        var offsetRock = $"offset:{refRock}";
        var coverRock = $"{GroupUserData.FolderCoverPrefix}collection:{cidRock}/";
        var tagJazz = GroupUserData.TupleKey("tag", refJazz, "MOOD");

        Assert.True(GroupUserData.KeyReferencesCollection(tagRock, cidRock));
        Assert.True(GroupUserData.KeyReferencesCollection(offsetRock, cidRock));
        Assert.True(GroupUserData.KeyReferencesCollection(coverRock, cidRock));
        Assert.False(GroupUserData.KeyReferencesCollection(tagJazz, cidRock));
        Assert.False(GroupUserData.KeyReferencesCollection("playlist:p1", cidRock));

        var journal = new MeshJournal(new MemoryGroupRows(), () => 10_000L);
        journal.EnsureInitialized("pc-a", "inc-a");
        journal.Capture(new Dictionary<string, GroupSeed>
        {
            [tagRock] = new("\"SPORT\"", 100L),
            [offsetRock] = new("250", 100L),
            [tagJazz] = new("\"CALM\"", 100L),
        });
        var headBefore = journal.Info()["head"]!.GetValue<long>();
        Assert.Equal(3L, headBefore);

        // Disable local sync for Rock: forget projection, then capture without Rock's keys.
        var forgotten = journal.ForgetCollectionProjection(cidRock);
        Assert.Equal(2, forgotten);
        journal.Capture(new Dictionary<string, GroupSeed>
        {
            [tagJazz] = new("\"CALM\"", 100L),
        });

        // Zero tombstones should be emitted for Rock!
        Assert.Equal(headBefore, journal.Info()["head"]!.GetValue<long>());

        // Genuine deletion in still-synced Jazz still emits a tombstone as expected.
        journal.Capture(new Dictionary<string, GroupSeed>());
        Assert.Equal(headBefore + 1, journal.Info()["head"]!.GetValue<long>());
        var page = journal.PullPage(headBefore)["rows"]!.AsArray();
        var tomb = Assert.Single(page)!.AsObject()["mutation"]!.AsObject();
        Assert.Equal(tagJazz, tomb["key"]!.GetValue<string>());
        Assert.Null(tomb["payload"]);
    }
}
