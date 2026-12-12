using System.Text;
using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;
using JeekMusic.Library;

namespace JeekMusic.Sync;

/// <summary>Uses the library transaction so registers, receipts and user data commit together.</summary>
internal sealed class GroupSqlRows(LibraryDb db) : IGroupRows
{
    const int PageBytes = 1_048_576;
    Microsoft.Data.Sqlite.SqliteTransaction? _quotaTx;
    long _quotaRows;
    long _quotaBytes;
    bool _quotaDirty;

    internal JsonObject StorageStatus()
    {
        var quota = JsonNode.Parse(Read("quota", "global") ?? throw new IOException("Missing group storage quota"))!.AsObject();
        quota["analyzerVersion"] = Core.Analysis.AnalysisVersions.AnalyzerVersion;
        var meta = JsonNode.Parse(Read("meta", "mesh") ?? "{}")!.AsObject();
        quota["maxBytes"] = null;
        quota["maxRows"] = null;
        quota["cacheBytes"] = meta["cacheBytes"]?.GetValue<long>() ?? 0;
        quota["cacheSoftLimitBytes"] = MeshJournal.CacheSoftLimitBytes;
        quota["cacheEvictions"] = meta["cacheEvictions"]?.GetValue<long>() ?? 0;
        quota["cacheWritesPaused"] = !CacheSpaceAvailable();
        quota["cacheProjection"] = "sha256";
        return quota;
    }

    internal bool CacheSpaceAvailable()
    {
        if (db.StoragePath is "" or ":memory:") return true;
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(db.StoragePath))!).AvailableFreeSpace >= 256L * 1024 * 1024; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    // Called once at startup, inside the transaction that initializes the mesh.
    internal void PruneRetiredCaches()
    {
        var meta = JsonNode.Parse(Read("meta", "mesh")!)!.AsObject();
        if (Read("meta", "active") is { } raw)
        {
            var old = JsonNode.Parse(raw)!.AsObject();
            var id = old["groupId"]?.GetValue<string>();
            // Only retire the predecessor of this replica. Preserve any unmigrated user data.
            if (!string.IsNullOrEmpty(id) && id != MeshJournal.MeshGroupId &&
                old["incarnation"]?.GetValue<string>() == meta["incarnation"]!.GetValue<string>() &&
                CanRetireGroup(id))
            {
                string after = "";
                while (true)
                {
                    var headers = Scan("snapshot-header", after);
                    if (headers.Count == 0) break;
                    foreach (var header in headers)
                    {
                        after = header.Key;
                        if (JsonNode.Parse(header.Value)?["groupId"]?.GetValue<string>() != id) continue;
                        DeleteThrough("snapshot:" + header.Key, long.MaxValue);
                        Delete("snapshot-header", header.Key);
                    }
                }
                foreach (var name in new[] { "register", "projection", "apply", "journal", "member", "snapshot-owner" })
                    DeleteThrough(name + ":" + id, long.MaxValue);
                DeletePrefixThrough("origin:" + id + ":", long.MaxValue);
                Delete("meta", "active");
            }
        }

        var obsolete = new List<string>();
        using (var cmd = db.Command("""
            SELECT DISTINCT key FROM sync_group_row
            WHERE kind IN ('register:mesh','projection:mesh','apply:mesh') AND key GLOB 'features:*'
            """))
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
            {
                var key = reader.GetString(0);
                if (GroupUserData.IsObsoleteAnalysis(key)) obsolete.Add(key);
            }
        if (obsolete.Count == 0) return;
        foreach (var batch in obsolete.Chunk(200))
        {
            var args = batch.Select((key, i) => ("$k" + i, (object?)key)).ToArray();
            DeleteRange("kind IN ('register:mesh','projection:mesh','apply:mesh') AND key IN (" +
                string.Join(",", args.Select(a => a.Item1)) + ")", args);
        }
        // Never rewind head, origin clocks or peer checkpoints when pruning cached values.
        meta["registerCount"] = Count("register:mesh");
        meta.Remove("cacheBytes"); // Recount after bulk deletion in the startup transaction.
        Put("meta", "mesh", meta.ToJsonString());
    }

    bool CanRetireGroup(string id)
    {
        using var cmd = db.Command("""
            SELECT old.key FROM sync_group_row AS old WHERE old.kind=$kind
            AND NOT EXISTS (SELECT 1 FROM sync_group_row AS live WHERE live.kind='register:mesh' AND live.key=old.key)
            """);
        cmd.Parameters.AddWithValue("$kind", "register:" + id);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            if (!GroupUserData.IsObsoleteAnalysis(reader.GetString(0))) return false;
        return true;
    }

    void FlushQuota()
    {
        if (!_quotaDirty) return;
        _quotaDirty = false;
        db.Exec("UPDATE sync_group_row SET value=$value WHERE kind='quota' AND key='global'", null,
            ("$value", new JsonObject { ["rows"] = _quotaRows, ["bytes"] = _quotaBytes }.ToJsonString()));
    }

    public string? Read(string kind, string key)
    {
        if (kind == "quota" && key == "global" && _quotaDirty && ReferenceEquals(_quotaTx, db.CurrentTransaction) && _quotaTx is not null)
            return new JsonObject { ["rows"] = _quotaRows, ["bytes"] = _quotaBytes }.ToJsonString();
        return db.Scalar("SELECT value FROM sync_group_row WHERE kind=$kind AND key=$key", null, ("$kind", kind), ("$key", key)) as string;
    }

    void Quota(long rowDelta, long byteDelta)
    {
        var tx = db.CurrentTransaction;
        if (tx is not null)
        {
            if (!ReferenceEquals(_quotaTx, tx))
            {
                var raw = db.Scalar("SELECT value FROM sync_group_row WHERE kind='quota' AND key='global'") as string
                    ?? throw new IOException("Missing group storage quota");
                var quota = JsonNode.Parse(raw)!.AsObject();
                _quotaRows = quota["rows"]!.GetValue<long>();
                _quotaBytes = quota["bytes"]!.GetValue<long>();
                _quotaTx = tx;
                _quotaDirty = false;
                db.OnBeforeCommit(FlushQuota);
            }
            var nextRows = _quotaRows + rowDelta;
            var nextBytes = _quotaBytes + byteDelta;
            if (nextRows < 0 || nextBytes < 0) throw new GroupSyncException("storage_accounting");
            _quotaRows = nextRows;
            _quotaBytes = nextBytes;
            _quotaDirty = true;
            return;
        }
        var current = JsonNode.Parse(Read("quota", "global") ?? throw new IOException("Missing group storage quota"))!.AsObject();
        long count = current["rows"]!.GetValue<long>() + rowDelta, bytes = current["bytes"]!.GetValue<long>() + byteDelta;
        if (count < 0 || bytes < 0) throw new GroupSyncException("storage_accounting");
        db.Exec("UPDATE sync_group_row SET value=$value WHERE kind='quota' AND key='global'", null,
            ("$value", new JsonObject { ["rows"] = count, ["bytes"] = bytes }.ToJsonString()));
    }
    public void Put(string kind,string key,string value,long cursor=0)
    {
        if(kind=="quota" || Encoding.UTF8.GetByteCount(value)>2_000_000)throw new GroupSyncException("row_budget");
        var old=Read(kind,key);Quota(old is null?1:0,Encoding.UTF8.GetByteCount(value)-(old is null?0:Encoding.UTF8.GetByteCount(old))+(old is null?Encoding.UTF8.GetByteCount(kind)+Encoding.UTF8.GetByteCount(key):0));
        db.Exec("INSERT INTO sync_group_row(kind,key,value,cursor) VALUES($kind,$key,$value,$cursor) ON CONFLICT(kind,key) DO UPDATE SET value=excluded.value,cursor=excluded.cursor",null,
            ("$kind",kind),("$key",key),("$value",value),("$cursor",cursor));
    }
    public void Delete(string kind,string key)
    {
        if(kind=="quota")throw new InvalidOperationException();
        var old=Read(kind,key);if(old is null)return;Quota(-1,-Encoding.UTF8.GetByteCount(old)-Encoding.UTF8.GetByteCount(kind)-Encoding.UTF8.GetByteCount(key));
        db.Exec("DELETE FROM sync_group_row WHERE kind=$kind AND key=$key",null,("$kind",kind),("$key",key));
    }
    void DeleteRange(string where,params (string name,object? value)[] arguments)
    {
        using var query=db.Command("SELECT COUNT(*),COALESCE(SUM(length(CAST(value AS BLOB))+length(CAST(kind AS BLOB))+length(CAST(key AS BLOB))),0) FROM sync_group_row WHERE "+where);
        foreach(var arg in arguments)query.Parameters.AddWithValue(arg.name,arg.value ?? DBNull.Value);
        long count,bytes;using(var reader=query.ExecuteReader()) { reader.Read();count=reader.GetInt64(0);bytes=reader.GetInt64(1); }
        Quota(-count,-bytes);db.Exec("DELETE FROM sync_group_row WHERE "+where,null,arguments);
    }
    public void DeleteThrough(string kind,long cursor) { if(kind=="quota")throw new InvalidOperationException();DeleteRange("kind=$kind AND cursor<=$cursor",("$kind",kind),("$cursor",cursor)); }
    public void DeletePrefixThrough(string prefix,long cursor)
    {
        if(!prefix.StartsWith("origin:",StringComparison.Ordinal))throw new InvalidOperationException();
        DeleteRange("kind>=$prefix AND kind<$end AND cursor<=$cursor",("$prefix",prefix),("$end",prefix+"\uffff"),("$cursor",cursor));
    }
    IReadOnlyList<GroupRow> ReadPage(string sql,int limit,params (string name,object? value)[] arguments)
    {
        if(limit is <1 or >201)throw new GroupSyncException("batch_limit");
        using var query=db.Command(sql);
        foreach(var arg in arguments)query.Parameters.AddWithValue(arg.name,arg.value ?? DBNull.Value);
        query.Parameters.AddWithValue("$limit",limit);
        using var reader=query.ExecuteReader();var result=new List<GroupRow>();int bytes=0;
        while(reader.Read())
        {
            var value=reader.GetString(1);int length=Encoding.UTF8.GetByteCount(value);
            if(result.Count>0 && bytes+length>PageBytes)break;
            result.Add(new(reader.GetString(0),value,reader.GetInt64(2)));bytes+=length;
        }
        return result;
    }
    public IReadOnlyList<GroupRow> Page(string kind,long after,long through,int limit=200)=>ReadPage(
        "SELECT key,value,cursor FROM sync_group_row WHERE kind=$kind AND cursor>$after AND cursor<=$through ORDER BY cursor,key LIMIT $limit",limit,("$kind",kind),("$after",after),("$through",through));
    public IReadOnlyList<GroupRow> Scan(string kind,string afterKey="",int limit=200)=>ReadPage(
        "SELECT key,value,cursor FROM sync_group_row WHERE kind=$kind AND key>$after ORDER BY key LIMIT $limit",limit,("$kind",kind),("$after",afterKey));
    public long Count(string kind)=>(long)db.Scalar("SELECT COUNT(*) FROM sync_group_row WHERE kind=$kind",null,("$kind",kind))!;
}
