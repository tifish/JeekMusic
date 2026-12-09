using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace JeekMusic.Library;

public sealed partial class LibraryDb
{
    internal readonly record struct TrackLanguageMeta(long Mtime, long Size, long? StartMs, long? EndMs, long DurationMs)
    {
        public string Signature => SingingLanguage.Signature(Mtime, Size, StartMs, EndMs, DurationMs);
    }

    internal sealed record TrackLanguageExportRow(string TrackKey, string Data, string Source, long UpdatedAt, long Size, long DurationMs, long StartMs);

    internal List<TrackLanguageExportRow> ExportLanguageRows(IReadOnlyCollection<string>? trackKeys = null)
    {
        lock(Gate) {
            var rows=new List<TrackLanguageExportRow>();
            if(trackKeys is not null && trackKeys.Count==0) return rows;
            if(trackKeys is not null && trackKeys.Count<=64) {
                using var cmd=Command("SELECT l.track_key,l.signature,l.data,l.source,l.updated_at,t.mtime,t.size,t.start_ms,t.end_ms,t.duration_ms FROM track_language l JOIN track t ON t.track_key=l.track_key WHERE l.track_key=$k");
                var keyParam=cmd.Parameters.Add("$k",SqliteType.Text);
                foreach(var trackKey in trackKeys) {
                    keyParam.Value=trackKey;
                    using var reader=cmd.ExecuteReader();
                    while(reader.Read()) ReadExportRow(reader,rows);
                }
                return rows;
            }
            HashSet<string>? filter=trackKeys is null?null:trackKeys as HashSet<string> ?? new HashSet<string>(trackKeys,StringComparer.Ordinal);
            using var all=Command("SELECT l.track_key,l.signature,l.data,l.source,l.updated_at,t.mtime,t.size,t.start_ms,t.end_ms,t.duration_ms FROM track_language l JOIN track t ON t.track_key=l.track_key");
            using var allReader=all.ExecuteReader();
            while(allReader.Read()) {
                if(filter is not null && !filter.Contains(allReader.GetString(0))) continue;
                ReadExportRow(allReader,rows);
            }
            return rows;
        }
    }

    static void ReadExportRow(SqliteDataReader reader,List<TrackLanguageExportRow> rows)
    {
        var signature=SingingLanguage.Signature(reader.GetInt64(5),reader.GetInt64(6),reader.Long(7),reader.Long(8),reader.GetInt64(9));
        if(reader.GetString(1)!=signature) return;
        rows.Add(new(reader.GetString(0),reader.GetString(2),reader.GetString(3),reader.GetInt64(4),reader.GetInt64(6),reader.GetInt64(9),reader.Long(7)??0));
    }

    public JsonObject ExportLanguages(IReadOnlyDictionary<string,string> references)
    {
        var items=new JsonObject();
        foreach(var row in ExportLanguageRows()) {
            if(!references.TryGetValue(row.TrackKey,out var reference)) continue;
            var value=SingingLanguage.Parse(row.Data,row.Source);
            var list=items[reference] as JsonArray;
            if(list is null) items[reference]=list=new JsonArray();
            list.Add((JsonNode)new JsonObject { ["source"]=value.Source,["state"]=value.State,["languages"]=new JsonArray(value.Languages.Select(l=>(JsonNode?)JsonValue.Create(l)).ToArray()),
                ["confidence"]=value.Confidence,["updated_at"]=row.UpdatedAt,["size"]=row.Size,["duration_ms"]=row.DurationMs,["start_ms"]=row.StartMs });
        }
        return new JsonObject { ["version"]=1,["items"]=items };
    }

    public bool ImportLanguages(JsonObject? input,Func<string,string?> match)
        => input is not null && ImportLanguagesBatch([input],match);

    internal bool ImportLanguagesBatch(IReadOnlyList<JsonObject> inputs,Func<string,string?> match)
    {
        if(inputs.Count==0) return false;
        var totalItems=0;
        foreach(var input in inputs) {
            if(input["version"]?.GetValue<int>()!=1 || input["items"] is not JsonObject items || items.Count>100000) throw new ArgumentException("Unsupported vocal-language exchange");
            totalItems+=items.Count;
        }
        if(totalItems==0) return false;
        var changed=false;
        InTransaction(()=> {
            Dictionary<string,TrackLanguageMeta?>? cache=null;
            SqliteCommand? lookup=null;
            SqliteParameter? lookupKey=null;
            if(totalItems>64) {
                cache=new Dictionary<string,TrackLanguageMeta?>(StringComparer.Ordinal);
                using var all=Command("SELECT track_key,mtime,size,start_ms,end_ms,duration_ms FROM track");
                using var reader=all.ExecuteReader();
                while(reader.Read())
                    cache[reader.GetString(0)]=new TrackLanguageMeta(reader.GetInt64(1),reader.GetInt64(2),reader.Long(3),reader.Long(4),reader.GetInt64(5));
            } else {
                cache=new Dictionary<string,TrackLanguageMeta?>(StringComparer.Ordinal);
                lookup=Command("SELECT mtime,size,start_ms,end_ms,duration_ms FROM track WHERE track_key=$k");
                lookupKey=lookup.Parameters.Add("$k",SqliteType.Text);
            }
            using var lookupDispose=lookup;
            using var prior=Command("SELECT updated_at,data FROM track_language WHERE track_key=$k AND source=$s AND signature=$sig");
            var priorKey=prior.Parameters.Add("$k",SqliteType.Text);
            var priorSource=prior.Parameters.Add("$s",SqliteType.Text);
            var priorSig=prior.Parameters.Add("$sig",SqliteType.Text);
            using var upsert=Command("INSERT INTO track_language(track_key,signature,data,source,updated_at) VALUES($k,$sig,$d,$s,$at) ON CONFLICT(track_key,source) DO UPDATE SET signature=excluded.signature,data=excluded.data,updated_at=excluded.updated_at");
            var upsertKey=upsert.Parameters.Add("$k",SqliteType.Text);
            var upsertSig=upsert.Parameters.Add("$sig",SqliteType.Text);
            var upsertData=upsert.Parameters.Add("$d",SqliteType.Text);
            var upsertSource=upsert.Parameters.Add("$s",SqliteType.Text);
            var upsertAt=upsert.Parameters.Add("$at",SqliteType.Integer);

            bool TryGetTrack(string key,out TrackLanguageMeta meta)
            {
                if(cache.TryGetValue(key,out var cached)) {
                    if(cached is { } value) { meta=value; return true; }
                    meta=default; return false;
                }
                if(lookup is null) { meta=default; return false; }
                lookupKey!.Value=key;
                using var reader=lookup.ExecuteReader();
                if(reader.Read()) {
                    meta=new TrackLanguageMeta(reader.GetInt64(0),reader.GetInt64(1),reader.Long(2),reader.Long(3),reader.GetInt64(4));
                    cache[key]=meta; return true;
                }
                cache[key]=null; meta=default; return false;
            }

            foreach(var input in inputs) {
                var items=input["items"]!.AsObject();
                foreach(var (reference,node) in items) {
                    var key=match(reference);
                    if(key is null || !TryGetTrack(key,out var track)) continue;
                    if(node is not JsonArray rows || rows.Count>2) throw new ArgumentException("Invalid vocal-language records");
                    var seen=new HashSet<string>(StringComparer.Ordinal);
                    var signature=track.Signature;
                    foreach(var row in rows.OfType<JsonObject>()) {
                        var source=row["source"]!.GetValue<string>(); var state=row["state"]!.GetValue<string>();
                        if(!seen.Add(source)) throw new ArgumentException("Duplicate vocal-language source");
                        var languages=row["languages"]!.AsArray().Select(l=>l!.GetValue<string>()).ToArray();
                        var at=row["updated_at"]!.GetValue<long>(); var confidence=row["confidence"]?.GetValue<double>();
                        if(source is not ("AUTO" or "MANUAL") || state is not ("known" or "unknown" or "instrumental" or "auto") || state=="auto" && source!="MANUAL" ||
                            languages.Length>16 || languages.Distinct().Count()!=languages.Length || languages.Any(l=>!System.Text.RegularExpressions.Regex.IsMatch(l,"^(?:[a-z]{2,3}|other)$")) ||
                            (state=="known")!=(languages.Length>0) || at<0 || confidence is { } p && (!double.IsFinite(p) || p<0 || p>1)) throw new ArgumentException("Invalid vocal-language evidence");
                        if(!Sync.SyncFeature.CacheTrackMatches(track.Size,track.DurationMs,track.StartMs??0,track.EndMs is not null,row["size"]!.GetValue<long>(),row["duration_ms"]!.GetValue<long>(),row["start_ms"]!.GetValue<long>())) continue;
                        priorKey.Value=key; priorSource.Value=source; priorSig.Value=signature;
                        using(var reader=prior.ExecuteReader()) if(reader.Read()) {
                            var existing=reader.GetInt64(0);
                            if(existing>at) continue;
                            if(existing==at) {
                                var saved=SingingLanguage.Parse(reader.GetString(1),source);
                                var previousKey=saved.State+":"+string.Join(",",saved.Languages.Order(StringComparer.Ordinal));
                                var incomingKey=state+":"+string.Join(",",languages.Order(StringComparer.Ordinal));
                                var order=string.CompareOrdinal(previousKey,incomingKey);
                                if(order>0 || order==0 && (saved.Confidence??-1)>=(confidence??-1)) continue;
                            }
                        }
                        var value=new SingingLanguage(state,languages,source,confidence);
                        upsertKey.Value=key; upsertSig.Value=signature; upsertData.Value=value.ToJson().ToJsonString(); upsertSource.Value=source; upsertAt.Value=at;
                        upsert.ExecuteNonQuery();
                        changed=true;
                    }
                }
            }
        });
        return changed;
    }

    internal long MaxUserDataUpdatedAt()
    {
        lock(Gate) {
            var value=Scalar("""
                SELECT MAX(v) FROM (
                    SELECT COALESCE(MAX(updated_at), 0) AS v FROM playlist
                    UNION ALL SELECT COALESCE(MAX(deleted_at), 0) AS v FROM tombstone WHERE kind = 'PLAYLIST'
                    UNION ALL SELECT COALESCE(MAX(updated_at), 0) AS v FROM tag_override
                    UNION ALL SELECT COALESCE(MAX(updated_at), 0) AS v FROM lyrics_offset
                    UNION ALL SELECT COALESCE(MAX(updated_at), 0) AS v FROM track_language
                )
                """);
            return value is long max ? max : 0L;
        }
    }
}
