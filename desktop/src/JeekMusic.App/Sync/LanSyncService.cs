using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using JeekMusic.Core.Sync;
using JeekTools.Sync;
using JeekMusic.Infrastructure;
using JeekMusic.Library;

namespace JeekMusic.Sync;

/// <summary>TLS 1.2/1.3, pinned certificate + one-use invitation. Credentials never enter diagnostics/logs.</summary>
public sealed partial class LanSyncService : IDisposable
{
    readonly AppServices _app;
    readonly LanFirewall _firewall;
    readonly object _gate = new();
    readonly LanAdmission _admission = new();
    internal const int HandshakeTimeoutSeconds = 15;
    static readonly TimeSpan WorkAdmissionWait = TimeSpan.FromSeconds(5);
    const long DeviceTransferBytesPerSecond = 128L * 1024 * 1024;
    const long GlobalTransferBytesPerSecond = 256L * 1024 * 1024;
    readonly SemaphoreSlim _preAdmission = new(32);
    readonly SemaphoreSlim _largeFrames = new(4);
    readonly SemaphoreSlim _work = new(4);
    readonly SemaphoreSlim _planWork = new(1);
    readonly Dictionary<string, CancellationTokenSource> _deviceLifetimes = new();
    readonly Dictionary<string, (DateTime Window, int Count, DateTime Plan, int Plans, DateTime Write, DateTime Learn)> _rates = new();
    readonly Dictionary<string, PlanJob> _jobs = new();
    sealed class PlanJob(string device, CancellationTokenSource cancel,string kind="plan")
    {
        public string Device = device;
        public string Kind=kind;
        public CancellationTokenSource Cancel = cancel;
        public Task<JsonObject> Task = null!;
        public DateTime Created = DateTime.UtcNow;
    }
    readonly Dictionary<string, (DateTime Window, long Bytes)> _transfers = new();
    readonly Dictionary<string, (string DeviceId, DateTime Expires)> _meshChallenges = new(StringComparer.Ordinal);
    DateTime _transferWindow;
    long _transferBytes;
    long _authFailures, _protocolFailures, _limited, _overload;
    readonly Queue<JsonObject> _recentEvents = new();
    readonly Dictionary<string, (DateTime LastLog, int Suppressed)> _logThrottle = new(StringComparer.Ordinal);
    readonly HashSet<string> _rejectedKeys = new(StringComparer.Ordinal);
    static string Stamp() => Guid.NewGuid().ToString("N");
    internal const long PlansMaximumBytes = 32L * 1024 * 1024;
    internal static readonly TimeSpan PlanLifetime = TimeSpan.FromMinutes(20);
    readonly Dictionary<string, (string Device, string Root, DateTime Expires, IReadOnlyList<LanFiles.Entry> Files, Dictionary<string, LanFiles.Entry> ByPath, IReadOnlyList<string> Selection)> _plans = new();
    internal int ActivePlanCount { get { lock (_gate) return _plans.Count; } }
    void RemoveCompletedPlansLocked(string device, string rootId)
    {
        var now = DateTime.UtcNow;
        foreach (var key in _plans.Where(p => (p.Value.Device == device && p.Value.Root == rootId) || p.Value.Expires < now).Select(p => p.Key).ToArray())
            _plans.Remove(key);
    }
    readonly string _configPath = Path.Combine(AppPaths.DataDir, "lan-sync.json");
    readonly string _inbox = Path.Combine(AppPaths.DataDir, "lan-inbox");
    string CertPath => Path.Combine(Path.GetDirectoryName(_configPath) ?? AppPaths.DataDir, "lan-tls.pfx.dpapi");
    X509Certificate2? _certificate;
    JsonObject _config;
    TcpListener? _listener;
    int _firewallPendingPort;
    long _listenerRevision;
    bool _disposed;
    Task? _starting;
    Socket? _reservation;
    public bool Starting => _starting is { IsCompleted: false };
    CancellationTokenSource? _stop;
    string? _invitation;
    DateTime _invitationUntil;
    string _lastOperation = "";
    long _bytesServed;
    DateTime _lastNotify, _globalWindow;
    int _globalRequests;
    public SyncFeature? Merge { get; set; }
    public string Problem { get; private set; } = "";
    public event Action? Changed;
    public event Action? ActivityChanged;
    int _activeSyncOps;
    public bool IsSyncActive => Volatile.Read(ref _activeSyncOps) > 0;
    void BeginSyncActivity()
    {
        if (Interlocked.Increment(ref _activeSyncOps) == 1) ActivityChanged?.Invoke();
    }
    void EndSyncActivity()
    {
        if (Interlocked.Decrement(ref _activeSyncOps) == 0) ActivityChanged?.Invoke();
    }
    public int RootRevision { get; private set; }
    int _rootAuthorizationRevision;
    public int Port => (_listener?.LocalEndpoint as IPEndPoint)?.Port ?? 0;
    internal string BindAddress { get { lock (_gate) return _config["bindAddress"]?.GetValue<string>() ?? "0.0.0.0"; } }
    public string Fingerprint => SelfSignedTlsCertificate.GetSha256Fingerprint(Certificate());
    internal string TryExistingFingerprint()
    {
        lock (_gate)
        {
            if (_certificate is not null) return SelfSignedTlsCertificate.GetSha256Fingerprint(_certificate);
            var thumbprint = _config["certificate"]?.GetValue<string>();
            if (!File.Exists(CertPath) && string.IsNullOrEmpty(thumbprint)) return "";
            try { return SelfSignedTlsCertificate.GetSha256Fingerprint(Certificate()); }
            catch (CryptographicException) { return ""; }
        }
    }
    internal (JsonArray LanEndpoints, JsonObject? ExternalEndpoint) AdvertisedEndpoints()
    {
        lock (_gate) return BuildAdvertisedEndpointsLocked();
    }
    internal string? PrimaryEndpointString()
    {
        lock (_gate)
        {
            var (lan, ext) = BuildAdvertisedEndpointsLocked();
            if (lan.OfType<JsonObject>().FirstOrDefault() is { } first)
                return $"{first["host"]}:{first["port"]}";
            if (ext is not null)
                return $"{ext["host"]}:{ext["port"]}";
            return null;
        }
    }
    public string ExternalAddress { get { lock (_gate) return _config["externalAddress"]?.GetValue<string>() ?? ""; } }

    public void SetExternalAddress(string address)
    {
        var normalized = LanPairingQr.NormalizeExternalAddress(address);
        lock (_gate)
        {
            _config["externalAddress"] = normalized;
            Save();
            _invitation = null;
        }
        Notify();
    }

    public string InviteExternal()
    {
        var endpoint = LanPairingQr.ParseExternalAddress(ExternalAddress);
        return Invite(endpoint.Host, endpoint.Port);
    }
    JsonObject Roots => _config["roots"]!.AsObject();
    JsonObject Devices => _config["devices"]!.AsObject();

    public LanSyncService(AppServices app) : this(app, null, null, true) { }

    internal LanSyncService(AppServices app, LanFirewall? firewall, string? configPath, bool autoStart)
    {
        _app = app;
        FileEditTimes.Initialize();
        _firewall = firewall ?? LanFirewall.Create(Notify);
        if (configPath is not null) _configPath = configPath;
        try { _config = JsonNode.Parse(File.ReadAllText(_configPath))!.AsObject(); }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { _config = new(); }
        if (_config["enabled"] is null)
        {
            _config["enabled"] = true;
            if (_config["port"] is null && (_config["bindAddress"] is null || _config["bindAddress"]!.GetValue<string>() == "127.0.0.1"))
                _config["bindAddress"] = "0.0.0.0";
        }
        _config["bindAddress"] ??= "0.0.0.0";
        _config["roots"] ??= new JsonObject(); _config["devices"] ??= new JsonObject();
        LanPairingPolicy.Normalize(Devices);
        // Keep credentials and generations stable for all existing paired peers.
        foreach (var d in Devices.Select(p => p.Value).OfType<JsonObject>())
        {
            d["generation"] ??= Stamp();
            // Legacy expiresAt is retained for rollback compatibility but is never enforced.
        }
        Save();
        // Pre-release folderId-only grants cannot establish which record originally owned the ID.
        foreach (var r in Roots.Select(p => p.Value).OfType<JsonObject>())
            if (r["folderIdentity"] is null) r["enabled"] = false;
        app.Library.SnapshotChanged += ReconcileRoots;
        app.Library.Watcher.DirsChanged += OnFileDirectoriesChanged;
        app.Library.Watcher.Failed += OnFileWatcherFailed;
        app.Library.Watcher.MetadataChanged += OnFileMetadataChanged;
        // Optional network setup must not delay construction of the main window.
        if (autoStart) Dispatcher.UIThread.Post(async () =>
        {
            if (_disposed) return;
            if (_config["enabled"]?.GetValue<bool>() == true)
                try { await StartAsync(); } catch (IOException) { /* Player remains usable. */ }
            else if (_config["firewallManaged"]?.GetValue<bool>() == true) await _firewall.Set(_config["bindAddress"]!.GetValue<string>(), 0);
        }, DispatcherPriority.Background);
    }

    X509Certificate2 Certificate()
    {
        lock (_gate)
        {
            if (_certificate is not null) return _certificate;
            var certPath = CertPath;
            if (!File.Exists(certPath) && OperatingSystem.IsWindows())
            {
                var legacyThumbprint = _config["certificate"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(legacyThumbprint))
                {
                    using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
                    store.Open(OpenFlags.ReadOnly);
                    var legacy = store.Certificates
                        .Find(X509FindType.FindByThumbprint, legacyThumbprint, false)
                        .OfType<X509Certificate2>()
                        .FirstOrDefault(c => c.HasPrivateKey);
                    if (legacy is not null)
                    {
                        // Preserve existing paired peers' fingerprint: migrate exportable legacy store
                        // certificates to the DPAPI file, or keep using a non-exportable store key directly.
                        try
                        {
                            SelfSignedTlsCertificate.ProtectAndSave(certPath, legacy);
                            _certificate = SelfSignedTlsCertificate.LoadOrCreate(certPath);
                            legacy.Dispose();
                            return _certificate;
                        }
                        catch (CryptographicException)
                        {
                            _certificate = legacy;
                            return _certificate;
                        }
                    }
                }
            }

            _certificate = SelfSignedTlsCertificate.LoadOrCreate(certPath);
            return _certificate;
        }
    }

    void Save() => SyncFeature.AtomicWrite(_configPath, _config.ToJsonString());
    void Notify() => Dispatcher.UIThread.Post(() => { if (!_disposed) Changed?.Invoke(); });
    public Task StartAsync(int? port = null)
    {
        if (_starting is { IsCompleted: false }) return _starting;
        return _starting = StartCoreAsync(port);
    }

    async Task StartCoreAsync(int? port)
    {
        long revision;
        IPAddress bind;
        int actualPort;
        Socket? reservation = null;
        Task firewall = Task.CompletedTask;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is not null) { _ = _firewall.Set(_config["bindAddress"]!.GetValue<string>(), Port); return; }
            revision = ++_listenerRevision;
            bind = IPAddress.Parse(_config["bindAddress"]?.GetValue<string>() ?? "0.0.0.0");
            actualPort = port ?? _config["port"]?.GetValue<int>() ?? 39843;
        }
        try
        {
            lock (_gate)
            {
                Certificate(); // Only provision a private key when the user enables LAN sharing.
                ReconcileRoots(shareAll: true);
                if (!IPAddress.IsLoopback(bind))
                {
                    // Reserve the actual port without listening, so the precise rule exists before
                    // Windows sees an inbound listener. Port 0 never becomes an all-ports rule.
                    _reservation = reservation = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    reservation.Bind(new IPEndPoint(bind, actualPort));
                    actualPort = ((IPEndPoint)reservation.LocalEndPoint!).Port;
                    _config["firewallManaged"] = true; Save();
                    _firewallPendingPort = actualPort;
                    firewall = _firewall.Set(bind.ToString(), actualPort);
                }
            }
            // The service gate and UI dispatcher stay available during the helper/UAC wait.
            Notify();
            await firewall;
            lock (_gate)
            {
                if (_disposed || revision != _listenerRevision) return;
                if (!IPAddress.IsLoopback(bind) && _firewall.Status()["state"]?.GetValue<string>() != "configured")
                {
                    Problem = "Windows firewall setup needs attention; the network listener was not started. See firewall status and repair.";
                    throw new IOException(Problem);
                }
                reservation?.Dispose(); reservation = null; _reservation = null;
                _listener = new TcpListener(bind, actualPort); _listener.Start(32);
                _stop = new CancellationTokenSource();
                if (!IPAddress.IsLoopback(bind)) _config["firewallManaged"] = true;
                _config["enabled"] = true; _config["port"] = Port; Save(); Problem = "";
                StartLanDiscovery();
                _ = Accept(_listener, _stop.Token);
                _firewallPendingPort = 0;
                if (IPAddress.IsLoopback(bind)) _ = _firewall.Set(bind.ToString(), Port);
            }
        }
        catch (Exception e) when (e is SocketException or CryptographicException or UnauthorizedAccessException or IOException)
        {
            lock (_gate)
            {
                if (_disposed || revision != _listenerRevision) return;
                _listener?.Stop(); _listener = null;
                if (e is SocketException || _firewall.Status()["state"]?.GetValue<string>() == "configured") _ = _firewall.Set(bind.ToString(), 0);
                if (!Problem.StartsWith("Windows firewall", StringComparison.Ordinal)) Problem = "Cannot start LAN sharing: port, certificate storage or configuration is unavailable. Player remains usable.";
                throw new IOException(Problem, e);
            }
        }
        finally { reservation?.Dispose(); Notify(); }
    }
    public void Stop()
    {
        StopLanDiscovery();
        lock (_gate) { _listenerRevision++; _starting = null; _reservation?.Dispose(); _reservation = null; _firewallPendingPort = 0; InvalidateAll(); _stop?.Cancel(); _listener?.Stop(); _listener = null; _invitation = null; _plans.Clear();_manifestCache.Clear(); _config["enabled"] = false; Save(); }
        _ = _firewall.Set(_config["bindAddress"]!.GetValue<string>(), 0);
        Notify();
    }
    public async Task<JsonObject> RepairFirewall()
    {
        if (_firewallPendingPort > 0)
        {
            try { await StartAsync(_firewallPendingPort); } catch (IOException) { }
            return Diagnostics();
        }
        Task pending; lock (_gate) pending = _firewall.Set(_config["bindAddress"]!.GetValue<string>(), Port);
        await pending; return Diagnostics();
    }
    public JsonObject EnableRoot(long folderId, bool enabled)
    {
        if (!enabled) throw new InvalidOperationException("Per-folder unshare is no longer supported. All registered library folders are shared while LAN service is enabled. Stop the LAN service to disable sharing.");
        var folder = _app.Db.Folders().FirstOrDefault(f => f.Id == folderId) ?? throw new ArgumentException("Unknown library folder");
        if (Port == 0) throw new InvalidOperationException("LAN service is disabled. Start it to share all registered library folders; per-folder sharing is no longer supported.");
        ReconcileRoots();
        lock (_gate)
        {
            var root = Roots.FirstOrDefault(p => p.Value?["folderIdentity"]?.GetValue<string>() == folder.Identity && p.Value?["revoked"]?.GetValue<bool>() != true);
            if (root.Key is null) throw new InvalidOperationException("Library root identity is unavailable");
            return new JsonObject { ["rootId"] = root.Key, ["enabled"] = true, ["sharingMode"] = "library", ["deprecated"] = true };
        }
    }
    public string? Reference(long folderId, string relative)
    {
        var identity = _app.Library.Snapshot.Folder(folderId)?.Identity;
        if (identity is not { Length: > 0 } || !_app.GroupSync.IsFolderBoundToMesh(identity)) return null;
        lock (_gate)
        {
            var root = Roots.FirstOrDefault(p => p.Value?["folderIdentity"]?.GetValue<string>() == identity && p.Value?["revoked"]?.GetValue<bool>() != true);
            return root.Key is null ? null : "root:" + root.Key + "/" + relative.Replace('\\', '/');
        }
    }
    internal string EnsureRootIdentity(long folderId)
    {
        var folder=_app.Db.Folders().Single(f=>f.Id==folderId);
        var shared = Port != 0 && _app.GroupSync.IsFolderBoundToMesh(folder.Identity);
        lock(_gate)
        {
            var existing=Roots.FirstOrDefault(p=>p.Value?["folderIdentity"]?.ToString()==folder.Identity && p.Value?["revoked"]?.GetValue<bool>()!=true);
            if(existing.Key is not null)
            {
                if(existing.Value is JsonObject row && row["enabled"]?.GetValue<bool>() != shared)
                { row["enabled"] = shared; RootRevision++; Save(); }
                return existing.Key;
            }
            var id=Guid.NewGuid().ToString("N");
            Roots[id]=new JsonObject { ["folderId"]=folder.Id,["folderIdentity"]=folder.Identity,["name"]=folder.DisplayName,["enabled"]=shared };
            RootRevision++;Save();return id;
        }
    }
    public string Invite(string host, int? advertisedPort = null, JsonObject? permissions = null, int credentialDays = 90)
    {
        if (Port == 0) throw new InvalidOperationException("LAN service is disabled. Enable it to pair and automatically share registered music folders.");
        if (host.Length > 253 || !Uri.CheckHostName(host).Equals(UriHostNameType.IPv4) && !Uri.CheckHostName(host).Equals(UriHostNameType.Dns)) throw new ArgumentException("Enter LAN IPv4 address or hostname");
        if (advertisedPort is < 1 or > 65535) throw new ArgumentException("Invalid endpoint");
        lock (_gate)
        {
            LanPairingPolicy.RejectLegacyPermissions(permissions); // credentialDays remains an ignored compatibility input.
            _invitation = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            _invitationUntil = DateTime.UtcNow.AddMinutes(5);
            Notify();
            return $"jeeklan://{host}:{advertisedPort ?? Port}/{Fingerprint}/{_invitation}";
        }
    }
    public bool IsInvitationCurrent(string value)
    {
        lock (_gate) return Port != 0 && _invitation is not null && DateTime.UtcNow < _invitationUntil && value.EndsWith("/" + _invitation, StringComparison.Ordinal);
    }
    public void Revoke(string id) { lock (_gate) { Invalidate(id); Devices.Remove(id); _rates.Remove(id); _transfers.Remove(id); _app.GroupSync.Revoke(id); Save(); } Notify(); }
    internal void RevokeLocalOnly(string id) { lock (_gate) { Invalidate(id); if (Devices.Remove(id)) { _rates.Remove(id); _transfers.Remove(id); Save(); } } Notify(); }
    public void Authorize(string id, JsonObject permissions, int credentialDays = 90) =>
        throw new NotSupportedException("Per-permission authorization is retired. Paired devices have all sync capabilities. Use revoke to remove access.");
    public void Configure(string bindAddress, int port)
    {
        if (!IPAddress.TryParse(bindAddress, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || port is < 1 or > 65535 || (!ip.Equals(IPAddress.Any) && (ip.GetAddressBytes()[0] == 0 || ip.GetAddressBytes()[0] >= 224)) || ip.Equals(IPAddress.Broadcast)) throw new ArgumentException("IPv4 bind and port 1–65535 required");
        lock (_gate)
        {
            if (Port != 0 || Starting) throw new InvalidOperationException("Stop service before configuring listener");
            _config["bindAddress"] = ip.ToString(); _config["port"] = port; Save();
        }
        Notify();
    }
    void Invalidate(string id)
    {
        if (_deviceLifetimes.Remove(id, out var lifetime)) { lifetime.Cancel(); lifetime.Dispose(); }
        RetireFileUploads(id);
        foreach (var key in _plans.Where(p => p.Value.Device == id).Select(p => p.Key).ToArray()) _plans.Remove(key);
        foreach (var key in _jobs.Where(p => p.Value.Device == id).Select(p => p.Key).ToArray()) { RetireJob(_jobs[key]); _jobs.Remove(key); }
        _app.Preferences.Training.CancelOwned("lan:" + id);
    }
    static void RetireJob(PlanJob job)
    {
        if (job.Task.IsCompleted) job.Cancel.Dispose();
        else { job.Cancel.Cancel(); _ = job.Task.ContinueWith(_ => job.Cancel.Dispose(), TaskScheduler.Default); }
    }
    void InvalidateAll() { foreach (var id in Devices.Select(p => p.Key).ToArray()) Invalidate(id); }
    (string Device, string Generation, CancellationToken Lifetime) Authenticate(JsonObject a)
    {
        var id = a["deviceId"]?.GetValue<string>() ?? "";
        lock (_gate)
        {
            if (Devices[id] is not JsonObject d || !Fixed(d["tokenHash"]!.GetValue<string>(), Hash(a["token"]?.GetValue<string>() ?? "")))
            { throw new UnauthorizedAccessException(); }
            if (_deviceLifetimes.TryGetValue(id, out var old) && old.IsCancellationRequested) { _deviceLifetimes.Remove(id); old.Dispose(); }
            if (!_deviceLifetimes.TryGetValue(id, out var lifetime))
            {
                _deviceLifetimes[id] = lifetime = new();
                lifetime.Token.Register(() => _app.Preferences.Training.CancelOwned("lan:" + id));
            }
            return (id, d["generation"]!.GetValue<string>(), lifetime.Token);
        }
    }
    void Require(string device, string permission)
    {
        if (!LanPairingPolicy.Keys.Contains(permission) || Devices[device] is not JsonObject paired || !LanPairingPolicy.HasCredential(paired)) throw new UnauthorizedAccessException();
    }
    internal IReadOnlyDictionary<string,string> DeviceNames()
    {
        lock(_gate)return Devices.ToDictionary(p=>p.Key,p=>p.Value?["name"]?.GetValue<string>()??p.Key,StringComparer.Ordinal);
    }
    void RequireOperation(string device, string? operation)
    {
        if (operation is "capabilities" or "app_release" or "app_apk_read") return;
        if(operation?.StartsWith("file_",StringComparison.Ordinal)==true) {
            Require(device,"readMusic");
            if(operation is "file_begin" or "file_chunk" or "file_finish" or "file_reuse_audio" or "file_rename")Require(device,"writeFiles");
            if(operation=="file_delete") { Require(device,"writeFiles");Require(device,"deleteFiles"); }
            return;
        }
        if (operation is "state" or "preference_delta" || operation?.StartsWith("mesh_",StringComparison.Ordinal)==true) Require(device, "writeSync");
        else if (operation is "preference_training" or "preference_results")
        {
            Require(device, "readMusic");
        }
        else Require(device, "readMusic");
    }
    public JsonObject CancelTask(string id, string? device = null)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var job) || device is not null && job.Device != device) throw new UnauthorizedAccessException();
            if (!job.Task.IsCompleted) job.Cancel.Cancel();
            Notify(); return new JsonObject { ["state"] = job.Cancel.IsCancellationRequested ? "cancelled" : "complete" };
        }
    }
    void Rate(string device, string? op)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow; var r = _rates.GetValueOrDefault(device);
            if ((now - r.Window).TotalSeconds >= 1) { r.Window = now; r.Count = 0; }
            if ((now - _globalWindow).TotalSeconds >= 1) { _globalWindow = now; _globalRequests = 0; }
            bool limited = ++r.Count > 300 || ++_globalRequests > 1000;
            _rates[device] = r;
            if (limited) { Interlocked.Increment(ref _limited); throw Busy(); }
        }
    }
    void RatePlan(string device) {
        lock(_gate) {
            var now=DateTime.UtcNow;var r=_rates.GetValueOrDefault(device);
            if((now-r.Plan).TotalMinutes>=1) { r.Plan=now;r.Plans=0; }
            r.Plans++;_rates[device]=r;
            if(r.Plans>20) { Interlocked.Increment(ref _limited);throw Busy(); }
        }
    }
    async Task WaitTransferBudgetAsync(string device, int bytes, CancellationToken cancel)
    {
        while (true)
        {
            int waitMs;
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                var rate = _transfers.GetValueOrDefault(device);
                if ((now - rate.Window).TotalSeconds >= 1) rate = (now, 0);
                if ((now - _transferWindow).TotalSeconds >= 1) { _transferWindow = now; _transferBytes = 0; }
                var deviceOver = rate.Bytes + bytes > DeviceTransferBytesPerSecond;
                var globalOver = _transferBytes + bytes > GlobalTransferBytesPerSecond;
                if (!deviceOver && !globalOver)
                {
                    rate.Bytes += bytes;
                    _transferBytes += bytes;
                    _transfers[device] = rate;
                    return;
                }
                var waitSeconds = 0.0;
                if (deviceOver) waitSeconds = Math.Max(waitSeconds, 1.0 - (now - rate.Window).TotalSeconds);
                if (globalOver) waitSeconds = Math.Max(waitSeconds, 1.0 - (now - _transferWindow).TotalSeconds);
                waitMs = Math.Clamp((int)Math.Ceiling(waitSeconds * 1000) + 15, 20, 1050);
            }
            await Task.Delay(waitMs, cancel);
        }
    }
    LanBusyException Busy() { Interlocked.Increment(ref _overload); return new(); }
    JsonObject BusyResponse() { Interlocked.Increment(ref _overload); return Error("busy"); }
    sealed class LanBusyException : IOException { }

    public JsonObject Diagnostics()
    {
        ReconcileRoots();
        var folders = _app.Db.Folders();
        var upInterfaces = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up).ToArray();
        lock (_gate)
        {
        var advertised = BuildAdvertisedEndpointsLocked(upInterfaces);
        return new JsonObject
        {
            ["starting"] = Starting,
            ["externalAddress"] = ExternalAddress, ["externalTransport"] = "tls-tcp", ["externalReachability"] = "not_verified",
            ["lanFirstProtocol"] = 1,
            ["lanEndpoints"] = advertised.LanEndpoints,
            ["externalEndpoint"] = advertised.ExternalEndpoint,
            ["userDataSyncReady"] = Merge is not null, ["firewall"] = _firewall.Status(), ["authorizationPolicy"] = LanPairingPolicy.Mode, ["enabled"] = Port != 0, ["port"] = Port, ["problem"] = Problem, ["protocol"] = 4, ["appUpdateProtocol"] = 1, ["peerScheduleProtocol"] = 1, ["legacySmallFrames"] = true,["fileSync"]=FileDiagnostics(),["fileWatch"]=WatchDiagnostics(),["manifestCache"]=_manifestCache.Diagnostics(),["stSync"]=StSyncDiagnostics(),
            ["appPackage"] = AppPackageDiagnostics(),
            ["bindAddress"] = _config["bindAddress"]?.GetValue<string>() ?? "0.0.0.0", ["configuredPort"] = _config["port"]?.GetValue<int>() ?? 39843,
            ["activeConnections"] = _admission.Active, ["unauthenticatedConnections"] = _admission.Pending,
            ["sourceBuckets"] = _admission.SourceCount, ["connectionRejected"] = _admission.Rejected, ["idleEvictions"] = _admission.IdleEvictions,
            ["authenticationFailures"] = Interlocked.Read(ref _authFailures), ["protocolFailures"] = Interlocked.Read(ref _protocolFailures), ["rateLimited"] = Interlocked.Read(ref _limited), ["overloadRejected"] = Interlocked.Read(ref _overload),
            ["recentEvents"] = RecentEventsSnapshot(),
            ["budgets"] = new JsonObject { ["handshakeSeconds"] = HandshakeTimeoutSeconds, ["authenticationSeconds"] = HandshakeTimeoutSeconds, ["requestSeconds"] = 30, ["writeSeconds"] = 15, ["connections"] = LanAdmission.MaxConnections, ["unauthenticated"] = LanAdmission.MaxUnauthenticated, ["unauthenticatedPerSource"] = LanAdmission.MaxUnauthenticatedPerSource, ["authenticated"] = LanAdmission.MaxAuthenticated, ["authenticatedPerSource"] = LanAdmission.MaxAuthenticatedPerSource, ["deviceAuthenticatedConnections"] = LanAdmission.DeviceSessions, ["sourceConnectionsPerMinute"] = LanAdmission.MaxSourceConnectionsPerMinute, ["sourceFailuresPerMinute"] = LanAdmission.MaxSourceFailuresPerMinute, ["largeFrames"] = 4, ["expensiveWork"] = 4, ["workWaitSeconds"] = (int)WorkAdmissionWait.TotalSeconds, ["planConcurrency"] = 1, ["deviceRequestsPerSecond"] = 300, ["globalRequestsPerSecond"] = 1000, ["plansPerDevicePerMinute"] = 20, ["cachedPlansConsumeScanBudget"] = false, ["deviceReadBytesPerSecond"] = DeviceTransferBytesPerSecond, ["globalReadBytesPerSecond"] = GlobalTransferBytesPerSecond, ["authenticationBytes"] = LanLimits.AuthFrame, ["smallFrameBytes"] = LanLimits.SmallFrame, ["largeFrameBytes"] = LanLimits.LargeFrame, ["planFiles"] = 100000, ["planBytes"] = 500L * 1024 * 1024 * 1024, ["planSeconds"] = 1800 },
            ["learningOwner"] = _app.Preferences.Training.RemoteOwner,
            ["tasks"] = new JsonArray(_jobs.Select(j => (JsonNode)new JsonObject { ["id"] = j.Key, ["deviceId"] = j.Value.Device,["kind"]=j.Value.Kind,["reason"]=j.Value.Task.IsCompletedSuccessfully?j.Value.Task.Result["reason"]?.DeepClone():null, ["state"] = j.Value.Cancel.IsCancellationRequested ? "cancelled" : j.Value.Task.IsFaulted || j.Value.Task.IsCompletedSuccessfully && j.Value.Task.Result.ContainsKey("error") ? "failed" : j.Value.Task.IsCompletedSuccessfully && j.Value.Task.Result["conflict"]?.GetValue<bool>()==true?"conflict":j.Value.Task.IsCompletedSuccessfully && j.Value.Task.Result["deferred"]?.GetValue<bool>()==true?"deferred":j.Value.Task.IsCompleted ? "complete" : "running" }).ToArray()),
            ["invitationActive"] = _invitation is not null && DateTime.UtcNow < _invitationUntil,
            ["lastOperation"] = _lastOperation, ["bytesServed"] = _bytesServed,
            ["metadataSync"] = MetadataDiagnostics(),
            ["sharingMode"] = "library", ["libraryFolderCount"] = folders.Count,
            ["sharedFolderCount"] = Port == 0 ? 0 : Roots.Count(p => p.Value?["enabled"]?.GetValue<bool>() == true && p.Value?["revoked"]?.GetValue<bool>() != true),
            ["addresses"] = new JsonArray(upInterfaces
                .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
                .Select(a => (JsonNode?)JsonValue.Create(a.Address.ToString())).ToArray()),
            ["roots"] = BuildRootsArrayLocked(folders, enabledOnly: false),
            ["devices"] = new JsonArray(Devices.Select(p => (JsonNode)new JsonObject { ["id"] = p.Key, ["name"] = p.Value!["name"]!.DeepClone(), ["permissions"] = LanPairingPolicy.HasCredential(p.Value.AsObject()) ? LanPairingPolicy.Permissions() : null, ["expiresAt"] = null, ["credentialPolicy"]="until_revoked", ["migration"] = p.Value["permissionMigration"]?.DeepClone() }).ToArray())
        };
        }
    }
    JsonArray BuildRootsArrayLocked(IReadOnlyList<LibraryFolder> folders, bool enabledOnly)
    {
        var arr = new JsonArray();
        foreach (var p in Roots)
        {
            var r = p.Value!;
            var enabled = r["enabled"]!.GetValue<bool>();
            var revoked = r["revoked"]?.GetValue<bool>() ?? false;
            if (enabledOnly && (!enabled || revoked)) continue;
            var folderId = r["folderId"]!.GetValue<long>();
            var identity = r["folderIdentity"]?.GetValue<string>();
            var f = folders.FirstOrDefault(x => x.Id == folderId && x.Identity == identity);
            arr.Add((JsonNode)new JsonObject
            {
                ["rootId"] = p.Key,
                ["folderId"] = folderId,
                ["name"] = f?.DisplayName ?? r["name"]?.GetValue<string>(),
                ["revoked"] = revoked,
                ["enabled"] = enabled,
                ["available"] = f is { Available: true },
            });
        }
        return arr;
    }

    string RootPath(string id)
    {
        LibraryFolder folder;
        lock (_gate)
        {
            if (Roots[id] is not JsonObject root || root["enabled"]?.GetValue<bool>() != true) throw new IOException("Root is not shared");
            folder = _app.Db.Folders().FirstOrDefault(f => f.Id == root["folderId"]!.GetValue<long>())??throw new IOException("Root unavailable");
            if (!folder.Available || folder.Identity != root["folderIdentity"]?.GetValue<string>())throw new IOException("Root unavailable; no deletions inferred");
        }
        if (!_app.GroupSync.IsFolderBoundToMesh(folder.Identity)) throw new IOException("Root is not shared");
        // Filesystem/driver waits never retain the service gate used by UI authorization.
        if(!Directory.Exists(folder.Root))throw new IOException("Root offline; no deletions inferred");
        return LanFiles.Resolve(folder.Root,"",true);
    }
    internal void ReconcileRoots() => ReconcileRoots(Port != 0);
    internal void InvalidateReferenceCache() { lock (_gate) RootRevision++; }
    void ReconcileRoots(bool shareAll)
    {
        // Use persisted records, not an initially empty/loading UI snapshot. Removal is permanent
        // revocation, while an unavailable disk leaves its record/identity intact.
        var folders = _app.Db.Folders();
        var boundIdentities = _app.GroupSync.ComputeLocalMeshFolders(includeRootIds: false).Bound.Select(f => f.FolderIdentity).ToHashSet(StringComparer.Ordinal);
        lock (_gate)
        {
            var previouslyShared = Roots.Where(p => p.Value?["enabled"]?.GetValue<bool>() == true && p.Value?["revoked"]?.GetValue<bool>() != true).Select(p => p.Key).ToArray();
            if (ReconcileRegisteredRoots(Roots, folders, shareAll, f => boundIdentities.Contains(f.Identity)))
            {
                if (previouslyShared.Any(id => Roots[id]?["enabled"]?.GetValue<bool>() != true || Roots[id]?["revoked"]?.GetValue<bool>() == true))
                { InvalidateAll(); _plans.Clear();_manifestCache.Clear(); _rootAuthorizationRevision++; }
                RootRevision++; Save(); Notify();
            }
        }
    }
    // Identity, never a reusable row ID, owns the network namespace. Legacy ID-only and
    // revoked grants remain tombstones; migration must allocate a fresh namespace for them.
    internal static bool ReconcileRegisteredRoots(JsonObject roots, IReadOnlyList<LibraryFolder> folders, bool shareAll, Func<LibraryFolder, bool>? isFolderShared = null)
    {
        var identities = folders.Select(f => f.Identity).Where(i => !string.IsNullOrEmpty(i)).ToHashSet();
        bool changed = false;
        foreach (var root in roots.Select(p => p.Value).OfType<JsonObject>())
            if (root["folderIdentity"]?.GetValue<string>() is not { Length: > 0 } identity || !identities.Contains(identity) || root["revoked"]?.GetValue<bool>() == true)
            {
                if (root["enabled"]?.GetValue<bool>() != false || root["revoked"]?.GetValue<bool>() != true)
                { root["enabled"] = false; root["revoked"] = true; changed = true; }
            }
        if (!shareAll) return changed;
        foreach (var folder in folders.Where(f => !string.IsNullOrEmpty(f.Identity)))
        {
            var shared = isFolderShared is null || isFolderShared(folder);
            var existing = roots.FirstOrDefault(p => p.Value?["folderIdentity"]?.GetValue<string>() == folder.Identity && p.Value?["revoked"]?.GetValue<bool>() != true);
            if (existing.Value is JsonObject root)
            {
                if (root["enabled"]?.GetValue<bool>() != shared || root["folderId"]?.GetValue<long>() != folder.Id || root["name"]?.GetValue<string>() != folder.DisplayName)
                { root["enabled"] = shared; root["folderId"] = folder.Id; root["name"] = folder.DisplayName; changed = true; }
            }
            else if (shared)
            {
                roots[Guid.NewGuid().ToString("N")] = new JsonObject { ["folderId"] = folder.Id, ["folderIdentity"] = folder.Identity, ["name"] = folder.DisplayName, ["enabled"] = true };
                changed = true;
            }
        }
        return changed;
    }
    async Task Accept(TcpListener listener, CancellationToken cancel)
    {
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cancel);
                client.NoDelay = true;
                try
                {
                    client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                    client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
                    client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
                    client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
                }
                catch (SocketException) { }
                if (!_preAdmission.Wait(0))
                {
                    RecordLanEvent("rejected", "pre_admission", "pre_admission_full", null, proxied: false, ip: null, retryAfterSec: 1);
                    client.Dispose();
                    continue;
                }
                _ = Task.Run(() => AcceptAndHandle(client, cancel));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }
    static string SourceKind(IPAddress? ip)
    {
        if (ip is null) return "unknown";
        if (IPAddress.IsLoopback(ip)) return "loopback";
        var bytes = ip.GetAddressBytes();
        if (bytes.Length == 4 && (bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) || (bytes[0] == 192 && bytes[1] == 168)))
            return "lan";
        return "external";
    }
    static string MaskIp(IPAddress? ip)
    {
        if (ip is null) return "unknown";
        if (IPAddress.IsLoopback(ip)) return "127.0.0.1";
        var bytes = ip.GetAddressBytes();
        if (bytes.Length == 4) return $"{bytes[0]}.{bytes[1]}.{bytes[2]}.*";
        return ip.AddressFamily.ToString();
    }
    JsonArray RecentEventsSnapshot()
    {
        // Caller holds _gate.
        return new JsonArray(_recentEvents.Select(e => (JsonNode)e.DeepClone()).ToArray());
    }
    void RecordLanEvent(string kind, string stage, string reason, string? op, bool proxied, IPAddress? ip,
        int retryAfterSec = 0, long elapsedMs = -1, string? trackKey = null, bool warn = true)
    {
        var now = DateTime.UtcNow;
        var srcKind = SourceKind(ip);
        var active = _admission.Active;
        var pending = _admission.Pending;
        var entry = new JsonObject
        {
            ["atUtc"] = now.ToString("O"),
            ["kind"] = kind,
            ["stage"] = stage,
            ["reason"] = reason,
            ["op"] = op,
            ["proxied"] = proxied,
            ["sourceKind"] = srcKind,
            ["active"] = active,
            ["pending"] = pending,
        };
        if (retryAfterSec > 0) entry["retryAfterSec"] = retryAfterSec;
        if (elapsedMs >= 0) entry["elapsedMs"] = elapsedMs;

        bool shouldLog = false;
        int suppressed = 0;
        lock (_gate)
        {
            if (_recentEvents.Count >= 20) _recentEvents.Dequeue();
            _recentEvents.Enqueue(entry);
            if (kind == "rejected" && !string.IsNullOrEmpty(trackKey))
            {
                if (_rejectedKeys.Count >= 128) _rejectedKeys.Clear();
                _rejectedKeys.Add(trackKey);
            }
            var throttleKey = $"{kind}:{stage}:{reason}:{srcKind}";
            if (!_logThrottle.TryGetValue(throttleKey, out var state) || (now - state.LastLog).TotalSeconds >= 5)
            {
                suppressed = state.Suppressed;
                _logThrottle[throttleKey] = (now, 0);
                if (_logThrottle.Count > 64)
                    foreach (var old in _logThrottle.Where(p => (now - p.Value.LastLog).TotalMinutes >= 5).Select(p => p.Key).ToArray())
                        _logThrottle.Remove(old);
                shouldLog = true;
            }
            else
            {
                _logThrottle[throttleKey] = (state.LastLog, state.Suppressed + 1);
            }
        }
        if (!shouldLog) return;
        var msg = $"{kind} stage={stage} reason={reason} src={MaskIp(ip)}({srcKind},proxied={proxied})" +
            (string.IsNullOrEmpty(op) ? "" : $" op={op}") +
            $" active={active} pending={pending}" +
            (retryAfterSec > 0 ? $" retryAfter={retryAfterSec}s" : "") +
            (elapsedMs >= 0 ? $" ms={elapsedMs}" : "") +
            (suppressed > 0 ? $" (+{suppressed} suppressed)" : "");
        if (warn) Log.Warn("lan", msg);
        else Log.Info("lan", msg);
    }
    void RecordRecoveryIfNeeded(string? ipKey, string? deviceKey, IPAddress? ip, bool proxied)
    {
        bool recovered = false;
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(ipKey) && _rejectedKeys.Remove(ipKey)) recovered = true;
            if (!string.IsNullOrEmpty(deviceKey) && _rejectedKeys.Remove(deviceKey)) recovered = true;
        }
        if (recovered)
            RecordLanEvent("recovered", "authenticate", "recovered_after_rejection", null, proxied, ip, warn: false);
    }
    void LogConnectedThrottled(string deviceId, IPAddress clientIp, bool isProxied, string? firstOp, long elapsedMs)
    {
        var now = DateTime.UtcNow;
        var srcKind = SourceKind(clientIp);
        var throttleKey = $"connected:{deviceId}:{srcKind}:{isProxied}";
        int suppressed = 0;
        lock (_gate)
        {
            if (_logThrottle.TryGetValue(throttleKey, out var state) && (now - state.LastLog).TotalSeconds < 60)
            {
                _logThrottle[throttleKey] = (state.LastLog, state.Suppressed + 1);
                return;
            }
            suppressed = state.Suppressed;
            _logThrottle[throttleKey] = (now, 0);
            if (_logThrottle.Count > 64)
                foreach (var old in _logThrottle.Where(p => (now - p.Value.LastLog).TotalMinutes >= 5).Select(p => p.Key).ToArray())
                    _logThrottle.Remove(old);
        }
        var shortDev = deviceId.Length > 8 ? deviceId[..8] : deviceId;
        var msg = $"connected dev={shortDev} src={MaskIp(clientIp)}({srcKind},proxied={isProxied})" +
            (string.IsNullOrEmpty(firstOp) ? "" : $" op={firstOp}") +
            $" active={_admission.Active} pending={_admission.Pending} ms={elapsedMs}" +
            (suppressed > 0 ? $" (+{suppressed} suppressed)" : "");
        Log.Info("lan", msg);
    }
    async Task AcceptAndHandle(TcpClient client, CancellationToken cancel)
    {
        LanAdmission.Lease? lease = null;
        var preHeld = true;
        var started = System.Diagnostics.Stopwatch.StartNew();
        IPAddress? rawIp = null;
        IPAddress? clientIp = null;
        bool isProxied = false;
        var stage = "enter";
        try
        {
            rawIp = ProxyProtocolV2.Normalize(((IPEndPoint)client.Client.RemoteEndPoint!).Address);
            clientIp = rawIp;
            var loopback = IPAddress.IsLoopback(rawIp);
            lease = _admission.Enter(rawIp.ToString(), DateTime.UtcNow, out var enterReason, out var enterRetry, deferredLoopback: loopback);
            _preAdmission.Release();
            preHeld = false;
            if (lease is null)
            {
                RecordLanEvent("rejected", "enter", enterReason, null, proxied: false, ip: rawIp, retryAfterSec: enterRetry, elapsedMs: started.ElapsedMilliseconds, trackKey: "ip:" + rawIp);
                client.Dispose();
                return;
            }

            Stream transport;
            byte firstByte;
            using (var initialDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                initialDeadline.CancelAfter(TimeSpan.FromSeconds(HandshakeTimeoutSeconds));
                using var abort = initialDeadline.Token.Register(client.Dispose);
                stage = "proxy_v2";
                (clientIp, isProxied, transport) = await ProxyProtocolV2.UnwrapAsync(client.GetStream(), rawIp, initialDeadline.Token);
                stage = "peek";
                (firstByte, transport) = await PeekFirstByteAsync(transport, initialDeadline.Token);
            }
            if ((isProxied || loopback) && !_admission.ReassignSource(lease, clientIp.ToString(), DateTime.UtcNow, out var reassignReason, out var reassignRetry))
            {
                RecordLanEvent("rejected", "reassign", reassignReason, null, proxied: isProxied, ip: clientIp, retryAfterSec: reassignRetry, elapsedMs: started.ElapsedMilliseconds, trackKey: "ip:" + clientIp);
                client.Dispose();
                return;
            }
            if (firstByte is (byte)'G' or (byte)'H')
            {
                await HandleHttpDownloadAsync(client, transport, clientIp, isProxied, cancel);
                return;
            }
            await Handle(client, transport, lease, clientIp, isProxied, cancel);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
        {
            Interlocked.Increment(ref _protocolFailures);
            var failIp = clientIp ?? rawIp;
            if (failIp is not null && !IPAddress.IsLoopback(failIp))
                _admission.RecordFailure(failIp.ToString(), DateTime.UtcNow);
            RecordLanEvent("protocol_error", stage, e.GetType().Name, null, proxied: isProxied, ip: failIp, elapsedMs: started.ElapsedMilliseconds);
            client.Dispose();
        }
        finally
        {
            if (preHeld) _preAdmission.Release();
            if (lease is not null) _admission.Exit(lease);
        }
    }
    static JsonObject Error(string code) => new() { ["code"] = code, ["error"] = code switch
    {
        "unauthorized" or "invitation_rejected" => "Authorization denied; ask the PC administrator to authorize or pair this device.",
        "upgrade_required" => "Upgrade both clients for authenticated large frames and asynchronous plans.",
        "busy" => "Resource budget reached. Retry after 30 seconds or select smaller folders.",
        _ => "Request refused. Check authorization, source availability and selection on the PC."
    }};
    async Task Handle(TcpClient client, Stream transport, LanAdmission.Lease lease, IPAddress clientIp, bool isProxied, CancellationToken stopping)
    {
        using (client)
        using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping))
        using (var ssl = new SslStream(transport))
        {
            using var abort = lifetime.Token.Register(client.Dispose);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var started = System.Diagnostics.Stopwatch.StartNew();
            var stage = "tls_handshake";
            string? currentOp = null;
            try
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(HandshakeTimeoutSeconds));
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = Certificate(), EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, deadline.Token);
                stage = "auth_read";
                deadline.CancelAfter(TimeSpan.FromSeconds(HandshakeTimeoutSeconds));
                var first = await ReadFrame(ssl, deadline.Token, LanLimits.AuthFrame, authentication: true);
                var firstOp = first["op"]?.GetValue<string>();
                currentOp = firstOp;
                if (firstOp is "lan_pair_request" or "lan_pair_status" or "lan_pair_cancel")
                {
                    if (isProxied || !LanNetworkGuard.IsLocalAddress(clientIp))
                        throw new UnauthorizedAccessException();
                    stage = "dispatch";
                    var reply = await DispatchLanPairAsync(first, clientIp, deadline.Token);
                    stage = "write_response";
                    deadline.CancelAfter(TimeSpan.FromSeconds(15));
                    await WriteFrame(ssl, reply, deadline.Token);
                    return;
                }
                if (firstOp is "pair" or "mesh_challenge" or "mesh_auth")
                {
                    stage = "dispatch";
                    var reply = await Dispatch(first, deadline.Token);
                    stage = "write_response";
                    deadline.CancelAfter(TimeSpan.FromSeconds(15)); await WriteFrame(ssl, reply, deadline.Token); return;
                }
                stage = "auth_verify";
                var auth = Authenticate(first);
                if (!_admission.Authenticate(lease, auth.Device, out var authRejectReason, out var evictedIdle))
                {
                    RecordLanEvent("rejected", "authenticate", authRejectReason, firstOp, isProxied, clientIp, retryAfterSec: 30, elapsedMs: started.ElapsedMilliseconds, trackKey: "dev:" + auth.Device);
                    await WriteFrame(ssl, BusyResponse(), deadline.Token);
                    return;
                }
                if (evictedIdle)
                    RecordLanEvent("idle_evicted", "authenticate", "device_idle_replaced", firstOp, isProxied, clientIp, elapsedMs: started.ElapsedMilliseconds, warn: false);
                RecordRecoveryIfNeeded("ip:" + clientIp, "dev:" + auth.Device, clientIp, isProxied);
                LogConnectedThrottled(auth.Device, clientIp, isProxied, firstOp, started.ElapsedMilliseconds);
                using var revoked = auth.Lifetime.Register(lifetime.Cancel);
                lifetime.CancelAfter(TimeSpan.FromHours(6)); // Session resource lifetime, never a credential expiry.
                var modern = first["op"]?.GetValue<string>() == "auth" && first["protocol"]?.GetValue<int>() == 4;
                if (first["op"]?.GetValue<string>() == "auth" && !modern) { await WriteFrame(ssl, Error("upgrade_required"), deadline.Token); return; }
                JsonObject? pending = modern ? null : first;
                if (modern) { stage = "auth_reply"; await WriteFrame(ssl, new JsonObject { ["protocol"] = 4, ["authenticated"] = true }, deadline.Token); }
                for (var request = 0; request < 100_000 && !lifetime.IsCancellationRequested; request++)
                {
                    bool large = false;
                    try
                    {
                        using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        readDeadline.CancelAfter(TimeSpan.FromSeconds(30));
                        string? kind = null;
                        var a = pending; pending = null;
                        if (a is null)
                        {
                            stage = "request_header";
                            currentOp = null;
                            _admission.SetIdle(lease, true, DateTime.UtcNow, () => { try { client.Dispose(); } catch { } });
                            try
                            {
                                if (modern)
                                {
                                    JsonObject? header;
                                    try { header = await ReadFrameOrEof(ssl, readDeadline.Token, LanLimits.AuthFrame, authentication: true); }
                                    catch (OperationCanceledException) when (readDeadline.IsCancellationRequested && !lifetime.IsCancellationRequested) { break; }
                                    _admission.SetIdle(lease, false, DateTime.UtcNow);
                                    if (header is null) break;
                                    kind = header["kind"]?.GetValue<string>();
                                    currentOp = kind;
                                    var length = header["length"]?.GetValue<int>() ?? 0;
                                    if (header["op"]?.GetValue<string>() != "request" || length < 2 || length > LanLimits.Request(kind)) throw new IOException("Invalid request header");
                                    lock (_gate) RequireOperation(auth.Device, kind); // Deny unauthorized work before body allocation or acknowledgement.
                                    if (length > LanLimits.SmallFrame || kind is "state" or "preference_delta")
                                    {
                                        large = await _largeFrames.WaitAsync(WorkAdmissionWait, readDeadline.Token);
                                        if (!large)
                                        {
                                            RecordLanEvent("busy", "request_header", "large_frame_budget", kind, isProxied, clientIp, retryAfterSec: 2);
                                            await WriteFrame(ssl, BusyResponse(), readDeadline.Token);
                                            return;
                                        }
                                    }
                                    await WriteFrame(ssl, new JsonObject { ["ready"] = true }, readDeadline.Token);
                                    stage = "request_body";
                                    a = await ReadFrame(ssl, readDeadline.Token, length);
                                    if (a["op"]?.GetValue<string>() != kind) throw new IOException("Operation mismatch");
                                }
                                else
                                {
                                    try { a = await ReadFrameOrEof(ssl, readDeadline.Token, LanLimits.SmallFrame); }
                                    catch (OperationCanceledException) when (readDeadline.IsCancellationRequested && !lifetime.IsCancellationRequested) { break; }
                                    _admission.SetIdle(lease, false, DateTime.UtcNow);
                                    if (a is null) break;
                                }
                            }
                            finally
                            {
                                _admission.SetIdle(lease, false, DateTime.UtcNow);
                            }
                        }
                        if (!modern && a["op"]?.GetValue<string>() is "auth" or "pair") throw new UnauthorizedAccessException();
                        BeginSyncActivity();
                        try
                        {
                            var current = Authenticate(a);
                            if (current.Device != auth.Device || current.Generation != auth.Generation) throw new UnauthorizedAccessException();
                            kind = a["op"]?.GetValue<string>();
                            currentOp = kind;
                            if (!large && kind is "state" or "preference_delta") { large = await _largeFrames.WaitAsync(WorkAdmissionWait, lifetime.Token); if (!large) throw Busy(); }
                            Rate(auth.Device, kind);
                            stage = "dispatch";
                            using var dispatchDeadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                            dispatchDeadline.CancelAfter(TimeSpan.FromSeconds(kind == "plan" && !modern ? 90 : 30));
                            var response = await Dispatch(a, dispatchDeadline.Token, modern);
                            lifetime.Token.ThrowIfCancellationRequested();
                            stage = "write_response";
                            using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                            writeDeadline.CancelAfter(TimeSpan.FromSeconds(15));
                            await WriteFrame(ssl, response, writeDeadline.Token, LanLimits.Response(kind));
                            if(kind=="state") MetadataSent(auth.Device,response);
                        }
                        finally { EndSyncActivity(); }
                    }
                    finally { if (large) _largeFrames.Release(); }
                }
            }
            catch (Exception e) when (e is IOException or AuthenticationException or OperationCanceledException or SocketException or System.Text.Json.JsonException or FormatException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or ObjectDisposedException or OverflowException)
            {
                if (lease.Evicted) return; // Replaced intentionally by a newer connection from the same authenticated device.
                if (stopping.IsCancellationRequested) return;
                Interlocked.Increment(ref _protocolFailures);
                if (e is UnauthorizedAccessException) Interlocked.Increment(ref _authFailures);
                if ((e is UnauthorizedAccessException || lease.Device is null) && !IPAddress.IsLoopback(clientIp))
                    _admission.RecordFailure(clientIp.ToString(), DateTime.UtcNow);
                var kind = e is UnauthorizedAccessException ? "auth_error" : e is LanBusyException ? "busy" : "protocol_error";
                var reason = e is JeekMusic.Core.Sync.GroupSyncException failure ? failure.Code : e.GetType().Name;
                RecordLanEvent(kind, stage, reason, currentOp, isProxied, clientIp, elapsedMs: started.ElapsedMilliseconds);
                try
                {
                    using var errorDeadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); errorDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                    await WriteFrame(ssl, Error(e is UnauthorizedAccessException ? "unauthorized" : e is JeekMusic.Core.Sync.GroupSyncException group ? group.Code : e is LanBusyException ? "busy" : e is FrameTooLargeException ? "upgrade_required" : "request_refused"), errorDeadline.Token);
                }
                catch (Exception ignored) when (ignored is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or SocketException) { }
            }
        }
    }
    async Task<JsonObject> Dispatch(JsonObject a, CancellationToken cancel, bool modern = false)
    {
        var op = a["op"]?.GetValue<string>();
        if (op == "mesh_challenge")
        {
            lock (_gate)
            {
                var id = a["deviceId"]?.GetValue<string>() ?? "";
                if (!MeshTrust.IsValidDeviceId(id) || _app.GroupSync.IsRevoked(id)) throw new UnauthorizedAccessException();
                var now = DateTime.UtcNow;
                foreach (var key in _meshChallenges.Where(p => p.Value.Expires < now).Select(p => p.Key).ToArray())
                    _meshChallenges.Remove(key);
                if (_meshChallenges.Count >= 64) throw Busy();
                var nonce = MeshTrust.GenerateKeyHex();
                _meshChallenges[nonce] = (id, now.AddSeconds(30));
                return new JsonObject
                {
                    ["nonce"] = nonce,
                    ["deviceId"] = _app.GroupSync.LocalDeviceId,
                    ["pin"] = Fingerprint,
                    ["protocol"] = 4,
                };
            }
        }
        if (op == "mesh_auth")
        {
            string id, name, platform, remotePin, remoteEndpoint, token;
            JsonArray lanEndpoints;
            JsonObject? externalEndpoint;
            lock (_gate)
            {
                id = a["deviceId"]?.GetValue<string>() ?? "";
                var nonce = a["nonce"]?.GetValue<string>() ?? "";
                var proof = a["proof"]?.GetValue<string>() ?? "";
                name = a["name"]?.GetValue<string>() ?? "Device";
                platform = a["platform"]?.GetValue<string>() ?? "windows";
                remotePin = a["pin"]?.GetValue<string>() ?? "";
                remoteEndpoint = a["endpoint"]?.GetValue<string>() ?? "";
                if (!MeshTrust.IsValidDeviceId(id) || name.Length > 100 || !_meshChallenges.Remove(nonce, out var challenge)
                    || challenge.DeviceId != id || challenge.Expires < DateTime.UtcNow)
                    throw new UnauthorizedAccessException();
                if (!_app.GroupSync.VerifyMeshAuth(nonce, id, Fingerprint, proof))
                    throw new UnauthorizedAccessException();
                if (Devices[id] is null && Devices.Count >= 64) throw Busy();
                token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                Invalidate(id);
                Devices[id] = new JsonObject
                {
                    ["name"] = name,
                    ["tokenHash"] = Hash(token),
                    ["generation"] = Stamp(),
                    ["permissions"] = LanPairingPolicy.Permissions(),
                    ["permissionMigration"] = LanPairingPolicy.Mode,
                    ["source"] = "mesh",
                };
                Save();
                Notify();
                (lanEndpoints, externalEndpoint) = BuildAdvertisedEndpointsLocked();
            }
            _app.GroupSync.OnPeerAuthenticatedInbound(id, name, platform, remotePin, remoteEndpoint, defaultSyncEnabled: true, source: "mesh");
            var bundle = _app.GroupSync.BuildMeshPairingBundle(includeKey: false);
            return new JsonObject
            {
                ["token"] = token,
                ["protocol"] = 4,
                ["deviceId"] = _app.GroupSync.LocalDeviceId,
                ["pin"] = Fingerprint,
                ["name"] = _app.GroupSync.LocalDeviceName,
                ["lanEndpoints"] = lanEndpoints,
                ["externalEndpoint"] = externalEndpoint,
                ["meshId"] = bundle["meshId"]?.DeepClone(),
                ["meshDirectory"] = bundle["meshDirectory"]?.DeepClone(),
                ["meshRevoked"] = bundle["meshRevoked"]?.DeepClone(),
                ["meshFolderCatalog"] = bundle["meshFolderCatalog"]?.DeepClone(),
            };
        }
        if (op == "pair")
        {
            string id, name, platform, remotePin, remoteEndpoint, token;
            JsonArray lanEndpoints;
            JsonObject? externalEndpoint;
            lock (_gate)
            {
                var invitation = a["invitation"]?.GetValue<string>() ?? "";
                if (_invitation is null || _invitationUntil < DateTime.UtcNow || !Fixed(invitation, _invitation)) { throw new UnauthorizedAccessException(); }
                id = a["deviceId"]?.GetValue<string>() ?? "";
                if (id.Length is < 16 or > 64 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) throw new ArgumentException("Invalid device id");
                name = a["name"]?.GetValue<string>() ?? "Android";
                if (name.Length > 100) throw new ArgumentException("Invalid device name");
                platform = a["platform"]?.GetValue<string>() ?? "android";
                remotePin = a["pin"]?.GetValue<string>() ?? "";
                remoteEndpoint = a["endpoint"]?.GetValue<string>() ?? "";
                token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                if (Devices[id] is null && Devices.Count >= 64) throw Busy();
                Invalidate(id);
                Devices[id] = new JsonObject { ["name"] = name, ["tokenHash"] = Hash(token), ["generation"] = Stamp(), ["permissions"] = LanPairingPolicy.Permissions(), ["permissionMigration"] = LanPairingPolicy.Mode, ["source"] = "paired" };
                _invitation = null; Save(); Notify();
                (lanEndpoints, externalEndpoint) = BuildAdvertisedEndpointsLocked();
            }
            _app.GroupSync.ClearRevocation(id);
            _app.GroupSync.OnPeerAuthenticatedInbound(id, name, platform, remotePin, remoteEndpoint, defaultSyncEnabled: true, source: "paired");
            var bundle = _app.GroupSync.BuildMeshPairingBundle(includeKey: true);
            return new JsonObject
            {
                ["token"] = token,
                ["protocol"] = 4,
                ["deviceId"] = _app.GroupSync.LocalDeviceId,
                ["pin"] = Fingerprint,
                ["name"] = _app.GroupSync.LocalDeviceName,
                ["lanEndpoints"] = lanEndpoints,
                ["externalEndpoint"] = externalEndpoint,
                ["meshId"] = bundle["meshId"]?.DeepClone(),
                ["meshKey"] = bundle["meshKey"]?.DeepClone(),
                ["meshDirectory"] = bundle["meshDirectory"]?.DeepClone(),
                ["meshRevoked"] = bundle["meshRevoked"]?.DeepClone(),
                ["meshFolderCatalog"] = bundle["meshFolderCatalog"]?.DeepClone(),
            };
        }
        cancel.ThrowIfCancellationRequested();
        var device = Authenticate(a).Device;
        if (op == "capabilities")
        {
            lock (_gate)
            {
                var (lanEndpoints, externalEndpoint) = BuildAdvertisedEndpointsLocked();
                return new JsonObject
                {
                    ["protocol"] = 4,
                    ["appUpdateProtocol"] = 1,
                    ["lanFirstProtocol"] = 1,
                    ["lanEndpoints"] = lanEndpoints,
                    ["externalEndpoint"] = externalEndpoint,
                    ["deviceId"] = _app.GroupSync.LocalDeviceId,
                    ["platform"] = "windows",
                    ["pin"] = Fingerprint,
                    ["meshSyncProtocol"] = 1,
                    ["meshFolderProtocol"] = 1,
                    ["artistCoverProtocol"] = 1,
                    ["folderCoverProtocol"] = 1,
                    ["folderPlaybackProtocol"] = 1,
                    ["meshAuthProtocol"] = 1,
                    ["userDataFormat"] = 3,
                    ["peerScheduleProtocol"] = 1,
                    ["fileProtocol"] = 3,
                    ["stSyncProtocol"] = 1,
                    ["contentHashing"] = false,
                    ["conflictProtocol"] = 1,
                    ["conflictStatusProtocol"] = 1,
                    ["replicaConflictSyncProtocol"] = 1,
                    ["syncNetworkPolicy"] = true,
                    ["syncPerformanceDiagnostics"] = true,
                    ["fileDeltaProtocol"] = 1,
                    ["fileAudioReuse"] = 1,
                    ["localFileIndex"] = 1,
                    ["fileComparisonPolicy"] = "mtime_then_size_then_last_edit",
                    ["comparison"] = "size+mtime-exact",
                    ["authorizationPolicy"] = LanPairingPolicy.Mode,
                    ["userDataSyncReady"] = Merge is not null,
                    ["permissions"] = LanPairingPolicy.Permissions(),
                    ["expiresAt"] = null,
                    ["credentialPolicy"] = "until_revoked",
                };
            }
        }
        lock (_gate)
        {
            RequireOperation(device, op);
        }
        if (op is "app_release" or "app_apk_read") return await DispatchAppUpdate(device, op, a, cancel);
        if (op?.StartsWith("mesh_", StringComparison.Ordinal) == true)
        {
            if (!modern) throw new JeekMusic.Core.Sync.GroupSyncException("upgrade_required");
            if (!await _work.WaitAsync(WorkAdmissionWait, cancel)) throw Busy();
            try
            {
                return _app.GroupSync.HandleMesh(op, device, a, commit =>
                {
                    lock (_gate) { cancel.ThrowIfCancellationRequested(); Authenticate(a); RequireOperation(device, op); commit(); }
                });
            }
            finally { _work.Release(); }
        }
        if (op?.StartsWith("file_", StringComparison.Ordinal) == true) return await DispatchFile(a, cancel, modern);
        if (op is not ("roots" or "state" or "preference_training" or "preference_results" or "preference_delta" or "tree" or "plan" or "plan_status" or "plan_cancel" or "manifest" or "read" or "verify")) throw new ArgumentException("Unknown operation");
        lock (_gate) _lastOperation = op;
        if (op == "roots")
        {
            ReconcileRoots();
            var folders = _app.Db.Folders();
            JsonArray roots;
            lock (_gate) roots = BuildRootsArrayLocked(folders, enabledOnly: true);
            var boundRoots = new JsonArray();
            foreach (var row in roots.OfType<JsonObject>())
            {
                var itemRootId = row["rootId"]!.ToString();
                var folderId = row["folderId"]?.GetValue<long>() ?? 0L;
                var folder = folders.FirstOrDefault(f => f.Id == folderId);
                if (folder is not null && !_app.GroupSync.IsFolderBoundToMesh(folder.Identity)) continue;
                if (folder is not null && _app.GroupSync.MeshDisplayNameForFolder(folder) is { Length: > 0 } meshName)
                    row["name"] = meshName;
                row["collectionId"] = _app.GroupSync.CollectionIdForRoot(itemRootId);
                boundRoots.Add(row.DeepClone());
            }
            return new JsonObject { ["roots"] = boundRoots };
        }
        if (op == "state")
        {
            var file = a["state"] as JsonObject;
            MetadataRequested(device,file??new());
            // Compatibility format-2 transport calls the domain merge directly; no disk inbox or directory writes.
            var admitted=false;
            try {
                if (Merge is null) throw Busy(); // Startup readiness is temporary, never a permission failure.
                if(file is null) throw new ArgumentException("Missing state");
                if (file["format"]?.GetValue<int>() != 2 || file["device"]?["id"]?.GetValue<string>() != device) throw new UnauthorizedAccessException();
                if (SyncMerge.ParseFile(file.ToJsonString()) is null) throw new ArgumentException("Invalid sync state");
                if (!(admitted=await _work.WaitAsync(WorkAdmissionWait, cancel))) throw Busy();
                return await Dispatcher.UIThread.InvokeAsync(() => { lock (_gate) { cancel.ThrowIfCancellationRequested(); Authenticate(a); Require(device, "writeSync"); return Merge?.LanExchange(file, a["features"] as JsonObject, a["includeFeatures"]?.GetValue<bool>()??true, cancel, commit => { lock (_gate) { cancel.ThrowIfCancellationRequested(); Authenticate(a); Require(device, "writeSync"); commit(); } }) ?? throw new IOException("Sync merge not ready"); } });
            } catch(Exception ex) { MetadataFailed(device,ex);throw; }
            finally { if(admitted) _work.Release(); }
        }
        if (op is "preference_training" or "preference_results")
        {
            if(a["protocol"]?.GetValue<int>()!=3) throw new ArgumentException("Learning sync requires both devices to upgrade");
            var training=_app.Preferences.Training;
            if(op=="preference_results")
            {
                if (!await _work.WaitAsync(WorkAdmissionWait, cancel)) throw Busy();
                try { cancel.ThrowIfCancellationRequested(); return training.ResultPage(a["offset"]?.GetValue<int>()??0,a["version"]?.GetValue<string>(),cancel); }
                finally { _work.Release(); }
            }
            var action=a["action"]?.GetValue<string>()??"status";
            if(action is "learn" or "resume" or "cancel")
            {
                lock (_gate)
                {
                    cancel.ThrowIfCancellationRequested(); Authenticate(a); Require(device, "manageLearning");
                    if (action == "cancel") { training.CancelOwned("lan:" + device); return training.LearningStatus(); }
                    var r = _rates.GetValueOrDefault(device); var now = DateTime.UtcNow;
                    if ((now - r.Learn).TotalMinutes < 1) throw Busy();
                    r.Learn = now; _rates[device] = r;
                    var download = a["downloadConfirmed"]?.GetValue<bool>() == true;
                    if (download) Require(device, "downloadLearning");
                    return training.StartLearning(download, owner: "lan:" + device, allowDownload: true);
                }
            }
            if(action!="status") throw new ArgumentException("Unsupported remote learning action");
            if (!await _work.WaitAsync(WorkAdmissionWait, cancel)) throw Busy();
            try { cancel.ThrowIfCancellationRequested(); return _app.Preferences.Status(); }
            finally { _work.Release(); }
        }
        if (op == "preference_delta")
        {
            if (!await _work.WaitAsync(WorkAdmissionWait, cancel)) throw Busy();
            try { lock (_gate) { cancel.ThrowIfCancellationRequested(); Authenticate(a); Require(device, "writeSync"); if (a["page"] is not JsonObject) throw new ArgumentException("Missing delta page"); return _app.Preferences.Delta(a); } }
            finally { _work.Release(); }
        }
        if (op is "plan_status" or "plan_cancel")
        {
            lock (_gate)
            {
                var jobId = a["job"]?.GetValue<string>() ?? "";
                if (!_jobs.TryGetValue(jobId, out var job) || job.Device != device) throw new UnauthorizedAccessException();
                if (op == "plan_cancel") return CancelTask(jobId, device);
                if (!job.Task.IsCompleted) return new JsonObject { ["pending"] = true, ["job"] = jobId };
                return job.Task.GetAwaiter().GetResult().DeepClone().AsObject();
            }
        }
        var rootId = a["rootId"]?.GetValue<string>() ?? "";
        var root = RootPath(rootId);
        if (op == "tree")
        {
            var relative = a["path"]?.GetValue<string>() ?? "";
            if (!await _work.WaitAsync(WorkAdmissionWait, cancel)) throw Busy();
            try { return new JsonObject { ["pageSize"] = modern ? 200 : 100_000, ["directories"] = new JsonArray(LanFiles.Directories(root, relative, cancel).Skip(Math.Max(0, a["offset"]?.GetValue<int>() ?? 0)).Take(modern ? 200 : 100_000).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()) }; } finally { _work.Release(); }
        }
        if (op == "plan")
        {
            if(a["fileProtocol"]?.GetValue<int>()!=3)return Error("upgrade_required");
            var selectionArray = a["selection"] as JsonArray ?? throw new ArgumentException("Missing selection");
            var selected = new string[selectionArray.Count];
            for (var i = 0; i < selectionArray.Count; i++)
            {
                if (selectionArray[i] is not JsonValue sv || !sv.TryGetValue<string>(out var item))
                    throw new ArgumentException("Invalid selection entry");
                selected[i] = item;
            }
            if (selected.Length is < 1 or > 1000) throw new ArgumentException("Invalid selection");
            foreach(var selection in selected) {
                LanFiles.Relative(selection,true);
                try { if(!Directory.Exists(LanFiles.Resolve(root,selection,true)))throw new ArgumentException("Selections must be directories"); }
                catch(Exception e) when(e is FileNotFoundException or DirectoryNotFoundException) { /* Missing selected directories are represented by an empty snapshot. */ }
            }
            if (!_planWork.Wait(0)) throw Busy();
            CancellationTokenSource workCancel;
            try
            {
            lock (_gate)
            {
                cancel.ThrowIfCancellationRequested();
                foreach (var key in _jobs.Where(j => j.Value.Task.IsCompleted && (j.Value.Device == device || (DateTime.UtcNow - j.Value.Created).TotalHours > 2)).Select(j => j.Key).ToArray()) { RetireJob(_jobs[key]); _jobs.Remove(key); }
                if (_jobs.Values.Any(j => j.Device == device && !j.Task.IsCompleted) || _jobs.Count >= 64) throw Busy();
                workCancel = CancellationTokenSource.CreateLinkedTokenSource(Authenticate(a).Lifetime, _stop!.Token);
            }
            } catch { _planWork.Release(); throw; }
            workCancel.CancelAfter(TimeSpan.FromMinutes(modern ? 30 : 1.5));
            var revision = _rootAuthorizationRevision;
            async Task<JsonObject> BuildPlan()
            {
                BeginSyncActivity();
                try
                {
                    EnsureRootMarker(rootId, root);
                    long folder;string watch;bool reliable;
                    lock(_gate) { folder=Roots[rootId]!["folderId"]!.GetValue<long>();watch=WatchRevision(rootId);reliable=_app.Library.Watcher.IsWatching(folder); }
                    var elapsed=System.Diagnostics.Stopwatch.StartNew();
                    var cacheVersion=_manifestCache.Version(folder);
                    var cached=_manifestCache.TryGet(rootId,root,selected,watch,reliable,Environment.TickCount64,out var entries,recordMiss:false);
                    var incremental=false;var refreshed=0;var shared=0;
                    if(!cached)cached=incremental=_manifestCache.TryRefresh(folder,rootId,root,selected,watch,reliable,Environment.TickCount64,workCancel.Token,out entries,out refreshed,out shared);
                    if(!cached) {
                        RatePlan(device);
                        _manifestCache.FullScanStarted();
                        entries=await LanFiles.Manifest(root,selected,workCancel.Token,metadataOnly:true,cueCacheDirectory:Path.Combine(AppPaths.DataDir,"lan-cue-metadata"));
                    }
                    var currentRoot=RootPath(rootId);
                    lock (_gate)
                    {
                        workCancel.Token.ThrowIfCancellationRequested(); Authenticate(a); Require(device, "readMusic");
                        if (revision != _rootAuthorizationRevision || currentRoot != root) throw new UnauthorizedAccessException();
                        if(!cached && watch==WatchRevision(rootId))_manifestCache.Store(folder,rootId,root,selected,watch,_app.Library.Watcher.IsWatching(folder),Environment.TickCount64,entries,cacheVersion);
                        foreach (var key in _plans.Where(p => p.Value.Device == device || p.Value.Expires < DateTime.UtcNow).Select(p => p.Key).ToArray()) _plans.Remove(key);
                        if (_plans.Count >= 16 || _plans.Values.Sum(p => p.Files.Count) + entries.Count > 200_000 || _plans.Values.Sum(p => ManifestMemory(p.Files)) + ManifestMemory(entries) > PlansMaximumBytes) throw Busy();
                        var id = Stamp(); var byPath = new Dictionary<string, LanFiles.Entry>(entries.Count, StringComparer.Ordinal);
                        foreach (var e in entries) byPath[e.Path] = e;
                        _plans[id] = (device, rootId, DateTime.UtcNow + PlanLifetime, entries, byPath, selected);
                        return new JsonObject { ["plan"] = id, ["total"] = entries.Count, ["bytes"] = entries.Sum(e => e.Size), ["verification"] = "size+mtime-exact",["cacheHit"]=cached,["incremental"]=incremental,["refreshedPaths"]=refreshed,["libraryMetadataReused"]=shared,["scanMs"]=cached&&!incremental?0:elapsed.ElapsedMilliseconds };
                    }
                }
                catch (OperationCanceledException) { return BusyResponse(); }
                catch (LanBusyException) { return Error("busy"); }
                catch (LanFileDeferred e) { return Error(e.Reason); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return Error("request_refused"); }
                finally { _planWork.Release(); EndSyncActivity(); }
            }
            if (!modern) { using (workCancel) using (cancel.Register(workCancel.Cancel)) return await Task.Run(BuildPlan); }
            lock (_gate)
            {
                var id = Stamp(); var job = new PlanJob(device, workCancel); _jobs[id] = job;
                job.Task = Task.Run(BuildPlan);
                return new JsonObject { ["pending"] = true, ["job"] = id };
            }
        }

        (string Device, string Root, DateTime Expires, IReadOnlyList<LanFiles.Entry> Files, Dictionary<string, LanFiles.Entry> ByPath, IReadOnlyList<string> Selection) plan;
        lock (_gate)
            if (!_plans.TryGetValue(a["plan"]?.GetValue<string>() ?? "", out plan) || plan.Device != device || plan.Root != rootId || plan.Expires < DateTime.UtcNow) throw new UnauthorizedAccessException();
        if (op == "manifest")
        {
            var offset = a["offset"]?.GetValue<int>() ?? 0;
            if (offset < 0) throw new ArgumentException("Invalid offset");
            return new JsonObject { ["files"] = new JsonArray(plan.Files.Skip(offset).Take(200).Select(e => (JsonNode)new JsonObject { ["path"] = e.Path, ["size"] = e.Size, ["modifiedNs"] = e.ModifiedNs, ["exists"] = true, ["metadataVersion"] = FileMetadata.Version(e.Size,e.ModifiedNs), ["precisionNs"] = 100,
                ["dependencies"] = new JsonArray((e.Dependencies ?? []).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()) }).ToArray()) };
        }
        if (op == "read")
        {
            var relative = a["path"]?.GetValue<string>() ?? "";
            if (!plan.ByPath.TryGetValue(relative, out var entry)) throw new UnauthorizedAccessException();
            var offset = a["offset"]?.GetValue<long>() ?? throw new ArgumentException("Missing offset");
            if (offset < 0 || offset > entry.Size) throw new ArgumentException("Invalid offset");
            if (!await _work.WaitAsync(WorkAdmissionWait, cancel)) throw Busy();
            try
            {
            using var input = LanFiles.OpenRead(root, relative);
            if (input.Length != entry.Size || FileMetadata.Token(FileMetadata.Observe(root,relative))!=FileMetadata.Version(entry.Size,entry.ModifiedNs)) throw new IOException("Source changed");
            // Fixed, bounded transport chunks only; no custom block-diff algorithm or whole-file allocation.
            input.Position = offset;
            var length = (int)Math.Min(256 * 1024, input.Length - offset);
            var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, length));
            try
            {
                await WaitTransferBudgetAsync(device, length, cancel);
                await input.ReadExactlyAsync(buffer.AsMemory(0, length), cancel);
                lock (_gate) { Interlocked.Add(ref FileMetadata.TransferBytes, length); _bytesServed += length; if (DateTime.UtcNow - _lastNotify > TimeSpan.FromMilliseconds(500)) { _lastNotify = DateTime.UtcNow; Notify(); } }
                cancel.ThrowIfCancellationRequested();
                return new JsonObject { ["data"] = Convert.ToBase64String(buffer, 0, length) };
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            } finally { _work.Release(); }
        }
        if(op=="verify")
        {
            if(a["fileProtocol"]?.GetValue<int>()!=3)return Error("upgrade_required");
            var path=a["path"]?.GetValue<string>()??"";
            if (!plan.ByPath.TryGetValue(path, out var entry)) throw new UnauthorizedAccessException();
            if(entry.Size>8L*1024*1024*1024)throw new IOException("Verification file byte budget exceeded");
            var expected=FileMetadata.Version(entry.Size,entry.ModifiedNs);
            if(a["expectedVersion"]?.GetValue<string>()!=expected)throw new IOException("Source changed");
            if(!await _work.WaitAsync(WorkAdmissionWait, cancel))throw Busy();
            try {
                using var input=LanFiles.OpenRead(root,path);
                if(FileMetadata.Token(FileMetadata.Observe(root,path))!=expected)throw new IOException("Source changed");
                var result=FileMetadata.Observe(root,path,true);if(FileMetadata.Token(result)!=expected)throw new IOException("Source changed");
                result["stamp"]=FileMetadata.Token(result);return result;
            }finally { _work.Release(); }
        }
        throw new ArgumentException("Unknown operation");
    }
    internal IEnumerable<JsonObject> Incoming(bool features) => ReadIncoming(_inbox, features);

    internal static IEnumerable<JsonObject> ReadIncoming(string directory, bool features)
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").Where(p => p.EndsWith(".features.json") == features))
        {
            JsonObject? file = null;
            try
            {
                if (new FileInfo(path).Length <= 32_000_000)
                {
                    var text = File.ReadAllText(path);
                    file = features ? JsonNode.Parse(text) as JsonObject : SyncMerge.ParseFile(text);
                }
            }
            catch (IOException) { } catch (System.Text.Json.JsonException) { }
            if (file is not null) yield return file;
        }
    }
    static long ManifestMemory(IReadOnlyList<LanFiles.Entry> entries) => entries.Sum(e => 192L + e.Path.Length * 2L + (e.Dependencies?.Sum(d => 32L + d.Length * 2L) ?? 0));
    static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
    static bool Fixed(string a, string b) => CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));
    internal static async Task<JsonObject?> ReadFrameOrEof(Stream stream, CancellationToken cancel = default, int maximum = LanLimits.LargeFrame, bool authentication = false)
    {
        var prefix = new byte[4];
        var read = 0;
        while (read < 4)
        {
            var n = await stream.ReadAsync(prefix.AsMemory(read, 4 - read), cancel);
            if (n == 0)
            {
                if (read == 0) return null;
                throw new EndOfStreamException();
            }
            read += n;
        }
        var length = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (length < 2 || length > maximum) throw new FrameTooLargeException();
        var buffer = new byte[length]; await stream.ReadExactlyAsync(buffer, cancel);
        return LanLimits.Parse(buffer, authentication);
    }
    internal static async Task<JsonObject> ReadFrame(Stream stream, CancellationToken cancel = default, int maximum = LanLimits.LargeFrame, bool authentication = false)
    {
        var prefix = new byte[4]; await stream.ReadExactlyAsync(prefix, cancel); var length = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (length < 2 || length > maximum) throw new FrameTooLargeException();
        var buffer = new byte[length]; await stream.ReadExactlyAsync(buffer, cancel);
        return LanLimits.Parse(buffer, authentication);
    }
    internal static async Task WriteFrame(Stream stream, JsonObject value, CancellationToken cancel = default, int maximum = LanLimits.LargeFrame)
    {
        using var buffer = new FrameBuffer(maximum, cancel);
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer)) { value.WriteTo(writer); writer.Flush(); }
        var prefix = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(prefix, (int)buffer.Length);
        await stream.WriteAsync(prefix, cancel); await stream.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), cancel); await stream.FlushAsync(cancel);
    }
    sealed class FrameBuffer(int maximum, CancellationToken cancel) : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> bytes) { cancel.ThrowIfCancellationRequested(); if (Length + bytes.Length > maximum) throw new IOException("Response budget exceeded; upgrade or split data"); base.Write(bytes); }
        public override void Write(byte[] bytes, int offset, int count) { cancel.ThrowIfCancellationRequested(); if (Length + count > maximum) throw new IOException("Response budget exceeded; upgrade or split data"); base.Write(bytes, offset, count); }
    }
    sealed class FrameTooLargeException : IOException { }
    Task? _shutdown;
    internal Task StopForExit()
    {
        lock (_gate)
        {
            if (_shutdown is not null) return _shutdown;
            _disposed = true; _listenerRevision++; _reservation?.Dispose(); _reservation = null;
            _app.Library.SnapshotChanged -= ReconcileRoots;
            _app.Library.Watcher.DirsChanged -= OnFileDirectoriesChanged;
            _app.Library.Watcher.Failed -= OnFileWatcherFailed;
            _app.Library.Watcher.MetadataChanged -= OnFileMetadataChanged;
            StopLanDiscovery();
            InvalidateAll(); _stop?.Cancel(); _listener?.Stop(); _listener = null;
            _certificate?.Dispose();
            return _shutdown = FinishShutdown();
        }
    }
    async Task FinishShutdown()
    {
        try
        {
            if (_config["firewallManaged"]?.GetValue<bool>() == true)
                await _firewall.Set(_config["bindAddress"]!.GetValue<string>(), 0).ConfigureAwait(false);
        }
        finally
        {
            await _firewall.CloseAsync().ConfigureAwait(false);
            await _fileWork.WaitAsync().ConfigureAwait(false);
            try { _fileStore?.Dispose(); _fileStore = null; }
            finally { _fileWork.Release(); }
        }
    }
    public void Dispose() => StopForExit().GetAwaiter().GetResult();
}
