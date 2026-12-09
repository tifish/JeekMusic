using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;

namespace JeekMusic.Core.Tests;

public sealed class GroupTranscriptTests
{
    [Fact] public void SharedBusinessIngressRejectsPermissiveJsonAndKeepsCacheVersionsSeparate()
    {
        var fixture=SharedCases.Load("sync-group-business.json");
        foreach(var row in fixture["invalid"]!.AsArray().OfType<JsonObject>())
        {
            var mutation=new GroupMutation("group-a",1,row["key"]!.GetValue<string>(),new(new(1,0),"pc-a","inc-a",1),row["payload"]!.GetValue<string>());
            Assert.ThrowsAny<Exception>(()=>GroupUserData.Materialize([mutation],2));
        }
        var seeds=GroupUserData.Flatten(fixture["cacheState"]!.AsObject());Assert.Equal(3,seeds.Count);
        var mutations=seeds.Select((pair,index)=>new GroupMutation("group-a",1,pair.Key,new(new(pair.Value.EditedAtMs,0),"pc-a","inc-a",index+1),pair.Value.Payload)).ToArray();
        var actual=GroupUserData.Flatten(GroupUserData.Materialize(mutations,500));
        Assert.Equal(seeds.ToDictionary(p=>p.Key,p=>p.Value.Payload),actual.ToDictionary(p=>p.Key,p=>p.Value.Payload));
        Assert.All(seeds.Keys,key=>Assert.False(GroupUserData.DeletesWhenMissing(key)));
    }
    [Fact] public void SharedFingerprintsMatchCrossPlatformVectors()
    {
        var fixture=SharedCases.Load("sync-group-transcript.json");
        foreach(var row in fixture["fingerprints"]!.AsArray().OfType<JsonObject>())
            Assert.Equal(row["expected"]!.GetValue<string>(),MeshJournal.Fingerprint(GroupSyncContract.ReadMutation(row["mutation"]!.AsObject())));
    }

    [Fact] public void CanonicalValuesUseUtf16TupleLengthsAndNeverIncludeLegacyTimestamps()
    {
        var reference="collection:music/曲目🎵.flac";
        var state=JsonNode.Parse("""{"playlists":[{"uid":"list-a","name":"<test>/曲目🎵","items":[],"updated_at":1}],"tag_overrides":{}}""")!.AsObject();
        state["tag_overrides"]![reference]=new JsonObject { ["MOOD"]=new JsonObject { ["value"]="SPORT",["updated_at"]=1L } };
        var seeds=GroupUserData.Flatten(state);
        Assert.Contains(GroupUserData.TupleKey("tag",reference,"MOOD"),seeds.Keys);
        Assert.DoesNotContain("updated_at",seeds["playlist:list-a"].Payload!);
        var mutations=seeds.Select((p,index)=>new GroupMutation("group-a",1,p.Key,new(new(1,0),"pc-a","inc-a",index+1),p.Value.Payload));
        var restored=GroupUserData.Flatten(GroupUserData.Materialize(mutations,200));
        Assert.Equal(seeds.ToDictionary(p=>p.Key,p=>p.Value.Payload),restored.ToDictionary(p=>p.Key,p=>p.Value.Payload));
    }
}
