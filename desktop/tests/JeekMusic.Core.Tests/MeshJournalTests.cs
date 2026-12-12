using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;
using Xunit;

namespace JeekMusic.Core.Tests;

public sealed class MeshJournalTests
{
    sealed class MemoryRows : IGroupRows
    {
        readonly Dictionary<(string Kind, string Key), GroupRow> _rows = new();
        public string? Read(string kind, string key) => _rows.TryGetValue((kind, key), out var row) ? row.Value : null;
        public void Put(string kind, string key, string value, long cursor = 0) => _rows[(kind, key)] = new(key, value, cursor);
        public void Delete(string kind, string key) => _rows.Remove((kind, key));
        public void DeleteThrough(string kind, long cursor)
        {
            foreach (var k in _rows.Where(p => p.Key.Kind == kind && p.Value.Cursor <= cursor).Select(p => p.Key).ToArray()) _rows.Remove(k);
        }
        public void DeletePrefixThrough(string prefix, long cursor)
        {
            foreach (var k in _rows.Where(p => p.Key.Kind.StartsWith(prefix, StringComparison.Ordinal) && p.Value.Cursor <= cursor).Select(p => p.Key).ToArray()) _rows.Remove(k);
        }
        public IReadOnlyList<GroupRow> Page(string kind, long after, long through, int limit = 200)
            => _rows.Where(p => p.Key.Kind == kind && p.Value.Cursor > after && p.Value.Cursor <= through)
                .Select(p => p.Value).OrderBy(r => r.Cursor).ThenBy(r => r.Key, StringComparer.Ordinal).Take(limit).ToArray();
        public IReadOnlyList<GroupRow> Scan(string kind, string afterKey = "", int limit = 200)
            => _rows.Where(p => p.Key.Kind == kind && string.CompareOrdinal(p.Key.Key, afterKey) > 0)
                .Select(p => p.Value).OrderBy(r => r.Key, StringComparer.Ordinal).Take(limit).ToArray();
        public long Count(string kind) => _rows.Keys.Count(k => k.Kind == kind);
    }

    static void SyncPair(MeshJournal a, MeshJournal b)
    {
        var infoA = a.Info();
        var infoB = b.Info();
        var idB = infoB["deviceId"]!.GetValue<string>();
        var incB = infoB["incarnation"]!.GetValue<string>();
        var cursor = a.ReadPeerCursor(idB);
        var pullSeq = cursor.RemoteIncarnation == incB ? cursor.PullSeq : 0L;
        var pushSeq = cursor.RemoteIncarnation == incB ? cursor.PushSeq : 0L;

        while (true)
        {
            var page = b.PullPage(pullSeq);
            var rows = page["rows"]!.AsArray().OfType<JsonObject>()
                .Select(r => GroupSyncContract.ReadMutation(r["mutation"]!.AsObject())).ToArray();
            if (rows.Length > 0) a.MergeIncoming(rows);
            pullSeq = page["next"]!.GetValue<long>();
            if (!page["hasMore"]!.GetValue<bool>()) break;
        }

        while (true)
        {
            var page = a.PullPage(pushSeq);
            var rows = page["rows"]!.AsArray().OfType<JsonObject>()
                .Select(r => GroupSyncContract.ReadMutation(r["mutation"]!.AsObject())).ToArray();
            if (rows.Length > 0) b.MergeIncoming(rows);
            pushSeq = page["next"]!.GetValue<long>();
            if (!page["hasMore"]!.GetValue<bool>()) break;
        }

        a.SavePeerCursor(idB, incB, pullSeq, pushSeq);
    }

    static Dictionary<string, string?> DumpRegisters(MeshJournal journal)
    {
        var page = journal.PullPage(0);
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var row in page["rows"]!.AsArray().OfType<JsonObject>())
        {
            var m = GroupSyncContract.ReadMutation(row["mutation"]!.AsObject());
            result[m.Key] = m.Payload;
        }
        return result;
    }

    [Fact]
    public void ArtistChoiceAndResetRelayWithoutTheIntermediateDeviceHavingTheMusic()
    {
        const string key = "artist-cover:歌手";
        const string reference = "collection:shared/专辑/音乐.flac#02";
        var origin = new MeshJournal(new MemoryRows(), () => 1000);
        var relay = new MeshJournal(new MemoryRows(), () => 2000);
        var rows = new MemoryRows();
        var phone = new MeshJournal(rows, () => 3000);
        origin.EnsureInitialized("pc-a");
        relay.EnsureInitialized("pc-b");
        phone.EnsureInitialized("phone");
        var original = new ArtistCoverChoices(new MemoryRows());
        original.Migrate(new Dictionary<string, string> { ["歌手"] = "pc-track", ["private"] = "local" });
        var seeds = new Dictionary<string, GroupSeed>();
        original.Project(seeds, new Dictionary<string, string> { ["pc-track"] = reference, ["local"] = "device:pc-a/local:private" }, _ => null);
        Assert.Equal(key, Assert.Single(seeds).Key);
        origin.Capture(seeds);
        SyncPair(origin, relay);
        SyncPair(relay, phone);

        var covers = new ArtistCoverChoices(rows);
        var pending = phone.PendingApply();
        var choice = Assert.Single(pending);
        Assert.Equal(seeds[key].Payload, GroupUserData.Flatten(GroupUserData.Materialize(pending, 1))[key].Payload);
        covers.Apply(choice, _ => null);
        Assert.Equal("foreign:" + reference, covers.Read("歌手"));
        var actual = new Dictionary<string, GroupSeed>();
        covers.Project(actual, new Dictionary<string, string>(), _ => null);
        phone.Projected(actual, pending);
        var head = phone.Info()["head"]!.GetValue<long>();
        actual.Clear();
        Assert.True(covers.Project(actual, new Dictionary<string, string> { ["phone-track"] = reference },
            r => r == reference ? "phone-track" : null));
        Assert.Equal("phone-track", covers.Read("歌手"));
        phone.Capture(actual);
        phone.Capture(new Dictionary<string, GroupSeed>()); // A temporarily missing file is not a deletion.
        Assert.Equal(head, phone.Info()["head"]!.GetValue<long>());

        covers.Set("歌手", null);
        actual.Clear();
        covers.Project(actual, new Dictionary<string, string>(), _ => null);
        phone.Capture(actual);
        SyncPair(relay, phone);
        SyncPair(origin, relay);
        original.Apply(Assert.Single(origin.PendingApply()), _ => null);
        original.Migrate(new Dictionary<string, string> { ["歌手"] = "pc-track" });
        Assert.Null(original.Read("歌手"));
        Assert.Equal("local", original.Read("private"));
        Assert.Null(DumpRegisters(origin)[key]);
    }

    [Fact]
    public void FolderChoicesRespectCapabilityScopeReplayAndReset()
    {
        var pc = new MeshJournal(new MemoryRows(), () => 1000);
        var phone = new MeshJournal(new MemoryRows(), () => 2000);
        pc.EnsureInitialized("pc");
        phone.EnsureInitialized("phone");
        const string root = "folder-cover:collection:music/";
        const string key = root + "A/Live/";
        const string image = """{"image":"YWJj","track":""}""";
        const string song = """{"image":"ZGVm","track":"Disc/曲.mp3#02"}""";
        var choices = new Dictionary<string, GroupSeed> { [root] = new(image), [key] = new(song) };
        pc.Capture(choices);
        phone.Capture(new Dictionary<string, GroupSeed>());
        var page = pc.PullPage(0, includeFolderCovers: false);
        Assert.Empty(page["rows"]!.AsArray());
        Assert.Equal(2L, page["next"]!.GetValue<long>());
        SyncPair(phone, pc);
        phone.Projected(new Dictionary<string, GroupSeed>(), phone.PendingApply());
        phone.Capture(choices);
        Assert.Empty(phone.PullPage(2)["rows"]!.AsArray());
        Assert.Equal(song, DumpRegisters(phone)[key]);
        phone.Capture(new Dictionary<string, GroupSeed> { [key] = new(null) });
        SyncPair(phone, pc);
        Assert.Null(DumpRegisters(pc)[key]);
        Assert.Equal(image, DumpRegisters(pc)[root]);
        foreach (var bad in new[] { "C:/music/", "a/../", "/absolute/", "a\\b/", "no-slash" })
            Assert.False(GroupUserData.ValidFolderKey(root + bad));
        foreach (var bad in new[] { "../a.mp3", "C:/a.mp3", "/a.mp3" })
            Assert.Throws<GroupSyncException>(() => pc.MergeIncoming([new GroupMutation("mesh", 1, key,
                new(new(3000, 0), "phone", "inc", 5), song.Replace("Disc/曲.mp3#02", bad))]));
    }

    [Fact]
    public void LegacyPagesAdvancePastCoversAndRejectLocalPathsOnIngress()
    {
        var mesh = new MeshJournal(new MemoryRows(), () => 1000);
        mesh.EnsureInitialized("pc-a");
        mesh.Capture(new Dictionary<string, GroupSeed> { ["artist-cover:"] = new(null), ["offset:x"] = new("42") });
        var legacy = mesh.PullPage(0, 1, includeArtistCovers: false);
        Assert.Empty(legacy["rows"]!.AsArray());
        Assert.True(legacy["hasMore"]!.GetValue<bool>());
        Assert.Single(mesh.PullPage(legacy["next"]!.GetValue<long>(), includeArtistCovers: false)["rows"]!.AsArray());
        Assert.Equal(2, mesh.PullPage(0)["rows"]!.AsArray().Count);
        foreach (var path in new[] { "device:x/local:song", "collection:abc/../song", "collection:C:/music/song" })
        {
            var bad = new GroupMutation("mesh", 1, "artist-cover:abc", new(new(1, 0), "phone", "inc", 1),
                GroupUserData.Canonical(JsonValue.Create(path)));
            Assert.Throws<GroupSyncException>(() => mesh.MergeIncoming([bad]));
        }
    }

    [Fact]
    public void TriangleMeshConvergesWithoutLoopsAndPreservesTombstones()
    {
        long clock = 1000;
        var a = new MeshJournal(new MemoryRows(), () => clock += 10);
        var b = new MeshJournal(new MemoryRows(), () => clock += 10);
        var c = new MeshJournal(new MemoryRows(), () => clock += 10);
        a.EnsureInitialized("pc-a", "inc-a");
        b.EnsureInitialized("pc-b", "inc-b");
        c.EnsureInitialized("phone-c", "inc-c");

        var tagKey = GroupUserData.TupleKey("tag", "collection:col1/a.flac", "MOOD");
        a.Capture(new Dictionary<string, GroupSeed> { [tagKey] = new("\"SPORT\"", 500) });
        b.Capture(new Dictionary<string, GroupSeed> { ["offset:collection:col1/b.flac"] = new("120", 600) });

        // Triangle sync: A<->B, B<->C, C<->A
        SyncPair(a, b);
        SyncPair(b, c);
        SyncPair(c, a);

        var headA = a.Info()["head"]!.GetValue<long>();
        var headB = b.Info()["head"]!.GetValue<long>();
        var headC = c.Info()["head"]!.GetValue<long>();

        // Re-syncing around the cycle must produce zero new localSeq updates (no sync storm).
        SyncPair(a, b);
        SyncPair(b, c);
        SyncPair(c, a);
        Assert.Equal(headA, a.Info()["head"]!.GetValue<long>());
        Assert.Equal(headB, b.Info()["head"]!.GetValue<long>());
        Assert.Equal(headC, c.Info()["head"]!.GetValue<long>());
        Assert.Equal(DumpRegisters(a), DumpRegisters(b));
        Assert.Equal(DumpRegisters(a), DumpRegisters(c));

        // Deletion on A propagates through B to C and never resurrects.
        a.Projected(new Dictionary<string, GroupSeed> { [tagKey] = new("\"SPORT\"", 500) }, a.PendingApply());
        a.Capture(new Dictionary<string, GroupSeed>()); // explicit deletion of tagKey
        SyncPair(a, b);
        SyncPair(b, c);
        SyncPair(c, a);
        Assert.Null(DumpRegisters(c)[tagKey]);
        Assert.Null(DumpRegisters(b)[tagKey]);
    }

    [Fact]
    public void MigratesLegacyGroupRegistersWithoutFalsifyingTimestamps()
    {
        var rows = new MemoryRows();
        rows.Put("meta", "active", new JsonObject
        {
            ["groupId"] = "oldgroup1",
            ["incarnation"] = "inc-legacy",
            ["nextOrigin"] = 1,
            ["clockMs"] = 1234,
            ["clockCounter"] = 0,
            ["seeded"] = true,
        }.ToJsonString());
        var legacyMutation = new GroupMutation(
            "oldgroup1",
            1,
            "offset:collection:c1/song.flac",
            new GroupVersion(new GroupClock(1234, 0), "pc-a", "inc-legacy", 1),
            "42");
        rows.Put("register:oldgroup1", legacyMutation.Key, GroupSyncContract.WriteMutation(legacyMutation).ToJsonString(), 1);
        rows.Put("projection:oldgroup1", legacyMutation.Key, new JsonObject { ["payload"] = "42" }.ToJsonString());

        var mesh = new MeshJournal(rows, () => 9999);
        mesh.EnsureInitialized("pc-a");
        var page = mesh.PullPage(0);
        var item = Assert.Single(page["rows"]!.AsArray().OfType<JsonObject>());
        var mutation = GroupSyncContract.ReadMutation(item["mutation"]!.AsObject());
        Assert.Equal(MeshJournal.MeshGroupId, mutation.GroupId);
        Assert.Equal(1234L, mutation.Version.Clock.PhysicalMs);
        Assert.Equal("42", mutation.Payload);
    }

    [Fact]
    public void ReinstalledPeerWithNewIncarnationReceivesFullStateAutomatically()
    {
        long clock = 2000;
        var a = new MeshJournal(new MemoryRows(), () => clock += 10);
        var b = new MeshJournal(new MemoryRows(), () => clock += 10);
        a.EnsureInitialized("pc-a", "inc-a");
        b.EnsureInitialized("pc-b", "inc-b1");

        a.Capture(new Dictionary<string, GroupSeed> { ["offset:collection:c1/x.flac"] = new("77", 1000) });
        SyncPair(a, b);
        Assert.Equal("77", DumpRegisters(b)["offset:collection:c1/x.flac"]);

        // Simulate PC-B wiped and reinstalled with a new incarnation.
        var bReinstalled = new MeshJournal(new MemoryRows(), () => clock += 10);
        bReinstalled.EnsureInitialized("pc-b", "inc-b2");
        SyncPair(a, bReinstalled);
        Assert.Equal("77", DumpRegisters(bReinstalled)["offset:collection:c1/x.flac"]);
    }
}
