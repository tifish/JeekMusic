using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;
using JeekMusic.Library;
using JeekMusic.Sync;

namespace JeekMusic.App.Tests;

public sealed class GroupJournalTests
{
    sealed class Fixture : IDisposable
    {
        readonly string directory = Path.Combine(Path.GetTempPath(), "jeek-mesh-" + Guid.NewGuid().ToString("N"));
        public LibraryDb Db { get; }
        public GroupSqlRows Rows { get; }
        public MeshJournal Journal { get; }
        public Fixture()
        {
            Directory.CreateDirectory(directory);
            Db = new(Path.Combine(directory, "library.db"));
            Rows = new(Db);
            Journal = new(Rows, () => 1000);
        }
        public void Tx(Action action) => Db.InTransaction(action);
        public T Tx<T>(Func<T> action) { T result = default!; Db.InTransaction(() => result = action()); return result; }
        public void Dispose() { Db.Dispose(); Directory.Delete(directory, true); }
    }

    static GroupMutation Change(string key, string? payload, long sequence = 1, long time = 20, string actor = "phone-a", string incarnation = "inc-a") =>
        new(MeshJournal.MeshGroupId, 1, key, new(new(time, 0), actor, incarnation, sequence), payload);

    static void Setup(Fixture server) => server.Tx(() => server.Journal.EnsureInitialized("pc-a", "inc-pc"));

    [Fact]
    public void PruningRetiredAnalysisIsAtomicAndOldPeersCannotRestoreIt()
    {
        using var server = new Fixture();
        Setup(server);
        var rows = server.Rows;
        var journal = server.Journal;
        const string reference = "collection:music/专辑🎵/a.mp3";
        GroupMutation Feature(int version) => Change(GroupUserData.TupleKey("features", reference, $"{version}:1:2:0"),
            GroupUserData.Canonical(new JsonObject { ["analyzer_version"] = version, ["size"] = 1, ["duration_ms"] = 2,
                ["start_ms"] = 0, ["features"] = new JsonObject() }), version);
        var stale = Feature(6);
        var current = Feature(7);
        var cover = Change("artist-cover:周深", GroupUserData.Canonical(JsonValue.Create(reference)), 8);
        server.Tx(() =>
        {
            journal.MergeIncoming([current]);
            journal.Projected(new Dictionary<string, GroupSeed>(), [current]);
            rows.Put("meta", "active", """{"groupId":"old","incarnation":"inc-pc"}""");
            rows.Put("register:old", "offset:private", "preserve");
            rows.Put("snapshot-header", "id", """{"groupId":"old"}""");
            rows.Put("snapshot:id", stale.Key, "copy");
            rows.Put("journal:old", "1", "copy");
            rows.Put("origin:old:pc:inc", "1", "receipt");
            rows.Put("snapshot-header", "unrelated", """{"groupId":"other"}""");
            rows.Put("snapshot:unrelated", "other", "keep");
            rows.Put("register:mesh", stale.Key, GroupSyncContract.WriteMutation(stale).ToJsonString(), 2);
            rows.Put("projection:mesh", stale.Key, "{}");
            rows.Put("apply:mesh", stale.Key, "");
            var meta = JsonNode.Parse(rows.Read("meta", "mesh")!)!.AsObject();
            meta["registerCount"] = 2;
            meta["head"] = 2;
            rows.Put("meta", "mesh", meta.ToJsonString());
            journal.SavePeerCursor("remote", "inc", 18, 1);
        });
        var before = rows.Read("quota", "global");
        Assert.Throws<IOException>(() => server.Tx(() => { rows.PruneRetiredCaches(); throw new IOException(); }));
        Assert.Equal(before, rows.Read("quota", "global"));
        Assert.NotNull(rows.Read("register:mesh", stale.Key));
        server.Tx(rows.PruneRetiredCaches);
        Assert.Equal("preserve", rows.Read("register:old", "offset:private"));
        Assert.Equal(2L, journal.PullPage(1)["next"]!.GetValue<long>());
        Assert.Equal(("inc", 18L, 1L), journal.ReadPeerCursor("remote"));
        Assert.Empty(journal.PendingApply());
        server.Tx(() =>
        {
            journal.MergeIncoming([Change("offset:private", "100", 10)]);
            rows.PruneRetiredCaches();
        });
        Assert.Null(rows.Read("meta", "active"));
        Assert.Equal(0, rows.Count("snapshot:id"));
        Assert.Equal(0, rows.Count("origin:old:pc:inc"));
        Assert.Equal(0, rows.Count("journal:old"));
        Assert.Equal("keep", rows.Read("snapshot:unrelated", "other"));
        var after = rows.Read("quota", "global");
        server.Tx(rows.PruneRetiredCaches);
        Assert.Equal(after, rows.Read("quota", "global"));
        var response = server.Tx(() => journal.MergeIncoming([stale, cover]));
        Assert.Equal(2, response["accepted"]!.GetValue<int>());
        Assert.Equal(1, response["applied"]!.GetValue<int>());
        Assert.Equal(new[] { current.Key, "offset:private", cover.Key }, journal.PullPage(0)["rows"]!.AsArray()
            .Select(r => r!["mutation"]!["key"]!.GetValue<string>()));
        Assert.Equal(3, JsonNode.Parse(rows.Read("meta", "mesh")!)!["registerCount"]!.GetValue<long>());
        var actual = (long)server.Db.Scalar("SELECT SUM(length(CAST(kind AS BLOB))+length(CAST(key AS BLOB))+length(CAST(value AS BLOB))) FROM sync_group_row WHERE kind<>'quota'")!;
        Assert.Equal(actual, rows.StorageStatus()["bytes"]!.GetValue<long>());
    }

    [Fact]
    public void ExplicitBindingPreservesHistoricalClockAndDoesNotDeleteIndependentSource()
    {
        using var server = new Fixture();
        Setup(server);
        var oldKey = GroupUserData.TupleKey("tag", "collection:old/song.flac", "MOOD");
        var newKey = GroupUserData.TupleKey("tag", "collection:shared/song.flac", "MOOD");
        server.Tx(() => server.Journal.Capture(new Dictionary<string, GroupSeed> { [oldKey] = new("\"SPORT\"", 10), [newKey] = new("\"NON_SPORT\"", 30) }));
        var historical = GroupSyncContract.ReadMutation(JsonNode.Parse(server.Rows.Read("register:mesh", oldKey)!)!.AsObject());
        historical = historical with { Version = historical.Version with { Clock = new(10, 7) } };
        server.Tx(() => server.Rows.Put("register:mesh", oldKey, GroupSyncContract.WriteMutation(historical).ToJsonString(), 1));
        var actual = new Dictionary<string, GroupSeed> { [newKey] = new("\"SPORT\"", 10) };
        server.Tx(() =>
        {
            server.Journal.RebindReferences(r => r.Replace("collection:old/", "collection:shared/", StringComparison.Ordinal), actual);
            server.Journal.Capture(actual);
        });
        Assert.Equal("\"NON_SPORT\"", server.Journal.PendingApply().Single(m => m.Key == newKey).Payload);
        Assert.Equal("\"SPORT\"", GroupSyncContract.ReadMutation(JsonNode.Parse(server.Rows.Read("register:mesh", oldKey)!)!.AsObject()).Payload);
        Assert.Null(server.Rows.Read("projection:mesh", oldKey));
    }

    [Fact]
    public void RebindReferencesSkipsPendingApplyWhenLocalProjectionAlreadyMatches()
    {
        using var server = new Fixture();
        Setup(server);
        var oldKey = GroupUserData.TupleKey("tag", "collection:old/song.flac", "GENRE");
        var newKey = GroupUserData.TupleKey("tag", "collection:shared/song.flac", "GENRE");
        server.Tx(() => server.Journal.Capture(new Dictionary<string, GroupSeed> { [oldKey] = new("\"CLASSICAL\"", 10) }));
        var actual = new Dictionary<string, GroupSeed> { [newKey] = new("\"CLASSICAL\"", 10) };
        server.Tx(() =>
        {
            server.Journal.RebindReferences(r => r.Replace("collection:old/", "collection:shared/", StringComparison.Ordinal), actual);
            server.Journal.Capture(actual);
        });
        Assert.Empty(server.Journal.PendingApply());
        Assert.Equal("\"CLASSICAL\"", GroupSyncContract.ReadMutation(JsonNode.Parse(server.Rows.Read("register:mesh", newKey)!)!.AsObject()).Payload);
        Assert.Null(server.Rows.Read("projection:mesh", oldKey));
    }

    [Fact]
    public void ReusedOriginWithDifferentPayloadRollsBackBusinessAndMeshWrites()
    {
        using var server = new Fixture();
        Setup(server);
        var first = Change("offset:song", "100");
        server.Tx(() => server.Journal.MergeIncoming([first]));
        var next = Change("offset:other", "200", 2);
        var error = Assert.Throws<GroupSyncException>(() => server.Tx(() => server.Journal.MergeIncoming([next, first with { Payload = "999" }])));
        Assert.Equal("origin_reused", error.Code);
        Assert.Null(server.Rows.Read("register:mesh", "offset:other"));
    }

    [Fact]
    public void ProjectionAndMeshWritesRollBackAlongWithBusinessTransaction()
    {
        using var server = new Fixture();
        Setup(server);
        Assert.Throws<IOException>(() => server.Tx(() =>
        {
            server.Journal.MergeIncoming([Change("offset:song", "250")]);
            server.Db.CreatePlaylist("Should roll back", "list-a", 1);
            throw new IOException("Synthetic interruption");
        }));
        Assert.Empty(server.Db.Playlists());
        Assert.Equal(0, server.Rows.Count("register:mesh"));
        Assert.Equal(0, server.Journal.Info()["head"]!.GetValue<long>());
    }

    [Fact]
    public void ReapplyCachesSkipsAlreadyProjectedCachesAndKeepsUnmatchedOnes()
    {
        using var server = new Fixture();
        Setup(server);
        var matchedKey = GroupUserData.TupleKey("language", "collection:music/a.mp3", "AUTO:100:20000:0");
        var missingKey = GroupUserData.TupleKey("language", "collection:music/b.mp3", "AUTO:100:20000:0");
        var payload = GroupUserData.Canonical(new JsonObject { ["source"] = "AUTO", ["state"] = "known", ["languages"] = new JsonArray("zh"), ["confidence"] = 0.9, ["size"] = 100L, ["duration_ms"] = 20000L, ["start_ms"] = 0L });
        server.Tx(() => server.Journal.MergeIncoming([Change(matchedKey, payload, 1), Change(missingKey, payload, 2)]));
        var actual = new Dictionary<string, GroupSeed> { [matchedKey] = new(payload, 10) };
        server.Tx(() =>
        {
            var pending = server.Journal.PendingApply();
            server.Journal.Projected(actual, pending);
            Assert.Empty(server.Journal.PendingApply());
            server.Journal.ReapplyCaches(actual);
        });
        var reapplied = server.Tx(server.Journal.PendingApply);
        Assert.Equal(missingKey, Assert.Single(reapplied).Key);
    }

    [Fact]
    public void ReplayingLargeCachesKeepsRoomForArtistCoverAndBoundsEachApplyPage()
    {
        using var server = new Fixture();
        Setup(server);
        var version = JeekMusic.Analysis.AnalysisFeature.AnalyzerVersion;
        var payload = GroupUserData.Canonical(new JsonObject
        {
            ["analyzer_version"] = version, ["size"] = 1, ["duration_ms"] = 2, ["start_ms"] = 0,
            ["features"] = new JsonObject { ["data"] = new string('a', 360_000) }
        });
        var entries = Enumerable.Range(1, 3).Select(i => Change(
            GroupUserData.TupleKey("features", $"collection:music/{i}.mp3", $"{version}:1:2:0"), payload, i)).ToArray();
        server.Tx(() => server.Journal.Capture(entries.ToDictionary(m => m.Key, m => new GroupSeed(m.Payload))));
        var context = new SyncFeature.GroupContext(new(), s => s, _ => "track");
        Assert.False(GroupSyncService.CanReplayCache(context, GroupUserData.TupleKey("features", "collection:music/1.mp3", "1:1:2:0")));
        var before = server.Rows.StorageStatus();
        Assert.Null(before["maxBytes"]);
        Assert.Null(before["maxRows"]);
        Assert.Equal(1024L * 1024 * 1024, before["cacheSoftLimitBytes"]!.GetValue<long>());
        Assert.InRange(before["cacheBytes"]!.GetValue<long>(), 1_080_000, 1_090_000);
        server.Tx(() => server.Journal.ReapplyCaches(null, key => GroupSyncService.CanReplayCache(context, key)));
        var queued = server.Rows.StorageStatus();
        Assert.InRange(queued["bytes"]!.GetValue<long>() - before["bytes"]!.GetValue<long>(), 1, 1024);
        Assert.Equal(before["rows"]!.GetValue<long>() + 3, queued["rows"]!.GetValue<long>());
        var cover = Change("artist-cover:周深", GroupUserData.Canonical(JsonValue.Create("collection:music/1.mp3")), 4);
        server.Tx(() => server.Journal.MergeIncoming([cover]));
        var first = server.Journal.PendingApply();
        Assert.Equal(3, first.Count);
        Assert.Equal(cover, first[0]);
        Assert.Equal(payload, first[1].Payload);
        server.Tx(() => server.Journal.Projected(new Dictionary<string, GroupSeed>(), first));
        Assert.Equal(payload, Assert.Single(server.Journal.PendingApply()).Payload);
    }

    [Fact]
    public void CachePressurePreservesManualLanguageUserEditsAndCheckpointsWithoutReplay()
    {
        using var server = new Fixture();
        var rows = server.Rows;
        bool available = true;
        var journal = new MeshJournal(rows, () => 1000, cacheLimit: 2200, cacheSpaceAvailable: () => available);
        const string reference = "collection:music/专辑🎵/a.mp3";
        var manual = GroupUserData.TupleKey("language", reference, "MANUAL:1:2:0");
        var auto = GroupUserData.TupleKey("language", reference, "AUTO:1:2:0");
        var feature = GroupUserData.TupleKey("features", reference, "7:1:2:0");
        var tag = GroupUserData.TupleKey("tag", reference, "VOICE");
        var cover = Change("artist-cover:周深", GroupUserData.Canonical(JsonValue.Create(reference)), 8);
        string Language(string source) => GroupUserData.Canonical(new JsonObject {
            ["source"] = source, ["state"] = source == "MANUAL" ? "auto" : "unknown", ["languages"] = new JsonArray(),
            ["size"] = 1, ["duration_ms"] = 2, ["start_ms"] = 0 });
        string Feature(int length) => GroupUserData.Canonical(new JsonObject {
            ["analyzer_version"] = 7, ["size"] = 1, ["duration_ms"] = 2, ["start_ms"] = 0,
            ["features"] = new JsonObject { ["data"] = new string('a', length) } });
        var seeds = new Dictionary<string, GroupSeed> {
            [manual] = new(Language("MANUAL")), [auto] = new(Language("AUTO")), [tag] = new("\"VOCAL\""),
            ["playlist:one"] = new(null), [feature] = new(Feature(900)) };
        server.Tx(() => {
            journal.EnsureInitialized("pc-a", "inc-pc");
            journal.Capture(seeds);
            journal.SavePeerCursor("phone", "inc", 17, 1);
        });
        var first = GroupSyncContract.ReadMutation(JsonNode.Parse(rows.Read("register:mesh", feature)!)!.AsObject());
        Assert.Equal(64, JsonNode.Parse(rows.Read("projection:mesh", feature)!)!["sha256"]!.GetValue<string>().Length);
        var other = Change(GroupUserData.TupleKey("features", "collection:music/b.mp3", "7:1:2:0"), Feature(1350), 6);
        var before = rows.StorageStatus().ToJsonString();
        Assert.Throws<IOException>(() => server.Tx(() => { journal.MergeIncoming([other, cover]); throw new IOException(); }));
        Assert.Equal(before, rows.StorageStatus().ToJsonString());
        server.Tx(() => journal.MergeIncoming([other, cover]));
        Assert.Null(rows.Read("register:mesh", feature));
        Assert.Null(rows.Read("register:mesh", auto));
        foreach (var key in new[] { manual, tag, "playlist:one", other.Key, cover.Key }) Assert.NotNull(rows.Read("register:mesh", key));
        Assert.Equal(("inc", 17L, 1L), journal.ReadPeerCursor("phone"));
        var head = journal.Info()["head"]!.GetValue<long>();
        server.Tx(() => { journal.Capture(seeds); journal.MergeIncoming([first]); });
        Assert.Equal(head, journal.Info()["head"]!.GetValue<long>());
        Assert.Equal(2L, rows.StorageStatus()["cacheEvictions"]!.GetValue<long>());
        Assert.Equal((long)server.Db.Scalar("SELECT SUM(length(CAST(kind AS BLOB))+length(CAST(key AS BLOB))+length(CAST(value AS BLOB))) FROM sync_group_row WHERE kind='register:mesh' AND key GLOB 'features:*'")!,
            rows.StorageStatus()["cacheBytes"]!.GetValue<long>());
        available = false;
        var reset = Change(cover.Key, null, 10, 2000);
        server.Tx(() => journal.MergeIncoming([Change(feature, Feature(400), 9, 2000), reset]));
        Assert.Equal(reset, Assert.Single(journal.PendingApply()));
        available = true;
        seeds[feature] = new(Feature(100));
        server.Tx(() => journal.Capture(seeds));
        Assert.NotNull(rows.Read("register:mesh", feature));
    }

    [Fact]
    public void DurableEditsCrossFormerGlobalLimitsAndKeepPageAndPayloadChecks()
    {
        using var server = new Fixture();
        Setup(server);
        server.Tx(() =>
        {
            var meta = JsonNode.Parse(server.Rows.Read("meta", "mesh")!)!.AsObject();
            meta["registerCount"] = 100_000;
            server.Rows.Put("meta", "mesh", meta.ToJsonString());
        });
        server.Db.Exec("""UPDATE sync_group_row SET value='{"rows":500000,"bytes":268435456}' WHERE kind='quota'""");
        var edit = Change("artist-cover:周深", "\"collection:music/a.mp3\"");
        server.Tx(() => server.Journal.MergeIncoming([edit]));
        Assert.Equal(edit, Assert.Single(server.Journal.PendingApply()));
        var status = server.Rows.StorageStatus();
        Assert.True(status["bytes"]!.GetValue<long>() > 268435456);
        Assert.True(status["rows"]!.GetValue<long>() > 500000);
        Assert.Throws<GroupSyncException>(() => server.Journal.PullPage(0, 201));
        var oversized = edit with { Payload = new string('x', MeshJournal.MaximumPayloadBytes + 1) };
        Assert.Equal("payload_limit", Assert.Throws<GroupSyncException>(() =>
            server.Tx(() => server.Journal.MergeIncoming([oversized]))).Code);
    }

    [Fact]
    public void ExistingCacheProjectionsMigrateInPlaceWithoutPublishingChanges()
    {
        using var server = new Fixture();
        Setup(server);
        var key = GroupUserData.TupleKey("features", "collection:music/a.mp3", "7:1:2:0");
        var payload = """{"analyzer_version":7,"duration_ms":2,"features":{},"size":1,"start_ms":0}""";
        var seeds = new Dictionary<string, GroupSeed> { [key] = new(payload) };
        server.Tx(() => {
            server.Journal.Capture(seeds);
            var meta = JsonNode.Parse(server.Rows.Read("meta", "mesh")!)!.AsObject();
            meta.Remove("cacheBytes");
            server.Rows.Put("meta", "mesh", meta.ToJsonString());
            server.Rows.Put("projection:mesh", key, new JsonObject { ["payload"] = payload }.ToJsonString());
            server.Journal.PrepareCacheStorage();
            server.Journal.PrepareCacheStorage();
            server.Journal.Capture(seeds);
        });
        Assert.Equal(1L, server.Journal.Info()["head"]!.GetValue<long>());
        Assert.Contains("sha256", server.Rows.Read("projection:mesh", key));
        Assert.True(server.Rows.StorageStatus()["cacheBytes"]!.GetValue<long>() > 0);
    }

    [Fact]
    public void CaptureHandlesLargeUnchangedProjectionAndStillCapturesEditsAndDeletions()
    {
        using var server = new Fixture();
        Setup(server);
        var seeds = Enumerable.Range(0, 1200).ToDictionary(i => "offset:song-" + i.ToString("D4"), i => new GroupSeed(i.ToString(), i));
        server.Tx(() => server.Journal.Capture(seeds));
        var headAfterSeed = server.Tx(server.Journal.Info)["head"]!.GetValue<long>();
        Assert.Equal(1200L, headAfterSeed);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        server.Tx(() => server.Journal.Capture(seeds));
        sw.Stop();
        Assert.Equal(headAfterSeed, server.Tx(server.Journal.Info)["head"]!.GetValue<long>());
        Assert.True(sw.ElapsedMilliseconds < 5000, $"Unchanged capture took {sw.ElapsedMilliseconds}ms");
        seeds["offset:song-0010"] = new("9999", 2000);
        seeds.Remove("offset:song-0020");
        server.Tx(() => server.Journal.Capture(seeds));
        Assert.Equal(headAfterSeed + 2, server.Tx(server.Journal.Info)["head"]!.GetValue<long>());
        Assert.Equal("9999", GroupSyncContract.ReadMutation(JsonNode.Parse(server.Rows.Read("register:mesh", "offset:song-0010")!)!.AsObject()).Payload);
        Assert.Null(GroupSyncContract.ReadMutation(JsonNode.Parse(server.Rows.Read("register:mesh", "offset:song-0020")!)!.AsObject()).Payload);
    }

    [Fact]
    public void ReapplyCachesFilterSkipsUnmatchableForeignCacheKeys()
    {
        using var server = new Fixture();
        Setup(server);
        var localKey = GroupUserData.TupleKey("language", "collection:music/a.mp3", "AUTO:100:20000:0");
        var foreignKey = GroupUserData.TupleKey("language", "peer:other/root:1/b.mp3", "AUTO:100:20000:0");
        var payload = GroupUserData.Canonical(new JsonObject { ["source"] = "AUTO", ["state"] = "known", ["languages"] = new JsonArray("zh"), ["confidence"] = 0.9, ["size"] = 100L, ["duration_ms"] = 20000L, ["start_ms"] = 0L });
        server.Tx(() => server.Journal.MergeIncoming([Change(localKey, payload, 1), Change(foreignKey, payload, 2)]));
        server.Tx(() =>
        {
            server.Journal.Projected(new Dictionary<string, GroupSeed>(), server.Journal.PendingApply());
            server.Journal.ReapplyCaches(new Dictionary<string, GroupSeed>(), key => key == localKey);
        });
        var reapplied = server.Tx(server.Journal.PendingApply);
        Assert.Equal(localKey, Assert.Single(reapplied).Key);
    }

    [Fact]
    public void TransactionQuotaBatchingStaysExactAcrossCommitAndRollback()
    {
        using var server = new Fixture();
        Setup(server);
        var before = JsonNode.Parse(server.Rows.Read("quota", "global")!)!.AsObject();
        var beforeRows = before["rows"]!.GetValue<long>();
        var beforeBytes = before["bytes"]!.GetValue<long>();
        Assert.Throws<IOException>(() => server.Tx(() =>
        {
            server.Rows.Put("projection:mesh", "offset:temp", "{\"payload\":\"1\"}");
            throw new IOException("abort");
        }));
        var afterRollback = JsonNode.Parse(server.Rows.Read("quota", "global")!)!.AsObject();
        Assert.Equal(beforeRows, afterRollback["rows"]!.GetValue<long>());
        Assert.Equal(beforeBytes, afterRollback["bytes"]!.GetValue<long>());

        var batch = Enumerable.Range(1, 200).Select(i => Change(GroupUserData.TupleKey("tag", $"collection:music/s{i:D4}.mp3", "VOICE"), "\"VOCAL\"", i, 100 + i)).ToArray();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        server.Tx(() => server.Journal.MergeIncoming(batch));
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 5000, $"200-tag MergeIncoming took {sw.ElapsedMilliseconds}ms");
        var committed = JsonNode.Parse(server.Rows.Read("quota", "global")!)!.AsObject();
        Assert.True(committed["rows"]!.GetValue<long>() >= beforeRows + 400);
    }
}
