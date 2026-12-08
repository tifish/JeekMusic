using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace JeekMusic.Core.Sync;

/// <summary>
/// Pure cryptographic and merge helpers for decentralized mesh authorization and peer directory gossip.
/// Shared semantics with Android MeshTrust.kt.
/// </summary>
public static class MeshTrust
{
    public const int MaxDirectoryEntries = 64;
    public const int MaxRevokedEntries = 128;
    public const int MaxAcceptedKeys = 4;

    public static bool IsValidHex64(string? value)
        => value is { Length: 64 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public static bool IsValidHex32(string? value)
        => value is { Length: 32 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public static bool IsValidDeviceId(string? value)
        => value is { Length: >= 1 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static string GenerateKeyHex() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    public static string GenerateIdHex() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public static string ComputeAuthProof(string meshKeyHex, string nonce, string clientDeviceId, string serverPin)
    {
        if (!IsValidHex64(meshKeyHex)) throw new ArgumentException("Invalid mesh key");
        if (!IsValidHex64(nonce)) throw new ArgumentException("Invalid mesh challenge nonce");
        if (!IsValidDeviceId(clientDeviceId)) throw new ArgumentException("Invalid client device id");
        if (!IsValidHex64(serverPin)) throw new ArgumentException("Invalid server fingerprint");
        var key = Convert.FromHexString(meshKeyHex);
        var message = Encoding.UTF8.GetBytes($"jeekmusic-mesh-auth-v1:{nonce}:{clientDeviceId}:{serverPin}");
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, message));
    }

    public static bool VerifyAuthProof(IEnumerable<string> meshKeysHex, string nonce, string clientDeviceId, string serverPin, string proof)
    {
        if (!IsValidHex64(proof) || !IsValidHex64(nonce) || !IsValidDeviceId(clientDeviceId) || !IsValidHex64(serverPin))
            return false;
        var provided = Convert.FromHexString(proof);
        var message = Encoding.UTF8.GetBytes($"jeekmusic-mesh-auth-v1:{nonce}:{clientDeviceId}:{serverPin}");
        foreach (var hex in meshKeysHex)
        {
            if (!IsValidHex64(hex)) continue;
            var expected = HMACSHA256.HashData(Convert.FromHexString(hex), message);
            if (CryptographicOperations.FixedTimeEquals(expected, provided))
                return true;
        }
        return false;
    }

    static string S(JsonNode? n) => n?.GetValue<string>() ?? "";
    static long N(JsonNode? n) => SyncMerge.Number(n);

    public sealed record MergeResult(
        JsonObject Directory,
        JsonObject Revoked,
        IReadOnlyList<JsonObject> DiscoveredConnectablePeers,
        IReadOnlyList<string> NewlyRevokedDeviceIds);

    public static MergeResult MergeDirectory(
        JsonObject localDirectory,
        JsonObject localRevoked,
        JsonObject? remoteDirectory,
        JsonObject? remoteRevoked,
        string localDeviceId,
        string introducerName)
    {
        var mergedRevoked = new JsonObject();
        foreach (var pair in localRevoked)
            if (IsValidDeviceId(pair.Key)) mergedRevoked[pair.Key] = N(pair.Value);

        var newlyRevoked = new List<string>();
        if (remoteRevoked is not null)
        {
            foreach (var pair in remoteRevoked)
            {
                if (!IsValidDeviceId(pair.Key) || pair.Key == localDeviceId) continue;
                var ts = N(pair.Value);
                if (ts <= 0) continue;
                var old = mergedRevoked[pair.Key] is { } existing ? N(existing) : 0L;
                if (ts > old)
                {
                    mergedRevoked[pair.Key] = ts;
                    if (old == 0L) newlyRevoked.Add(pair.Key);
                }
            }
        }

        // Bound revoked tombstones to newest MaxRevokedEntries.
        if (mergedRevoked.Count > MaxRevokedEntries)
        {
            var keep = mergedRevoked.OrderByDescending(p => N(p.Value)).Take(MaxRevokedEntries).ToArray();
            mergedRevoked = new JsonObject();
            foreach (var p in keep) mergedRevoked[p.Key] = p.Value?.DeepClone();
        }

        var mergedDir = new JsonObject();
        foreach (var pair in localDirectory)
        {
            if (!IsValidDeviceId(pair.Key) || pair.Value is not JsonObject obj) continue;
            mergedDir[pair.Key] = SanitizeEntry(pair.Key, obj);
        }

        var discovered = new List<JsonObject>();
        if (remoteDirectory is not null)
        {
            foreach (var pair in remoteDirectory)
            {
                var id = pair.Key;
                if (!IsValidDeviceId(id) || id == localDeviceId || pair.Value is not JsonObject raw) continue;
                var incoming = SanitizeEntry(id, raw);
                var incomingUpdated = N(incoming["updatedAt"]);
                var revokedAt = mergedRevoked[id] is { } r ? N(r) : 0L;
                if (revokedAt > 0 && incomingUpdated <= revokedAt) continue;

                var existing = mergedDir[id] as JsonObject;
                if (existing is null)
                {
                    if (mergedDir.Count >= MaxDirectoryEntries) continue;
                    if (S(incoming["introducedBy"]).Length == 0 && introducerName.Length > 0)
                        incoming["introducedBy"] = introducerName;
                    mergedDir[id] = incoming;
                    if (IsConnectable(incoming)) discovered.Add(incoming.DeepClone().AsObject());
                }
                else
                {
                    var oldUpdated = N(existing["updatedAt"]);
                    var oldPin = S(existing["pin"]);
                    var newPin = S(incoming["pin"]);
                    // Never allow an older or conflicting entry to silently swap a pinned certificate unless strictly newer.
                    if (incomingUpdated > oldUpdated || (oldPin.Length == 0 && newPin.Length > 0))
                    {
                        if (S(incoming["introducedBy"]).Length == 0)
                            incoming["introducedBy"] = S(existing["introducedBy"]).Length > 0 ? existing["introducedBy"]!.DeepClone() : introducerName;
                        mergedDir[id] = incoming;
                        if (IsConnectable(incoming)) discovered.Add(incoming.DeepClone().AsObject());
                    }
                }
            }
        }

        // Prune revoked entries that are not newer than revocation.
        foreach (var key in mergedDir.Select(p => p.Key).ToArray())
        {
            if (key == localDeviceId) continue;
            var revokedAt = mergedRevoked[key] is { } r ? N(r) : 0L;
            if (revokedAt > 0 && N(mergedDir[key]?["updatedAt"]) <= revokedAt)
            {
                mergedDir.Remove(key);
                if (!newlyRevoked.Contains(key)) newlyRevoked.Add(key);
            }
        }

        return new MergeResult(mergedDir, mergedRevoked, discovered, newlyRevoked);
    }

    public static bool IsConnectable(JsonObject entry)
    {
        if (!IsValidHex64(S(entry["pin"]))) return false;
        var lan = entry["lanEndpoints"] as JsonArray;
        var hasLan = lan is not null && lan.OfType<JsonObject>().Any(IsValidEndpoint);
        var hasExt = entry["externalEndpoint"] is JsonObject ext && IsValidEndpoint(ext);
        return hasLan || hasExt;
    }

    public static bool IsValidEndpoint(JsonObject? ep)
    {
        if (ep is null) return false;
        var host = S(ep["host"]).Trim();
        var port = (int)N(ep["port"]);
        return host.Length is >= 1 and <= 253 && port is >= 1 and <= 65535;
    }

    public static JsonObject SanitizeEntry(string deviceId, JsonObject raw)
    {
        var name = S(raw["name"]).Trim();
        if (name.Length > 100) name = name[..100];
        if (name.Length == 0) name = deviceId[..Math.Min(8, deviceId.Length)];
        var platform = S(raw["platform"]) is "windows" or "android" ? S(raw["platform"]) : "windows";
        var pin = IsValidHex64(S(raw["pin"])) ? S(raw["pin"]) : "";
        var lan = new JsonArray();
        if (raw["lanEndpoints"] is JsonArray arr)
        {
            foreach (var item in arr.OfType<JsonObject>().Where(IsValidEndpoint).Take(8))
                lan.Add((JsonNode)new JsonObject { ["host"] = S(item["host"]).Trim(), ["port"] = (int)N(item["port"]) });
        }
        JsonObject? ext = raw["externalEndpoint"] is JsonObject e && IsValidEndpoint(e)
            ? new JsonObject { ["host"] = S(e["host"]).Trim(), ["port"] = (int)N(e["port"]) }
            : null;
        var result = new JsonObject
        {
            ["deviceId"] = deviceId,
            ["name"] = name,
            ["platform"] = platform,
            ["pin"] = pin,
            ["lanEndpoints"] = lan,
            ["updatedAt"] = Math.Max(0L, N(raw["updatedAt"])),
        };
        if (ext is not null) result["externalEndpoint"] = ext;
        var introducer = S(raw["introducedBy"]).Trim();
        if (introducer.Length > 0) result["introducedBy"] = introducer.Length > 100 ? introducer[..100] : introducer;
        return result;
    }
}
