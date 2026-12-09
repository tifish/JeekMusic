using System.Text.Json;
using System.Text.Json.Nodes;

namespace JeekMusic.Sync;

/// <summary>Fixed global ceilings remain authoritative even with distributed sources. No queues.</summary>
internal sealed class LanAdmission
{
    // File transfer, learning, automatic polling and conflict exchange use independent sessions.
    // Keep the global (16) and per-source (8) ceilings authoritative.
    internal const int DeviceSessions = 4;
    internal sealed class Lease(string source)
    {
        public string Source { get; internal set; } = source;
        public string? Device;
        internal bool SourceCounted;
        internal bool Idle;
        internal DateTime IdleSince;
        internal Action? Evict;
        internal volatile bool Evicted;
    }
    sealed class Source { public DateTime Window; public int Attempts; }
    readonly object gate = new();
    readonly Dictionary<string, Source> sources = new();
    readonly HashSet<Lease> live = new();
    DateTime window;
    int attempts;
    public long Rejected { get; private set; }
    public long IdleEvictions { get; private set; }
    public int Active { get { lock (gate) return live.Count; } }
    public int Pending { get { lock (gate) return live.Count(l => l.Device is null); } }
    public int SourceCount { get { lock (gate) return sources.Count; } }
    public Lease? Enter(string ip, DateTime now) => Enter(ip, now, out _, out _, deferredLoopback: false);
    public Lease? Enter(string ip, DateTime now, out string reason, out int retryAfterSec, bool deferredLoopback = false)
    {
        reason = "";
        retryAfterSec = 0;
        lock (gate)
        {
            if ((now - window).TotalSeconds >= 1) { window = now; attempts = 0; }
            if (++attempts > 64) { Rejected++; reason = "global_rate_limit"; retryAfterSec = 1; return null; }
            if (live.Count >= 24) { Rejected++; reason = "global_connections_full"; return null; }
            if (live.Count(l => l.Device is null) >= 8) { Rejected++; reason = "global_unauth_full"; return null; }
            if (deferredLoopback)
            {
                // Local proxy connections (e.g. frpc on 127.0.0.1) share one loopback address until PROXY v2 unwraps the real client IP.
                var proxyLease = new Lease(ip) { SourceCounted = false };
                live.Add(proxyLease);
                return proxyLease;
            }
            if (!sources.TryGetValue(ip, out var source))
            {
                foreach (var key in sources.Where(p => (now - p.Value.Window).TotalSeconds >= 60).Select(p => p.Key).ToArray()) sources.Remove(key);
                if (sources.Count >= 1024) { Rejected++; reason = "source_table_full"; return null; }
                sources[ip] = source = new Source { Window = now };
            }
            if ((now - source.Window).TotalSeconds >= 60) { source.Window = now; source.Attempts = 0; }
            if (live.Count(l => l.Device is null && l.Source == ip) >= 4)
            { Rejected++; reason = "source_unauth_full"; return null; }
            if (source.Attempts >= 120)
            {
                Rejected++;
                reason = "source_rate_limit";
                retryAfterSec = Math.Max(1, (int)Math.Ceiling(60.0 - (now - source.Window).TotalSeconds));
                return null;
            }
            source.Attempts++;
            var lease = new Lease(ip) { SourceCounted = true }; live.Add(lease); return lease;
        }
    }
    public bool ReassignSource(Lease lease, string newIp, DateTime now) => ReassignSource(lease, newIp, now, out _, out _);
    public bool ReassignSource(Lease lease, string newIp, DateTime now, out string reason, out int retryAfterSec)
    {
        reason = "";
        retryAfterSec = 0;
        lock (gate)
        {
            if (lease.Source == newIp && lease.SourceCounted) return true;
            var oldIp = lease.Source;
            if (lease.SourceCounted && sources.TryGetValue(oldIp, out var oldSource) && oldSource.Attempts > 0)
                oldSource.Attempts--;
            lease.SourceCounted = false;
            if (!sources.TryGetValue(newIp, out var target))
            {
                foreach (var key in sources.Where(p => (now - p.Value.Window).TotalSeconds >= 60).Select(p => p.Key).ToArray()) sources.Remove(key);
                if (sources.Count >= 1024) { Rejected++; reason = "source_table_full"; return false; }
                sources[newIp] = target = new Source { Window = now };
            }
            if ((now - target.Window).TotalSeconds >= 60) { target.Window = now; target.Attempts = 0; }
            if (live.Count(l => !ReferenceEquals(l, lease) && l.Device is null && l.Source == newIp) >= 4)
            { Rejected++; reason = "source_unauth_full"; return false; }
            if (target.Attempts >= 120)
            {
                Rejected++;
                reason = "source_rate_limit";
                retryAfterSec = Math.Max(1, (int)Math.Ceiling(60.0 - (now - target.Window).TotalSeconds));
                return false;
            }
            target.Attempts++;
            lease.Source = newIp;
            lease.SourceCounted = true;
            return true;
        }
    }
    public void SetIdle(Lease lease, bool idle, DateTime now, Action? evict = null)
    {
        lock (gate)
        {
            if (!live.Contains(lease)) return;
            lease.Idle = idle;
            lease.IdleSince = idle ? now : default;
            lease.Evict = idle ? evict : null;
        }
    }
    public bool Authenticate(Lease lease, string device) => Authenticate(lease, device, out _, out _);
    public bool Authenticate(Lease lease, string device, out string reason, out bool evictedIdle)
    {
        reason = "";
        evictedIdle = false;
        Action? evictAction = null;
        lock (gate)
        {
            if (lease.Device == device) return true;
            if (lease.Device is not null) { Rejected++; reason = "already_authenticated"; return false; }
            bool overGlobal = live.Count(l => l.Device is not null) >= 16;
            bool overDevice = live.Count(l => l.Device == device) >= DeviceSessions;
            bool overSource = live.Count(l => l.Device is not null && l.Source == lease.Source) >= 8;
            if (overGlobal || overDevice || overSource)
            {
                // Replace the oldest idle keepalive session for the SAME authenticated device
                // so cellular NAT drops or reconnect bursts do not lock out the device for 30s.
                var stale = live.Where(l => !ReferenceEquals(l, lease) && l.Device == device && l.Idle)
                    .OrderBy(l => l.IdleSince)
                    .FirstOrDefault();
                if (stale is not null)
                {
                    stale.Evicted = true;
                    stale.Idle = false;
                    evictAction = stale.Evict;
                    stale.Evict = null;
                    live.Remove(stale);
                    IdleEvictions++;
                    evictedIdle = true;
                    overGlobal = live.Count(l => l.Device is not null) >= 16;
                    overDevice = live.Count(l => l.Device == device) >= DeviceSessions;
                    overSource = live.Count(l => l.Device is not null && l.Source == lease.Source) >= 8;
                }
            }
            if (overGlobal || overDevice || overSource)
            {
                Rejected++;
                reason = overDevice ? "device_sessions_full" : overSource ? "source_auth_full" : "global_auth_full";
                return false;
            }
            lease.Device = device;
            lease.Idle = false;
            lease.Evict = null;
        }
        evictAction?.Invoke();
        return true;
    }
    public void Exit(Lease lease) { lock (gate) live.Remove(lease); }
}

internal static class LanLimits
{
    public const int SmallFrame = 64 * 1024;
    public const int AuthFrame = 4096;
    public const int LargeFrame = 32_000_000;
    public static int Request(string? op) => op switch { "state" => LargeFrame, "preference_delta" or "group_push" or "mesh_push" => 4_000_000, "mesh_gossip" => 512 * 1024, "file_chunk"=>512*1024, _ => SmallFrame };
    public static int Response(string? op) => op == "state" ? LargeFrame : op?.StartsWith("group_",StringComparison.Ordinal)==true || op?.StartsWith("mesh_",StringComparison.Ordinal)==true ? 4_000_000 : 2_000_000;
    public static void Validate(JsonObject value, bool authentication)
    {
        var count = 0;
        void Visit(JsonNode? node, int depth)
        {
            if (++count > (authentication ? 32 : 1_000_000) || depth > (authentication ? 4 : 32)) throw new IOException("JSON budget exceeded");
            if (node is JsonObject obj)
            {
                if (obj.Count > (authentication ? 8 : 100_000)) throw new IOException("Too many fields");
                foreach (var p in obj) { if (p.Key.Length > (authentication ? 128 : 4096)) throw new IOException("Field too long"); Visit(p.Value, depth + 1); }
            }
            else if (node is JsonArray array) foreach (var child in array) Visit(child, depth + 1);
            else if (node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > (authentication ? 256 : 1_000_000)) throw new IOException("String too long");
        }
        Visit(value, 0);
        foreach (var field in new[] { "op", "deviceId", "token", "invitation", "rootId", "plan", "job", "kind", "scope", "operation", "mapping" })
            if (value[field] is { } n && (n is not JsonValue v || !v.TryGetValue<string>(out var s) || s.Length > 64)) throw new IOException("Invalid control field");
    }
    public static JsonObject Parse(byte[] bytes, bool authentication)
    {
        // Validate token count, strings and duplicates before allocating a DOM.
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = authentication ? 4 : 32 });
        var objects = new Stack<HashSet<string>>();
        int tokens = 0;
        while (reader.Read())
        {
            if (++tokens > (authentication ? 64 : 1_000_000)) throw new IOException("JSON token budget exceeded");
            if (reader.TokenType == JsonTokenType.StartObject) objects.Push(new(StringComparer.Ordinal));
            else if (reader.TokenType == JsonTokenType.EndObject) objects.Pop();
            else if (reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueSpan.Length > (authentication ? 512 : 16_384)) throw new IOException("Field budget exceeded");
                var key = reader.GetString()!;
                if (!objects.Peek().Add(key) || objects.Peek().Count > (authentication ? 8 : 100_000)) throw new IOException("Duplicate or excessive fields");
            }
            else if (reader.TokenType == JsonTokenType.String)
            {
                if (reader.ValueSpan.Length > (authentication ? 1024 : 4_000_000)) throw new IOException("String budget exceeded");
                var text = reader.GetString()!; // strict UTF-8 validation, before DOM creation
                if (text.Length > (authentication ? 256 : 1_000_000)) throw new IOException("String budget exceeded");
            }
        }
        var value = JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { MaxDepth = authentication ? 4 : 32 }) as JsonObject ?? throw new IOException("Object required");
        Validate(value, authentication); return value;
    }
}
