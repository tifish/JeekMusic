using System.Text;
using System.Text.Json.Nodes;
using JeekMusic.Sync;
using JeekMusic.Automation;

namespace JeekMusic.App.Tests;

public sealed class LanSecurityTests
{
    [Fact]
    public void McpNestedPermissionsRequireAllBooleanFieldsAndRejectUnknownKeys()
    {
        var schema = McpTools.BuildCatalog().Single(t => t!["name"]!.GetValue<string>() == "lan_sync_control")!["inputSchema"]!.AsObject();
        var a = JsonNode.Parse("{\"action\":\"authorize\",\"deviceId\":\"test\",\"permissions\":{\"readMusic\":true,\"writeSync\":false,\"manageLearning\":false,\"downloadLearning\":false}}")!.AsObject();
        McpSession.Validate(a, schema);
        a["permissions"]!["extra"] = true; Assert.Throws<ArgumentException>(() => McpSession.Validate(a, schema));
        a["permissions"]!.AsObject().Remove("extra"); a["permissions"]!["writeSync"] = "yes";
        Assert.Throws<ArgumentException>(() => McpSession.Validate(a, schema));
        a["permissions"]!.AsObject().Remove("writeSync"); Assert.Throws<ArgumentException>(() => McpSession.Validate(a, schema));
    }
    [Fact]
    public void AdmissionSeparatesStagesBoundsDistributedKeysAndRecovers()
    {
        var b = new LanAdmission(); var now = DateTime.UtcNow;
        var peers = new List<LanAdmission.Lease>();
        for (int i = 0; i < LanAdmission.MaxAuthenticated; i++)
        {
            var p = Assert.IsType<LanAdmission.Lease>(b.Enter("nat" + i / LanAdmission.MaxAuthenticatedPerSource, now.AddSeconds(i)));
            Assert.True(b.Authenticate(p, "device" + i / 2)); peers.Add(p);
        }
        for (int i = 0; i < LanAdmission.MaxUnauthenticated; i++)
            peers.Add(Assert.IsType<LanAdmission.Lease>(b.Enter("attack" + i, now.AddSeconds(40 + i))));
        Assert.Equal(LanAdmission.MaxAuthenticated + LanAdmission.MaxUnauthenticated, b.Active);
        Assert.Equal(LanAdmission.MaxUnauthenticated, b.Pending);
        Assert.Null(b.Enter("extra", now.AddSeconds(60)));
        foreach (var p in peers) b.Exit(p);
        Assert.Equal(0, b.Active);
        for (int i = 0; i < 5000; i++) { var p = b.Enter("source" + i, now.AddSeconds(61 + i / 128)); if (p is not null) b.Exit(p); }
        Assert.InRange(b.SourceCount, 0, LanAdmission.MaxSources);
        var recovered = b.Enter("legitimate", now.AddMinutes(5)); Assert.NotNull(recovered); b.Exit(recovered!);
    }
    [Fact]
    public void NatSupportsGenerousAuthenticatedDevicesAndIndependentSyncSessionsPerDevice()
    {
        var b = new LanAdmission(); var now = DateTime.UtcNow;
        var peers = new List<LanAdmission.Lease>();
        for (int i = 0; i < LanAdmission.MaxAuthenticatedPerSource; i++) { var p = b.Enter("nat", now)!; Assert.True(b.Authenticate(p, "device" + i)); peers.Add(p); }
        var extra = b.Enter("nat", now)!; Assert.False(b.Authenticate(extra, "extra")); b.Exit(extra);
        foreach (var p in peers) b.Exit(p);
        var sessions = new List<LanAdmission.Lease>();
        for (int i = 0; i < LanAdmission.DeviceSessions; i++) {
            var session = b.Enter("nat", now)!;
            Assert.True(b.Authenticate(session, "same")); sessions.Add(session);
        }
        var over = b.Enter("other", now)!; Assert.False(b.Authenticate(over, "same")); b.Exit(over);
        b.Exit(sessions[0]);
        Assert.True(b.Authenticate(b.Enter("nat", now)!, "same"));
    }
    [Theory]
    [InlineData("{\"op\":\"auth\",\"op\":\"pair\"}")]
    [InlineData("{\"op\":[]}")]
    [InlineData("{\"a\":{\"b\":{\"c\":{\"d\":{\"e\":1}}}}}")]
    public void AuthenticationRejectsAmbiguousFieldsAndDepth(string json) => Assert.ThrowsAny<Exception>(() => LanLimits.Parse(Encoding.UTF8.GetBytes(json), true));
    [Fact]
    public async Task FramesRejectBeforeBodyAllocationAndValidateEncodingAndCancellation()
    {
        await Assert.ThrowsAnyAsync<IOException>(() => LanSyncService.ReadFrame(new MemoryStream(new byte[] { 1, 0, 0, 0 }), maximum: 4096, authentication: true));
        Assert.ThrowsAny<Exception>(() => LanLimits.Parse(new byte[] { 123, 34, 97, 34, 58, 34, 255, 34, 125 }, true));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LanSyncService.ReadFrame(new MemoryStream(), cancelled.Token, 4096, true));
        await Assert.ThrowsAnyAsync<IOException>(() => LanSyncService.WriteFrame(new MemoryStream(), new JsonObject { ["data"] = new string('x', 8192) }, maximum: 4096));
    }

    [Fact]
    public async Task ProxyProtocolV2AutoDetectsFromAnySourceAndPassesThroughDirectTls()
    {
        var tlsClientHello = new byte[] { 0x16, 0x03, 0x01, 0x00, 0x05, 0xAA, 0xBB };
        var header = ProxyProtocolV2.BuildHeader(
            System.Net.IPAddress.Parse("203.0.113.42"), 54321,
            System.Net.IPAddress.Parse("192.168.1.7"), 39843);
        var proxiedPayload = header.Concat(tlsClientHello).ToArray();

        // LAN proxy (e.g., FRP on 192.168.1.5): real client IP restored and TLS bytes intact.
        var (clientIp, isProxied, unwrapped) = await ProxyProtocolV2.UnwrapAsync(
            new MemoryStream(proxiedPayload), System.Net.IPAddress.Parse("192.168.1.5"), CancellationToken.None);
        Assert.True(isProxied);
        Assert.Equal("203.0.113.42", clientIp.ToString());
        var remaining = new byte[tlsClientHello.Length];
        await unwrapped.ReadExactlyAsync(remaining);
        Assert.Equal(tlsClientHello, remaining);

        // Public/non-RFC1918 proxy IP also has PROXY v2 header parsed (no source IP restriction).
        var (pubClientIp, pubProxied, pubUnwrapped) = await ProxyProtocolV2.UnwrapAsync(
            new MemoryStream(proxiedPayload), System.Net.IPAddress.Parse("198.51.100.9"), CancellationToken.None);
        Assert.True(pubProxied);
        Assert.Equal("203.0.113.42", pubClientIp.ToString());
        var pubRemaining = new byte[tlsClientHello.Length];
        await pubUnwrapped.ReadExactlyAsync(pubRemaining);
        Assert.Equal(tlsClientHello, pubRemaining);

        // Direct TLS client without PROXY header (LAN or public): passes through untouched with exact bytes.
        var (lanIp, lanProxied, lanStream) = await ProxyProtocolV2.UnwrapAsync(
            new MemoryStream(tlsClientHello), System.Net.IPAddress.Parse("192.168.1.50"), CancellationToken.None);
        Assert.False(lanProxied);
        Assert.Equal("192.168.1.50", lanIp.ToString());
        var lanBytes = new byte[tlsClientHello.Length];
        await lanStream.ReadExactlyAsync(lanBytes);
        Assert.Equal(tlsClientHello, lanBytes);

        var (directPubIp, directPubProxied, directPubStream) = await ProxyProtocolV2.UnwrapAsync(
            new MemoryStream(tlsClientHello), System.Net.IPAddress.Parse("198.51.100.9"), CancellationToken.None);
        Assert.False(directPubProxied);
        Assert.Equal("198.51.100.9", directPubIp.ToString());
        var directPubBytes = new byte[tlsClientHello.Length];
        await directPubStream.ReadExactlyAsync(directPubBytes);
        Assert.Equal(tlsClientHello, directPubBytes);
    }

    [Fact]
    public void LanPeerStoreEncryptsTokenAtRestWithDpapiAndReadsLegacyPlaintext()
    {
        var dir = Directory.CreateTempSubdirectory("jeekmusic-peerstore");
        try
        {
            var path = Path.Combine(dir.FullName, "sync-peers.json");
            var store = new LanPeerStore(path);
            const string rawToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            store.Save("peer1", new JsonObject { ["host"] = "h.198059.xyz", ["port"] = 39843, ["token"] = rawToken });

            var diskText = File.ReadAllText(path);
            Assert.DoesNotContain(rawToken, diskText);
            Assert.Contains("dpapi:", diskText);

            var loaded = store.Connection("peer1");
            Assert.Equal(rawToken, loaded["token"]?.GetValue<string>());

            // Legacy plaintext token remains readable.
            File.WriteAllText(path, new JsonObject { ["peers"] = new JsonObject { ["legacy"] = new JsonObject { ["token"] = rawToken } } }.ToJsonString());
            Assert.Equal(rawToken, store.Connection("legacy")["token"]?.GetValue<string>());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void FileRequiredFieldHelpersThrowArgumentExceptionOnMissingOrWrongType()
    {
        var empty = new JsonObject();
        Assert.Throws<ArgumentException>(() => LanSyncService.RequireString(empty, "path"));
        Assert.Throws<ArgumentException>(() => LanSyncService.RequireInt(empty, "offset"));
        Assert.Throws<ArgumentException>(() => LanSyncService.RequireLong(empty, "size"));
        Assert.Throws<ArgumentException>(() => LanSyncService.RequireArray(empty, "ids"));
        Assert.Throws<ArgumentException>(() => LanSyncService.RequireStringArray(new JsonObject { ["selection"] = new JsonArray(JsonValue.Create(123)) }, "selection"));
    }

    [Fact]
    public void LoopbackProxyPreUnwrapDoesNotPoisonLoopbackQuotaAndConcurrencyRejectionPreservesRateBudget()
    {
        var b = new LanAdmission();
        var now = DateTime.UtcNow;

        // Six simultaneous pre-unwrap proxied connections arriving via 127.0.0.1 (frpc)
        // stay within global pending ceiling (8) and are accounted against their real client IPs after PROXY v2 unwrap.
        var proxied = new List<LanAdmission.Lease>();
        for (int i = 0; i < 6; i++)
        {
            var lease = b.Enter("127.0.0.1", now, out var reason, out _, deferredLoopback: true);
            Assert.NotNull(lease);
            Assert.Equal("", reason);
            Assert.True(b.ReassignSource(lease!, $"203.0.113.{i + 1}", now, out _, out _));
            proxied.Add(lease!);
        }
        foreach (var lease in proxied) b.Exit(lease);

        // Concurrency rejection (9th unauth from same IP) must not burn the failure or flood budgets.
        var same = new List<LanAdmission.Lease>();
        for (int i = 0; i < LanAdmission.MaxUnauthenticatedPerSource; i++) same.Add(Assert.IsType<LanAdmission.Lease>(b.Enter("198.51.100.7", now, out _, out _)));
        for (int i = 0; i < 150; i++)
        {
            Assert.Null(b.Enter("198.51.100.7", now.AddMilliseconds(i * 20), out var reason, out _));
            Assert.Equal("source_unauth_full", reason);
        }
        foreach (var lease in same) b.Exit(lease);
        var recovered = b.Enter("198.51.100.7", now.AddSeconds(5), out var recReason, out _);
        Assert.NotNull(recovered);
        Assert.Equal("", recReason);
        b.Exit(recovered!);
    }

    [Fact]
    public void FailureBasedRateLimitBlocksAbusiveSourceWhileAllowingHeavyLegitimateShortConnections()
    {
        var b = new LanAdmission();
        var now = DateTime.UtcNow;

        // A legitimate paired phone opening 250 short-lived sessions in 50s is never locked out.
        for (int i = 0; i < 250; i++)
        {
            var lease = Assert.IsType<LanAdmission.Lease>(b.Enter("203.0.113.50", now.AddMilliseconds(i * 200), out var reason, out _));
            Assert.Equal("", reason);
            Assert.True(b.Authenticate(lease, "my-phone"));
            b.Exit(lease);
        }

        // An abusive scanner accumulating 30 failures in 60s gets throttled until the window expires.
        for (int i = 0; i < LanAdmission.MaxSourceFailuresPerMinute; i++)
            b.RecordFailure("198.51.100.99", now.AddSeconds(1));
        Assert.Null(b.Enter("198.51.100.99", now.AddSeconds(10), out var blockedReason, out var retrySec));
        Assert.Equal("source_failure_rate_limit", blockedReason);
        Assert.InRange(retrySec, 1, 60);

        // After the 60s penalty window expires, the source recovers cleanly.
        var after = b.Enter("198.51.100.99", now.AddSeconds(65), out var afterReason, out _);
        Assert.NotNull(after);
        Assert.Equal("", afterReason);
        b.Exit(after!);
    }

    [Fact]
    public void IdleAuthenticatedSessionForSameDeviceIsEvictedOnReconnectWithoutBusyRejection()
    {
        var b = new LanAdmission();
        var now = DateTime.UtcNow;
        var sessions = new List<LanAdmission.Lease>();
        var evictedOrder = new List<int>();
        for (int i = 0; i < LanAdmission.DeviceSessions; i++)
        {
            var idx = i;
            var s = Assert.IsType<LanAdmission.Lease>(b.Enter("203.0.113.10", now.AddMilliseconds(i)));
            Assert.True(b.Authenticate(s, "phone-1", out _, out var evicted));
            Assert.False(evicted);
            if (i < 2) b.SetIdle(s, true, now.AddSeconds(i), () => evictedOrder.Add(idx));
            sessions.Add(s);
        }

        // Fifth session from the same device replaces the oldest idle session instead of failing with busy.
        var reconnect = Assert.IsType<LanAdmission.Lease>(b.Enter("203.0.113.11", now.AddSeconds(10)));
        Assert.True(b.Authenticate(reconnect, "phone-1", out var reason, out var didEvict));
        Assert.Equal("", reason);
        Assert.True(didEvict);
        Assert.Equal([0], evictedOrder);
        Assert.True(sessions[0].Evicted);
        Assert.Equal(1, b.IdleEvictions);

        // Once all 4 remaining sessions are active (no idle left), a 6th is still rejected with device_sessions_full.
        b.SetIdle(sessions[1], false, now.AddSeconds(11));
        var sixth = Assert.IsType<LanAdmission.Lease>(b.Enter("203.0.113.11", now.AddSeconds(12)));
        Assert.False(b.Authenticate(sixth, "phone-1", out var fullReason, out var sixthEvicted));
        Assert.Equal("device_sessions_full", fullReason);
        Assert.False(sixthEvicted);
        b.Exit(sixth);
        foreach (var s in sessions) b.Exit(s);
        b.Exit(reconnect);
    }

    [Fact]
    public async Task ReadFrameOrEofReturnsNullOnCleanBoundaryEofAndThrowsOnTruncatedPrefix()
    {
        Assert.Null(await LanSyncService.ReadFrameOrEof(new MemoryStream(), CancellationToken.None, 4096, true));
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            LanSyncService.ReadFrameOrEof(new MemoryStream(new byte[] { 0x00, 0x00 }), CancellationToken.None, 4096, true));
    }

    [Fact]
    public void HandshakeTimeoutAllowsCellularAndProxiedRoundTrips()
    {
        Assert.Equal(15, LanSyncService.HandshakeTimeoutSeconds);
    }
}
