using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless;
using JeekMusic.Automation;
using JeekMusic.Library;
using JeekMusic.Playback;
using JeekMusic.Settings;
using JeekMusic.Sync;
using JeekMusic.Update;
using JeekTools.Update;

namespace JeekMusic.App.Tests;

[Collection("Avalonia UI")]
public sealed class CompanionUpdateServerTests
{
    private sealed class MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int PackageDownloads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) == true)
                PackageDownloads++;
            return Task.FromResult(responder(request));
        }
    }

    [Fact]
    public async Task CompanionPackageSyncDownloadsUpgradesAndNeverDowngrades()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jeek-companion-sync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var apkV10 = Encoding.UTF8.GetBytes("FAKE-APK-PAYLOAD-VERSION-10-" + new string('A', 4096));
            var shaV10 = Convert.ToHexStringLower(SHA256.HashData(apkV10));
            var apkV12 = Encoding.UTF8.GetBytes("FAKE-APK-PAYLOAD-VERSION-12-" + new string('B', 6144));
            var shaV12 = Convert.ToHexStringLower(SHA256.HashData(apkV12));

            var remoteVersion = 10;
            byte[] remoteApk = apkV10;
            string remoteSha = shaV10;

            var handler = new MockHttpHandler(req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("android-latest.json", StringComparison.Ordinal))
                {
                    var manifest = new JsonObject
                    {
                        ["version"] = remoteVersion,
                        ["displayVersion"] = $"v{remoteVersion}",
                        ["tag"] = "latest",
                        ["file"] = "JeekMusic-android.apk",
                        ["size"] = remoteApk.Length,
                        ["sha256"] = remoteSha,
                        ["notes"] = $"Release v{remoteVersion}",
                    };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(manifest.ToJsonString(), Encoding.UTF8, "application/json"),
                    };
                }
                if (path.EndsWith(".apk", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(remoteApk),
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var sync = new CompanionPackageSync(
                new CompanionPackageSyncOptions
                {
                    Sources = [new UpdateSource("CNB", "https://example.test/android-latest.json", "https://example.test/JeekMusic-android.apk")],
                    Directory = dir,
                    ApplicationId = "com.tinyfish.jeekmusic",
                    ApkFileName = "JeekMusic-android.apk",
                },
                () => new HttpClient(handler, disposeHandler: false));

            Assert.Null(sync.Current());

            var first = await sync.SyncLatestAsync();
            Assert.True(first.Downloaded);
            Assert.Equal(10, first.Release.VersionCode);
            Assert.Equal(shaV10, first.Release.Sha256);
            Assert.Equal("com.tinyfish.jeekmusic", first.Release.ApplicationId);
            Assert.Equal(1, handler.PackageDownloads);

            // Second sync when remote == local should skip downloading.
            var second = await sync.SyncLatestAsync();
            Assert.False(second.Downloaded);
            Assert.Equal(10, second.Release.VersionCode);
            Assert.Equal(1, handler.PackageDownloads);

            // Remote upgrade to v12 downloads new APK.
            remoteVersion = 12;
            remoteApk = apkV12;
            remoteSha = shaV12;
            var third = await sync.SyncLatestAsync();
            Assert.True(third.Downloaded);
            Assert.Equal(12, third.Release.VersionCode);
            Assert.Equal(shaV12, third.Release.Sha256);
            Assert.Equal(2, handler.PackageDownloads);

            // Remote downgrade to v10 must never replace newer local v12.
            remoteVersion = 10;
            remoteApk = apkV10;
            remoteSha = shaV10;
            var fourth = await sync.SyncLatestAsync();
            Assert.False(fourth.Downloaded);
            Assert.Equal(12, fourth.Release.VersionCode);
            Assert.Equal(2, handler.PackageDownloads);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task LanSyncDefaultsEnabledAndServesHttpDownloadAndPairedTlsUpdate()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "jeek-lan-appupdate-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var configPath = Path.Combine(root, "lan.json");
            var androidDir = Path.Combine(root, "android");
            Directory.CreateDirectory(androidDir);

            var apkBytes = Encoding.UTF8.GetBytes("JEEK-TEST-APK-PAYLOAD-" + new string('Z', 300_000));
            var apkSha = Convert.ToHexStringLower(SHA256.HashData(apkBytes));
            File.WriteAllBytes(Path.Combine(androidDir, "JeekMusic-android.apk"), apkBytes);
            File.WriteAllText(Path.Combine(androidDir, "output-metadata.json"), $$"""
                {
                  "version": 3,
                  "applicationId": "com.tinyfish.jeekmusic",
                  "elements": [
                    {
                      "versionCode": 42,
                      "versionName": "v42",
                      "outputFile": "JeekMusic-android.apk",
                      "notes": "PC hosted release"
                    }
                  ]
                }
                """);

            var settings = new SettingsStore(Path.Combine(root, "settings.json"));
            using var app = new AppServices(settings, new LibraryDb(":memory:"),
                source => new PlayerService(source, o => new OutputModeSwitchTests.FakeEngine(o), new OutputModeSwitchTests.FakeEndpointVolume()),
                owner => new LanSyncService(owner, null, configPath, false));

            // Inject isolated offline companion APK cache directory into app.Updates.
            var offlineHandler = new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
            var testCompanion = new CompanionPackageSync(
                new CompanionPackageSyncOptions
                {
                    Sources = [new UpdateSource("Test", "https://example.test/android-latest.json", "https://example.test/JeekMusic-android.apk")],
                    Directory = androidDir,
                    ApplicationId = "com.tinyfish.jeekmusic",
                    ApkFileName = "JeekMusic-android.apk",
                },
                () => new HttpClient(offlineHandler, disposeHandler: false));
            app.Updates.CompanionApk = testCompanion;

            // Fresh config defaults to enabled=true and bindAddress=0.0.0.0.
            var persisted = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
            Assert.True(persisted["enabled"]!.GetValue<bool>());
            Assert.Equal("0.0.0.0", persisted["bindAddress"]!.GetValue<string>());

            // Switch to loopback for test listener without invoking Windows Firewall.
            app.LanSync.Configure("127.0.0.1", 39843);
            using var rsa = RSA.Create(2048);
            using var created = new CertificateRequest("CN=AppUpdate fixture", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var cert = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
            typeof(LanSyncService).GetField("_certificate", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app.LanSync, cert);

            await app.LanSync.StartAsync(0);
            var port = app.LanSync.Port;
            Assert.True(port > 0);

            // 1. Plain HTTP /download page and /download/JeekMusic.apk on the SAME TCP port.
            using (var http = new HttpClient())
            {
                var page = await http.GetAsync($"http://127.0.0.1:{port}/download");
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                var html = await page.Content.ReadAsStringAsync();
                Assert.Contains("Jeek Music", html);
                Assert.Contains("/download/JeekMusic.apk", html);
                Assert.Contains("v42", html);

                var apkResp = await http.GetAsync($"http://127.0.0.1:{port}/download/JeekMusic.apk");
                Assert.Equal(HttpStatusCode.OK, apkResp.StatusCode);
                var downloaded = await apkResp.Content.ReadAsByteArrayAsync();
                Assert.Equal(apkBytes, downloaded);

                var unknown = await http.GetAsync($"http://127.0.0.1:{port}/secret");
                Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            }

            // Configure external address to verify dual-endpoint advertisement in Diagnostics, pair, and capabilities.
            app.LanSync.SetExternalAddress("home.example.com:49000");

            var diag = app.LanSync.Diagnostics();
            Assert.Equal(1, diag["lanFirstProtocol"]!.GetValue<int>());
            // Bound to 127.0.0.1 -> loopback must not be advertised as a LAN endpoint.
            Assert.Empty(diag["lanEndpoints"]!.AsArray());
            Assert.Equal("home.example.com", diag["externalEndpoint"]!["host"]!.GetValue<string>());
            Assert.Equal(49000, diag["externalEndpoint"]!["port"]!.GetValue<int>());

            // 2. Paired TLS app_release and app_apk_read on the SAME TCP port.
            var invite = app.LanSync.Invite("192.168.1.10", port);
            var invitationCode = invite.Split('/').Last();
            var deviceId = "test-device-1234567890";
            string token;
            using (var tcp = new TcpClient("127.0.0.1", port))
            using (var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true))
            {
                await ssl.AuthenticateAsClientAsync("localhost");
                await LanSyncService.WriteFrame(ssl, new JsonObject
                {
                    ["op"] = "pair",
                    ["invitation"] = invitationCode,
                    ["deviceId"] = deviceId,
                    ["name"] = "TestPhone",
                });
                var paired = await LanSyncService.ReadFrame(ssl);
                token = paired["token"]!.GetValue<string>();
                Assert.NotNull(paired["lanEndpoints"]);
                Assert.Empty(paired["lanEndpoints"]!.AsArray());
                Assert.Equal("home.example.com", paired["externalEndpoint"]!["host"]!.GetValue<string>());
                Assert.Equal(49000, paired["externalEndpoint"]!["port"]!.GetValue<int>());
            }

            using (var tcp = new TcpClient("127.0.0.1", port))
            using (var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true))
            {
                await ssl.AuthenticateAsClientAsync("localhost");
                await LanSyncService.WriteFrame(ssl, new JsonObject { ["op"] = "auth", ["protocol"] = 4, ["deviceId"] = deviceId, ["token"] = token });
                var authResp = await LanSyncService.ReadFrame(ssl);
                Assert.True(authResp["authenticated"]!.GetValue<bool>());

                async Task<JsonObject> Call(string op, JsonObject args)
                {
                    args["op"] = op;
                    args["deviceId"] = deviceId;
                    args["token"] = token;
                    var bytes = Encoding.UTF8.GetBytes(args.ToJsonString());
                    await LanSyncService.WriteFrame(ssl, new JsonObject { ["op"] = "request", ["kind"] = op, ["length"] = bytes.Length });
                    var ready = await LanSyncService.ReadFrame(ssl);
                    Assert.True(ready["ready"]!.GetValue<bool>());
                    await LanSyncService.WriteFrame(ssl, args);
                    return await LanSyncService.ReadFrame(ssl);
                }

                var caps = await Call("capabilities", new JsonObject());
                Assert.Equal(1, caps["appUpdateProtocol"]!.GetValue<int>());
                Assert.Equal(1, caps["lanFirstProtocol"]!.GetValue<int>());
                Assert.Empty(caps["lanEndpoints"]!.AsArray());
                Assert.Equal("home.example.com", caps["externalEndpoint"]!["host"]!.GetValue<string>());
                Assert.Equal(49000, caps["externalEndpoint"]!["port"]!.GetValue<int>());

                // Clearing externalAddress removes externalEndpoint from subsequent capabilities.
                app.LanSync.SetExternalAddress("");
                var capsNoExt = await Call("capabilities", new JsonObject());
                Assert.True(capsNoExt.ContainsKey("externalEndpoint"));
                Assert.Null(capsNoExt["externalEndpoint"]);

                var rel = await Call("app_release", new JsonObject());
                Assert.True(rel["available"]!.GetValue<bool>());
                Assert.Equal(42, rel["versionCode"]!.GetValue<long>());
                Assert.Equal(apkSha, rel["sha256"]!.GetValue<string>());

                using var ms = new MemoryStream();
                long offset = 0;
                while (offset < apkBytes.Length)
                {
                    var chunkResp = await Call("app_apk_read", new JsonObject
                    {
                        ["versionCode"] = 42L,
                        ["offset"] = offset,
                        ["length"] = 131072,
                    });
                    var chunk = Convert.FromBase64String(chunkResp["data"]!.GetValue<string>());
                    ms.Write(chunk, 0, chunk.Length);
                    offset += chunk.Length;
                }
                Assert.Equal(apkBytes, ms.ToArray());

                // Rapid back-to-back 512 KB reads exceeding 16 MB/s must pace smoothly instead of returning busy.
                var largeApk = new byte[18 * 1024 * 1024];
                new Random(12345).NextBytes(largeApk);
                File.WriteAllBytes(Path.Combine(androidDir, "JeekMusic-android.apk"), largeApk);
                File.WriteAllText(Path.Combine(androidDir, "output-metadata.json"), """
                    {
                      "version": 3,
                      "applicationId": "com.tinyfish.jeekmusic",
                      "elements": [
                        {
                          "versionCode": 43,
                          "versionName": "v43",
                          "outputFile": "JeekMusic-android.apk",
                          "notes": "Large APK transfer budget test"
                        }
                      ]
                    }
                    """);
                long largeOffset = 0;
                while (largeOffset < largeApk.Length)
                {
                    var chunkResp = await Call("app_apk_read", new JsonObject
                    {
                        ["versionCode"] = 43L,
                        ["offset"] = largeOffset,
                        ["length"] = 524288,
                    });
                    Assert.False(chunkResp.ContainsKey("error"), $"Unexpected error at offset {largeOffset}: {chunkResp}");
                    largeOffset += chunkResp["length"]!.GetValue<int>();
                }
                Assert.Equal(largeApk.Length, largeOffset);
            }

            // 3. Manual Stop persists enabled=false across reloads.
            app.LanSync.Stop();
            var afterStop = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
            Assert.False(afterStop["enabled"]!.GetValue<bool>());

            // 4. MCP get_mobile_download reflects PC server mode.
            var tools = new McpTools(app);
            var mobileInfo = await tools.CallAsync("get_mobile_download", new JsonObject { ["sync"] = false });
            Assert.Equal("pc_server", mobileInfo["mode"]!.GetValue<string>());
            Assert.False(mobileInfo["serverEnabled"]!.GetValue<bool>());
            Assert.Equal(43L, mobileInfo["localPackage"]!["versionCode"]!.GetValue<long>());

            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CheckUpdateStillSyncsCompanionApkWhenDesktopManifestReturns404()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "jeek-check-update-decoupled-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var androidDir = Path.Combine(root, "android");
                Directory.CreateDirectory(androidDir);
                var apkBytes = Encoding.UTF8.GetBytes("DECOUPLED-ANDROID-APK-V55-" + new string('M', 8192));
                var apkSha = Convert.ToHexStringLower(SHA256.HashData(apkBytes));

                var handler = new MockHttpHandler(req =>
                {
                    var path = req.RequestUri!.AbsolutePath;
                    if (path.EndsWith("desktop-latest.json", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    if (path.EndsWith("android-latest.json", StringComparison.Ordinal))
                    {
                        var manifest = new JsonObject
                        {
                            ["version"] = 55,
                            ["displayVersion"] = "v55",
                            ["tag"] = "latest",
                            ["file"] = "JeekMusic-android.apk",
                            ["size"] = apkBytes.Length,
                            ["sha256"] = apkSha,
                            ["notes"] = "Android only release",
                        };
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(manifest.ToJsonString(), Encoding.UTF8, "application/json"),
                        };
                    }
                    if (path.EndsWith("JeekMusic-android.apk", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(apkBytes) };
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });

                var settings = new SettingsStore(Path.Combine(root, "settings.json"));
                using var app = new AppServices(settings, new LibraryDb(":memory:"),
                    source => new PlayerService(source, o => new OutputModeSwitchTests.FakeEngine(o), new OutputModeSwitchTests.FakeEndpointVolume()),
                    owner => new LanSyncService(owner, null, Path.Combine(root, "lan.json"), false));

                var desktopClient = new AppUpdateClient(
                    new UpdateOptions
                    {
                        Sources = [new UpdateSource("Test", "https://example.test/desktop-latest.json", "https://example.test/JeekMusic-desktop-win-x64.zip")],
                        AppExeName = "JeekMusic.exe",
                        StagingRoot = Path.Combine(root, "update"),
                        CurrentVersion = 0,
                    },
                    () => new HttpClient(handler, disposeHandler: false));
                var companionSync = new CompanionPackageSync(
                    new CompanionPackageSyncOptions
                    {
                        Sources = [new UpdateSource("Test", "https://example.test/android-latest.json", "https://example.test/JeekMusic-android.apk")],
                        Directory = androidDir,
                        ApplicationId = "com.tinyfish.jeekmusic",
                        ApkFileName = "JeekMusic-android.apk",
                    },
                    () => new HttpClient(handler, disposeHandler: false));
                app.Updates = new UpdateService(settings, desktopClient, companionSync);

                var tools = new McpTools(app);
                var result = await tools.CallAsync("check_update", new JsonObject());

                Assert.False(result["available"]!.GetValue<bool>());
                Assert.Contains("404", result["desktopError"]!.GetValue<string>());
                var companion = result["companionPackage"]!.AsObject();
                Assert.True(companion["available"]!.GetValue<bool>());
                Assert.True(companion["downloaded"]!.GetValue<bool>());
                Assert.Equal(55L, companion["versionCode"]!.GetValue<long>());
                Assert.Equal(apkSha, companion["sha256"]!.GetValue<string>());
                Assert.Null(companion["error"]);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            return 0;
        }, CancellationToken.None);
    }
}
