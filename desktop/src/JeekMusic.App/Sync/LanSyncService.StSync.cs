using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;
using JeekMusic.Infrastructure;
using JeekTools.Sync;

namespace JeekMusic.Sync;

/// <summary>
/// Syncthing-compatible .stfolder marker circuit breaker, .stignore path checks,
/// UDP LAN auto-discovery beacon, and lightweight head+tail fingerprint rename support
/// powered by the shared JeekTools.Sync library.
/// </summary>
public sealed partial class LanSyncService
{
    LanDiscoveryBeacon? _lanDiscovery;

    void StartLanDiscovery()
    {
        StopLanDiscovery();
        var port = Port;
        if (port <= 0) return;
        var beacon = new LanDiscoveryBeacon(
            service: "jeekmusic",
            certificateFingerprint: Fingerprint,
            getAdvertisement: () => (_app.GroupSync.LocalDeviceId, Environment.MachineName, Port, CollectLanHostPorts()),
            onWarning: (message, ex) => Log.Warn("lan", ex is null ? message : $"{message}: {ex.Message}"));
        beacon.Start();
        _lanDiscovery = beacon;
    }

    void StopLanDiscovery()
    {
        var existing = Interlocked.Exchange(ref _lanDiscovery, null);
        existing?.Dispose();
    }

    IReadOnlyList<string> CollectLanHostPorts()
    {
        var port = Port;
        if (port <= 0) return [];
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                    && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                    && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel
                    && !IsVirtualAdapter(n))
                .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.IsLoopback(a.Address)
                    && LanNetworkGuard.IsLocalAddress(a.Address))
                .OrderBy(a => a.Address.GetAddressBytes()[3] == 1 ? 1 : 0)
                .Select(a => $"{a.Address}:{port}")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    static bool IsVirtualAdapter(NetworkInterface nic)
    {
        var text = (nic.Name + " " + nic.Description).ToLowerInvariant();
        return text.Contains("wintun") || text.Contains("sing-box") || text.Contains("clash")
            || text.Contains("mihomo") || text.Contains("wireguard") || text.Contains("tailscale")
            || text.Contains("easytier") || text.Contains("zerotier") || text.Contains("tap-")
            || text.Contains("vethernet") || text.Contains("hyper-v") || text.Contains("vmware")
            || text.Contains("virtualbox") || text.Contains("docker") || text.Contains("wsl");
    }

    /// <summary>
    /// Ensures a shared music root has a valid Syncthing-compatible <c>.stfolder</c> marker.
    /// First-time roots automatically create a hidden <c>.stfolder</c> directory (or reuse an existing
    /// Syncthing <c>.stfolder</c> directory/file) and persist <c>stfolderInitialized=true</c>.
    /// Once initialized, a missing <c>.stfolder</c> trips a circuit breaker (<c>folder_marker_missing</c>)
    /// so an unmounted/empty drive never propagates mass deletions.
    /// </summary>
    internal void EnsureRootMarker(string rootId, string rootPath)
    {
        if (!Directory.Exists(rootPath))
            throw new LanFileDeferred("root_unavailable");

        bool initialized;
        lock (_gate)
        {
            initialized = Roots[rootId]?["stfolderInitialized"]?.GetValue<bool>() == true;
        }

        if (StFolderMarker.Exists(rootPath))
        {
            if (!initialized)
            {
                lock (_gate)
                {
                    if (Roots[rootId] is JsonObject record)
                    {
                        record["stfolderInitialized"] = true;
                        Save();
                    }
                }
            }
            return;
        }

        if (initialized)
            throw new LanFileDeferred("folder_marker_missing");

        if (StFolderMarker.EnsureCreated(rootPath))
        {
            lock (_gate)
            {
                if (Roots[rootId] is JsonObject record)
                {
                    record["stfolderInitialized"] = true;
                    Save();
                }
            }
        }
    }

    /// <summary>Probes this PC's UDP LAN auto-discovery beacon on loopback (for MCP diagnostics &amp; tests).</summary>
    public async Task<JsonObject> ProbeLanDiscoveryAsync(int timeoutMs = 1500, string? fpPrefix = null)
    {
        var clamped = Math.Clamp(timeoutMs, 100, 5000);
        var listening = _lanDiscovery?.IsListening == true;
        var port = _lanDiscovery?.DiscoveryPort ?? LanDiscoveryBeacon.DefaultPort;
        var prefix = string.IsNullOrWhiteSpace(fpPrefix) ? Fingerprint[..16] : fpPrefix.Trim();
        var reply = await LanDiscoveryBeacon.ProbeAsync(
            service: "jeekmusic",
            fingerprintPrefix: prefix,
            timeout: TimeSpan.FromMilliseconds(clamped),
            discoveryPort: port);

        var hosts = new JsonArray();
        if (reply is not null)
        {
            foreach (var h in reply.Hosts)
                hosts.Add((JsonNode?)JsonValue.Create(h));
        }

        return new JsonObject
        {
            ["listening"] = listening,
            ["discoveryPort"] = port,
            ["service"] = "jeekmusic",
            ["found"] = reply is not null,
            ["name"] = reply?.Name,
            ["port"] = reply?.Port ?? 0,
            ["hosts"] = hosts,
        };
    }

    JsonObject StSyncDiagnostics()
    {
        var markerStates = new JsonArray();
        var folders = _app.Db.Folders();
        lock (_gate)
        {
            foreach (var (rootId, node) in Roots)
            {
                if (node is not JsonObject r || r["revoked"]?.GetValue<bool>() == true) continue;
                var f = folders.FirstOrDefault(x => x.Id == r["folderId"]?.GetValue<long>() && x.Identity == r["folderIdentity"]?.GetValue<string>());
                var exists = f is { Available: true } && Directory.Exists(f.Root);
                var markerExists = exists && StFolderMarker.Exists(f!.Root);
                var initialized = r["stfolderInitialized"]?.GetValue<bool>() == true;
                markerStates.Add((JsonNode)new JsonObject
                {
                    ["rootId"] = rootId,
                    ["initialized"] = initialized,
                    ["markerValid"] = exists && (!initialized || markerExists),
                });
            }
        }

        return new JsonObject
        {
            ["protocol"] = 1,
            ["stfolderCompatible"] = true,
            ["stignoreCompatible"] = true,
            ["persistentWatchRevision"] = true,
            ["fingerprintRename"] = true,
            ["lanDiscovery"] = new JsonObject
            {
                ["listening"] = _lanDiscovery?.IsListening == true,
                ["port"] = _lanDiscovery?.DiscoveryPort ?? LanDiscoveryBeacon.DefaultPort,
                ["service"] = "jeekmusic",
            },
            ["rootMarkers"] = markerStates,
        };
    }

    JsonObject HandleStSyncFileOp(
        string op,
        LanFileSyncStore store,
        string scope,
        string root,
        JsonObject a,
        Action<Action> mutationGuard)
    {
        if (op == "file_fingerprint")
        {
            var path = RequireString(a, "path");
            store.PathAllowed(scope, path);
            var ignore = StIgnoreMatcher.LoadFromDirectory(root, defaultCaseInsensitive: OperatingSystem.IsWindows());
            if (ignore.IsIgnored(path, isDirectory: false))
                throw new LanFileDeferred("path_ignored");
            var full = LanFiles.Resolve(root, path);
            if (!File.Exists(full))
                return new JsonObject { ["exists"] = false };
            var info = new FileInfo(full);
            var ns = checked((info.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100);
            var fp = SyncFingerprint.Compute(full);
            return new JsonObject
            {
                ["exists"] = true,
                ["path"] = path,
                ["size"] = info.Length,
                ["modifiedNs"] = ns,
                ["metadataVersion"] = FileMetadata.Version(info.Length, ns),
                ["editedAtMs"] = FileEditTimes.Read(full, info.Length, ns),
                ["fingerprint"] = fp,
            };
        }

        if (op == "file_rename")
        {
            var fromPath = RequireString(a, "fromPath");
            var toPath = RequireString(a, "toPath");
            var expectedVersion = RequireString(a, "expectedVersion");
            var expectedFp = RequireString(a, "expectedFingerprint");
            store.PathAllowed(scope, fromPath);
            store.PathAllowed(scope, toPath);
            var ignore = StIgnoreMatcher.LoadFromDirectory(root, defaultCaseInsensitive: OperatingSystem.IsWindows());
            if (ignore.IsIgnored(fromPath, isDirectory: false) || ignore.IsIgnored(toPath, isDirectory: false))
                throw new LanFileDeferred("path_ignored");

            var fromFull = LanFiles.Resolve(root, fromPath);
            LanFiles.Relative(toPath, false);
            var cleanRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var toFull = cleanRoot;
            foreach (var part in toPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                toFull = Path.Combine(toFull, part);
                if (Path.Exists(toFull) && (File.GetAttributes(toFull) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Links are not shared");
            }
            if (!File.Exists(fromFull))
                return new JsonObject { ["renamed"] = false, ["reason"] = "source_missing" };
            if (File.Exists(toFull) && !fromFull.Equals(toFull, StringComparison.OrdinalIgnoreCase))
                throw new LanFileConflict("target_exists");

            var info = new FileInfo(fromFull);
            var ns = checked((info.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100);
            var currentVersion = FileMetadata.Version(info.Length, ns);
            if (!string.Equals(currentVersion, expectedVersion, StringComparison.Ordinal))
                return new JsonObject { ["renamed"] = false, ["reason"] = "source_changed" };

            var actualFp = SyncFingerprint.Compute(fromFull);
            if (!string.Equals(actualFp, expectedFp, StringComparison.OrdinalIgnoreCase))
                return new JsonObject { ["renamed"] = false, ["reason"] = "fingerprint_mismatch" };

            // Preserve JeekMusic's FileEditTimes entry across the in-place rename!
            var oldEditedAtMs = FileEditTimes.Read(fromFull, info.Length, ns);
            var targetDir = Path.GetDirectoryName(toFull)!;
            Directory.CreateDirectory(targetDir);

            mutationGuard(() => File.Move(fromFull, toFull, overwrite: false));

            var moved = new FileInfo(toFull);
            var movedNs = checked((moved.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100);
            FileEditTimes.Remove(fromFull);
            if (oldEditedAtMs > 0)
                FileEditTimes.Set(toFull, oldEditedAtMs);

            return new JsonObject
            {
                ["renamed"] = true,
                ["path"] = toPath,
                ["size"] = moved.Length,
                ["modifiedNs"] = movedNs,
                ["metadataVersion"] = FileMetadata.Version(moved.Length, movedNs),
                ["editedAtMs"] = oldEditedAtMs,
            };
        }

        throw new ArgumentException("Unknown stSync operation");
    }
}
