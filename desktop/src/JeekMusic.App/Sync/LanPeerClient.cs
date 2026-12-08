using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;
using JeekTools.Sync;

namespace JeekMusic.Sync;

internal sealed class LanPeerException(string code) : IOException("PC sync request refused: " + code)
{
    public string Code { get; } = code;
}

internal sealed record MeshClientAuth(
    string MeshKey,
    string LocalName,
    string LocalPin,
    string? LocalEndpoint,
    Action<JsonObject, string, int> OnMeshAuthenticated);

/// <summary>
/// The same v4 TLS framing used by Android, with multi-endpoint fallback and transparent
/// mesh challenge-response authorization for mesh-introduced peers.
/// </summary>
internal sealed class LanPeerClient(JsonObject connection, MeshClientAuth? meshAuth = null) : IAsyncDisposable
{
    TcpClient? tcp;
    SslStream? stream;
    bool authenticated;
    long nextRequest;
    string connectedHost = "";
    int connectedPort;
    readonly SemaphoreSlim serial = new(1, 1);
    static string S(JsonNode? node) => node?.GetValue<string>() ?? "";

    public void Cancel()
    {
        stream?.Dispose();
        tcp?.Dispose();
        stream = null;
        tcp = null;
        authenticated = false;
    }

    List<(string Host, int Port)> CandidateEndpoints()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<(string Host, int Port)>();
        void Add(string? host, int port)
        {
            host = host?.Trim() ?? "";
            if (host.Length == 0 || port is < 1 or > 65535) return;
            if (seen.Add($"{host}:{port}")) list.Add((host, port));
        }

        if (connection["host"] is JsonValue hv && hv.TryGetValue<string>(out var h) && connection["port"] is JsonValue pv && pv.TryGetValue<int>(out var p))
            Add(h, p);
        if (connection["lanEndpoints"] is JsonArray lan)
        {
            foreach (var item in lan.OfType<JsonObject>())
                if (item["port"] is JsonValue lp && lp.TryGetValue<int>(out var port)) Add(S(item["host"]), port);
        }
        if (connection["externalEndpoint"] is JsonObject ext && ext["port"] is JsonValue ep && ep.TryGetValue<int>(out var eport))
            Add(S(ext["host"]), eport);
        return list;
    }

    async Task Connect(CancellationToken cancellation)
    {
        if (stream is not null) return;
        var pin = S(connection["pin"]);
        if (!MeshTrust.IsValidHex64(pin)) throw new ArgumentException("Invalid PC fingerprint");
        var candidates = CandidateEndpoints();
        if (candidates.Count == 0) throw new IOException("Missing PC endpoint");

        Exception? firstError = null;
        foreach (var (host, port) in candidates)
        {
            TcpClient? attemptTcp = null;
            SslStream? attemptSsl = null;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                attemptTcp = new TcpClient { NoDelay = true };
                await attemptTcp.ConnectAsync(host, port, deadline.Token);
                attemptSsl = new SslStream(attemptTcp.GetStream(), false, (_, certificate, _, _) =>
                {
                    if (certificate is null) return false;
                    using var cert = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                    return Convert.ToHexStringLower(SHA256.HashData(cert.RawData)) == pin
                        && cert.NotBefore.ToUniversalTime() <= DateTime.UtcNow
                        && cert.NotAfter.ToUniversalTime() >= DateTime.UtcNow;
                });
                await attemptSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                }, deadline.Token);
                tcp = attemptTcp;
                stream = attemptSsl;
                connectedHost = host;
                connectedPort = port;
                connection["host"] = host;
                connection["port"] = port;
                return;
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException && !cancellation.IsCancellationRequested)
            {
                attemptSsl?.Dispose();
                attemptTcp?.Dispose();
                firstError ??= e;
            }
            catch
            {
                attemptSsl?.Dispose();
                attemptTcp?.Dispose();
                throw;
            }
        }
        throw firstError ?? new IOException("PC is unreachable");
    }

    async Task Send(JsonObject value, int maximum, CancellationToken cancellation)
    {
        var bytes = Encoding.UTF8.GetBytes(value.ToJsonString());
        if (bytes.Length > maximum) throw new IOException("PC request exceeds operation budget");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
        await stream!.WriteAsync(header, cancellation);
        await stream.WriteAsync(bytes, cancellation);
        await stream.FlushAsync(cancellation);
    }

    async Task<JsonObject> Receive(int maximum, CancellationToken cancellation)
    {
        var header = new byte[4];
        await stream!.ReadExactlyAsync(header, cancellation);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length < 2 || length > maximum) throw new IOException("Invalid PC response length");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, cancellation);
        var value = JsonNode.Parse(new UTF8Encoding(false, true).GetString(bytes)) as JsonObject ?? throw new IOException("Invalid PC response");
        if (value.ContainsKey("error"))
        {
            var code = S(value["code"]);
            if (code.Length is < 1 or > 64 || code.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) code = "request_refused";
            throw new LanPeerException(code);
        }
        return value;
    }

    async Task EnsureMeshTokenAsync(CancellationToken token)
    {
        if (meshAuth is null || !MeshTrust.IsValidHex64(meshAuth.MeshKey))
            throw new LanPeerException("unauthorized");
        var deviceId = S(connection["deviceId"]);
        var pin = S(connection["pin"]);

        // Step 1: obtain one-time challenge nonce over pinned TLS.
        await Connect(token);
        await Send(new JsonObject { ["op"] = "mesh_challenge", ["deviceId"] = deviceId }, 4096, token);
        var challenge = await Receive(4096, token);
        var nonce = S(challenge["nonce"]);
        if (!MeshTrust.IsValidHex64(nonce)) throw new LanPeerException("upgrade_required");
        Cancel();

        // Step 2: submit HMAC proof and receive a durable per-peer protocol-4 token.
        var proof = MeshTrust.ComputeAuthProof(meshAuth.MeshKey, nonce, deviceId, pin, service: "jeekmusic");
        var request = new JsonObject
        {
            ["op"] = "mesh_auth",
            ["deviceId"] = deviceId,
            ["name"] = meshAuth.LocalName,
            ["platform"] = "windows",
            ["nonce"] = nonce,
            ["proof"] = proof,
        };
        if (MeshTrust.IsValidHex64(meshAuth.LocalPin)) request["pin"] = meshAuth.LocalPin;
        if (!string.IsNullOrEmpty(meshAuth.LocalEndpoint)) request["endpoint"] = meshAuth.LocalEndpoint;

        await Connect(token);
        await Send(request, 4096, token);
        var response = await Receive(2_000_000, token);
        var issuedToken = S(response["token"]);
        if (!MeshTrust.IsValidHex64(issuedToken)) throw new LanPeerException("invalid_contract");
        connection["token"] = issuedToken;
        meshAuth.OnMeshAuthenticated(response, connectedHost, connectedPort);
        Cancel();
    }

    public async Task<JsonObject> Call(string operation, JsonObject? arguments = null, CancellationToken cancellation = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return await CallOnce(operation, arguments, cancellation); }
            catch (LanPeerException e) when (e.Code == "busy" && attempt < 2 && operation != "pair") { await Task.Delay(600 * (attempt + 1), cancellation); }
        }
    }

    async Task<JsonObject> CallOnce(string operation, JsonObject? arguments, CancellationToken cancellation)
    {
        await serial.WaitAsync(cancellation);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            var token = deadline.Token;
            var wait = nextRequest - Environment.TickCount64;
            if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait), token);
            nextRequest = Environment.TickCount64 + (operation is "state" or "preference_delta" ? 550 : 20);

            if (operation != "pair" && !authenticated)
            {
                if (S(connection["token"]).Length == 0)
                    await EnsureMeshTokenAsync(token);

                await Connect(token);
                await Send(new JsonObject { ["op"] = "auth", ["protocol"] = 4, ["deviceId"] = S(connection["deviceId"]), ["token"] = S(connection["token"]) }, 4096, token);
                JsonObject accepted;
                try
                {
                    accepted = await Receive(4096, token);
                }
                catch (LanPeerException e) when (e.Code == "unauthorized" && meshAuth is not null)
                {
                    // Token may have been cleared on remote reinstall; re-authorize via mesh key if still trusted.
                    Cancel();
                    await EnsureMeshTokenAsync(token);
                    await Connect(token);
                    await Send(new JsonObject { ["op"] = "auth", ["protocol"] = 4, ["deviceId"] = S(connection["deviceId"]), ["token"] = S(connection["token"]) }, 4096, token);
                    accepted = await Receive(4096, token);
                }
                if (accepted["authenticated"]?.GetValue<bool>() != true || accepted["protocol"]?.GetValue<int>() != 4)
                    throw new LanPeerException("upgrade_required");
                authenticated = true;
            }
            else
            {
                await Connect(token);
            }

            var request = arguments?.DeepClone().AsObject() ?? new JsonObject();
            request["op"] = operation;
            request["deviceId"] = S(connection["deviceId"]);
            if (operation != "pair") request["token"] = S(connection["token"]);
            int maximum = operation switch
            {
                "pair" => 4096,
                "state" => 32_000_000,
                "preference_delta" or "group_push" or "mesh_push" => 4_000_000,
                "mesh_gossip" => 512 * 1024,
                "file_chunk" => 512 * 1024,
                _ => 64 * 1024,
            };
            var bytes = Encoding.UTF8.GetByteCount(request.ToJsonString());
            if (bytes > maximum) throw new IOException("PC request exceeds operation budget");
            if (operation != "pair")
            {
                await Send(new JsonObject { ["op"] = "request", ["kind"] = operation, ["length"] = bytes }, 4096, token);
                if ((await Receive(4096, token))["ready"]?.GetValue<bool>() != true) throw new IOException("PC did not accept request");
            }
            await Send(request, maximum, token);
            return await Receive(
                operation == "state" ? 32_000_000 :
                operation.StartsWith("group_", StringComparison.Ordinal) || operation.StartsWith("mesh_", StringComparison.Ordinal) ? 4_000_000 :
                2_000_000,
                token);
        }
        catch { Cancel(); throw; }
        finally { serial.Release(); }
    }

    public async Task<JsonObject> Operation(string operation, JsonObject arguments, CancellationToken cancellation)
    {
        string? job = null;
        try
        {
            var result = await Call(operation, arguments, cancellation);
            var started = Environment.TickCount64;
            int delay = 50;
            while (result["pending"]?.GetValue<bool>() == true)
            {
                job = S(result["job"]);
                if (job.Length != 32 || Environment.TickCount64 - started > 31 * 60_000) throw new LanFileDeferred("remote_job_time_budget");
                await Task.Delay(delay, cancellation);
                delay = Math.Min(500, delay * 2);
                result = await Call("plan_status", new JsonObject { ["job"] = job }, cancellation);
            }
            job = null;
            if (result["conflict"]?.GetValue<bool>() == true) throw new LanFileConflict(S(result["reason"]));
            if (result["deferred"]?.GetValue<bool>() == true) throw new LanFileDeferred(S(result["reason"]));
            return result;
        }
        finally
        {
            if (job is not null)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await using var control = new LanPeerClient(connection, meshAuth); await control.Call("plan_cancel", new JsonObject { ["job"] = job }, deadline.Token); }
                catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { }
            }
        }
    }

    public ValueTask DisposeAsync() { Cancel(); return ValueTask.CompletedTask; }
}
