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
}
