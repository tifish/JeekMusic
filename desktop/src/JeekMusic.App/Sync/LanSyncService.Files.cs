using System.Buffers;
using System.Text.Json.Nodes;
using JeekMusic.Infrastructure;

namespace JeekMusic.Sync;

public sealed partial class LanSyncService
{
    internal const int FileAdmissionWaitMs=1000;
    readonly SemaphoreSlim _fileWork=new(1);
    LanFileSyncStore? _fileStore;
    volatile JsonObject _fileDiagnostics=new() { ["fileProtocol"]=3,["comparison"]="size+mtime-exact",["state"]="idle",["fileWorkLimit"]=1,["taskSeconds"]=900,["fileBytesLimit"]=8L*1024*1024*1024,["stagingBytesLimit"]=16L*1024*1024*1024,["backupBytesLimit"]=32L*1024*1024*1024,["deviceDailyUploadBytesLimit"]=64L*1024*1024*1024,["globalDailyUploadBytesLimit"]=256L*1024*1024*1024 };
    int _refreshingFiles;
    public long ConflictCount { get; private set; }
    string FileSyncDir => Path.Combine(Path.GetDirectoryName(_configPath) ?? AppPaths.DataDir, "lan-file-sync");
    public async Task<JsonObject> FileConflicts(string action="list",string? id=null,string? choice=null,int offset=0) {
        await _fileWork.WaitAsync().ConfigureAwait(false);
        var previousCount=ConflictCount;
        try {
            return await Task.Run(()=> {
                if(_disposed)throw new ObjectDisposedException(nameof(LanSyncService));
                _fileStore??=new LanFileSyncStore(FileSyncDir);
                if(action=="list") {
                    var page=_fileStore.ConflictPage(offset);
                    lock(_gate)foreach(var row in page["rows"]!.AsArray().OfType<JsonObject>())row["deviceName"]=Devices[row["device"]!.GetValue<string>()]?["name"]?.GetValue<string>()??"";
                    return page;
                }
                if(action=="choose_all") {
                    if(choice is null)throw new ArgumentException("Invalid conflict choice");
                    return _fileStore.ChooseAllConflicts(choice,scope=> {
                        try {
                            var owner=_fileStore.ConflictOwner(scope);
                            lock(_gate)if(Devices[owner.Device] is not JsonObject device || device["revoked"]?.GetValue<bool>()==true)return (false,"");
                            return (true,RootPath(owner.Root));
                        } catch(Exception e) when(e is UnauthorizedAccessException or IOException or ArgumentException) { return (false,""); }
                    });
                }
                if(action!="choose" || id is null || choice is null)throw new ArgumentException("Invalid conflict action");
                var scope=_fileStore.ConflictScope(id);var owner=_fileStore.ConflictOwner(scope);
                lock(_gate)if(Devices[owner.Device] is not JsonObject device || device["revoked"]?.GetValue<bool>()==true)throw new UnauthorizedAccessException();
                return _fileStore.ChooseConflict(scope,RootPath(owner.Root),id,choice);
            }).ConfigureAwait(false);
        } finally { if(!_disposed && _fileStore!=null)ConflictCount=_fileStore.PendingConflictCount;_fileWork.Release();if(!_disposed && (action!="list" || previousCount!=ConflictCount))Notify(); }
    }
    readonly HashSet<string> _retiringUploads=new();
    void RetireFileUploads(string device) {
        lock(_retiringUploads)if(!_retiringUploads.Add(device))return;
        _=Task.Run(async ()=> {
            await _fileWork.WaitAsync();try { _fileStore?.RetireUploads(device); }catch(Exception e) when(e is IOException or Microsoft.Data.Sqlite.SqliteException) { }finally { _fileWork.Release();lock(_retiringUploads)_retiringUploads.Remove(device); }
        });
    }
    void ScheduleFileRefresh() {
        if(Interlocked.Exchange(ref _refreshingFiles,1)!=0)return;
        _=Task.Run(async ()=> {
            try {
                await Task.Delay(1000);
                var refreshedAny=false;
                for(var batch=0;batch<8;batch++) {
                    if(!await _fileWork.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))return;
                    IReadOnlyList<(string Id,string Root,string Path)> rows;
                    try { if(_disposed)return;_fileStore??=new LanFileSyncStore(FileSyncDir);rows=_fileStore.PendingRefresh(); }finally { _fileWork.Release(); }
                    if(rows.Count==0)break;
                    var completed=new List<string>();
                    foreach(var group in rows.GroupBy(r=>r.Root)) {
                        long? folderId;lock(_gate)folderId=Roots[group.Key]?["revoked"]?.GetValue<bool>()==true?null:Roots[group.Key]?["folderId"]?.GetValue<long>();
                        if(folderId!=null && await _app.Library.RefreshSyncedFilesAsync(folderId.Value,group.Select(r=>r.Path).Distinct().ToArray()).ConfigureAwait(false))completed.AddRange(group.Select(r=>r.Id));
                    }
                    if(completed.Count==0)break;
                    refreshedAny=true;
                    if(!await _fileWork.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))return;
                    try { if(!_disposed)_fileStore?.Refreshed(completed); }finally { _fileWork.Release(); }
                }
                if(refreshedAny && !_disposed)_app.Memory.AfterLanSyncBatch();
            }catch(Exception e) when(e is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { /* Durable refresh receipts remain pending. */ }
            finally { Interlocked.Exchange(ref _refreshingFiles,0); }
        });
    }
    JsonObject FileDiagnostics() {
        var result=_fileDiagnostics.DeepClone().AsObject();
        result["admissionWaitMs"]=FileAdmissionWaitMs;
        result["audioReuse"]=_fileStore?.AudioDiagnostics()??new JsonObject { ["protocol"]=1,["scanReadsAudio"]=false };
        result["metadataDelta"]=_fileStore?.DeltaStatus()??new JsonObject { ["protocol"]=1,["policy"]="confirmed_snapshot_delta",["history"]=false };
        result["fileComparisonPolicy"]="mtime_then_size_then_last_edit";result["lastFileEditTime"]=FileEditTimes.Diagnostics();
        result["pendingConflicts"]=ConflictCount;result["conflictProtocol"]=1;result["conflictStatusProtocol"]=1;
        result["metadataObservations"]=Interlocked.Read(ref JeekMusic.Core.Sync.FileMetadata.MetadataObservations);
        result["hashBytes"]=Interlocked.Read(ref JeekMusic.Core.Sync.FileMetadata.HashBytes);
        result["transferBytes"]=Interlocked.Read(ref JeekMusic.Core.Sync.FileMetadata.TransferBytes);
        result["sidecarParseBytes"]=Interlocked.Read(ref JeekMusic.Core.Sync.FileMetadata.SidecarParseBytes);
        return result;
    }
    public async Task<JsonObject> FileBackups(string action,string? receipt=null,int offset=0) {
        if(!_fileWork.Wait(0))throw new InvalidOperationException("File work busy; retry later");
        try {
            _fileStore??=new LanFileSyncStore(FileSyncDir);
            if(action=="list")return _fileStore.Backups(offset);
            if(action is not ("restore" or "purge") || receipt is null || receipt.Length!=64 || receipt.Any(c=>!char.IsAsciiHexDigitLower(c)))throw new ArgumentException("Invalid backup action/receipt");
            // Stopped service prevents remote mutation/revocation racing local administrator recovery.
            if(Port!=0)throw new InvalidOperationException("Stop LAN service before backup recovery or cleanup");
            var rootId=_fileStore.BackupRoot(receipt);var root=RootPath(rootId);var revision=_rootAuthorizationRevision;using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(15));
            return await _fileStore.MaintainBackup(receipt,root,action=="purge",deadline.Token,commit=> { lock(_gate) { deadline.Token.ThrowIfCancellationRequested();if(Port!=0 || revision!=_rootAuthorizationRevision || Roots[rootId]?["revoked"]?.GetValue<bool>()==true)throw new InvalidOperationException("Service/root changed; retry after stopping");commit(); } });
        } finally { if(_fileStore!=null)_fileDiagnostics=_fileStore.Diagnostics();_fileWork.Release();ScheduleFileRefresh(); }
    }
    string FileOwner(string device) { lock(_gate) { if(Devices[device] is not JsonObject record)throw new UnauthorizedAccessException();return Hash(device+":"+record["tokenHash"]!.GetValue<string>()); } }
    async Task<JsonObject> DispatchFile(JsonObject a,CancellationToken request,bool modern)
    {
        var op=a["op"]!.GetValue<string>();
        if(!modern || a["fileProtocol"]?.GetValue<int>()!=3)return Error("upgrade_required");
        if(op is not ("file_audio_layout" or "file_reuse_audio" or "file_delta" or "file_delta_rows" or "file_delta_commit" or "file_open" or "file_revision" or "file_schedule" or "file_rows" or "file_baseline" or "file_probe" or "file_verify" or "file_ack" or "file_begin" or "file_chunk" or "file_finish" or "file_delete" or "file_upload_status" or "file_read" or "file_abort" or "file_conflict" or "file_conflict_choose" or "file_conflict_clear" or "file_conflict_status" or "file_fingerprint" or "file_rename"))throw new ArgumentException("Unknown file operation");
        if(!await _fileWork.WaitAsync(TimeSpan.FromMilliseconds(FileAdmissionWaitMs),request))throw Busy();
        bool handedOff=false;
        // Metadata checks and acknowledgements no longer require a background content pass.
        var independent=op is "file_finish" or "file_delete" or "file_audio_layout" or "file_reuse_audio";
        CancellationTokenSource? lifetime=null;
        try
        {
            var auth=Authenticate(a);var owner=FileOwner(auth.Device);var revision=_rootAuthorizationRevision;
            lifetime=CancellationTokenSource.CreateLinkedTokenSource(auth.Lifetime,_stop!.Token);
            lifetime.CancelAfter(TimeSpan.FromMinutes(15));
            var token=independent?lifetime.Token:request;
            async Task<JsonObject> Work()
            {
                BeginSyncActivity();
                try
                {
                    _fileStore??=new LanFileSyncStore(FileSyncDir);
                    var store=_fileStore;
                    string scope=a["scope"]?.GetValue<string>()??"";
                    string rootId=op=="file_open"?RequireString(a,"rootId"):store.Root(scope,owner);
                    var root=RootPath(rootId);
                    EnsureRootMarker(rootId, root);
                    var mutationPath=op=="file_finish"?store.OperationPath(scope,RequireString(a,"operation")):op=="file_delete"?RequireString(a,"path"):op=="file_rename"?RequireString(a,"fromPath"):null;
                    void MutationGuard(Action action) {
                        var path=Path.Combine(root,(mutationPath??throw new InvalidOperationException()).Replace('/',Path.DirectorySeparatorChar));
                        if(_app.Player.IsPathInUse(path))throw new LanFileDeferred("playing_file");
                        lock(Online.TagWriteCommit.Gate)Guard(()=> { if(_app.Player.IsPathInUse(path))throw new LanFileDeferred("playing_file");action(); });
                    }
                    void Guard(Action commit) {
                        lock(_gate) {
                            token.ThrowIfCancellationRequested();var current=Authenticate(a);RequireOperation(auth.Device,op);
                            if(current.Generation!=auth.Generation || revision!=_rootAuthorizationRevision || Roots[rootId]?["enabled"]?.GetValue<bool>()!=true)throw new UnauthorizedAccessException();
                            commit(); // Only handle renames here; no hashing, copying or SQLite I/O.
                        }
                    }
                    Guard(()=>{});
                    JsonObject result;
                    switch(op)
                    {
                        case "file_open":result=store.Open(auth.Device,owner,rootId,RequireString(a,"mapping"),RequireStringArray(a,"selection"));break;
                        case "file_delta": {
                            (string Device,string Root,DateTime Expires,IReadOnlyList<JeekMusic.Core.Sync.LanFiles.Entry> Files,Dictionary<string,JeekMusic.Core.Sync.LanFiles.Entry> ByPath,IReadOnlyList<string> Selection) plan;
                            lock(_gate)if(!_plans.TryGetValue(RequireString(a,"plan"),out plan) || plan.Device!=auth.Device || plan.Root!=rootId || plan.Expires<DateTime.UtcNow)throw new UnauthorizedAccessException();
                            result=store.Delta(scope,a["cursor"]?.GetValue<string>()??"",plan.Files,plan.Selection,FileEditTimes.Snapshot(root),token);break;
                        }
                        case "file_delta_rows":result=store.DeltaRows(scope,RequireString(a,"cursor"),RequireInt(a,"offset"));break;
                        case "file_delta_commit":
                            result=store.CommitDelta(scope,RequireString(a,"cursor"));
                            if(result["accepted"]?.GetValue<bool>()==true) {
                                lock(_gate)RemoveCompletedPlansLocked(auth.Device,rootId);
                                _app.Memory.AfterLanSyncBatch();
                            }
                            break;
                        case "file_revision":result=new() { ["revision"]=WatchRevision(rootId)+":"+store.ConflictRevision(scope),["pollSeconds"]=30,["fallbackSeconds"]=900 };break;
                        case "file_conflict_status":result=store.ConflictStatus(scope,RequireArray(a,"ids"));break;
                        case "file_conflict":result=store.ReportConflict(scope,root,a);break;
                        case "file_conflict_choose":result=store.ChooseConflict(scope,root,RequireString(a,"id"),RequireString(a,"choice"));break;
                        case "file_conflict_clear":result=store.ClearConvergedConflict(scope,root,a);break;
                        case "file_schedule":result=store.Schedule(scope,a);break;
                        case "file_rows":result=store.Baselines(scope,a["offset"]?.GetValue<int>()??0,RequireString(a,"revision"));break;
                        case "file_baseline":result=store.BaselineRow(scope,RequireString(a,"path"));break;
                        case "file_probe": { var probePath=RequireString(a,"path");store.PathAllowed(scope,probePath);result=await store.Probe(root,probePath,token,scope);break; }
                        case "file_verify":result=await store.Verify(scope,root,RequireString(a,"path"),a,token);break;
                        case "file_ack": {
                            if(!a.ContainsKey("remoteVersion"))throw new ArgumentException("Metadata acknowledgement required");
                            result=await store.Ack(scope,root,a,token,Guard);
                            try { _app.WindowsReplicas?.OnPeerFileConverged(auth.Device,rootId,RequireString(a,"path"),a["remoteVersion"]?.GetValue<string>(),a["localVersion"]?.GetValue<string>()); }
                            catch(Exception e) when(e is IOException or ArgumentException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { }
                            break;
                        }
                        case "file_begin":if(!a.ContainsKey("expectedVersion"))throw new ArgumentException("Metadata precondition required");result=store.Begin(scope,a);break;
                        case "file_chunk":await WaitTransferBudgetAsync(auth.Device,Math.Min(262144,(a["data"]?.GetValue<string>().Length??0)*3/4),token);result=await store.Chunk(scope,a,token);break;
                        case "file_audio_layout":result=await store.AudioLayout(scope,root,RequireString(a,"path"),a,token);break;
                        case "file_reuse_audio":result=await store.ReuseAudio(scope,root,a,token);break;
                        case "file_abort":result=store.Abort(scope,RequireString(a,"operation"));break;
                        case "file_read": {
                            var path=RequireString(a,"path");store.PathAllowed(scope,path);
                            var offset=RequireLong(a,"offset");var size=RequireLong(a,"size");
                            if(offset<0 || size<0 || size>store.MaximumFileBytes || offset>size)throw new ArgumentException("Invalid file range");
                            await using var input=JeekMusic.Core.Sync.LanFiles.OpenRead(root,path);if(input.Length!=size || JeekMusic.Core.Sync.FileMetadata.Token(JeekMusic.Core.Sync.FileMetadata.Observe(root,path))!=a["sourceVersion"]?.GetValue<string>())throw new LanFileDeferred("source_changed");
                            var count=a["count"]?.GetValue<int>()??262144;if(count is <1 or >262144)throw new ArgumentException("Invalid read count");
                            input.Position=offset;var length=(int)Math.Min(count,size-offset);var bytes=ArrayPool<byte>.Shared.Rent(Math.Max(1,length));
                            try {
                                await WaitTransferBudgetAsync(auth.Device,length,token);await input.ReadExactlyAsync(bytes.AsMemory(0,length),token);
                                Interlocked.Add(ref JeekMusic.Core.Sync.FileMetadata.TransferBytes,length);result=new JsonObject { ["data"]=Convert.ToBase64String(bytes,0,length) };
                            } finally { ArrayPool<byte>.Shared.Return(bytes); }
                            break;
                        }
                        case "file_upload_status":result=store.UploadStatus(scope,RequireString(a,"operation"));break;
                        case "file_finish":result=await store.Finish(scope,root,RequireString(a,"operation"),token,MutationGuard);break;
                        case "file_delete":if(!a.ContainsKey("expectedVersion"))throw new ArgumentException("Metadata precondition required");result=await store.Delete(scope,root,a,token,MutationGuard);break;
                        case "file_fingerprint":
                        case "file_rename":result=HandleStSyncFileOp(op,store,scope,root,a,MutationGuard);break;
                        default:throw new ArgumentException();
                    }
                    return result;
                }
                catch(LanFileConflict e) { return new JsonObject { ["conflict"]=true,["reason"]=e.Reason }; }
                catch(LanFileDeferred e) { _fileStore?.RecordDeferred();return new JsonObject { ["deferred"]=true,["reason"]=e.Reason }; }
                catch(OperationCanceledException) { _fileStore?.RecordDeferred();return new JsonObject { ["deferred"]=true,["reason"]="cancelled_or_time_budget" }; }
                catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
                { _fileStore?.RecordDeferred();return new JsonObject { ["deferred"]=true,["reason"]=e is UnauthorizedAccessException?"authorization_changed":"file_busy_unavailable_or_invalid" }; }
                finally { if(_fileStore!=null) { var diagnostics=_fileStore.Diagnostics();diagnostics["state"]="idle";diagnostics["lastAction"]=op;ConflictCount=_fileStore.PendingConflictCount;diagnostics["pendingConflicts"]=ConflictCount;_fileDiagnostics=diagnostics; }_fileWork.Release();EndSyncActivity();if(op is "file_conflict" or "file_conflict_choose" or "file_conflict_clear" or "file_ack")Notify();if(op is "file_open" or "file_finish" or "file_delete" or "file_ack" or "file_rename")ScheduleFileRefresh(); }
            }
            if(!independent) { handedOff=true;using var ownedLifetime=lifetime;lifetime=null;return await Work(); }
            lock(_gate)
            {
                foreach(var key in _jobs.Where(j=>j.Value.Task.IsCompleted && j.Value.Device==auth.Device).Select(j=>j.Key).ToArray()) { RetireJob(_jobs[key]);_jobs.Remove(key); }
                if(_jobs.Count>=64 || _jobs.Values.Any(j=>j.Device==auth.Device && !j.Task.IsCompleted))throw Busy();
                var id=Stamp();var job=new PlanJob(auth.Device,lifetime,op);lifetime=null;_jobs[id]=job;handedOff=true;job.Task=Task.Run(Work);return new JsonObject { ["pending"]=true,["job"]=id };
            }
        }
        catch { lifetime?.Dispose();if(!handedOff)_fileWork.Release();throw; }
    }

    internal static string RequireString(JsonObject a, string key) =>
        a[key] is JsonValue v && v.TryGetValue<string>(out var value) ? value : throw new ArgumentException($"Missing or invalid {key}");
    internal static int RequireInt(JsonObject a, string key) =>
        a[key] is JsonValue v && v.TryGetValue<int>(out var value) ? value : throw new ArgumentException($"Missing or invalid {key}");
    internal static long RequireLong(JsonObject a, string key) =>
        a[key] is JsonValue v && v.TryGetValue<long>(out var value) ? value : throw new ArgumentException($"Missing or invalid {key}");
    internal static JsonArray RequireArray(JsonObject a, string key) =>
        a[key] as JsonArray ?? throw new ArgumentException($"Missing or invalid {key}");
    internal static string[] RequireStringArray(JsonObject a, string key)
    {
        var arr = RequireArray(a, key);
        var items = new string[arr.Count];
        for (var i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JsonValue v || !v.TryGetValue<string>(out var s))
                throw new ArgumentException($"Invalid {key} entry");
            items[i] = s;
        }
        return items;
    }
}
