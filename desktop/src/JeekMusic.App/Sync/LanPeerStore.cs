using System.Text;
using System.Text.Json.Nodes;
using JeekMusic.Infrastructure;
using JeekMusic.Platform;

namespace JeekMusic.Sync;

/// <summary>Device-local credentials, outside all group payloads and MCP diagnostic projections.</summary>
internal sealed class LanPeerStore
{
    private const string DpapiPrefix = "dpapi:";
    private static readonly byte[] TokenEntropy = Encoding.UTF8.GetBytes("JeekMusic.LanPeerStore.Token.v1");

    readonly Lock gate=new();
    readonly string path;

    public LanPeerStore() : this(Path.Combine(AppPaths.DataDir,"sync-peers.json")) { }
    internal LanPeerStore(string storePath) { path=storePath; }

    static string ProtectToken(string token)
    {
        if(string.IsNullOrEmpty(token) || token.StartsWith(DpapiPrefix,StringComparison.Ordinal))return token;
        return DpapiPrefix+Convert.ToBase64String(Win32.ProtectCurrentUser(Encoding.UTF8.GetBytes(token),TokenEntropy));
    }

    static string UnprotectToken(string stored)
    {
        if(!stored.StartsWith(DpapiPrefix,StringComparison.Ordinal))return stored;
        var cipher=Convert.FromBase64String(stored[DpapiPrefix.Length..]);
        return Encoding.UTF8.GetString(Win32.UnprotectCurrentUser(cipher,TokenEntropy));
    }

    static JsonObject ProtectPeerForDisk(JsonObject connection)
    {
        var copy=connection.DeepClone().AsObject();
        if(copy["token"] is JsonValue v && v.TryGetValue<string>(out var token) && !string.IsNullOrEmpty(token))
            copy["token"]=ProtectToken(token);
        return copy;
    }

    static JsonObject UnprotectPeerFromDisk(JsonObject stored)
    {
        var copy=stored.DeepClone().AsObject();
        if(copy["token"] is JsonValue v && v.TryGetValue<string>(out var token) && !string.IsNullOrEmpty(token))
            copy["token"]=UnprotectToken(token);
        return copy;
    }

    void Write(JsonObject state)
    {
        var temporary=path+".tmp";var bytes=Encoding.UTF8.GetBytes(state.ToJsonString());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using(var file=new FileStream(temporary,FileMode.Create,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough)) { file.Write(bytes);file.Flush(true); }
        if(!File.ReadAllBytes(temporary).AsSpan().SequenceEqual(bytes))throw new IOException("PC settings verification failed");
        if(File.Exists(path))File.Replace(temporary,path,path+".prev");else File.Move(temporary,path);
    }
    JsonObject Read()
    {
        if(!File.Exists(path))return new() { ["peers"]=new JsonObject() };
        return JsonNode.Parse(File.ReadAllText(path))!.AsObject();
    }
    public JsonObject Connection(string peerId)
    {
        lock(gate)
        {
            var entry=Read()["peers"]?[peerId] as JsonObject ?? throw new ArgumentException("Unknown PC connection");
            return UnprotectPeerFromDisk(entry);
        }
    }
    public JsonArray List()
    {
        lock(gate)
        {
            var peers=Read()["peers"]!.AsObject();
            return new(peers.Select(p=>(JsonNode)new JsonObject { ["peerId"]=p.Key,["host"]=p.Value!["host"]?.DeepClone(),
                ["port"]=p.Value["port"]?.DeepClone(),["name"]=p.Value["name"]?.DeepClone() }).ToArray());
        }
    }
    public void Save(string peerId,JsonObject connection)
    {
        lock(gate)
        {
            var state=Read();var peers=state["peers"]!.AsObject();
            if(!peers.ContainsKey(peerId) && peers.Count>=32)throw new ArgumentException("PC connection limit reached");
            peers[peerId]=ProtectPeerForDisk(connection);Write(state);
        }
    }
    public string SavePaired(JsonObject connection)
    {
        lock(gate)
        {
            var entries=Read()["peers"]!.AsObject();
            var existing=entries.FirstOrDefault(p=>p.Value?["pin"]?.ToString()==connection["pin"]?.ToString());
            var peer=existing.Key??Guid.NewGuid().ToString("N");
            var merged=existing.Value is JsonObject obj?UnprotectPeerFromDisk(obj):new JsonObject();
            foreach(var pair in connection)merged[pair.Key]=pair.Value?.DeepClone();
            Save(peer,merged);return peer;
        }
    }
    public void Forget(string peerId) { lock(gate) { var state=Read();state["peers"]!.AsObject().Remove(peerId);Write(state); } }
    public static (JsonObject Connection,string Invitation) Invitation(string value,string actorId)
    {
        static ArgumentException Invalid()=>new("Invalid PC invitation");
        if(value.Length is <1 or >450 || value.Any(c=>c<=' ' || c>='\u007f') || !Uri.TryCreate(value,UriKind.Absolute,out var uri) || uri.Scheme!="jeeklan" || uri.Port is <1 or >65535 || uri.UserInfo.Length>0 || uri.Query.Length>0 || uri.Fragment.Length>0)throw Invalid();
        if(uri.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.Dns) || uri.Host.Length>253)throw Invalid();
        var parts=uri.AbsolutePath.Split('/');
        if(parts.Length!=3 || parts.Skip(1).Any(p=>p.Length!=64 || p.Any(c=>c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))))throw Invalid();
        return (new() { ["host"]=uri.Host,["port"]=uri.Port,["pin"]=parts[1],["deviceId"]=actorId },parts[2]);
    }
}
