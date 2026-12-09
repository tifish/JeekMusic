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
