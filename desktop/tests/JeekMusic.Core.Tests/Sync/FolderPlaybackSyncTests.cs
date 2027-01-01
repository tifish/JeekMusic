using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;

namespace JeekMusic.Core.Tests.Sync;

public sealed class FolderPlaybackSyncTests
{
    sealed class MemoryRows : IGroupRows
    {
        readonly Dictionary<(string Kind, string Key), GroupRow> _rows = new();
        public string? Read(string kind, string key) => _rows.TryGetValue((kind, key), out var r) ? r.Value : null;
        public void Put(string kind, string key, string value, long cursor = 0) => _rows[(kind, key)] = new(key, value, cursor);
        public void Delete(string kind, string key) => _rows.Remove((kind, key));
        public void DeleteThrough(string kind, long cursor)
        {
            foreach (var k in _rows.Where(p => p.Key.Kind == kind && p.Value.Cursor <= cursor).Select(p => p.Key).ToArray())
                _rows.Remove(k);
        }
        public void DeletePrefixThrough(string prefix, long cursor)
        {
            foreach (var k in _rows.Where(p => p.Key.Kind.StartsWith(prefix, StringComparison.Ordinal) && p.Value.Cursor <= cursor).Select(p => p.Key).ToArray())
                _rows.Remove(k);
        }
        public IReadOnlyList<GroupRow> Page(string kind, long after, long through, int limit = 200) =>
            _rows.Where(p => p.Key.Kind == kind && p.Value.Cursor > after && p.Value.Cursor <= through)
                .Select(p => p.Value).OrderBy(r => r.Cursor).ThenBy(r => r.Key, StringComparer.Ordinal).Take(limit).ToArray();
        public IReadOnlyList<GroupRow> Scan(string kind, string afterKey = "", int limit = 200) =>
            _rows.Where(p => p.Key.Kind == kind && string.CompareOrdinal(p.Key.Key, afterKey) > 0)
                .Select(p => p.Value).OrderBy(r => r.Key, StringComparer.Ordinal).Take(limit).ToArray();
        public long Count(string kind) => _rows.Count(p => p.Key.Kind == kind);
    }

    static void SyncPair(MeshJournal a, MeshJournal b)
    {
        void PushPull(MeshJournal local, MeshJournal remote)
        {
            var page = remote.PullPage(0);
            var incoming = page["rows"]!.AsArray().OfType<JsonObject>()
                .Select(r => GroupSyncContract.ReadMutation(r["mutation"]!.AsObject())).ToArray();
            if (incoming.Length > 0) local.MergeIncoming(incoming);
        }
        PushPull(a, b);
        PushPull(b, a);
    }

    [Fact]
    public void KeyAndPayloadContractValidationAndCrossPlatformFormat()
    {
        var cid = MeshFolderCatalog.CollectionIdForName("Music");
        var rootKey = GroupUserData.FolderPlaybackPrefix + $"collection:{cid}/";
        var subKey = GroupUserData.FolderPlaybackPrefix + $"collection:{cid}/Rock/Live/";

        Assert.True(GroupUserData.IsFolderPlayback(rootKey));
        Assert.True(GroupUserData.ValidFolderPlaybackKey(rootKey));
        Assert.True(GroupUserData.ValidFolderPlaybackKey(subKey));
        Assert.Equal((cid, ""), GroupUserData.TryParseFolderPlaybackKey(rootKey));
        Assert.Equal((cid, "Rock/Live/"), GroupUserData.TryParseFolderPlaybackKey(subKey));

        Assert.False(GroupUserData.ValidFolderPlaybackKey(GroupUserData.FolderPlaybackPrefix + $"collection:{cid}")); // missing trailing slash
        Assert.False(GroupUserData.ValidFolderPlaybackKey(GroupUserData.FolderPlaybackPrefix + $"collection:{cid}/../evil/"));
        Assert.False(GroupUserData.ValidFolderPlaybackKey(GroupUserData.FolderPlaybackPrefix + "root:abc/"));

        Assert.True(GroupUserData.KeyReferencesCollection(rootKey, cid));
        Assert.True(GroupUserData.KeyReferencesCollection(subKey, cid));
        Assert.False(GroupUserData.KeyReferencesCollection(subKey, "fn_000000000000000000000000"));
        Assert.False(GroupUserData.DeletesWhenMissing(rootKey));

        var payload = GroupUserData.FormatFolderPlaybackPayload("Sub/disc.flac#02", 42_500);
        Assert.Equal("""{"position_ms":42500,"track":"Sub/disc.flac#02"}""", payload);
        Assert.Equal(("Sub/disc.flac#02", 42_500L), GroupUserData.TryParseFolderPlaybackPayload(payload));

        var validMutation = new GroupMutation("mesh", 1, rootKey, new(new(1_000, 0), "dev-a", "inc-a", 1), payload);
        _ = GroupUserData.Materialize([validMutation], 1_000);

        // Reject path traversal & negative position & empty track
        var badTrack = new GroupMutation("mesh", 1, rootKey, new(new(1_000, 0), "dev-a", "inc-a", 2), """{"position_ms":100,"track":"../a.mp3"}""");
        Assert.Throws<GroupSyncException>(() => GroupUserData.Materialize([badTrack], 1_000));

        var badPos = new GroupMutation("mesh", 1, rootKey, new(new(1_000, 0), "dev-a", "inc-a", 3), """{"position_ms":-1,"track":"a.mp3"}""");
        Assert.Throws<GroupSyncException>(() => GroupUserData.Materialize([badPos], 1_000));

        var emptyTrack = new GroupMutation("mesh", 1, rootKey, new(new(1_000, 0), "dev-a", "inc-a", 4), """{"position_ms":10,"track":""}""");
        Assert.Throws<GroupSyncException>(() => GroupUserData.Materialize([emptyTrack], 1_000));
    }

    [Fact]
    public void MeshJournalLwwUsesTrueEditedTimestampEvenWhenOfflineEditIsCapturedLater()
    {
        var clockA = 10_000L;
        var clockB = 10_000L;
        var journalA = new MeshJournal(new MemoryRows(), () => clockA);
        var journalB = new MeshJournal(new MemoryRows(), () => clockB);
        journalA.EnsureInitialized("device-a");
        journalB.EnsureInitialized("device-b");
        // Both already seeded beforehand
        journalA.Capture(new Dictionary<string, GroupSeed>());
        journalB.Capture(new Dictionary<string, GroupSeed>());

        var key = GroupUserData.FolderPlaybackPrefix + "collection:fn_111111111111111111111111/";
        var pA = GroupUserData.FormatFolderPlaybackPayload("song1.mp3", 30_000);
        var pB = GroupUserData.FormatFolderPlaybackPayload("song2.mp3", 90_000);

        // Device B edits at T=20_000 and captures at T=20_000
        clockB = 20_000;
        journalB.Capture(new Dictionary<string, GroupSeed> { [key] = new(pB, 20_000) });

        // Device A edited earlier offline at T=15_000, but only reconnects and captures at T=50_000!
        clockA = 50_000;
        journalA.Capture(new Dictionary<string, GroupSeed> { [key] = new(pA, 15_000) });

        SyncPair(journalA, journalB);

        // Device B's edit at T=20_000 MUST win over Device A's earlier T=15_000 edit!
        var pendingA = journalA.PendingApply();
        Assert.Single(pendingA);
        Assert.Equal(pB, pendingA[0].Payload);
        Assert.Equal(20_000, pendingA[0].Version.Clock.PhysicalMs);
        Assert.Empty(journalB.PendingApply());

        // Now Device A edits later at T=60_000 -> Device A wins
        journalA.Projected(new Dictionary<string, GroupSeed> { [key] = new(pB, 20_000) }, pendingA);
        var pA2 = GroupUserData.FormatFolderPlaybackPayload("song3.mp3", 12_000);
        clockA = 60_000;
        journalA.Capture(new Dictionary<string, GroupSeed> { [key] = new(pA2, 60_000) });
        SyncPair(journalA, journalB);

        var pendingB = journalB.PendingApply();
        Assert.Single(pendingB);
        Assert.Equal(pA2, pendingB[0].Payload);
        Assert.Equal(60_000, pendingB[0].Version.Clock.PhysicalMs);
    }

    [Fact]
    public void ForgetCollectionProjectionAndReapplyAndLegacyPullFilter()
    {
        var rows = new MemoryRows();
        var journal = new MeshJournal(rows, () => 10_000);
        journal.EnsureInitialized("device-a");

        var cid = MeshFolderCatalog.CollectionIdForName("Jazz");
        var key = GroupUserData.FolderPlaybackPrefix + $"collection:{cid}/";
        var payload = GroupUserData.FormatFolderPlaybackPayload("01.flac", 15_000);
        journal.Capture(new Dictionary<string, GroupSeed>
        {
            [key] = new(payload, 10_000),
            ["navigation"] = new("[]", 10_000),
        });

        // Legacy peer without folderPlaybackProtocol=1 must not receive folder-playback rows
        var legacyPage = journal.PullPage(0, includeFolderPlayback: false);
        var legacyKeys = legacyPage["rows"]!.AsArray().OfType<JsonObject>()
            .Select(r => r["mutation"]!["key"]!.GetValue<string>()).ToArray();
        Assert.DoesNotContain(key, legacyKeys);
        Assert.Contains("navigation", legacyKeys);

        // Modern peer receives folder-playback rows
        var modernPage = journal.PullPage(0, includeFolderPlayback: true);
        var modernKeys = modernPage["rows"]!.AsArray().OfType<JsonObject>()
            .Select(r => r["mutation"]!["key"]!.GetValue<string>()).ToArray();
        Assert.Contains(key, modernKeys);

        // Disabling folder sync drops local projection without writing tombstone to register
        Assert.Equal(1, journal.ForgetCollectionProjection(cid));
        Assert.NotNull(rows.Read("register:mesh", key));
        Assert.Null(rows.Read("projection:mesh", key));

        // Re-enabling re-enqueues existing register into apply queue
        Assert.Equal(1, journal.ReapplyCollectionFolderPlayback(cid));
        var pending = journal.PendingApply();
        Assert.Single(pending);
        Assert.Equal(key, pending[0].Key);
        Assert.Equal(payload, pending[0].Payload);
    }
}
