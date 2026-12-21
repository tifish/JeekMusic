using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace JeekMusic.Core.Sync;

/// <summary>
/// Pure cross-platform Mesh folder-name identity, catalog sanitization, LWW merge, and aggregation.
/// Folders in a Mesh network are matched purely by normalized logical name -> deterministic collectionId
/// ("fn_" + first 32 lowercase hex chars of SHA-256(UTF8(NFC(trimmed).ToLowerInvariant()))).
/// Never carries local filesystem paths, drive letters, volume IDs, or Android SAF URIs.
/// </summary>
public static class MeshFolderCatalog
{
    public const int ProtocolVersion = 1;
    public const int MaxNameLength = 128;
    public const int MaxFoldersPerDevice = 64;
    public const int MaxCatalogDevices = 64;
    public const long MaxFutureSkewMs = 300_000L;

    static readonly char[] ForbiddenChars = ['/', '\\', ':', '<', '>', '"', '|', '?', '*'];

    public sealed record DeviceBinding(
        string DeviceId,
        string DeviceName,
        string Platform,
        string RootId,
        bool Available,
        bool IsSelf);

    public sealed record AggregatedFolder(
        string CollectionId,
        string Name,
        bool LocalBound,
        bool LocalAvailable,
        string LocalRootId,
        IReadOnlyList<DeviceBinding> Devices);

    public static bool TryNormalizeName(string? raw, out string displayName)
    {
        displayName = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxNameLength) return false;
        if (trimmed is "." or ".." || trimmed.EndsWith('.')) return false;
        for (int i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (c < ' ' || c == '\u007f') return false;
            if (Array.IndexOf(ForbiddenChars, c) >= 0) return false;
            if (char.IsHighSurrogate(c))
            {
                if (++i >= trimmed.Length || !char.IsLowSurrogate(trimmed[i])) return false;
            }
            else if (char.IsLowSurrogate(c))
            {
                return false;
            }
        }
        displayName = trimmed.Normalize(NormalizationForm.FormC);
        return displayName.Length is >= 1 and <= MaxNameLength;
    }

    public static string ValidateName(string? raw)
    {
        if (!TryNormalizeName(raw, out var name))
            throw new GroupSyncException("invalid_folder_name");
        return name;
    }

    /// <summary>
    /// Derives a valid logical Mesh folder name from a local directory path (leaf directory name).
    /// Handles drive roots (e.g. "D:\" -> "Drive_D") and strips trailing separators/forbidden characters.
    /// </summary>
    public static string DeriveLocalFolderName(string? rootPath, string? fallbackDisplayName = null)
    {
        if (!string.IsNullOrWhiteSpace(rootPath))
        {
            var trimmed = rootPath.Trim().TrimEnd('\\', '/');
            if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
                return "Drive_" + char.ToUpperInvariant(trimmed[0]);
            var sep = Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/'));
            var leaf = sep >= 0 ? trimmed[(sep + 1)..] : trimmed;
            if (TryNormalizeName(leaf, out var normalizedLeaf))
                return normalizedLeaf;
            var cleaned = SanitizeFallbackName(leaf);
            if (TryNormalizeName(cleaned, out var cleanedLeaf))
                return cleanedLeaf;
        }
        if (TryNormalizeName(fallbackDisplayName, out var normalizedFallback))
            return normalizedFallback;
        var sanitizedFallback = SanitizeFallbackName(fallbackDisplayName ?? "");
        if (TryNormalizeName(sanitizedFallback, out var validFallback))
            return validFallback;
        return "Music";
    }

    static string SanitizeFallbackName(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw.Trim())
        {
            if (c < ' ' || c == '\u007f') continue;
            sb.Append(Array.IndexOf(ForbiddenChars, c) >= 0 ? '_' : c);
        }
        var result = sb.ToString().Trim().TrimEnd('.');
        if (result.Length > MaxNameLength) result = result[..MaxNameLength].Trim().TrimEnd('.');
        return result;
    }

    public static string NormalizeKey(string displayName)
    {
        var valid = ValidateName(displayName);
        return valid.Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }

    public static string CollectionIdForName(string displayName)
    {
        var key = NormalizeKey(displayName);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return "fn_" + Convert.ToHexStringLower(hash)[..32];
    }

    public static bool IsNamedCollectionId(string? value) =>
        value is { Length: 35 }
        && value.StartsWith("fn_", StringComparison.Ordinal)
        && value.AsSpan(3).IndexOfAnyExcept("0123456789abcdef") < 0;

    public static bool IsValidRootId(string? value) =>
        value is { Length: 32 }
        && value.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;

    static bool IsValidDeviceId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length is < 8 or > 64) return false;
        foreach (var c in value)
        {
            if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_'))
                return false;
        }
        return true;
    }

    static string S(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    static long N(JsonNode? node) => SyncMerge.Number(node);

    /// <summary>
    /// Strictly allowlists only logical fields (name, collectionId, rootId, available).
    /// Drops any local path, drive letter, volume ID, or SAF URI fields.
    /// </summary>
    public static JsonObject SanitizeDeviceFolders(JsonObject raw, long maxAllowedMs)
    {
        var updatedAt = N(raw["updatedAt"]);
        if (updatedAt < 0) updatedAt = 0;
        if (updatedAt > maxAllowedMs) updatedAt = maxAllowedMs;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cleanFolders = new JsonArray();
        if (raw["folders"] is JsonArray arr)
        {
            foreach (var item in arr.OfType<JsonObject>())
            {
                if (cleanFolders.Count >= MaxFoldersPerDevice) break;
                if (!TryNormalizeName(S(item["name"]), out var name)) continue;
                var collectionId = CollectionIdForName(name);
                if (!seen.Add(collectionId)) continue;
                var rootId = S(item["rootId"]);
                if (!IsValidRootId(rootId)) rootId = "";
                var available = item["available"] is JsonValue av && av.TryGetValue<bool>(out var b) ? b : true;
                cleanFolders.Add((JsonNode)new JsonObject
                {
                    ["name"] = name,
                    ["collectionId"] = collectionId,
                    ["rootId"] = rootId,
                    ["available"] = available,
                });
            }
        }

        return new JsonObject
        {
            ["updatedAt"] = updatedAt,
            ["folders"] = cleanFolders,
        };
    }

    public static JsonObject MergeCatalog(
        JsonObject? localCatalog,
        JsonObject? remoteCatalog,
        JsonObject? revoked,
        string localDeviceId,
        long nowMs)
    {
        var maxAllowedMs = nowMs + MaxFutureSkewMs;
        var merged = new JsonObject();

        bool IsRevoked(string deviceId)
        {
            if (revoked is null || deviceId == localDeviceId) return false;
            return revoked[deviceId] is { } node && N(node) > 0;
        }

        if (localCatalog is not null)
        {
            foreach (var pair in localCatalog)
            {
                if (!IsValidDeviceId(pair.Key) || IsRevoked(pair.Key) || pair.Value is not JsonObject obj) continue;
                merged[pair.Key] = SanitizeDeviceFolders(obj, maxAllowedMs);
            }
        }

        if (remoteCatalog is not null)
        {
            foreach (var pair in remoteCatalog)
            {
                var deviceId = pair.Key;
                if (!IsValidDeviceId(deviceId) || deviceId == localDeviceId || IsRevoked(deviceId)) continue;
                if (pair.Value is not JsonObject raw) continue;
                var incoming = SanitizeDeviceFolders(raw, maxAllowedMs);
                var incomingTs = N(incoming["updatedAt"]);
                if (merged[deviceId] is JsonObject existing)
                {
                    var oldTs = N(existing["updatedAt"]);
                    if (incomingTs > oldTs)
                        merged[deviceId] = incoming;
                }
                else if (merged.Count < MaxCatalogDevices)
                {
                    merged[deviceId] = incoming;
                }
            }
        }

        return merged;
    }

    /// <summary>
    /// Aggregates all logical folders across non-revoked devices in the Mesh.
    /// Automatically omits any folder with 0 bound devices (no ghost entries).
    /// </summary>
    public static IReadOnlyList<AggregatedFolder> AggregateFolders(
        JsonObject? catalog,
        JsonObject? directory,
        string localDeviceId,
        string localDeviceName = "",
        string localPlatform = "windows")
    {
        if (catalog is null || catalog.Count == 0) return [];

        var byCollection = new Dictionary<string, (string DisplayName, long NameUpdatedAt, bool NameFromSelf, List<DeviceBinding> Devices)>(StringComparer.Ordinal);

        foreach (var pair in catalog)
        {
            var deviceId = pair.Key;
            if (!IsValidDeviceId(deviceId) || pair.Value is not JsonObject deviceEntry) continue;
            var updatedAt = N(deviceEntry["updatedAt"]);
            var folders = deviceEntry["folders"] as JsonArray;
            if (folders is null || folders.Count == 0) continue;

            var isSelf = string.Equals(deviceId, localDeviceId, StringComparison.Ordinal);
            var dirEntry = directory?[deviceId] as JsonObject;
            var deviceName = isSelf && !string.IsNullOrWhiteSpace(localDeviceName)
                ? localDeviceName
                : S(dirEntry?["name"]);
            if (string.IsNullOrWhiteSpace(deviceName))
                deviceName = deviceId[..Math.Min(8, deviceId.Length)];
            var platform = isSelf
                ? localPlatform
                : (S(dirEntry?["platform"]) is "android" or "windows" ? S(dirEntry?["platform"]) : "windows");

            foreach (var item in folders.OfType<JsonObject>())
            {
                if (!TryNormalizeName(S(item["name"]), out var name)) continue;
                var collectionId = CollectionIdForName(name);
                var rootId = IsValidRootId(S(item["rootId"])) ? S(item["rootId"]) : "";
                var available = item["available"] is JsonValue av && av.TryGetValue<bool>(out var b) ? b : true;

                var binding = new DeviceBinding(deviceId, deviceName, platform, rootId, available, isSelf);
                if (!byCollection.TryGetValue(collectionId, out var acc))
                {
                    byCollection[collectionId] = (name, updatedAt, isSelf, [binding]);
                }
                else
                {
                    acc.Devices.Add(binding);
                    var chooseIncomingName = isSelf && !acc.NameFromSelf
                        || (!acc.NameFromSelf && (updatedAt > acc.NameUpdatedAt
                            || (updatedAt == acc.NameUpdatedAt && string.CompareOrdinal(name, acc.DisplayName) < 0)));
                    if (chooseIncomingName)
                        byCollection[collectionId] = (name, updatedAt, isSelf, acc.Devices);
                }
            }
        }

        return byCollection
            .Where(p => p.Value.Devices.Count > 0)
            .Select(p =>
            {
                var devices = p.Value.Devices
                    .OrderByDescending(d => d.IsSelf)
                    .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(d => d.DeviceId, StringComparer.Ordinal)
                    .ToArray();
                var selfBinding = devices.FirstOrDefault(d => d.IsSelf);
                return new AggregatedFolder(
                    CollectionId: p.Key,
                    Name: p.Value.DisplayName,
                    LocalBound: selfBinding is not null,
                    LocalAvailable: selfBinding?.Available ?? false,
                    LocalRootId: selfBinding?.RootId ?? "",
                    Devices: devices);
            })
            .OrderByDescending(f => f.LocalBound)
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.CollectionId, StringComparer.Ordinal)
            .ToArray();
    }
}
