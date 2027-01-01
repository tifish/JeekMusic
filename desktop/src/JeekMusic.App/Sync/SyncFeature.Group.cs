using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using JeekMusic.Core.Library;
using JeekMusic.Core.Sync;
using static JeekMusic.Core.Sync.SyncMerge;

namespace JeekMusic.Sync;

public sealed partial class SyncFeature
{
    readonly record struct LanguageSeedCache(string RawData, long Size, long DurationMs, long StartMs, string Suffix, string CanonicalPayload);
    readonly record struct FeatureSeedCache(string Signature, int AnalyzerVersion, string RawData, long Size, long DurationMs, long StartMs, bool Complete, string? Suffix, string? CanonicalPayload);
    readonly Lock _seedCacheGate = new();
    readonly Dictionary<(string TrackKey, string Source), LanguageSeedCache> _languageSeedCache = new();
    readonly Dictionary<string, FeatureSeedCache> _featureSeedCache = new(StringComparer.Ordinal);

    internal void AttachForTests(AppServices app,string deviceId)
    {
        _app=app;
        _device=new JsonObject { ["id"]=deviceId,["name"]="test-pc",["platform"]="windows" };
        app.GroupSync.Bind(this);
    }
    internal sealed record GroupContext(
        Dictionary<string,string> References,
        Func<string,string> Canonical,
        Func<string,string?> Match,
        Dictionary<long,string>? FolderRoots = null,
        HashSet<string>? UnsyncedTrackKeys = null,
        Dictionary<long,string>? FolderCollections = null);
    internal GroupContext PrepareGroupContext(IReadOnlyDictionary<string,string> bindings)
    {
        string Canonical(string reference)
        {
            if(reference.StartsWith("root:",StringComparison.Ordinal))
            {
                int slash=reference.IndexOf('/',5);
                if(slash>5) { var root=reference[5..slash];return "collection:"+bindings.GetValueOrDefault(root,root)+reference[slash..]; }
            }
            return BackupRefs.IsManagedReference(reference)?reference:"device:"+DeviceId+"/"+reference;
        }
        var snapshot = _app.Library.Snapshot;
        var folderCollections = _app.GroupSync.BoundFolderCollections();
        var syncedFolderIds = snapshot.Folders
            .Where(f => _app.GroupSync.IsFolderBoundToMesh(f.Identity))
            .Select(f => f.Id)
            .ToHashSet();
        var unsyncedTrackKeys = snapshot.ByKey.Values
            .Where(t => !syncedFolderIds.Contains(t.FolderId))
            .Select(t => t.TrackKey)
            .ToHashSet(StringComparer.Ordinal);
        var legacy=References();
        var references=legacy
            .Where(p=>!unsyncedTrackKeys.Contains(p.Key))
            .ToDictionary(p=>p.Key,p=>BackupRefs.IsManagedReference(p.Value)?Canonical(p.Value):"device:"+DeviceId+"/local:"+p.Key);
        var index=references.GroupBy(p=>p.Value,StringComparer.Ordinal).Where(g=>g.Count()==1).ToDictionary(g=>g.Key,g=>g.Single().Key,StringComparer.Ordinal);
        foreach(var pair in legacy.Where(p=>!unsyncedTrackKeys.Contains(p.Key) && BackupRefs.IsManagedReference(p.Value)))index.TryAdd(pair.Value,pair.Key);
        string? Match(string reference)=>index.GetValueOrDefault(reference)??index.GetValueOrDefault(Canonical(reference));
        var roots = new Dictionary<long, string>();
        foreach (var root in snapshot.Roots)
            if (syncedFolderIds.Contains(root.Folder.Id) && _app.LanSync.Reference(root.Folder.Id, "") is { } reference)
                roots[root.Folder.Id] = GroupUserData.FolderCoverPrefix + Canonical(reference);
        return new(references,Canonical,Match,roots,unsyncedTrackKeys,folderCollections);
    }
    internal bool NormalizeGroupLocal(GroupContext context)
    {
        var resolvedFolderPlayback = ResolveForeignFolderPlaybacks(context);
        var oldKeys=_app.Db.TagOverrides().Select(t=>t.TrackKey).Concat(_app.Db.LyricsOffsets().Select(t=>t.TrackKey)).Where(k=>k.StartsWith("foreign:",StringComparison.Ordinal)).Distinct().ToArray();
        bool changed=oldKeys.Any(key=>context.Match(context.Canonical(key[8..])) is not null || context.Canonical(key[8..])!=key[8..]) ||
            _app.Db.AllPlaylistItems().Values.SelectMany(items=>items).Any(item=>item.ForeignRef is { } reference && (context.Match(context.Canonical(reference)) is not null || context.Canonical(reference)!=reference));
        if(!changed)return resolvedFolderPlayback;
        _applying=true;
        try
        {
            Apply(new(NormalizeReferences(Capture(context.References,context.UnsyncedTrackKeys),context.Canonical),[],[]),context.Match,prune:false,preserveLocalPlaylistTracks:context.UnsyncedTrackKeys);
            foreach(var key in oldKeys.Where(k=>context.Match(context.Canonical(k[8..])) is not null || context.Canonical(k[8..])!=k[8..]))
            {
                _app.Db.Exec("DELETE FROM tag_override WHERE track_key=$key",null,("$key",key));
                _app.Db.Exec("DELETE FROM lyrics_offset WHERE track_key=$key",null,("$key",key));
            }
        }
        finally { _applying=false; }
        return true;
    }

    string? FindTrackKeyInFolder(long folderId, string relativeWithOptionalCue)
    {
        foreach (var track in _app.Library.Snapshot.ByKey.Values)
        {
            if (track.FolderId != folderId) continue;
            var trackRel = track.RelativePath.Replace('\\', '/') + (track.CueTrackNo is { } n ? $"#{n:00}" : "");
            if (string.Equals(trackRel, relativeWithOptionalCue, StringComparison.OrdinalIgnoreCase))
                return track.TrackKey;
        }
        return null;
    }

    bool ResolveForeignFolderPlaybacks(GroupContext context)
    {
        var changed = false;
        foreach (var row in _app.Db.FolderPlaybacks())
        {
            if (!row.TrackKey.StartsWith("foreign:", StringComparison.Ordinal)) continue;
            var foreignRef = row.TrackKey[8..];
            var matched = context.Match(foreignRef);
            if (matched is null && context.FolderCollections is { } fc && fc.TryGetValue(row.FolderId, out var cid))
            {
                var prefix = "collection:" + cid + "/";
                if (foreignRef.StartsWith(prefix, StringComparison.Ordinal))
                    matched = FindTrackKeyInFolder(row.FolderId, foreignRef[prefix.Length..]);
            }
            if (matched is not null)
            {
                _app.Db.SetFolderPlayback(row.FolderId, row.Dir, matched, row.PositionMs, row.UpdatedAt);
                changed = true;
            }
        }
        return changed;
    }

    void AddFolderPlaybackSeeds(GroupContext context, Dictionary<string, GroupSeed> result, HashSet<string>? onlyKeys = null)
    {
        if (context.FolderCollections is not { Count: > 0 } folderCollections) return;
        foreach (var row in _app.Db.FolderPlaybacks())
        {
            if (!folderCollections.TryGetValue(row.FolderId, out var collectionId)) continue;
            var dir = Library.LibraryDb.NormalizeFolderDir(row.Dir);
            var key = GroupUserData.FolderPlaybackPrefix + "collection:" + collectionId + "/" + dir;
            if (onlyKeys is not null && !onlyKeys.Contains(key)) continue;
            if (!GroupUserData.ValidFolderPlaybackKey(key)) continue;
            var folderRefPrefix = "collection:" + collectionId + "/" + dir;
            string? relTrack = null;
            if (row.TrackKey.StartsWith("foreign:", StringComparison.Ordinal))
            {
                var foreignRef = row.TrackKey[8..];
                if (foreignRef.StartsWith(folderRefPrefix, StringComparison.Ordinal))
                    relTrack = foreignRef[folderRefPrefix.Length..];
            }
            else if (_app.Library.ByKey(row.TrackKey) is { } track && track.FolderId == row.FolderId)
            {
                var trackRel = track.RelativePath.Replace('\\', '/') + (track.CueTrackNo is { } n ? $"#{n:00}" : "");
                if (dir.Length == 0) relTrack = trackRel;
                else if (trackRel.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) relTrack = trackRel[dir.Length..];
            }
            if (string.IsNullOrEmpty(relTrack) || !GroupUserData.IsCoverReference(folderRefPrefix + relTrack)) continue;
            result[key] = new GroupSeed(GroupUserData.FormatFolderPlaybackPayload(relTrack, row.PositionMs), row.UpdatedAt);
        }
    }

    void ApplyFolderPlaybackMutation(GroupContext context, Dictionary<string, long> collectionFolders, GroupMutation mutation)
    {
        if (GroupUserData.TryParseFolderPlaybackKey(mutation.Key) is not { } parsed) return;
        if (!collectionFolders.TryGetValue(parsed.CollectionId, out var folderId)) return;
        var remoteStamp = mutation.Version.Clock.PhysicalMs;
        var existing = _app.Db.GetFolderPlayback(folderId, parsed.Dir);
        if (existing is not null && existing.UpdatedAt > remoteStamp) return;
        if (mutation.Payload is null)
        {
            if (existing is not null) _app.Db.DeleteFolderPlayback(folderId, parsed.Dir);
            return;
        }
        if (GroupUserData.TryParseFolderPlaybackPayload(mutation.Payload) is not { } pb) return;
        var fullRef = "collection:" + parsed.CollectionId + "/" + parsed.Dir + pb.Track;
        var matched = context.Match(fullRef) ?? FindTrackKeyInFolder(folderId, parsed.Dir + pb.Track);
        var trackKey = matched ?? ("foreign:" + fullRef);
        if (existing is not null && existing.TrackKey == trackKey && existing.PositionMs == pb.PositionMs && existing.UpdatedAt == remoteStamp) return;
        _app.Db.SetFolderPlayback(folderId, parsed.Dir, trackKey, pb.PositionMs, remoteStamp);
    }
    long NewestLocalTimestamp()
    {
        var newest=Math.Max(_app.Db.MaxUserDataUpdatedAt(),Math.Max(_app.Db.NavUpdatedAt,_app.Settings.Current.RulesUpdatedAt));
        if(_app.Db.GetValue("group_pending_rules") is { } pendingRules)
            newest=Math.Max(newest,Number(JsonNode.Parse(pendingRules)?["updated_at"]));
        return newest;
    }
    /// <summary>
    /// Cross-platform metadata match for synced feature/language caches.
    /// Whole audio files (non-CUE) match by exact path (caller) + exact byte size because TagLib and
    /// Android MediaStore can diverge by tens of seconds on VBR MP3 files without Xing/VBRI headers.
    /// CUE sub-tracks share one parent file size and therefore still require start_ms and <=1s duration match.
    /// </summary>
    internal static bool CacheTrackMatches(long trackSize, long trackDurationMs, long trackStartMs, bool isCue, long entrySize, long entryDurationMs, long entryStartMs)
    {
        if (entrySize != trackSize || entryStartMs != trackStartMs) return false;
        if (isCue || trackStartMs > 0) return Math.Abs(entryDurationMs - trackDurationMs) <= 1000;
        return true;
    }

    internal static bool CacheTrackMatches(Library.Track track, long entrySize, long entryDurationMs, long entryStartMs)
        => CacheTrackMatches(track.Size, track.DurationMs, track.StartMs ?? 0L, track.CueTrackNo is not null || track.EndMs is not null, entrySize, entryDurationMs, entryStartMs);

    internal void ApplyGroupRegisters(GroupContext context,IReadOnlyList<GroupMutation> mutations)
    {
        if(mutations.Count==0)return;
        var newest=NewestLocalTimestamp();
        if(newest==long.MaxValue)throw new GroupSyncException("clock_exhausted");
        var stamp=Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),newest+1);
        var nonCache=new List<GroupMutation>();
        var languageInputs=new List<JsonObject>();
        Dictionary<string, long>? collectionFolders = null;
        foreach(var mutation in mutations)
        {
            if (GroupUserData.IsFolderCover(mutation.Key))
            {
                _app.Library.SyncRows.Put("folder-pending", mutation.Key, mutation.Payload ?? "");
                continue;
            }
            if (GroupUserData.IsFolderPlayback(mutation.Key))
            {
                collectionFolders ??= (context.FolderCollections ?? []).ToDictionary(p => p.Value, p => p.Key, StringComparer.Ordinal);
                ApplyFolderPlaybackMutation(context, collectionFolders, mutation);
                continue;
            }
            if (GroupUserData.IsArtistCover(mutation.Key))
            {
                _app.Library.ArtistCovers.Apply(mutation, context.Match);
                continue;
            }
            if(!GroupUserData.IsCache(mutation.Key)) { nonCache.Add(mutation);continue; }
            var cache=GroupUserData.Materialize([mutation],stamp);
            if(cache["vocal_languages"] is JsonObject languages)languageInputs.Add(languages);
            foreach(var entry in Objects(cache["analysis_cache"]))
            {
                if(Number(entry["analyzer_version"])!=Analysis.AnalysisFeature.AnalyzerVersion || context.Match(Str(entry["reference"])) is not { } key || _app.Library.ByKey(key) is not { } track ||
                    !CacheTrackMatches(track,Number(entry["size"]),Number(entry["duration_ms"]),Number(entry["start_ms"])) || entry["features"] is not JsonObject data)continue;
                var json=data.ToJsonString();
                if(Analysis.FeaturesData.Parse(json)?.CurrentComplete!=true)continue;
                var signature=Analysis.AnalysisFeature.Signature(track);
                if(_app.Db.Features(key) is { Failed:false } old && old.AnalyzerVersion==Analysis.AnalysisFeature.AnalyzerVersion && old.Signature==signature && Analysis.FeaturesData.Parse(old.Data)?.CurrentComplete==true)continue;
                _app.Db.SaveFeatures(new Library.FeaturesRow(key,signature,Analysis.AnalysisFeature.AnalyzerVersion,json,false));
            }
        }
        if (mutations.Any(m => GroupUserData.IsFolderCover(m.Key))) ProjectFolderCovers(context, null);
        if(languageInputs.Count>0)_app.Db.ImportLanguagesBatch(languageInputs,context.Match);
        if(nonCache.Count==0)return;
        var changes=GroupUserData.Materialize(nonCache,stamp);
        if(nonCache.All(m=>m.Key.StartsWith("tag:",StringComparison.Ordinal) || m.Key.StartsWith("offset:",StringComparison.Ordinal)))
        {
            _applying=true;
            try
            {
                if(changes["tag_overrides"] is JsonObject tags)
                {
                    foreach(var (reference,dimsNode) in tags)
                    {
                        var matched=context.Match(reference);
                        var key=matched ?? "foreign:"+reference;
                        foreach(var (dimension,entryNode) in dimsNode!.AsObject())
                        {
                            var value=entryNode?["value"]?.GetValue<string>();
                            var existing=_app.Db.GetTagOverride(key,dimension);
                            if(existing is null || existing.Value!=value || existing.UpdatedAt!=stamp)
                                _app.Db.SetTagOverride(key,dimension,value,stamp);
                        }
                        if(matched is not null) _app.Db.Exec("DELETE FROM tag_override WHERE track_key=$k",null,("$k","foreign:"+reference));
                    }
                }
                if(changes["lyrics_offsets"] is JsonObject offsets)
                {
                    foreach(var (reference,entryNode) in offsets)
                    {
                        var matched=context.Match(reference);
                        var key=matched ?? "foreign:"+reference;
                        var value=Number(entryNode?["offset_ms"]);
                        if(value is < int.MinValue or > int.MaxValue)continue;
                        var previous=_app.Db.GetLyricsOffset(key);
                        if(previous is null || previous.OffsetMs!=(int)value || previous.UpdatedAt!=stamp)
                            _app.Db.SetLyricsOffset(key,(int)value,stamp);
                        if(previous?.OffsetMs!=value && _app.Library.ByKey(key) is { } track) _app.Lyrics.Invalidate(track);
                        if(matched is not null) _app.Db.Exec("DELETE FROM lyrics_offset WHERE track_key=$k",null,("$k","foreign:"+reference));
                    }
                }
            }
            finally { _applying=false; }
            return;
        }
        var local=NormalizeReferences(Capture(context.References,context.UnsyncedTrackKeys),context.Canonical);
        changes["format"]=2;changes["device"]=new JsonObject { ["id"]="group-projection",["name"]="同步组" };changes["written_at"]=stamp;
        var merged=Merge(local,[changes],DeviceId,stamp,retainTombstones:true);
        // Rules live in a JSON settings file. Persist intent inside the DB transaction, then apply after commit.
        if(changes["rules"] is { } rules) _app.Db.SetValue("group_pending_rules",rules.ToJsonString());
        merged.State.Remove("rules");
        _applying=true;
        try
        {
            Apply(merged,context.Match,prune:false,preserveLocalPlaylistTracks:context.UnsyncedTrackKeys);
            _app.Db.Exec("DELETE FROM sync_history WHERE replaced_at<$cutoff",null,("$cutoff",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()-30L*86_400_000));
        }
        finally { _applying=false; }
    }
    internal void ApplyPendingGroupRules()
    {
        var text=_app.Db.GetValue("group_pending_rules");if(text is null)return;
        if(!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(ApplyPendingGroupRules);return; }
        var rules=JsonNode.Parse(text)!.AsObject();var value=rules["value"]!;
        var settings=_app.Settings.Current;
        settings.ArtistSeparators=ReadStrings(value["artist_separators"]);settings.ArtistExceptions=ReadStrings(value["artist_exceptions"]);
        settings.InferFromFileName=value["infer_from_file_name"]?.GetValue<bool>()??true;
        settings.FileNameFormat=Str(value["file_name_format"]);settings.LegacyCharset=value["legacy_charset"]?.GetValue<string>();
        settings.RulesUpdatedAt=Number(rules["updated_at"]);_app.Settings.Save("sync-rules");_app.Settings.WriteNow();
        _app.Db.SetValue("group_pending_rules",null);
    }
    void AddLanguageSeeds(GroupContext context,Dictionary<string,GroupSeed> result,IReadOnlyCollection<string>? trackKeys)
    {
        foreach(var row in _app.Db.ExportLanguageRows(trackKeys))
        {
            if(!context.References.TryGetValue(row.TrackKey,out var reference))continue;
            string suffix,canonical;
            lock(_seedCacheGate)
            {
                if(_languageSeedCache.TryGetValue((row.TrackKey,row.Source),out var cached) &&
                    cached.RawData==row.Data && cached.Size==row.Size && cached.DurationMs==row.DurationMs && cached.StartMs==row.StartMs)
                {
                    suffix=cached.Suffix;canonical=cached.CanonicalPayload;
                }
                else
                {
                    var value=Library.SingingLanguage.Parse(row.Data,row.Source);
                    var payload=new JsonObject {
                        ["source"]=value.Source,["state"]=value.State,["languages"]=new JsonArray(value.Languages.Select(l=>(JsonNode?)JsonValue.Create(l)).ToArray()),
                        ["confidence"]=value.Confidence,["size"]=row.Size,["duration_ms"]=row.DurationMs,["start_ms"]=row.StartMs };
                    suffix=string.Create(CultureInfo.InvariantCulture,$"{value.Source}:{row.Size}:{row.DurationMs}:{row.StartMs}");
                    canonical=GroupUserData.Canonical(payload);
                    _languageSeedCache[(row.TrackKey,row.Source)]=new(row.Data,row.Size,row.DurationMs,row.StartMs,suffix,canonical);
                }
            }
            result[GroupUserData.TupleKey("language",reference,suffix)]=new(canonical,row.UpdatedAt);
        }
    }
    void AddFeatureSeeds(GroupContext context,Dictionary<string,GroupSeed> result,IReadOnlyCollection<string>? trackKeys)
    {
        var rows=trackKeys is null?_app.Db.AllFeatures():_app.Db.FeaturesForTracks(trackKeys);
        foreach(var row in rows)
        {
            if(row.Failed || row.AnalyzerVersion!=Analysis.AnalysisFeature.AnalyzerVersion || row.Data is null)continue;
            if(!context.References.TryGetValue(row.TrackKey,out var reference) || _app.Library.ByKey(row.TrackKey) is not { } track)continue;
            var signature=Analysis.AnalysisFeature.Signature(track);
            if(row.Signature!=signature)continue;
            var startMs=track.StartMs??0L;
            bool complete;string? suffix,canonical;
            lock(_seedCacheGate)
            {
                if(_featureSeedCache.TryGetValue(row.TrackKey,out var cached) &&
                    cached.Signature==signature && cached.AnalyzerVersion==row.AnalyzerVersion && cached.RawData==row.Data &&
                    cached.Size==track.Size && cached.DurationMs==track.DurationMs && cached.StartMs==startMs)
                {
                    complete=cached.Complete;suffix=cached.Suffix;canonical=cached.CanonicalPayload;
                }
                else
                {
                    complete=Analysis.FeaturesData.Parse(row.Data)?.CurrentComplete==true;
                    if(complete)
                    {
                        var payload=new JsonObject { ["analyzer_version"]=row.AnalyzerVersion,["size"]=track.Size,["duration_ms"]=track.DurationMs,["start_ms"]=startMs,["features"]=JsonNode.Parse(row.Data) };
                        suffix=string.Create(CultureInfo.InvariantCulture,$"{row.AnalyzerVersion}:{track.Size}:{track.DurationMs}:{startMs}");
                        canonical=GroupUserData.Canonical(payload);
                    }
                    else { suffix=null;canonical=null; }
                    _featureSeedCache[row.TrackKey]=new(signature,row.AnalyzerVersion,row.Data,track.Size,track.DurationMs,startMs,complete,suffix,canonical);
                }
            }
            if(complete)result[GroupUserData.TupleKey("features",reference,suffix!)]=new(canonical!,0);
        }
    }
    Dictionary<string,GroupSeed> FlattenUserData(GroupContext context)
    {
        var state=NormalizeReferences(Capture(context.References,context.UnsyncedTrackKeys),context.Canonical);
        if(_app.Db.GetValue("group_pending_rules") is { } rules)state["rules"]=JsonNode.Parse(rules);
        return GroupUserData.Flatten(state);
    }
    internal Dictionary<string,GroupSeed> GroupProjection(GroupContext context) => GroupProjection(context, out _);

    internal Dictionary<string,GroupSeed> GroupProjection(GroupContext context, out bool coversChanged)
    {
        var result=FlattenUserData(context);
        coversChanged = _app.Library.ArtistCovers.Project(result, context.References, context.Match);
        coversChanged |= ProjectFolderCovers(context, result);
        AddFolderPlaybackSeeds(context, result);
        AddLanguageSeeds(context,result,null);
        AddFeatureSeeds(context,result,null);
        return result;
    }
    internal Dictionary<string,GroupSeed> GroupProjectionForKeys(GroupContext context,IReadOnlyList<GroupMutation> mutations)
    {
        bool hasComplexNonCache=false, hasCovers=false;
        List<string>? simpleKeys=null;
        HashSet<string>? folderPlaybackKeys=null;
        HashSet<string>? languageTracks=null;
        HashSet<string>? featureTracks=null;
        foreach(var mutation in mutations)
        {
            if (GroupUserData.IsFolderCover(mutation.Key)) continue;
            if (GroupUserData.IsFolderPlayback(mutation.Key)) { (folderPlaybackKeys ??= new(StringComparer.Ordinal)).Add(mutation.Key); continue; }
            if (GroupUserData.IsArtistCover(mutation.Key)) { hasCovers=true; continue; }
            if(!GroupUserData.IsCache(mutation.Key))
            {
                if(GroupUserData.TryParseTagKey(mutation.Key) is { } tag && context.Canonical(tag.Reference)==tag.Reference)
                    (simpleKeys??=[]).Add(mutation.Key);
                else if(mutation.Key.StartsWith("offset:",StringComparison.Ordinal) && context.Canonical(mutation.Key[7..])==mutation.Key[7..])
                    (simpleKeys??=[]).Add(mutation.Key);
                else hasComplexNonCache=true;
                continue;
            }
            if(GroupUserData.TryParseCacheKey(mutation.Key) is not { } parsed)continue;
            if(context.Match(parsed.Reference) is not { } trackKey)continue;
            if(parsed.Kind=="language") (languageTracks??=new(StringComparer.Ordinal)).Add(trackKey);
            else (featureTracks??=new(StringComparer.Ordinal)).Add(trackKey);
        }
        var result=hasComplexNonCache?FlattenUserData(context):new Dictionary<string,GroupSeed>(StringComparer.Ordinal);
        if(!hasComplexNonCache && simpleKeys is not null)
        {
            foreach(var key in simpleKeys)
            {
                if(GroupUserData.TryParseTagKey(key) is { } tag)
                {
                    var trackKey=context.Match(tag.Reference) ?? "foreign:"+tag.Reference;
                    if(_app.Db.GetTagOverride(trackKey,tag.Dimension) is { } row)
                        result[key]=new(row.Value is null ? null : GroupUserData.Canonical(JsonValue.Create(row.Value)),row.UpdatedAt);
                }
                else if(key.StartsWith("offset:",StringComparison.Ordinal))
                {
                    var reference=key[7..];
                    var trackKey=context.Match(reference) ?? "foreign:"+reference;
                    if(_app.Db.GetLyricsOffset(trackKey) is { } row)
                        result[key]=new(GroupUserData.Canonical(JsonValue.Create(row.OffsetMs)),row.UpdatedAt);
                }
            }
        }
        if(hasCovers)_app.Library.ArtistCovers.Project(result,context.References,context.Match);
        if(folderPlaybackKeys is not null)AddFolderPlaybackSeeds(context,result,folderPlaybackKeys);
        if(languageTracks is not null)AddLanguageSeeds(context,result,languageTracks);
        if(featureTracks is not null)AddFeatureSeeds(context,result,featureTracks);
        return result;
    }
    internal void GroupProjectionChanged()
    {
        _app.Playlists.Invalidate();
        Analysis.AnalysisFeature.Current?.Invalidate();
        if(Dispatcher.UIThread.CheckAccess())Changed?.Invoke();
        else Dispatcher.UIThread.Post(()=>Changed?.Invoke());
    }
}
