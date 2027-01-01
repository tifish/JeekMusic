using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using JeekMusic.Settings;
using JeekMusic.Update;
using JeekTools.Update;

namespace JeekMusic.App.Tests;

public sealed class PortableUpdateTests
{
    static IReadOnlyList<UpdateSource> TestSources =>
        UpdateSources.ForGitHubAndCnb("tifish/JeekMusic", "tifish-dev/JeekMusic", "latest", "desktop-latest.json", "JeekMusic-desktop-win-x64.zip");

    [Fact]
    public void UpdateSourcesGeneratesFixedCnbAndGitHubUrls()
    {
        var sources = TestSources;
        Assert.Equal(2, sources.Count);
        Assert.Equal("CNB", sources[0].Name);
        Assert.Equal("https://cnb.cool/tifish-dev/JeekMusic/-/releases/download/latest/desktop-latest.json", sources[0].ManifestUrl);
        Assert.Equal("https://cnb.cool/tifish-dev/JeekMusic/-/releases/download/latest/JeekMusic-desktop-win-x64.zip", sources[0].PackageUrl);
        Assert.Equal("GitHub", sources[1].Name);
        Assert.Equal("https://github.com/tifish/JeekMusic/releases/download/latest/desktop-latest.json", sources[1].ManifestUrl);
        Assert.Equal("https://github.com/tifish/JeekMusic/releases/download/latest/JeekMusic-desktop-win-x64.zip", sources[1].PackageUrl);
    }

    [Fact]
    public async Task ManifestClientRacesSourcesAndPrefersNewerVersionWithinGraceWindow()
    {
        // Complete GitHub only after the synchronous CNB result has entered the grace
        // window. Two competing timers can fire out of order on a busy CI runner.
        var github = new TaskCompletionSource<HttpResponseMessage>();
        var handler = new StubHandler((req, ct) =>
        {
            if (req.RequestUri!.Host == "cnb.cool")
            {
                return Task.FromResult(JsonOk("""{"version":305,"displayVersion":"v305","tag":"latest","file":"JeekMusic-desktop-win-x64.zip","size":123,"sha256":"sha256:aaaa","notes":"CNB old"}"""));
            }

            return github.Task.WaitAsync(ct);
        });

        var fetch = ManifestClient.FetchLatestAsync(
            TestSources,
            () => new HttpClient(handler, disposeHandler: false),
            "Test/1",
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(300));

        Assert.False(fetch.IsCompleted);
        github.SetResult(JsonOk("""{"version":306,"displayVersion":"v306","tag":"latest","file":"JeekMusic-desktop-win-x64.zip","size":456,"sha256":"bbbb","notes":"GitHub fresh"}"""));
        var (manifest, source) = await fetch;
        Assert.Equal("GitHub", source.Name);
        Assert.Equal(306, manifest.Version);
        Assert.Equal("v306", manifest.DisplayVersion);
        Assert.Equal("bbbb", manifest.Sha256);
        Assert.Equal("GitHub fresh", manifest.Notes);
    }

    [Fact]
    public async Task ManifestClientFallsBackWhenOneSourceFails()
    {
        var handler = new StubHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "github.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            return Task.FromResult(JsonOk("""{"version":310,"file":"JeekMusic-desktop-win-x64.zip","size":10,"notes":"ok"}"""));
        });

        var (manifest, source) = await ManifestClient.FetchLatestAsync(
            TestSources,
            () => new HttpClient(handler, disposeHandler: false),
            "Test/1",
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(100));

        Assert.Equal("CNB", source.Name);
        Assert.Equal(310, manifest.Version);
        Assert.Equal("310", manifest.DisplayVersion);
    }

    [Fact]
    public async Task AppUpdateClientSkipsDevBuildsUnlessAllowed()
    {
        var handler = new StubHandler((_, _) =>
            Task.FromResult(JsonOk("""{"version":305,"displayVersion":"v305","tag":"latest","file":"JeekMusic-desktop-win-x64.zip","size":10,"notes":"n"}""")));

        var tempDir = Path.Combine(Path.GetTempPath(), "jeek-update-dev-" + Guid.NewGuid().ToString("N"));
        try
        {
            var client = new AppUpdateClient(new UpdateOptions
            {
                Sources = TestSources,
                AppExeName = "JeekMusic.exe",
                StagingRoot = tempDir,
                CurrentVersion = 0,
            }, () => new HttpClient(handler, disposeHandler: false));

            Assert.True(client.IsDevVersion);
            Assert.Null(await client.CheckAsync(allowDevCheck: false));
            var manual = await client.CheckAsync(allowDevCheck: true);
            Assert.NotNull(manual);
            Assert.Equal(305, manual.Manifest.Version);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SourceSpeedSelectorPicksFasterSourceAndCachesPreference()
    {
        var payload = new byte[128 * 1024];
        Random.Shared.NextBytes(payload);
        var cachePath = Path.Combine(Path.GetTempPath(), "jeek-update-cache-" + Guid.NewGuid().ToString("N"), "source.json");

        try
        {
            var probeCount = 0;
            var handler = new StubHandler(async (req, ct) =>
            {
                Interlocked.Increment(ref probeCount);
                if (req.RequestUri!.Host == "cnb.cool")
                    await Task.Delay(120, ct);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            });

            var selector = new SourceSpeedSelector(
                () => new HttpClient(handler, disposeHandler: false),
                "Test/1",
                cachePath: cachePath,
                probeTimeout: TimeSpan.FromSeconds(3),
                probeBytes: 128 * 1024,
                minUsefulBytes: 32 * 1024);

            var ordered = await selector.OrderSourcesAsync(TestSources);
            Assert.Equal("GitHub", ordered[0].Name);
            Assert.Equal("GitHub", selector.GetPreferredSourceName());
            Assert.True(File.Exists(cachePath));

            // Fresh instance loads persisted preference and skips probing.
            var beforeSecond = probeCount;
            var reloaded = new SourceSpeedSelector(
                () => new HttpClient(handler, disposeHandler: false),
                "Test/1",
                cachePath: cachePath);
            var ordered2 = await reloaded.OrderSourcesAsync(TestSources);
            Assert.Equal("GitHub", ordered2[0].Name);
            Assert.Equal(beforeSecond, probeCount);
        }
        finally
        {
            var dir = Path.GetDirectoryName(cachePath)!;
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task PackageDownloaderFallsBackOnSha256MismatchAndExtractsValidZip()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "jeek-update-dl-" + Guid.NewGuid().ToString("N"));
        try
        {
            var goodZip = CreateSampleZipBytes("JeekMusic/JeekMusic.exe", "new-binary");
            var badZip = CreateSampleZipBytes("JeekMusic/JeekMusic.exe", "corrupted!");
            var expectedSha = Convert.ToHexStringLower(SHA256.HashData(goodZip));

            var cachePath = Path.Combine(tempDir, "preferred.json");
            var options = new UpdateOptions
            {
                Sources = TestSources,
                AppExeName = "JeekMusic.exe",
                StagingRoot = Path.Combine(tempDir, "stage"),
                CurrentVersion = 300,
                PreferredSourceCachePath = cachePath,
                ProbeBytes = 64 * 1024,
                ProbeMinUsefulBytes = 1024,
            };

            // Pre-seed CNB as preferred, then serve corrupted zip from CNB and valid zip from GitHub.
            var handler = new StubHandler((req, _) =>
            {
                var bytes = req.RequestUri!.Host == "cnb.cool" ? badZip : goodZip;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
            });

            var selector = new SourceSpeedSelector(() => new HttpClient(handler, disposeHandler: false), "Test/1", cachePath);
            selector.RememberPreferred("CNB");
            var downloader = new PackageDownloader(options, selector, () => new HttpClient(handler, disposeHandler: false));

            var manifest = new ReleaseManifest(306, "v306", "latest", "JeekMusic-desktop-win-x64.zip", goodZip.Length, expectedSha, "notes");
            var (exePath, winner) = await downloader.DownloadAndStageAsync(manifest, TestSources);

            Assert.Equal("GitHub", winner.Name);
            Assert.Equal("GitHub", selector.GetPreferredSourceName());
            Assert.True(File.Exists(exePath));
            Assert.Equal("new-binary", await File.ReadAllTextAsync(exePath));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SelfUpdateApplierCopiesPayloadAndPreservesUserData()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "jeek-update-apply-" + Guid.NewGuid().ToString("N"));
        try
        {
            var source = Path.Combine(tempDir, "new");
            var target = Path.Combine(tempDir, "app");
            Directory.CreateDirectory(Path.Combine(source, "data"));
            Directory.CreateDirectory(Path.Combine(target, "data"));

            File.WriteAllText(Path.Combine(source, "JeekMusic.exe"), "new-exe");
            File.WriteAllText(Path.Combine(source, "portable.json"), "{}");
            File.WriteAllText(Path.Combine(source, "data", "settings.json"), "overwrite-attempt");

            File.WriteAllText(Path.Combine(target, "JeekMusic.exe"), "old-exe");
            File.WriteAllText(Path.Combine(target, "data", "settings.json"), "user-settings");

            var exit = SelfUpdateApplier.ApplyUpdate(
                sourceDir: source,
                targetAppDir: target,
                waitProcessId: null,
                isPayloadFile: rel => Updater.IsPayloadFile(rel, portableTarget: false),
                targetExeName: "JeekMusic.exe",
                launchUpdatedExe: false);

            Assert.Equal(0, exit);
            Assert.Equal("new-exe", File.ReadAllText(Path.Combine(target, "JeekMusic.exe")));
            Assert.Equal("user-settings", File.ReadAllText(Path.Combine(target, "data", "settings.json")));
            Assert.False(File.Exists(Path.Combine(target, "portable.json")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task UpdateServiceReusesStagedPackageAndCleansOnlyStaleStaging()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "jeek-update-svc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new SettingsStore(Path.Combine(tempDir, "settings.json"));
            var zipBytes = CreateSampleZipBytes("JeekMusic/JeekMusic.exe", "new-v312-binary");
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
            var zipRequests = 0;

            var handler = new StubHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("desktop-latest.json", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonOk(
                        $$"""{"version":312,"displayVersion":"v312","tag":"latest","file":"JeekMusic-desktop-win-x64.zip","size":{{zipBytes.Length}},"sha256":"{{sha256}}","notes":"hi"}"""));
                }

                Interlocked.Increment(ref zipRequests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) });
            });

            var stagingRoot = Path.Combine(tempDir, "stage");
            var cachePath = Path.Combine(tempDir, "preferred.json");
            var client = new AppUpdateClient(new UpdateOptions
            {
                Sources = TestSources,
                AppExeName = "JeekMusic.exe",
                StagingRoot = stagingRoot,
                CurrentVersion = 300,
                PreferredSourceCachePath = cachePath,
                ProbeBytes = 64 * 1024,
                ProbeMinUsefulBytes = 1024,
            }, () => new HttpClient(handler, disposeHandler: false));

            var service = new UpdateService(settings, client, stagingRoot: stagingRoot, currentVersion: 300);
            var info = await service.CheckAsync(manual: false);
            Assert.NotNull(info);
            Assert.Equal(312, info.Version);

            var first = await service.DownloadOrReuseAsync(info, progress: null, CancellationToken.None);
            Assert.True(File.Exists(first.ExePath));
            var countAfterFirst = zipRequests;
            Assert.True(countAfterFirst >= 1);

            // Second call for the same version + sha256 reuses staged files without HTTP requests.
            var second = await service.DownloadOrReuseAsync(info, progress: null, CancellationToken.None);
            Assert.Equal(first.ExePath, second.ExePath);
            Assert.Equal(countAfterFirst, zipRequests);

            // Staged newer version is preserved across restart before apply.
            service.CleanUpStaleStaging();
            Assert.True(File.Exists(first.ExePath));

            // Once upgraded to >= staged version, stale staging is cleaned up.
            var upgradedService = new UpdateService(settings, client, stagingRoot: stagingRoot, currentVersion: 312);
            upgradedService.CleanUpStaleStaging();
            Assert.False(Directory.Exists(stagingRoot));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("data/settings.json", false)]
    [InlineData("Data\\library.db", false)]
    [InlineData("data/logs/app.log", false)]
    [InlineData("runtime/JeekMusic.dll", true)]
    [InlineData("Models/clap2-xxs-audio-qint8.onnx", true)]
    [InlineData("portable.json", true)]
    [InlineData("JeekMusic.exe", true)]
    public void UpdatePreservesUserDataWhileReplacingPayload(string path, bool expected) =>
        Assert.Equal(expected, Updater.IsPayloadFile(path, portableTarget: true));

    [Fact]
    public void LegacyInstallKeepsItsExistingDataLocation()
    {
        Assert.False(Updater.IsPayloadFile("portable.json", portableTarget: false));
        Assert.False(Updater.IsPayloadFile("data/settings.json", portableTarget: false));
        Assert.True(Updater.IsPayloadFile("JeekMusic.exe", portableTarget: false));
    }

    [Fact]
    public async Task CompanionDownloadResolverReportsProgressAndSelectsFasterMirror()
    {
        var payload = new byte[64 * 1024];
        Random.Shared.NextBytes(payload);
        var reports = new List<CompanionDownloadProbeProgress>();
        var progress = new SyncProgress<CompanionDownloadProbeProgress>(p => reports.Add(p));

        var handler = new StubHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("android-latest.json", StringComparison.Ordinal))
                return JsonOk("""{"version":315,"displayVersion":"v315","tag":"latest","file":"JeekMusic-android.apk","size":27000000,"notes":"mobile"}""");

            if (req.RequestUri.Host == "github.com")
                await Task.Delay(120, ct);

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        });

        var resolver = new CompanionDownloadResolver(
            UpdateService.AndroidDownloadSources,
            () => new HttpClient(handler, disposeHandler: false),
            probeTimeout: TimeSpan.FromSeconds(3),
            probeBytes: 64 * 1024,
            minUsefulBytes: 16 * 1024);

        var result = await resolver.ResolveAsync(progress, probe: true);

        Assert.True(result.AnyReachable);
        Assert.Equal("CNB", result.Recommended.Name);
        Assert.Equal("https://cnb.cool/tifish-dev/JeekMusic/-/releases/download/latest/JeekMusic-android.apk", result.Recommended.PackageUrl);
        Assert.NotNull(result.Manifest);
        Assert.Equal(315, result.Manifest!.Version);
        Assert.Equal("v315", result.Manifest.DisplayVersion);
        Assert.True(reports.Count >= 3);
        Assert.Equal("probing", reports[0].Phase);
        Assert.Equal("ready", reports[^1].Phase);
        Assert.Equal(2, reports[^1].CompletedSources);

        var qr = result.EncodeRecommendedQrPng();
        Assert.True(qr.Length > 100);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, qr[..4]);
    }

    [Fact]
    public async Task CompanionDownloadResolverSelectsGitHubWhenCnbFailsAndHandlesAllOffline()
    {
        var payload = new byte[64 * 1024];
        Random.Shared.NextBytes(payload);

        var cnbFailHandler = new StubHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "cnb.cool")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            if (req.RequestUri.AbsolutePath.EndsWith("android-latest.json", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        });

        var svc1 = new CompanionDownloadResolver(
            UpdateService.AndroidDownloadSources,
            () => new HttpClient(cnbFailHandler, disposeHandler: false),
            probeBytes: 64 * 1024,
            minUsefulBytes: 16 * 1024);
        var res1 = await svc1.ResolveAsync(progress: null, probe: true);
        Assert.True(res1.AnyReachable);
        Assert.Equal("GitHub", res1.Recommended.Name);
        Assert.Null(res1.Manifest);

        var offlineHandler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var svc2 = new CompanionDownloadResolver(
            UpdateService.AndroidDownloadSources,
            () => new HttpClient(offlineHandler, disposeHandler: false));
        var res2 = await svc2.ResolveAsync(progress: null, probe: true);
        Assert.False(res2.AnyReachable);
        Assert.Equal("CNB", res2.Recommended.Name);

        var noProbeCount = 0;
        var countHandler = new StubHandler((_, _) => { Interlocked.Increment(ref noProbeCount); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); });
        var svc3 = new CompanionDownloadResolver(UpdateService.AndroidDownloadSources, () => new HttpClient(countHandler, disposeHandler: false));
        var res3 = await svc3.ResolveAsync(progress: null, probe: false);
        Assert.Equal(0, noProbeCount);
        Assert.Equal("CNB", res3.Recommended.Name);
    }

    [Fact]
    public void DevBuildIncludesBuildTimeInDisplayVersionAndTrayTooltip()
    {
        var buildTime = new DateTimeOffset(2026, 12, 6, 22, 48, 15, TimeSpan.FromHours(8));
        var expectedLocal = UpdateVersion.FormatBuildTime(buildTime)!;

        Assert.Equal($"dev ({expectedLocal})", UpdateVersion.FormatVersionDisplay(0, buildTime));
        Assert.Equal("v310", UpdateVersion.FormatVersionDisplay(310, buildTime));

        var previousLanguage = L.IsEnglish ? "en" : "zh-Hans";
        try
        {
            L.Initialize("zh-Hans");
            Assert.Equal($"极客音乐 (dev {expectedLocal})", JeekMusic.UI.Shell.FormatTrayToolTip(null, 0, buildTime));
            Assert.Equal($"极客音乐 (dev {expectedLocal})\nSong — Artist", JeekMusic.UI.Shell.FormatTrayToolTip("Song — Artist", 0, buildTime));
            Assert.Equal("极客音乐", JeekMusic.UI.Shell.FormatTrayToolTip(null, 310, buildTime));
            Assert.Equal("Song — Artist", JeekMusic.UI.Shell.FormatTrayToolTip("Song — Artist", 310, buildTime));

            var longTipZh = JeekMusic.UI.Shell.FormatTrayToolTip(new string('A', 200), 0, buildTime);
            Assert.Equal(127, longTipZh.Length);
            Assert.StartsWith($"极客音乐 (dev {expectedLocal})\n", longTipZh);
            Assert.EndsWith("…", longTipZh);

            L.Initialize("en");
            Assert.Equal($"Jeek Music (dev {expectedLocal})", JeekMusic.UI.Shell.FormatTrayToolTip(null, 0, buildTime));
            Assert.Equal($"Jeek Music (dev {expectedLocal})\nSong — Artist", JeekMusic.UI.Shell.FormatTrayToolTip("Song — Artist", 0, buildTime));
            Assert.Equal("Jeek Music", JeekMusic.UI.Shell.FormatTrayToolTip(null, 310, buildTime));

            var longTip = JeekMusic.UI.Shell.FormatTrayToolTip(new string('A', 200), 0, buildTime);
            Assert.Equal(127, longTip.Length);
            Assert.StartsWith($"Jeek Music (dev {expectedLocal})\n", longTip);
            Assert.EndsWith("…", longTip);
        }
        finally
        {
            L.Initialize(previousLanguage);
        }

        // App assembly embeds BuildTimeUtc at compile time.
        Assert.NotNull(UpdateService.BuildTime);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", UpdateService.BuildTimeText!);
    }

    sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    static byte[] CreateSampleZipBytes(string entryPath, string content)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(entryPath);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(content);
        }
        return ms.ToArray();
    }

    static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json) };

    sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
