using System.Text.Json.Nodes;
using Avalonia.Headless;
using JeekMusic.Analysis;
using JeekMusic.Automation;
using JeekMusic.Core.Queue;
using JeekMusic.Library;
using JeekMusic.Settings;

namespace JeekMusic.App.Tests;

[Collection("Avalonia UI")]
public sealed class SingingLanguageTests
{
    [Fact]
    public async Task PairedMetadataExchangesBothSourcesAndRestoreAutoWithoutResurrection()
    {
        using var session=HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(()=> {
            using var h=new PlayingVisibilityTests.Harness("Language exchange fixture");
            var track=h.Track(5); var db=h.App.Db;
            var refs=new Dictionary<string,string> { [track.TrackKey]="fixture/song.wav" };
            db.SaveLanguage(track,new("known",["en"],"AUTO",.95),"AUTO");
            db.SaveLanguage(track,SingingLanguage.Manual("CHINESE"),"MANUAL");
            var prior=db.ExportLanguages(refs);
            Assert.Equal(2,prior["items"]!["fixture/song.wav"]!.AsArray().Count);
            db.SaveLanguage(track,null,"MANUAL");
            Assert.False(db.ImportLanguages(prior,_=>track.TrackKey));
            Assert.True(db.Languages([track])[track.TrackKey].Matches("ENGLISH"));
            var remote=db.ExportLanguages(refs);
            var manual=remote["items"]!["fixture/song.wav"]!.AsArray().OfType<JsonObject>().Single(r=>r["source"]!.GetValue<string>()=="MANUAL");
            manual["state"]="known"; manual["languages"]=new JsonArray("zh","en"); manual["updated_at"]=manual["updated_at"]!.GetValue<long>()+10;
            Assert.True(db.ImportLanguages(remote,_=>track.TrackKey));
            Assert.True(db.Languages([track])[track.TrackKey].Matches("CHINESE"));
            Assert.True(db.Languages([track])[track.TrackKey].Matches("ENGLISH"));
            manual["size"]=track.Size+1; manual["updated_at"]=manual["updated_at"]!.GetValue<long>()+10;
            Assert.False(db.ImportLanguages(remote,_=>track.TrackKey));
            manual["size"]=track.Size; manual["languages"]=new JsonArray("not-a-language");
            Assert.Throws<ArgumentException>(()=>db.ImportLanguages(remote,_=>track.TrackKey));
            Assert.True(db.Languages([track])[track.TrackKey].Matches("CHINESE"));
            var conflict=db.ExportLanguages(refs);
            var equal=conflict["items"]!["fixture/song.wav"]!.AsArray().OfType<JsonObject>().Single(r=>r["source"]!.GetValue<string>()=="MANUAL");
            equal["state"]="unknown"; equal["languages"]=new JsonArray();
            Assert.True(db.ImportLanguages(conflict,_=>track.TrackKey));
            Assert.Equal("unknown",db.Languages([track])[track.TrackKey].State);
            manual["languages"]=new JsonArray("zh","en"); manual["updated_at"]=equal["updated_at"]!.GetValue<long>();
            Assert.False(db.ImportLanguages(remote,_=>track.TrackKey));
        },default);
    }
    [Theory]
    [InlineData("CHINESE",true,false,false,true)]
    [InlineData("ENGLISH",false,true,true,false)]
    [InlineData("CHINESE_ENGLISH",true,false,true,false)]
    [InlineData("OTHER",false,true,false,true)]
    [InlineData("INSTRUMENTAL",false,false,false,false)]
    [InlineData("UNKNOWN",false,false,false,false)]
    public void FiltersUseKnownVocalLanguagesAndNeverAssignUnknownToNegatives(string value,bool chinese,bool nonChinese,bool english,bool nonEnglish)
    {
        var result=SingingLanguage.Manual(value);
        Assert.Equal(chinese,result.Matches("CHINESE")); Assert.Equal(nonChinese,result.Matches("NON_CHINESE"));
        Assert.Equal(english,result.Matches("ENGLISH")); Assert.Equal(nonEnglish,result.Matches("NON_ENGLISH"));
        Assert.True(new SingingLanguage("known",["yue"],"AUTO").Matches("CHINESE"));
    }
    [Fact]
    public void PipelineUsesAudioResultsDespiteOppositeTitleAndMissingAnalysis()
    {
        Track Song(long id,string title)=>new() { Id=id,FolderId=1,TrackKey=id.ToString(),Title=title,FileName=$"{id}.flac",Dir="",ArtistDisplay="中文 English" };
        Track[] songs=[Song(1,"English title"),Song(2,"中文歌名"),Song(3,"123"),Song(4,"中文 English 未识别")];
        var folder=new LibraryFolder { Id=1,VolumeId="fixture",PathInVolume="\\",Root="Z:\\",DisplayName="Fixture" };
        var languages=new Dictionary<string,SingingLanguage> { ["1"]=SingingLanguage.Manual("CHINESE"),["2"]=SingingLanguage.Manual("ENGLISH"),["3"]=SingingLanguage.Manual("CHINESE_ENGLISH") };
        var snapshot=new LibrarySnapshot([folder],songs,new Dictionary<string,SongTags> { ["3"]=new("SPORT","VOCAL",null,false,true,false) },languages);
        var source=new QueueSource.Folder(1,"",true);
        Assert.Equal(new long[] {1,3},ListBuilder.Tracks(snapshot,source,new() { TagFilter=["CHINESE"] },null).Select(t=>t.Id));
        Assert.Equal(new long[] {2},ListBuilder.Tracks(snapshot,source,new() { TagFilter=["NON_CHINESE"] },null).Select(t=>t.Id));
        Assert.Equal(new long[] {1},ListBuilder.Tracks(snapshot,source,new() { TagFilter=["CHINESE","NON_ENGLISH","UNANNOTATED"] },null).Select(t=>t.Id));
        Assert.Equal(new long[] {3},ListBuilder.Tracks(snapshot,source,new() { TagFilter=["CHINESE","ENGLISH","VOCAL","MANUAL"] },null).Select(t=>t.Id));
        Assert.Equal(4,ListBuilder.Tracks(snapshot,source,new(),null).Count);
        Assert.Null(ListBuilder.FilterOf(snapshot,[]));
    }
    static JsonObject Sample(string? language,double probability,bool speech=true,double vocal=0)=>new() {
        ["language"]=language,["probability"]=probability,["speechConfirmed"]=speech,["vocalScore"]=vocal };
    [Fact]
    public void AudioEvidenceRequiresSpeechAndRepeatedOrStrongLanguageSupport()
    {
        var uncertain=SingingLanguageService.Aggregate(new JsonArray((JsonNode)Sample("zh",.75)));
        Assert.Equal("unknown",uncertain.State); Assert.False(uncertain.Matches("NON_ENGLISH"));
        var repeated=SingingLanguageService.Aggregate(new JsonArray((JsonNode)Sample("zh",.75),(JsonNode)Sample("zh",.7)));
        Assert.True(repeated.Matches("CHINESE"));
        var mixed=SingingLanguageService.Aggregate(new JsonArray((JsonNode)Sample("zh",.95),(JsonNode)Sample("en",.97)));
        Assert.True(mixed.Matches("CHINESE")); Assert.True(mixed.Matches("ENGLISH"));
        Assert.False(mixed.Matches("NON_CHINESE")); Assert.False(mixed.Matches("NON_ENGLISH"));
        var noSpeech=SingingLanguageService.Aggregate(new JsonArray((JsonNode)Sample("zh",.99,false),(JsonNode)Sample("en",.99,false)));
        Assert.Equal("unknown",noSpeech.State);
        var instrumental=SingingLanguageService.Aggregate(new JsonArray((JsonNode)Sample(null,0,false,-4),(JsonNode)Sample(null,0,false,-4)));
        Assert.Equal("instrumental",instrumental.State); Assert.False(instrumental.Matches("NON_CHINESE"));
    }
    [Theory] [InlineData(1000)] [InlineData(5000)] [InlineData(25000)] [InlineData(50000)] [InlineData(180000)]
    public void SamplingIsBoundedNonoverlappingAndRespectsLogicalCueTrack(long duration)
    {
        var track=new Track { TrackKey="cue",Title="",FileName="track.flac",ArtistDisplay="",Dir="",StartMs=90000,EndMs=90000+duration,DurationMs=duration };
        var windows=SingingLanguageService.Windows(track);
        Assert.InRange(windows.Count,0,3); Assert.True(windows.Sum(w=>w.EndMs-w.StartMs)<=60000);
        for(var i=0;i<windows.Count;i++) {
            Assert.InRange(windows[i].StartMs,90000,90000+duration);
            Assert.InRange(windows[i].EndMs,windows[i].StartMs+1,90000+duration);
            if(i>0) Assert.True(windows[i].StartMs>=windows[i-1].EndMs);
        }
    }
    [Fact]
    public async Task UiServiceMcpOverridesRefreshRestoreAutoAndIgnoreTitles()
    {
        using var session=HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(()=> {
            using var h=new PlayingVisibilityTests.Harness("中文歌名");
            var t=h.Track(5);
            h.Vm.ToggleTag("CHINESE"); h.Wait(()=>!h.Vm.ComputingRows); Assert.Empty(h.Rows);
            h.App.Db.SaveLanguage(t,new("known",["en"],"AUTO",.95),"AUTO");
            h.App.Library.RebuildSnapshot(); h.Pump();
            Assert.Empty(h.Rows);
            h.Tools.Call("singing_language",new() { ["action"]="set",["trackIds"]=new JsonArray(t.Id),["value"]="CHINESE_ENGLISH" });
            h.Wait(()=>!h.Vm.ComputingRows && h.Rows.Count==1);
            h.Vm.ToggleTag("ENGLISH"); h.Wait(()=>!h.Vm.ComputingRows); Assert.Single(h.Rows);
            h.Vm.ToggleTag("NON_CHINESE"); h.Wait(()=>!h.Vm.ComputingRows); Assert.Empty(h.Rows);
            h.Tools.Call("singing_language",new() { ["action"]="set",["trackIds"]=new JsonArray(t.Id),["value"]="AUTO" });
            h.Wait(()=>!h.Vm.ComputingRows && h.Rows.Count==1);
            Assert.Equal("AUTO",h.App.SingingLanguages.Result(t)!.Source);
            Assert.True(h.App.SingingLanguages.Result(t)!.Matches("ENGLISH"));
            var status=h.Tools.Call("singing_language",new() { ["action"]="status",["trackIds"]=new JsonArray(t.Id) });
            Assert.Equal("en",status["tracks"]!["items"]![0]!["language"]!["languages"]![0]!.GetValue<string>());
            var filters=h.Vm.TagFilter.ToArray();
            Assert.Equal(1,h.Tools.Call("search_tracks",new() { ["tags"]=new JsonArray("NON_CHINESE") })["total"]!.GetValue<int>());
            Assert.Equal(filters,h.Vm.TagFilter);
            Assert.Throws<ArgumentException>(()=>h.Tools.Call("song_filter",new() { ["action"]="set",["tags"]=new JsonArray("CHINESE","NON_CHINESE") }));
            Assert.Throws<ArgumentException>(()=>h.Tools.Call("singing_language",new() { ["action"]="set",["trackIds"]=new JsonArray(t.Id,99999L),["value"]="CHINESE" }));
            Assert.Equal("AUTO",h.App.SingingLanguages.Result(t)!.Source);
            Assert.Throws<ArgumentException>(()=>h.Tools.Call("singing_language",new() { ["action"]="status",["force"]=true }));
            Assert.False(h.Player.IsPlaying); Assert.Empty(h.Player.Queue.Items);
            h.Vm.ClearFilterCommand.Execute(null); h.Wait(()=>!h.Vm.ComputingRows); Assert.Equal(260,h.Rows.Count);
            return 0;
        },CancellationToken.None);
    }
    [Fact]
    public void PersistedResultsRestoreAndSignatureChangesInvalidateAutomaticAndManual()
    {
        var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".db");
        try {
            Track track;
            using(var db=new LibraryDb(path)) {
                var f=db.AddFolder("test","\\","Z:\\","fixture");
                using(var tx=db.Begin()) {
                    db.ReplaceFile(tx,f,"","audio.wav",[new() { FolderId=f,TrackKey="fixture",Title="misleading title",FileName="audio.wav",Dir="",ArtistDisplay="",Mtime=42,Size=100,DurationMs=50000 }]); tx.Commit();
                }
                track=db.AllTracks().Single();
                db.SaveLanguage(track,new("known",["en"],"AUTO",.95),"AUTO");
                db.SaveLanguage(track,SingingLanguage.Manual("CHINESE"),"MANUAL");
            }
            using(var db=new LibraryDb(path)) {
                Assert.True(db.Languages([track])[track.TrackKey].Matches("CHINESE"));
                db.SaveLanguage(track,null,"MANUAL"); Assert.True(db.Languages([track])[track.TrackKey].Matches("ENGLISH"));
                db.Exec("UPDATE track SET mtime=43"); Assert.Empty(db.Languages(db.AllTracks()));
                db.Exec("DELETE FROM track"); Assert.Equal(0L,db.Scalar("SELECT count(*) FROM track_language"));
            }
        } finally { File.Delete(path); }
    }
    [Fact]
    public void CoverageCountsEffectiveResultsAndPendingVersionsRatherThanTaskProgress()
    {
        using var db=new LibraryDb(":memory:");var folder=db.AddFolder("fixture","\\","Z:\\","fixture");
        using(var tx=db.Begin()) {
            for(var i=1;i<=5;i++) db.ReplaceFile(tx,folder,"",$"{i}.wav",[new() { FolderId=folder,TrackKey=$"{i}",Title="Fixture",FileName=$"{i}.wav",Dir="",ArtistDisplay="",Mtime=42,Size=100,DurationMs=50000 }]);
            tx.Commit();
        }
        var tracks=db.AllTracks().OrderBy(t=>t.TrackKey).ToArray();
        db.SaveLanguage(tracks[0],new("known",["en"],"AUTO"),"AUTO");
        db.SaveLanguage(tracks[0],SingingLanguage.Manual("CHINESE"),"MANUAL");
        db.SaveLanguage(tracks[1],new("unknown",[],"AUTO"),"AUTO");
        db.SaveLanguage(tracks[2],new("instrumental",[],"AUTO"),"AUTO");
        db.SaveLanguage(tracks[3],null,"MANUAL"); // Restore-auto without evidence is pending.
        db.SaveLanguage(tracks[4],new("known",["en"],"AUTO"),"AUTO");
        db.Exec("UPDATE track SET size=size+1 WHERE track_key=$k",null,("$k",tracks[4].TrackKey));
        var coverage=db.LanguageCoverage();
        Assert.Equal(5,coverage["totalTracks"]!.GetValue<int>());
        Assert.Equal(3,coverage["validCachedTracks"]!.GetValue<int>());
        Assert.Equal(2,coverage["pendingTracks"]!.GetValue<int>());
        Assert.Equal(1,coverage["knownTracks"]!.GetValue<int>());
        Assert.Equal(1,coverage["unknownTracks"]!.GetValue<int>());
        Assert.Equal(1,coverage["instrumentalTracks"]!.GetValue<int>());
        Assert.Equal(1,coverage["manualTracks"]!.GetValue<int>());
        Assert.Equal(2,coverage["automaticTracks"]!.GetValue<int>());
    }
    [Fact]
    public void UpdatingAnExistingTrackDoesNotCascadeDeleteAutomaticManualOrRestoreAutoRecords()
    {
        var path=Path.Combine(Path.GetTempPath(),"jeek-language-retain-"+Guid.NewGuid()+".db");
        try {
            using var db=new LibraryDb(path);var folder=db.AddFolder("test","\\","Z:\\","fixture");
            using(var tx=db.Begin()) { db.ReplaceFile(tx,folder,"","A.wav",[new() { FolderId=folder,TrackKey="fixture",Title="A",FileName="A.wav",Dir="",ArtistDisplay="",Mtime=42,Size=100,DurationMs=50000 }]);tx.Commit(); }
            var track=db.AllTracks().Single();
            Track Replacement(string title,long size)=>new() { Id=track.Id,FolderId=folder,TrackKey=track.TrackKey,Title=title,FileName=track.FileName,Dir="",ArtistDisplay="",Mtime=track.Mtime,Size=size,DurationMs=track.DurationMs };
            db.SaveLanguage(track,new("known",["en"],"AUTO",.95),"AUTO");db.SaveLanguage(track,SingingLanguage.Manual("CHINESE"),"MANUAL");
            using(var tx=db.Begin()) { db.ReplaceFile(tx,folder,"","A.wav",[Replacement("Updated title",100)]);tx.Commit(); }
            Assert.Equal(2L,db.Scalar("SELECT count(*) FROM track_language"));
            Assert.True(db.Languages(db.AllTracks())[track.TrackKey].Matches("CHINESE"));
            db.SaveLanguage(track,null,"MANUAL");
            using(var tx=db.Begin()) { db.ReplaceFile(tx,folder,"","A.wav",[track]);tx.Commit(); }
            Assert.Equal(2L,db.Scalar("SELECT count(*) FROM track_language"));Assert.True(db.Languages(db.AllTracks())[track.TrackKey].Matches("ENGLISH"));
            using(var tx=db.Begin()) { db.ReplaceFile(tx,folder,"","A.wav",[Replacement("Updated title",101)]);tx.Commit(); }
            Assert.Equal(2L,db.Scalar("SELECT count(*) FROM track_language"));Assert.Empty(db.Languages(db.AllTracks()));
            using(var tx=db.Begin()) { db.DeleteFile(tx,folder,"A.wav");tx.Commit(); }
            Assert.Equal(0L,db.Scalar("SELECT count(*) FROM track_language"));
        } finally { File.Delete(path); }
    }
    [Fact]
    public void BatchLanguageImportHandlesDuplicateDurationVariantsAndStaysFastOnLargeLibrary()
    {
        using var db=new LibraryDb(":memory:");
        var folder=db.AddFolder("test","\\","Z:\\","fixture");
        var refs=new Dictionary<string,string>(StringComparer.Ordinal);
        using(var tx=db.Begin()) {
            for(var i=0;i<1500;i++) {
                var file=$"song-{i:D4}.mp3";
                db.ReplaceFile(tx,folder,"",file,[new() { FolderId=folder,TrackKey=file,Title=file,FileName=file,Dir="",ArtistDisplay="Artist",Mtime=100,Size=50000+i,DurationMs=200000 }]);
                refs[file]="collection:c1/"+file;
            }
            tx.Commit();
        }
        var reverse=refs.ToDictionary(p=>p.Value,p=>p.Key,StringComparer.Ordinal);
        var inputs=new List<JsonObject>();
        for(var i=0;i<200;i++) {
            var reference="collection:c1/"+$"song-{i:D4}.mp3";
            // Simulate two AUTO cache entries for the same track with slight duration difference (PC vs mobile decoder).
            inputs.Add(new JsonObject { ["version"]=1,["items"]=new JsonObject { [reference]=new JsonArray((JsonNode)new JsonObject {
                ["source"]="AUTO",["state"]="known",["languages"]=new JsonArray("zh"),["confidence"]=0.92,["updated_at"]=1000L,["size"]=50000L+i,["duration_ms"]=200000L,["start_ms"]=0L }) } });
            inputs.Add(new JsonObject { ["version"]=1,["items"]=new JsonObject { [reference]=new JsonArray((JsonNode)new JsonObject {
                ["source"]="AUTO",["state"]="known",["languages"]=new JsonArray("en"),["confidence"]=0.95,["updated_at"]=2000L,["size"]=50000L+i,["duration_ms"]=200026L,["start_ms"]=0L }) } });
        }
        var sw=System.Diagnostics.Stopwatch.StartNew();
        Assert.True(db.ImportLanguagesBatch(inputs,r=>reverse.GetValueOrDefault(r)));
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds<3000,$"Batch import took {sw.ElapsedMilliseconds}ms");
        var exported=db.ExportLanguages(refs);
        Assert.Equal(200,exported["items"]!.AsObject().Count);
        var subsetRows=db.ExportLanguageRows(["song-0000.mp3","song-0001.mp3"]);
        Assert.Equal(2,subsetRows.Count);
        Assert.All(subsetRows,r=>Assert.Equal("known",SingingLanguage.Parse(r.Data,r.Source).State));
        Assert.Equal("en",SingingLanguage.Parse(subsetRows.Single(r=>r.TrackKey=="song-0000.mp3").Data,"AUTO").Languages.Single());
    }
    [Fact]
    public async Task FailedCacheWriteRetriesUserChangesButCannotAcknowledgeFailedUserWrites()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(() => {
            using var h = new PlayingVisibilityTests.Harness();
            var sync = new JeekMusic.Sync.SyncFeature();
            sync.AttachForTests(h.App, "pc-test-1");
            var rows = h.App.Library.SyncRows;
            var reference = "collection:music/a.mp3";
            var key = JeekMusic.Core.Sync.GroupUserData.TupleKey("features", reference, "7:1:2:0");
            JsonObject Mutation(string name, string payload, int seq) =>
                JeekMusic.Core.Sync.GroupSyncContract.WriteMutation(new("mesh", 1, name,
                    new(new(2000 + seq, 0), "phone", "inc", seq), payload));
            JsonObject Push(params JsonNode[] mutations) => h.App.GroupSync.HandleMesh("mesh_push", "phone",
                new JsonObject { ["meshSyncProtocol"] = 1, ["mutations"] = new JsonArray(mutations) }, commit => commit());
            h.App.Db.Exec("""
                CREATE TEMP TRIGGER refuse_cache BEFORE INSERT ON sync_group_row
                WHEN NEW.kind='register:mesh' AND NEW.key GLOB 'features:*'
                BEGIN SELECT RAISE(ABORT,'cache rejected'); END
                """);
            var reply = Push(Mutation("artist-cover:周深", "\"collection:music/a.mp3\"", 1),
                Mutation(key, """{"analyzer_version":7,"duration_ms":2,"features":{},"size":1,"start_ms":0}""", 2));
            Assert.Equal(2, reply["accepted"]!.GetValue<int>());
            Assert.Equal(1, reply["applied"]!.GetValue<int>());
            Assert.NotNull(rows.Read("register:mesh", "artist-cover:周深"));
            Assert.Null(rows.Read("register:mesh", key));
            Assert.Equal(1L, h.App.GroupSync.Status()["storage"]!["cacheWriteRetries"]!.GetValue<long>());
            h.App.Db.Exec("""
                CREATE TEMP TRIGGER refuse_user BEFORE INSERT ON sync_group_row
                WHEN NEW.kind='register:mesh' AND NEW.key='artist-cover:其他'
                BEGIN SELECT RAISE(ABORT,'user rejected'); END
                """);
            Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => Push(Mutation("artist-cover:其他", "\"collection:music/b.mp3\"", 3)));
            Assert.Null(rows.Read("register:mesh", "artist-cover:其他"));
            h.Pump();
        }, default);
    }

    [Fact]
    public async Task GroupSyncHandlesCachePushOffUiThreadAndProjectsKeysEquivalently()
    {
        using var session=HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(()=> {
            using var h=new PlayingVisibilityTests.Harness();
            var sync=new JeekMusic.Sync.SyncFeature();
            sync.AttachForTests(h.App,"pc-test-1");
            var uiThreadId=Environment.CurrentManagedThreadId;
            static T RunOnBackgroundThread<T>(int uiThread,Func<T> action)
            {
                T result=default!; Exception? error=null;
                var thread=new Thread(()=> {
                    try { Assert.NotEqual(uiThread,Environment.CurrentManagedThreadId); result=action(); }
                    catch(Exception ex) { error=ex; }
                }) { IsBackground=true };
                thread.Start(); thread.Join();
                if(error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                return result;
            }
            var groupId=JeekMusic.Core.Sync.MeshJournal.MeshGroupId;
            var context=sync.PrepareGroupContext(h.App.GroupSync.Bindings());
            var mutations=new JsonArray();
            long seq=1;
            for(var i=0;i<150;i++) {
                var track=h.Track(i);
                var reference=context.References[track.TrackKey];
                var payload=JeekMusic.Core.Sync.GroupUserData.Canonical(new JsonObject {
                    ["source"]="AUTO",["state"]="known",["languages"]=new JsonArray("zh"),["confidence"]=0.95,
                    ["size"]=track.Size,["duration_ms"]=track.DurationMs+25,["start_ms"]=track.StartMs??0L });
                var key=JeekMusic.Core.Sync.GroupUserData.TupleKey("language",reference,$"AUTO:{track.Size}:{track.DurationMs+25}:{track.StartMs??0L}");
                var mutation=new JeekMusic.Core.Sync.GroupMutation(groupId,1,key,new(new(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+i,0),"phone-1","phone-inc-1",seq++),payload);
                mutations.Add((JsonNode)JeekMusic.Core.Sync.GroupSyncContract.WriteMutation(mutation));
            }
            var pushReq=new JsonObject { ["meshSyncProtocol"]=1,["mutations"]=mutations };
            var sw=System.Diagnostics.Stopwatch.StartNew();
            var reply=RunOnBackgroundThread(uiThreadId,()=>h.App.GroupSync.HandleMesh("mesh_push","phone-1",pushReq,commit=>commit()));
            sw.Stop();
            Assert.Equal(150,reply["accepted"]!.GetValue<int>());
            Assert.True(sw.ElapsedMilliseconds<5000,$"Background mesh_push took {sw.ElapsedMilliseconds}ms");
            var full=sync.GroupProjection(context);
            var sampleMutations=mutations.OfType<JsonObject>().Take(20).Select(JeekMusic.Core.Sync.GroupSyncContract.ReadMutation).ToArray();
            var partial=sync.GroupProjectionForKeys(context,sampleMutations);
            foreach(var m in sampleMutations)
                Assert.Equal(full.GetValueOrDefault(m.Key),partial.GetValueOrDefault(m.Key));
            var langs=h.App.Db.Languages([h.Track(0),h.Track(149)]);
            Assert.True(langs[h.Track(0).TrackKey].Matches("CHINESE"));
            Assert.True(langs[h.Track(149).TrackKey].Matches("CHINESE"));
            h.Pump();
        },default);
    }
}
