using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using JeekTools.Update;

namespace JeekMusic.Sync;

public sealed record LanDownloadLinks(
    string? PreferredUrl,
    IReadOnlyList<string> LanUrls,
    string? ExternalUrl,
    DateTimeOffset? ExternalExpiresAt,
    bool IsLoopbackOnly);

public sealed partial class LanSyncService
{
    public const string DownloadLanPath = "/download";
    public const string DownloadLinkPath = "/d";
    private const string DownloadApkSegment = "JeekMusic.apk";
    private static readonly TimeSpan DownloadTokenLifetime = TimeSpan.FromHours(24);
    private readonly Dictionary<string, DateTimeOffset> _downloadTokens = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates download page URLs served directly by this PC's LAN service:
    /// LAN URLs (open directly on the home network) and an optional 24-hour temporary link when an external address is configured.
    /// </summary>
    public LanDownloadLinks CreateDownloadLinks()
    {
        int port;
        string bindAddress;
        string externalAddress;
        lock (_gate)
        {
            port = Port;
            bindAddress = _config["bindAddress"]?.GetValue<string>() ?? "0.0.0.0";
            externalAddress = _config["externalAddress"]?.GetValue<string>() ?? "";
        }

        if (port == 0)
            return new LanDownloadLinks(null, [], null, null, false);

        var isLoopback = IPAddress.TryParse(bindAddress, out var parsedBind) && IPAddress.IsLoopback(parsedBind);
        var lanUrls = new List<string>();
        if (!isLoopback)
        {
            if (parsedBind is not null && !parsedBind.Equals(IPAddress.Any))
            {
                lanUrls.Add($"http://{parsedBind}:{port}{DownloadLanPath}");
            }
            else
            {
                foreach (var ip in DetectLanIpv4Addresses())
                    lanUrls.Add($"http://{ip}:{port}{DownloadLanPath}");
            }
        }

        string? externalUrl = null;
        DateTimeOffset? externalExpiresAt = null;
        if (!string.IsNullOrWhiteSpace(externalAddress))
        {
            try
            {
                var endpoint = LanPairingQr.ParseExternalAddress(externalAddress);
                var (token, expiresAt) = CreateDownloadToken();
                externalUrl = $"http://{endpoint.Host}:{endpoint.Port}{DownloadLinkPath}/{token}";
                externalExpiresAt = expiresAt;
            }
            catch (ArgumentException)
            {
                // Invalid external address is ignored here.
            }
        }

        var preferred = lanUrls.FirstOrDefault() ?? externalUrl;
        return new LanDownloadLinks(preferred, lanUrls, externalUrl, externalExpiresAt, isLoopback);
    }

    private (string Token, DateTimeOffset ExpiresAt) CreateDownloadToken()
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var hash = Hash(token);
        var expires = DateTimeOffset.UtcNow + DownloadTokenLifetime;
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var expired in _downloadTokens.Where(p => p.Value <= now).Select(p => p.Key).ToArray())
                _downloadTokens.Remove(expired);
            while (_downloadTokens.Count >= 32)
            {
                var oldest = _downloadTokens.OrderBy(p => p.Value).First().Key;
                _downloadTokens.Remove(oldest);
            }
            _downloadTokens[hash] = expires;
        }
        return (token, expires);
    }

    private bool IsValidDownloadToken(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128)
            return false;
        var hash = Hash(token);
        lock (_gate)
        {
            if (!_downloadTokens.TryGetValue(hash, out var expires))
                return false;
            if (expires <= DateTimeOffset.UtcNow)
            {
                _downloadTokens.Remove(hash);
                return false;
            }
            return true;
        }
    }

    private JsonObject AppPackageDiagnostics()
    {
        var sync = _app.Updates.CompanionApk;
        var current = sync.Current();
        return new JsonObject
        {
            ["directory"] = sync.Directory,
            ["available"] = current is not null,
            ["applicationId"] = current?.ApplicationId,
            ["versionCode"] = current?.VersionCode,
            ["versionName"] = current?.VersionName,
            ["size"] = current?.Size,
            ["sha256"] = current?.Sha256,
            ["syncing"] = sync.IsSyncing,
            ["lastError"] = sync.LastError,
            ["lastCheckedAt"] = sync.LastCheckedAt?.ToString("O"),
        };
    }

    private (JsonArray LanEndpoints, JsonObject? ExternalEndpoint) BuildAdvertisedEndpointsLocked(NetworkInterface[]? upInterfaces = null)
    {
        var lanEndpoints = new JsonArray();
        var port = Port;
        var bindAddress = _config["bindAddress"]?.GetValue<string>() ?? "0.0.0.0";
        if (port > 0 && IPAddress.TryParse(bindAddress, out var parsedBind) && !IPAddress.IsLoopback(parsedBind))
        {
            if (!parsedBind.Equals(IPAddress.Any))
            {
                lanEndpoints.Add((JsonNode)new JsonObject { ["host"] = parsedBind.ToString(), ["port"] = port });
            }
            else
            {
                foreach (var ip in DetectLanIpv4Addresses(upInterfaces))
                    lanEndpoints.Add((JsonNode)new JsonObject { ["host"] = ip, ["port"] = port });
            }
        }

        JsonObject? externalEndpoint = null;
        var extRaw = _config["externalAddress"]?.GetValue<string>() ?? "";
        if (!string.IsNullOrWhiteSpace(extRaw))
        {
            try
            {
                var ep = LanPairingQr.ParseExternalAddress(extRaw);
                externalEndpoint = new JsonObject { ["host"] = ep.Host, ["port"] = ep.Port };
            }
            catch (ArgumentException)
            {
            }
        }

        return (lanEndpoints, externalEndpoint);
    }

    private static IReadOnlyList<string> DetectLanIpv4Addresses(NetworkInterface[]? upInterfaces = null)
    {
        var active = (upInterfaces ?? NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
            .Where(n => n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .ToArray();

        static bool HasIpv4Gateway(NetworkInterface n) =>
            n.GetIPProperties().GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));

        static IEnumerable<string> UnicastIpv4(NetworkInterface n) =>
            n.GetIPProperties().UnicastAddresses
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
                .Select(a => a.Address.ToString());

        // Prefer real LAN interfaces that have an IPv4 default gateway so virtual/tunnel adapters
        // (e.g. sing-box, VMware, WSL, Hyper-V) are not advertised ahead of or alongside the LAN IP.
        var gatewayIps = active
            .Where(HasIpv4Gateway)
            .SelectMany(UnicastIpv4)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (gatewayIps.Length > 0)
            return gatewayIps;

        return active
            .SelectMany(UnicastIpv4)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static readonly TimeSpan CompanionAppReleaseRefreshCooldown = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CompanionAppReleaseWaitLimit = TimeSpan.FromSeconds(3);

    private async Task<CompanionPackageRelease?> EnsureFreshCompanionPackageForReleaseCheckAsync(CancellationToken cancel)
    {
        var sync = _app.Updates.CompanionApk;
        var current = sync.Current();
        var lastChecked = sync.LastCheckedAt;
        var stale = current is null
            || lastChecked is null
            || DateTimeOffset.UtcNow - lastChecked.Value >= CompanionAppReleaseRefreshCooldown;
        if (!stale)
            return current;

        var syncTask = Task.Run(async () =>
        {
            try { return (await _app.Updates.SyncCompanionApkAsync()).Release; }
            catch (Exception) { return sync.Current(); }
        });

        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            waitCts.CancelAfter(CompanionAppReleaseWaitLimit);
            var completed = await Task.WhenAny(syncTask, Task.Delay(Timeout.Infinite, waitCts.Token));
            if (completed == syncTask)
                return await syncTask ?? sync.Current();
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // Keep sync running in the background while returning the cached release promptly.
        }
        return sync.Current();
    }

    private async Task<JsonObject> DispatchAppUpdate(string device, string op, JsonObject a, CancellationToken cancel)
    {
        lock (_gate) _lastOperation = op;
        var current = op == "app_release"
            ? await EnsureFreshCompanionPackageForReleaseCheckAsync(cancel)
            : _app.Updates.CompanionApk.Current();

        if (op == "app_release")
        {
            if (current is null)
                return new JsonObject { ["available"] = false };

            return new JsonObject
            {
                ["available"] = true,
                ["applicationId"] = current.ApplicationId,
                ["versionCode"] = current.VersionCode,
                ["versionName"] = current.VersionName,
                ["size"] = current.Size,
                ["sha256"] = current.Sha256,
                ["notes"] = current.Notes,
            };
        }

        if (op == "app_apk_read")
        {
            if (current is null)
                throw new IOException("No Android package available");

            var requestedVersion = a["versionCode"]?.GetValue<long>() ?? 0;
            if (requestedVersion != current.VersionCode)
                throw new IOException("Android package version changed");

            var offset = a["offset"]?.GetValue<long>() ?? throw new ArgumentException("Missing offset");
            var requestedLength = a["length"]?.GetValue<int>() ?? 262_144;
            if (offset < 0 || offset > current.Size || requestedLength is < 1 or > 524_288)
                throw new ArgumentException("Invalid APK read range");

            var count = (int)Math.Min(requestedLength, current.Size - offset);
            if (count > 0)
                await WaitTransferBudgetAsync(device, count, cancel);

            if (!await _work.WaitAsync(WorkAdmissionWait, cancel))
                throw Busy();

            try
            {
                await using var input = new FileStream(current.ApkPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length != current.Size)
                    throw new IOException("Android package changed during transfer");

                var buffer = new byte[count];
                if (count > 0)
                {
                    input.Position = offset;
                    await input.ReadExactlyAsync(buffer, cancel);
                    lock (_gate)
                    {
                        _bytesServed += count;
                        if (DateTime.UtcNow - _lastNotify > TimeSpan.FromMilliseconds(500))
                        {
                            _lastNotify = DateTime.UtcNow;
                            Notify();
                        }
                    }
                }

                cancel.ThrowIfCancellationRequested();
                return new JsonObject
                {
                    ["data"] = Convert.ToBase64String(buffer),
                    ["offset"] = offset,
                    ["length"] = count,
                    ["total"] = current.Size,
                };
            }
            finally
            {
                _work.Release();
            }
        }

        throw new ArgumentException("Unknown app update operation");
    }

    private static async Task<(byte First, Stream Stream)> PeekFirstByteAsync(Stream stream, CancellationToken cancel)
    {
        var first = new byte[1];
        var read = await stream.ReadAsync(first, cancel).ConfigureAwait(false);
        if (read == 0)
            throw new EndOfStreamException();
        return (first[0], new SingleBytePrefixedStream(stream, first[0]));
    }

    /// <summary>
    /// Minimal HTTP/1.1 handler multiplexed on the LAN port for browser-based QR downloads:
    /// <c>/download</c> and <c>/download/JeekMusic.apk</c> on local LAN;
    /// <c>/d/{token}</c> and <c>/d/{token}/JeekMusic.apk</c> via 24-hour temporary links.
    /// Any other path or unauthorized request receives a bare 404.
    /// </summary>
    private async Task HandleHttpDownloadAsync(
        TcpClient client,
        Stream transport,
        IPAddress clientIp,
        bool isProxied,
        CancellationToken stopping)
    {
        BeginSyncActivity();
        using (client)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            using var abort = deadline.Token.Register(client.Dispose);

            try
            {
                var headerText = await ReadHttpHeadersAsync(transport, deadline.Token).ConfigureAwait(false);
                if (string.IsNullOrEmpty(headerText))
                    return;

                var lines = headerText.Split("\r\n", StringSplitOptions.None);
                var requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                if (requestLine.Length < 2)
                {
                    await WriteHttpSimpleAsync(transport, "400 Bad Request", "text/plain; charset=utf-8", "", headOnly: false, deadline.Token).ConfigureAwait(false);
                    return;
                }

                var method = requestLine[0];
                if (method is not ("GET" or "HEAD"))
                {
                    await WriteHttpSimpleAsync(transport, "405 Method Not Allowed", "text/plain; charset=utf-8", "", headOnly: false, deadline.Token).ConfigureAwait(false);
                    return;
                }

                var headOnly = method == "HEAD";
                var rawTarget = requestLine[1];
                var queryIndex = rawTarget.IndexOf('?');
                var path = queryIndex >= 0 ? rawTarget[..queryIndex] : rawTarget;

                string? rangeHeader = null;
                for (var i = 1; i < lines.Length; i++)
                {
                    var colon = lines[i].IndexOf(':');
                    if (colon > 0 && lines[i][..colon].Trim().Equals("Range", StringComparison.OrdinalIgnoreCase))
                        rangeHeader = lines[i][(colon + 1)..].Trim();
                }

                var isLocal = !isProxied && IsLocalAddress(clientIp);
                string? authorizedBasePath = null;
                var wantsApk = false;

                if (path == DownloadLanPath || path == DownloadLanPath + "/")
                {
                    if (isLocal) authorizedBasePath = DownloadLanPath;
                }
                else if (path == $"{DownloadLanPath}/{DownloadApkSegment}")
                {
                    if (isLocal) { authorizedBasePath = DownloadLanPath; wantsApk = true; }
                }
                else if (path.StartsWith(DownloadLinkPath + "/", StringComparison.Ordinal))
                {
                    var rest = path[(DownloadLinkPath.Length + 1)..].TrimEnd('/');
                    var slash = rest.IndexOf('/');
                    var token = slash >= 0 ? rest[..slash] : rest;
                    var suffix = slash >= 0 ? rest[(slash + 1)..] : "";
                    if (IsValidDownloadToken(token))
                    {
                        if (suffix.Length == 0)
                            authorizedBasePath = $"{DownloadLinkPath}/{token}";
                        else if (suffix == DownloadApkSegment)
                        {
                            authorizedBasePath = $"{DownloadLinkPath}/{token}";
                            wantsApk = true;
                        }
                    }
                }

                if (authorizedBasePath is null)
                {
                    Interlocked.Increment(ref _authFailures);
                    await WriteHttpSimpleAsync(transport, "404 Not Found", "text/plain; charset=utf-8", "", headOnly, deadline.Token).ConfigureAwait(false);
                    return;
                }

                if (!wantsApk)
                {
                    var html = RenderDownloadHtml(authorizedBasePath);
                    await WriteHttpSimpleAsync(transport, "200 OK", "text/html; charset=utf-8", html, headOnly, deadline.Token).ConfigureAwait(false);
                    return;
                }

                var release = _app.Updates.CompanionApk.Current();
                if (release is null || !File.Exists(release.ApkPath))
                {
                    await WriteHttpSimpleAsync(transport, "404 Not Found", "text/plain; charset=utf-8", "", headOnly, deadline.Token).ConfigureAwait(false);
                    return;
                }

                deadline.CancelAfter(TimeSpan.FromMinutes(10));
                await WriteHttpApkAsync(transport, release, rangeHeader, headOnly, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
            finally
            {
                EndSyncActivity();
            }
        }
    }

    private string RenderDownloadHtml(string basePath)
    {
        var apkPath = $"{basePath}/{DownloadApkSegment}";
        var pcName = WebUtility.HtmlEncode(Environment.MachineName);
        var current = _app.Updates.CompanionApk.Current();
        var body = current is null
            ? (_app.Updates.CompanionApk.IsSyncing
                ? "<p>电脑正在自动下载最新手机端安装包，请稍候几秒后刷新本页面。</p>"
                : "<p>电脑上还没有缓存手机端安装包，请在电脑端点击“下载手机端”重试同步。</p>")
            : $"""
               <p class="meta">版本 {WebUtility.HtmlEncode(current.VersionName)} · {current.Size / (1024.0 * 1024.0):0.0} MB · Android</p>
               <a class="button" href="{apkPath}">下载安装包</a>
               <ol>
                 <li>下载后打开安装包。第一次安装时，按提示允许浏览器“安装未知应用”。</li>
                 <li>浏览器提示“文件可能有害”时选择保留，这是因为它不是从应用商店下载的。</li>
                 <li>装好后打开极客音乐，在“设置 → 局域网同步”中扫描电脑配对二维码，后续更新也会自动从电脑获取。</li>
               </ol>
               """;

        return $$"""
            <!DOCTYPE html>
            <html lang="zh-CN">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="robots" content="noindex">
            <title>安装极客音乐</title>
            <style>
              body { font-family: system-ui, sans-serif; margin: 0; padding: 32px 24px; max-width: 520px; line-height: 1.6;
                     color: #1c1b1f; background: #fffbfe; }
              h1 { font-size: 24px; margin: 0 0 4px; }
              .meta { color: #666; margin: 0 0 24px; }
              .button { display: block; text-align: center; padding: 14px; border-radius: 24px; background: #4a5c92;
                        color: #fff; text-decoration: none; font-size: 18px; margin-bottom: 24px; }
              ol { padding-left: 20px; color: #444; }
              @media (prefers-color-scheme: dark) { body { color: #e6e1e5; background: #1c1b1f; } .meta, ol { color: #aaa; } }
            </style>
            </head>
            <body>
            <h1>极客音乐 手机端</h1>
            <p class="meta">直接从电脑“{{pcName}}”高速下载</p>
            {{body}}
            </body>
            </html>
            """;
    }

    private static async Task<string> ReadHttpHeadersAsync(Stream stream, CancellationToken cancel)
    {
        var buffer = new byte[8192];
        var filled = 0;
        while (filled < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled), cancel).ConfigureAwait(false);
            if (n <= 0)
                break;
            filled += n;
            var span = buffer.AsSpan(0, filled);
            var end = span.IndexOf("\r\n\r\n"u8);
            if (end >= 0)
                return Encoding.ASCII.GetString(buffer, 0, end);
        }
        return "";
    }

    private static async Task WriteHttpSimpleAsync(
        Stream stream,
        string status,
        string contentType,
        string body,
        bool headOnly,
        CancellationToken cancel)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        var headers =
            $"HTTP/1.1 {status}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {payload.Length}\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "X-Frame-Options: DENY\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes, cancel).ConfigureAwait(false);
        if (!headOnly && payload.Length > 0)
            await stream.WriteAsync(payload, cancel).ConfigureAwait(false);
        await stream.FlushAsync(cancel).ConfigureAwait(false);
    }

    private async Task WriteHttpApkAsync(
        Stream stream,
        CompanionPackageRelease release,
        string? rangeHeader,
        bool headOnly,
        CancellationToken cancel)
    {
        await using var file = new FileStream(release.ApkPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        var totalLength = file.Length;
        long start = 0;
        long end = totalLength - 1;
        var partial = false;

        if (!string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var spec = rangeHeader[6..].Split(',')[0].Trim();
            var dash = spec.IndexOf('-');
            if (dash >= 0)
            {
                var startText = spec[..dash].Trim();
                var endText = spec[(dash + 1)..].Trim();
                if (startText.Length == 0 && long.TryParse(endText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var suffix) && suffix > 0)
                {
                    start = Math.Max(0, totalLength - suffix);
                    end = totalLength - 1;
                    partial = true;
                }
                else if (long.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStart) && parsedStart >= 0 && parsedStart < totalLength)
                {
                    var candidateEnd = totalLength - 1;
                    if (endText.Length > 0 && long.TryParse(endText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedEnd))
                        candidateEnd = Math.Min(totalLength - 1, parsedEnd);
                    if (candidateEnd >= parsedStart)
                    {
                        start = parsedStart;
                        end = candidateEnd;
                        partial = true;
                    }
                }
            }
        }

        var contentLength = totalLength == 0 ? 0 : (end - start + 1);
        var status = partial ? "206 Partial Content" : "200 OK";
        var fileName = $"JeekMusic-{release.VersionCode}.apk";
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {status}\r\n");
        sb.Append("Content-Type: application/vnd.android.package-archive\r\n");
        sb.Append($"Content-Disposition: attachment; filename=\"{fileName}\"\r\n");
        sb.Append($"ETag: \"{release.Sha256}\"\r\n");
        sb.Append("Accept-Ranges: bytes\r\n");
        if (partial)
            sb.Append($"Content-Range: bytes {start}-{end}/{totalLength}\r\n");
        sb.Append($"Content-Length: {contentLength}\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("Connection: close\r\n\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), cancel).ConfigureAwait(false);
        if (!headOnly && contentLength > 0)
        {
            file.Position = start;
            var remaining = contentLength;
            var buf = new byte[64 * 1024];
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(buf.Length, remaining);
                var read = await file.ReadAsync(buf.AsMemory(0, toRead), cancel).ConfigureAwait(false);
                if (read <= 0)
                    break;
                await stream.WriteAsync(buf.AsMemory(0, read), cancel).ConfigureAwait(false);
                remaining -= read;
                lock (_gate) _bytesServed += read;
            }
        }
        await stream.FlushAsync(cancel).ConfigureAwait(false);
    }

    internal static bool IsLocalAddress(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] is >= 64 and <= 127);
        }
        return address.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC;
    }

    private sealed class SingleBytePrefixedStream(Stream inner, byte first) : Stream
    {
        private bool _consumed;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (!_consumed && buffer.Length > 0)
            {
                buffer[0] = first;
                _consumed = true;
                return 1;
            }
            return inner.Read(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_consumed && buffer.Length > 0)
            {
                buffer.Span[0] = first;
                _consumed = true;
                return ValueTask.FromResult(1);
            }
            return inner.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.WriteAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.WriteAsync(buffer, cancellationToken);
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
