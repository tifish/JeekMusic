using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;
using JeekMusic.Sync;

namespace JeekMusic.App.Tests;

public sealed class WindowsReplicaTests
{
    [Fact] public async Task PreparedRenameWithALaterEditBecomesARetainedConflictInsteadOfBlockingEveryRetry()
    {
        var directory=Path.Combine(Path.GetTempPath(),"jeek-replica-prepared-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        var root=Path.Combine(directory,"music");Directory.CreateDirectory(root);File.WriteAllText(Path.Combine(root,"a.lrc"),"old");
        try
        {
            using var store=new LanFileSyncStore(Path.Combine(directory,"private"));
            var scope=store.Open("coordinator","owner","root",Guid.NewGuid().ToString("N"),[""])["scope"]!.GetValue<string>();
            var old=FileMetadata.Token(FileMetadata.Observe(root,"a.lrc"));var op=Guid.NewGuid().ToString("N");var stamp=FileMetadata.Version(3,1_790_000_000_000_000_000);
            store.Begin(scope,new() { ["path"]="a.lrc",["operation"]=op,["stamp"]=stamp,["expectedStamp"]=old,["expectedVersion"]=old,["baselineVersion"]="",["resolve"]=true,["size"]=3L,["modifiedNs"]=1_790_000_000_000_000_000L,["deviceId"]="pc" });
            await store.Chunk(scope,new() { ["operation"]=op,["offset"]=0L,["data"]=Convert.ToBase64String("new"u8) },default);
            await Assert.ThrowsAsync<IOException>(()=>store.Finish(scope,root,op,default,a=> { a();throw new IOException("simulate process loss after rename"); }));
            Assert.Equal("prepared",store.UploadStatus(scope,op)["state"]!.GetValue<string>());
            File.WriteAllText(Path.Combine(root,"a.lrc"),"later user edit");
            await Assert.ThrowsAsync<LanFileConflict>(()=>store.Finish(scope,root,op,default,a=>a()));
            Assert.Equal("conflict",store.UploadStatus(scope,op)["state"]!.GetValue<string>());
            Assert.True(store.Abort(scope,op)["aborted"]!.GetValue<bool>());
            Assert.Equal("later user edit",File.ReadAllText(Path.Combine(root,"a.lrc")));
            Assert.Equal("old",File.ReadAllText(Path.Combine(root,".jeek-sync-"+op+".bak")));
            Assert.Single(store.Backups()["backups"]!.AsArray());
        }
        finally { Directory.Delete(directory,true); }
    }
    [Fact] public void ClientCheckpointsSurviveReopenAndPagesNeverCrossMappingKinds()
    {
        var directory=Path.Combine(Path.GetTempPath(),"jeek-replicas-"+Guid.NewGuid().ToString("N"));
        try
        {
            using(var store=new WindowsReplicaStore(directory))
            {
                for(int i=0;i<205;i++)store.Put("pending:a",i.ToString("D4"),new() { ["operation"]=i,["state"]="landed" });
                store.Put("pending:b","0000",new() { ["state"]="created" });
                var first=store.Page("pending:a");Assert.Equal(200,first.Count);Assert.Equal(5,store.Page("pending:a",first[^1].Key).Count);
            }
            using(var store=new WindowsReplicaStore(directory))
            {
                Assert.Equal(205,store.Count("pending:a"));Assert.Equal("landed",store.Read("pending:a","0000")!["state"]!.GetValue<string>());
                store.Clear("pending:a");Assert.Equal(0,store.Count("pending:a"));Assert.Equal(1,store.Count("pending:b"));
            }
        }
        finally { Directory.Delete(directory,true); }
    }
    [Fact] public async Task AConfirmedLandingRetainsItsHistoricalVersionAfterAnotherLocalEdit()
    {
        var directory=Path.Combine(Path.GetTempPath(),"jeek-replica-landing-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        var root=Path.Combine(directory,"music");Directory.CreateDirectory(root);
        try
        {
            using var store=new LanFileSyncStore(Path.Combine(directory,"private"));
            var scope=store.Open("coordinator","owner","root",Guid.NewGuid().ToString("N"),[""])["scope"]!.GetValue<string>();
            var op=Guid.NewGuid().ToString("N");var stamp=FileMetadata.Version(3,1_790_000_000_000_000_000);
            store.Begin(scope,new() { ["path"]="a.lrc",["operation"]=op,["stamp"]=stamp,["expectedStamp"]=null,["expectedVersion"]=null,["baselineVersion"]="",["size"]=3L,["modifiedNs"]=1_790_000_000_000_000_000L,["deviceId"]="pc" });
            await store.Chunk(scope,new() { ["operation"]=op,["offset"]=0L,["data"]=Convert.ToBase64String("old"u8) },default);
            var landed=await store.Finish(scope,root,op,default,a=>a());
            File.WriteAllText(Path.Combine(root,"a.lrc"),"new user edit");
            var evidence=new JsonObject { ["operation"]=Guid.NewGuid().ToString("N"),["baselineVersion"]="",["remoteVersion"]=landed["resultVersion"]!.DeepClone(),["localVersion"]=stamp,["stamp"]=stamp,["mutationOperation"]=op };
            var first=store.ConfirmReplicaBaseline(scope,"a.lrc",evidence);
            Assert.Equal(first.ToJsonString(),store.ConfirmReplicaBaseline(scope,"a.lrc",evidence).ToJsonString());
            Assert.Equal("new user edit",File.ReadAllText(Path.Combine(root,"a.lrc")));
            Assert.Equal(stamp,store.BaselineRow(scope,"a.lrc")["remoteVersion"]!.GetValue<string>());
            Assert.Throws<LanFileDeferred>(()=>store.ConfirmReplicaBaseline(scope,"a.lrc",new() { ["operation"]=Guid.NewGuid().ToString("N"),["baselineVersion"]="",["remoteVersion"]=stamp,["localVersion"]=stamp }));
        }
        finally { Directory.Delete(directory,true); }
    }

    [Fact] public void SyncErrorClassificationSeparatesControlCancellationFromWatchdogTimeout()
    {
        Assert.Equal("cancelled", WindowsReplicaService.ClassifySyncError(new OperationCanceledException(), controlCancelled: true));
        Assert.Equal("sync_timeout", WindowsReplicaService.ClassifySyncError(new OperationCanceledException(), controlCancelled: false));
        Assert.Equal("file_unavailable", WindowsReplicaService.ClassifySyncError(new IOException("timeout"), controlCancelled: false));
        Assert.Equal("unconfirmed_files", WindowsReplicaService.ClassifySyncError(new LanFileDeferred("unconfirmed_files"), controlCancelled: false));
    }

    [Fact] public void RetryBackoffResetsAfterForwardProgressOnTransientErrors()
    {
        var (failures, delay) = WindowsReplicaService.ComputeRetryBackoff(previousFailures: 5, madeProgress: true, code: "sync_timeout");
        Assert.Equal(0, failures);
        Assert.Equal(5_000L, delay);

        var (ioFailures, ioDelay) = WindowsReplicaService.ComputeRetryBackoff(previousFailures: 5, madeProgress: true, code: "file_unavailable");
        Assert.Equal(0, ioFailures);
        Assert.Equal(5_000L, ioDelay);

        var (stalledFailures, stalledDelay) = WindowsReplicaService.ComputeRetryBackoff(previousFailures: 4, madeProgress: false, code: "file_unavailable");
        Assert.Equal(5, stalledFailures);
        Assert.Equal(900_000L, stalledDelay);

        var (conflictFailures, _) = WindowsReplicaService.ComputeRetryBackoff(previousFailures: 2, madeProgress: true, code: "unconfirmed_files");
        Assert.Equal(3, conflictFailures);
    }

    [Fact] public void ReconcilePriorityPlacesPendingCheckpointsAndChosenConflictsFirst()
    {
        var pending = new HashSet<string>(StringComparer.Ordinal) { "z-pending.mp3" };
        var chosen = new HashSet<string>(StringComparer.Ordinal) { "m-conflict.mp3" };
        var ordered = new[] { "a-normal.mp3", "m-conflict.mp3", "z-pending.mp3", "b-normal.mp3" }
            .OrderBy(p => WindowsReplicaService.ReconcilePriority(p, pending, chosen))
            .ThenBy(p => p, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["z-pending.mp3", "m-conflict.mp3", "a-normal.mp3", "b-normal.mp3"], ordered);
    }

    [Fact] public void ReplicaStorePutBatchAndListAllPersistAtomicallyAndMaintainQuota()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jeek-replicas-batch-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var store = new WindowsReplicaStore(directory))
            {
                var initial = Enumerable.Range(0, 120)
                    .Select(i => ("conflict:m1", $"track-{i:D3}.flac", new JsonObject { ["id"] = i.ToString("D64"), ["choice"] = null }))
                    .ToList();
                store.PutBatch(initial);
                Assert.Equal(120, store.Count("conflict:m1"));
                var all = store.ListAll("conflict:m1");
                Assert.Equal(120, all.Count);
                Assert.Equal("track-000.flac", all[0].Key);
                Assert.Equal("track-119.flac", all[^1].Key);

                // Overwriting existing rows updates values without inflating row count.
                var updates = all.Take(10)
                    .Select(r => ("conflict:m1", r.Key, new JsonObject { ["id"] = r.Value["id"]!.GetValue<string>(), ["choice"] = "local-root" }))
                    .ToList();
                store.PutBatch(updates);
                Assert.Equal(120, store.Count("conflict:m1"));
                Assert.Equal("local-root", store.Read("conflict:m1", "track-000.flac")!["choice"]!.GetValue<string>());
            }
            using (var reopened = new WindowsReplicaStore(directory))
            {
                Assert.Equal(120, reopened.Count("conflict:m1"));
                Assert.Equal("local-root", reopened.Read("conflict:m1", "track-009.flac")!["choice"]!.GetValue<string>());
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact] public void LanFileSyncStoreChooseAllConflictsRespectsFirstChoiceAndSkipsStaleFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jeek-lan-batch-conflict-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(directory, "music");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "a.flac"), "pc-version-a");
            File.WriteAllText(Path.Combine(root, "b.flac"), "pc-version-b");
            File.WriteAllText(Path.Combine(root, "c.flac"), "pc-version-c");

            using var store = new LanFileSyncStore(Path.Combine(directory, "private"));
            var mapping = Guid.NewGuid().ToString("N");
            var scope = store.Open("phone-1", "owner", "root-1", mapping, [""])["scope"]!.GetValue<string>();

            static string ConflictHash(string mappingId, string scopeId, string path, string localVer, string remoteVer)
            {
                var payload = string.Join("\n", mappingId, scopeId, path, "", localVer, remoteVer);
                return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload)));
            }

            string Report(string path)
            {
                var remoteVer = FileMetadata.Token(FileMetadata.Observe(root, path))!;
                var parts = remoteVer.Split(':');
                var localVer = $"m2:{long.Parse(parts[1]) + 10}:{parts[2]}";
                var id = ConflictHash(mapping, scope, path, localVer, remoteVer);
                store.ReportConflict(scope, root, new JsonObject
                {
                    ["id"] = id,
                    ["path"] = path,
                    ["localVersion"] = localVer,
                    ["remoteVersion"] = remoteVer,
                    ["baselineVersion"] = "",
                    ["reason"] = "same_time_different_size",
                });
                return id;
            }

            var idA = Report("a.flac");
            var idB = Report("b.flac");
            _ = Report("c.flac");

            // Pre-choose a.flac as local (phone), and modify c.flac on PC so it becomes stale.
            store.ChooseConflict(scope, root, idA, "local");
            File.WriteAllText(Path.Combine(root, "c.flac"), "pc-version-c-modified-later");

            var batchResult = store.ChooseAllConflicts("remote", _ => (true, root));
            Assert.Equal("remote", batchResult["choice"]!.GetValue<string>());
            Assert.Equal(1, batchResult["chosen"]!.GetValue<int>());
            Assert.Equal(0, batchResult["alreadyChosen"]!.GetValue<int>());
            Assert.Equal(1, batchResult["skipped"]!.GetValue<int>());
            Assert.Equal(1, batchResult["stale"]!.GetValue<int>());
            Assert.Equal(3, batchResult["total"]!.GetValue<int>());

            var page = store.ConflictPage();
            var rows = page["rows"]!.AsArray().OfType<JsonObject>().ToDictionary(r => r["path"]!.GetValue<string>());
            Assert.Equal("local", rows["a.flac"]["choice"]!.GetValue<string>());
            Assert.Equal("remote", rows["b.flac"]["choice"]!.GetValue<string>());
            Assert.Null(rows["c.flac"]["choice"]);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact] public void SingleConflictChoicePropagatesToPeerWithSwappedVersionsAndDefersWhilePeerSyncs()
    {
        var dirA = Path.Combine(Path.GetTempPath(), "jeek-replica-prop-a-" + Guid.NewGuid().ToString("N"));
        var dirB = Path.Combine(Path.GetTempPath(), "jeek-replica-prop-b-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string rootA = "66e9364f93a1495db1f3a21ddd95a77f";
            const string rootB = "e8b0d6096b50429999367db020f27b1b";
            const string verA = "m2:372174123:1511422804000000000";
            const string verB = "m2:372522766:1511422804000000000";
            const string path = "Album/Track 01.flac";

            using var storeA = new WindowsReplicaStore(dirA);
            using var storeB = new WindowsReplicaStore(dirB);
            storeA.Put("mapping", "mapA", new JsonObject { ["mappingId"] = "mapA", ["localRootId"] = rootA, ["rootId"] = rootB, ["state"] = "reconciling", ["paused"] = false });
            storeB.Put("mapping", "mapB", new JsonObject { ["mappingId"] = "mapB", ["localRootId"] = rootB, ["rootId"] = rootA, ["state"] = "waiting", ["paused"] = false, ["lastError"] = "unconfirmed_files", ["failures"] = 10, ["retryAt"] = 9_999_999_999_999L });

            // Peer A chooses Peer B's version (rootB) locally.
            storeA.Put("conflict:mapA", path, new JsonObject
            {
                ["id"] = new string('a', 64),
                ["path"] = path,
                ["localReplicaId"] = rootA,
                ["remoteReplicaId"] = rootB,
                ["localVersion"] = verA,
                ["remoteVersion"] = verB,
                ["choice"] = rootB,
                ["choiceSource"] = "local",
                ["chosenAt"] = 1_797_947_400_000L,
            });
            // Peer B has the mirrored unchosen conflict (local=rootB/verB, remote=rootA/verA).
            storeB.Put("conflict:mapB", path, new JsonObject
            {
                ["id"] = new string('b', 64),
                ["path"] = path,
                ["localReplicaId"] = rootB,
                ["remoteReplicaId"] = rootA,
                ["localVersion"] = verB,
                ["remoteVersion"] = verA,
                ["choice"] = null,
            });

            Assert.Equal(1, WindowsReplicaService.CountUnresolvedConflicts(storeB, "mapB"));

            var outgoing = WindowsReplicaService.BuildOutgoingConflictChoices(storeA, "mapA", 0, 100, out var hasMore);
            Assert.False(hasMore);
            var payload = new JsonArray(outgoing.Select(x => (JsonNode)x.DeepClone()).ToArray());

            var (applied, staged, allChosen) = WindowsReplicaService.ApplyIncomingConflictChoices(
                storeB, "mapB", "device-a", payload, peerActive: true, nowMsOverride: 1_797_947_401_000L);
            Assert.Equal(1, applied);
            Assert.Equal(0, staged);
            Assert.True(allChosen);
            Assert.Equal(0, WindowsReplicaService.CountUnresolvedConflicts(storeB, "mapB"));

            var rowB = storeB.Read("conflict:mapB", path)!;
            Assert.Equal(rootB, rowB["choice"]!.GetValue<string>());
            Assert.Equal("peer", rowB["choiceSource"]!.GetValue<string>());
            Assert.Equal("device-a", rowB["chosenByDeviceId"]!.GetValue<string>());

            var mapB = storeB.Read("mapping", "mapB")!;
            Assert.Equal("peer_resolving_conflict", mapB["lastError"]!.GetValue<string>());
            Assert.Equal(0, mapB["failures"]!.GetValue<long>());
            Assert.Equal(1_797_947_431_000L, mapB["retryAt"]!.GetValue<long>());

            // Peer-resolving backoff stays short (30s) rather than escalating to 15 min.
            var (peerFailures, peerDelay) = WindowsReplicaService.ComputeRetryBackoff(previousFailures: 8, madeProgress: false, code: "peer_resolving_conflict");
            Assert.Equal(0, peerFailures);
            Assert.Equal(30_000L, peerDelay);
        }
        finally
        {
            Directory.Delete(dirA, true);
            Directory.Delete(dirB, true);
        }
    }

    [Fact] public void BatchConflictChoicesPaginateRespectFirstChoiceSkipStaleSupportDeletionAndStageUnscanned()
    {
        var dirA = Path.Combine(Path.GetTempPath(), "jeek-replica-batch-a-" + Guid.NewGuid().ToString("N"));
        var dirB = Path.Combine(Path.GetTempPath(), "jeek-replica-batch-b-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string rootA = "11111111111111111111111111111111";
            const string rootB = "22222222222222222222222222222222";

            using var storeA = new WindowsReplicaStore(dirA);
            using var storeB = new WindowsReplicaStore(dirB);
            storeA.Put("mapping", "mapA", new JsonObject { ["mappingId"] = "mapA", ["localRootId"] = rootA, ["rootId"] = rootB, ["state"] = "waiting", ["paused"] = false });
            storeB.Put("mapping", "mapB", new JsonObject { ["mappingId"] = "mapB", ["localRootId"] = rootB, ["rootId"] = rootA, ["state"] = "waiting", ["paused"] = false, ["lastError"] = "unconfirmed_files", ["failures"] = 6, ["retryAt"] = 9_999_999_999_999L });

            var batchA = new List<(string, string, JsonObject)>();
            var batchB = new List<(string, string, JsonObject)>();
            for (int i = 0; i < 60; i++)
            {
                var path = $"Album/Track-{i:D3}.flac";
                var verA = $"m2:{1000 + i}:1700000000000000000";
                var verB = $"m2:{2000 + i}:1700000000000000000";
                batchA.Add(("conflict:mapA", path, new JsonObject
                {
                    ["id"] = i.ToString("D64"),
                    ["path"] = path,
                    ["localReplicaId"] = rootA,
                    ["remoteReplicaId"] = rootB,
                    ["localVersion"] = verA,
                    ["remoteVersion"] = verB,
                    ["choice"] = rootB,
                    ["choiceSource"] = "local",
                }));
                if (i < 55)
                {
                    // Track-000 already chose opposite locally on B; Track-001 has a stale version on B.
                    batchB.Add(("conflict:mapB", path, new JsonObject
                    {
                        ["id"] = (i + 1000).ToString("D64"),
                        ["path"] = path,
                        ["localReplicaId"] = rootB,
                        ["remoteReplicaId"] = rootA,
                        ["localVersion"] = i == 1 ? "m2:9999:1700000000000000000" : verB,
                        ["remoteVersion"] = verA,
                        ["choice"] = i == 0 ? rootA : null,
                        ["choiceSource"] = i == 0 ? "local" : null,
                    }));
                }
            }
            // Add a deletion conflict (localVersion=null on A, choosing deletion rootA).
            batchA.Add(("conflict:mapA", "Album/Deleted.flac", new JsonObject
            {
                ["id"] = new string('d', 64),
                ["path"] = "Album/Deleted.flac",
                ["localReplicaId"] = rootA,
                ["remoteReplicaId"] = rootB,
                ["localVersion"] = null,
                ["remoteVersion"] = "m2:5555:1700000000000000000",
                ["choice"] = rootA,
                ["choiceSource"] = "local",
            }));
            batchB.Add(("conflict:mapB", "Album/Deleted.flac", new JsonObject
            {
                ["id"] = new string('e', 64),
                ["path"] = "Album/Deleted.flac",
                ["localReplicaId"] = rootB,
                ["remoteReplicaId"] = rootA,
                ["localVersion"] = "m2:5555:1700000000000000000",
                ["remoteVersion"] = null,
                ["choice"] = null,
            }));

            storeA.PutBatch(batchA);
            storeB.PutBatch(batchB);

            // Paginate outgoing choices in pages of 25 and apply to B when peer A is NOT active.
            int offset = 0, totalApplied = 0, totalStaged = 0;
            while (true)
            {
                var page = WindowsReplicaService.BuildOutgoingConflictChoices(storeA, "mapA", offset, 25, out var hasMore);
                var arr = new JsonArray(page.Select(x => (JsonNode)x.DeepClone()).ToArray());
                var (applied, staged, _) = WindowsReplicaService.ApplyIncomingConflictChoices(storeB, "mapB", "device-a", arr, peerActive: false);
                totalApplied += applied;
                totalStaged += staged;
                offset += page.Count;
                if (!hasMore) break;
            }

            Assert.Equal(61, offset);
            // 55 - 2 (already chosen + stale) + 1 (deletion) = 54 applied; 5 unscanned (55..59) staged.
            Assert.Equal(54, totalApplied);
            Assert.Equal(5, totalStaged);
            // Track-000 preserved its original opposite choice (rootA).
            Assert.Equal(rootA, storeB.Read("conflict:mapB", "Album/Track-000.flac")!["choice"]!.GetValue<string>());
            // Track-001 stayed unchosen because its localVersion did not match.
            Assert.Null(storeB.Read("conflict:mapB", "Album/Track-001.flac")!["choice"]);
            // Track-002 adopted rootB from peer.
            Assert.Equal(rootB, storeB.Read("conflict:mapB", "Album/Track-002.flac")!["choice"]!.GetValue<string>());
            // Deletion conflict adopted rootA (delete local on B).
            Assert.Equal(rootA, storeB.Read("conflict:mapB", "Album/Deleted.flac")!["choice"]!.GetValue<string>());
            // Since peer A was not active, B cleared backoff so B can execute the choices immediately.
            var mapB = storeB.Read("mapping", "mapB")!;
            Assert.Equal(0, mapB["failures"]!.GetValue<long>());
            Assert.Equal(0, mapB["retryAt"]!.GetValue<long>());
            Assert.Equal("", mapB["lastError"]!.GetValue<string>());

            // Unscanned Track-055 was staged in peer_choice and is consumed only on exact version match.
            Assert.Null(WindowsReplicaService.ConsumeMatchingPeerChoice(storeB, "mapB", "Album/Track-055.flac", JsonValue.Create("m2:wrong:1"), JsonValue.Create("m2:1055:1700000000000000000")));
            var consumed = WindowsReplicaService.ConsumeMatchingPeerChoice(storeB, "mapB", "Album/Track-055.flac", JsonValue.Create("m2:2055:1700000000000000000"), JsonValue.Create("m2:1055:1700000000000000000"));
            Assert.NotNull(consumed);
            Assert.Equal(rootB, consumed!["choice"]!.GetValue<string>());
            Assert.Null(WindowsReplicaService.ConsumeMatchingPeerChoice(storeB, "mapB", "Album/Track-055.flac", JsonValue.Create("m2:2055:1700000000000000000"), JsonValue.Create("m2:1055:1700000000000000000")));
        }
        finally
        {
            Directory.Delete(dirA, true);
            Directory.Delete(dirB, true);
        }
    }

    [Fact] public void ClearConvergedConflictRemovesConflictImmediatelyAndTriggersSyncOnLastClear()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jeek-replica-clear-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new WindowsReplicaStore(dir);
            store.Put("mapping", "map1", new JsonObject
            {
                ["mappingId"] = "map1",
                ["localRootId"] = "rootLocal",
                ["rootId"] = "rootRemote",
                ["state"] = "waiting",
                ["paused"] = false,
                ["lastError"] = "peer_resolving_conflict",
                ["failures"] = 4,
                ["retryAt"] = 9_999_999_999_999L,
            });
            store.Put("conflict:map1", "a.flac", new JsonObject { ["id"] = new string('1', 64), ["path"] = "a.flac", ["choice"] = "rootLocal", ["choiceSource"] = "peer" });
            store.Put("conflict:map1", "b.flac", new JsonObject { ["id"] = new string('2', 64), ["path"] = "b.flac", ["choice"] = "rootLocal", ["choiceSource"] = "peer" });
            store.Put("peer_choice:map1", "a.flac", new JsonObject { ["path"] = "a.flac", ["choice"] = "rootLocal" });

            var first = WindowsReplicaService.ClearConvergedConflictForMapping(store, "map1", "a.flac");
            Assert.Equal(1, first.Cleared);
            Assert.False(first.TriggerSync);
            Assert.Equal(1, store.Count("conflict:map1"));
            Assert.Null(store.Read("peer_choice:map1", "a.flac"));

            // Repeated clear on already-cleared path is idempotent no-op.
            var duplicate = WindowsReplicaService.ClearConvergedConflictForMapping(store, "map1", "a.flac");
            Assert.Equal(0, duplicate.Cleared);
            Assert.False(duplicate.TriggerSync);

            // Clearing the final conflict resets backoff/error and requests a cursor-commit sync.
            var last = WindowsReplicaService.ClearConvergedConflictForMapping(store, "map1", "b.flac");
            Assert.Equal(1, last.Cleared);
            Assert.True(last.TriggerSync);
            Assert.Equal(0, store.Count("conflict:map1"));
            var map = store.Read("mapping", "map1")!;
            Assert.Equal(0, map["failures"]!.GetValue<long>());
            Assert.Equal(0, map["retryAt"]!.GetValue<long>());
            Assert.Equal("", map["lastError"]!.GetValue<string>());
        }
        finally { Directory.Delete(dir, true); }
    }
}
