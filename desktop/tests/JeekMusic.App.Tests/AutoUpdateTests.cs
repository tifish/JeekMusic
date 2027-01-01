using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekMusic.Settings;
using JeekMusic.UI;
using JeekMusic.Update;
using JeekTools.Update;

namespace JeekMusic.App.Tests;

public sealed class AutoUpdateTests
{
    static UpdateInfo SampleUpdate(int version = 320, string? sha256 = "abc123") => new(
        Version: version,
        VersionName: $"v{version}",
        Notes: "Release notes",
        DownloadUrl: "https://example.invalid/update.zip",
        Size: 1024,
        Sha256: sha256,
        Tag: "latest",
        ManifestSource: "CNB",
        Sources: UpdateSources.ForGitHubAndCnb("tifish/JeekMusic", "tifish-dev/JeekMusic", "latest", "desktop-latest.json", "JeekMusic-desktop-win-x64.zip"));

    [Fact]
    public void AutoDownloadUpdatesDefaultsToTrueAndMigratesLegacySettings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "jeek-settings-compat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsPath = Path.Combine(tempDir, "settings.json");
            // Legacy settings without autoDownloadUpdates and with obsolete skippedUpdateVersion.
            File.WriteAllText(settingsPath, """{"autoUpdateCheck":true,"lastUpdateCheck":12345,"skippedUpdateVersion":300}""");

            using var store = new SettingsStore(settingsPath);
            Assert.True(store.Current.AutoUpdateCheck);
            Assert.True(store.Current.AutoDownloadUpdates);

            store.Current.AutoDownloadUpdates = false;
            store.WriteNow();

            using var reloaded = new SettingsStore(settingsPath);
            Assert.False(reloaded.Current.AutoDownloadUpdates);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AutoCheckSkipsDownloadAndApplyWhenAutoDownloadDisabled()
    {
        var downloadCalls = 0;
        var applyCalls = 0;
        var update = SampleUpdate();

        using var coordinator = new AutoUpdateCoordinator(
            isAutoDownloadEnabled: () => false,
            isAppDirWritable: () => true,
            isPlaying: () => false,
            isSyncing: () => false,
            checkAsync: (_, _) => Task.FromResult<UpdateInfo?>(update),
            downloadAsync: (info, _, _) =>
            {
                Interlocked.Increment(ref downloadCalls);
                return Task.FromResult(("C:\\staged\\JeekMusic.exe", "CNB", info));
            },
            tryGetStaged: _ => null,
            applyUpdate: _ => Interlocked.Increment(ref applyCalls),
            idleDebounce: TimeSpan.FromMilliseconds(30),
            idlePollInterval: TimeSpan.FromMilliseconds(50),
            fileExists: _ => true);

        await coordinator.RunAutoCheckAsync();
        await Task.Delay(120);

        Assert.Equal(0, downloadCalls);
        Assert.Equal(0, applyCalls);
        Assert.Equal(AutoUpdatePhase.Available, coordinator.Snapshot.Phase);
        Assert.Equal(320, coordinator.Snapshot.Update?.Version);
    }

    [Fact]
    public async Task AutoDownloadWaitsUntilNotPlayingAndNotSyncingWithDebounceBeforeApplying()
    {
        var isPlaying = true;
        var isSyncing = false;
        var downloadCalls = 0;
        var appliedPaths = new List<string>();
        var appliedSignal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var update = SampleUpdate();

        using var coordinator = new AutoUpdateCoordinator(
            isAutoDownloadEnabled: () => true,
            isAppDirWritable: () => true,
            isPlaying: () => Volatile.Read(ref isPlaying),
            isSyncing: () => Volatile.Read(ref isSyncing),
            checkAsync: (_, _) => Task.FromResult<UpdateInfo?>(update),
            downloadAsync: (info, _, _) =>
            {
                Interlocked.Increment(ref downloadCalls);
                return Task.FromResult(("C:\\staged\\JeekMusic.exe", "CNB", info));
            },
            tryGetStaged: _ => null,
            applyUpdate: path =>
            {
                lock (appliedPaths) appliedPaths.Add(path);
                appliedSignal.TrySetResult(path);
            },
            idleDebounce: TimeSpan.FromMilliseconds(120),
            idlePollInterval: TimeSpan.FromMilliseconds(40),
            fileExists: _ => true);

        // 1. Discovers update and downloads in background while playing -> must NOT apply.
        await coordinator.RunAutoCheckAsync();
        await Task.Delay(180);
        Assert.Equal(1, downloadCalls);
        Assert.Empty(appliedPaths);
        Assert.Equal(AutoUpdatePhase.ReadyPendingIdle, coordinator.Snapshot.Phase);
        Assert.True(coordinator.Snapshot.WaitingForPlayback);
        Assert.False(coordinator.Snapshot.WaitingForSync);

        // 2. Playback stops, but sync is active -> must still NOT apply.
        Volatile.Write(ref isSyncing, true);
        Volatile.Write(ref isPlaying, false);
        coordinator.NotifyActivityChanged();
        await Task.Delay(180);
        Assert.Empty(appliedPaths);
        Assert.Equal(AutoUpdatePhase.ReadyPendingIdle, coordinator.Snapshot.Phase);
        Assert.False(coordinator.Snapshot.WaitingForPlayback);
        Assert.True(coordinator.Snapshot.WaitingForSync);

        // 3. Sync stops, briefly idle (< debounce), then playback resumes -> debounce cancels, must NOT apply.
        Volatile.Write(ref isSyncing, false);
        coordinator.NotifyActivityChanged();
        await Task.Delay(40);
        Volatile.Write(ref isPlaying, true);
        coordinator.NotifyActivityChanged();
        await Task.Delay(180);
        Assert.Empty(appliedPaths);

        // 4. Both idle continuously past debounce -> applies automatically once.
        Volatile.Write(ref isPlaying, false);
        coordinator.NotifyActivityChanged();
        var applied = await appliedSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("C:\\staged\\JeekMusic.exe", applied);
        await Task.Delay(150);
        Assert.Single(appliedPaths);
        Assert.Equal(AutoUpdatePhase.Applying, coordinator.Snapshot.Phase);
    }

    [Fact]
    public async Task DisablingAutoDownloadWhilePendingIdleCancelsAutoApplyAndReenablingResumesWithoutRedownload()
    {
        var autoDownload = true;
        var isPlaying = true;
        var downloadCalls = 0;
        var appliedSignal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var update = SampleUpdate();

        using var coordinator = new AutoUpdateCoordinator(
            isAutoDownloadEnabled: () => Volatile.Read(ref autoDownload),
            isAppDirWritable: () => true,
            isPlaying: () => Volatile.Read(ref isPlaying),
            isSyncing: () => false,
            checkAsync: (_, _) => Task.FromResult<UpdateInfo?>(update),
            downloadAsync: (info, _, _) =>
            {
                Interlocked.Increment(ref downloadCalls);
                return Task.FromResult(("C:\\staged\\JeekMusic.exe", "CNB", info));
            },
            tryGetStaged: _ => null,
            applyUpdate: path => appliedSignal.TrySetResult(path),
            idleDebounce: TimeSpan.FromMilliseconds(60),
            idlePollInterval: TimeSpan.FromMilliseconds(30),
            fileExists: _ => true);

        await coordinator.RunAutoCheckAsync();
        Assert.Equal(1, downloadCalls);
        Assert.Equal(AutoUpdatePhase.ReadyPendingIdle, coordinator.Snapshot.Phase);

        // User turns off auto-download before playback finishes.
        Volatile.Write(ref autoDownload, false);
        coordinator.NotifySettingsChanged();
        Assert.Equal(AutoUpdatePhase.ReadyManualOnly, coordinator.Snapshot.Phase);

        // Playback stops -> idle, but auto-download is off, so must NOT auto-apply.
        Volatile.Write(ref isPlaying, false);
        coordinator.NotifyActivityChanged();
        await Task.Delay(180);
        Assert.False(appliedSignal.Task.IsCompleted);

        // User re-enables auto-download -> applies already staged package without redownloading.
        Volatile.Write(ref autoDownload, true);
        coordinator.NotifySettingsChanged();
        var applied = await appliedSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("C:\\staged\\JeekMusic.exe", applied);
        Assert.Equal(1, downloadCalls);
    }

    [Fact]
    public async Task ManualUpdateDownloadsAndAppliesImmediatelyWithoutSecondConfirmationEvenWhenAutoDownloadDisabled()
    {
        var downloadCalls = 0;
        string? appliedExe = null;
        var update = SampleUpdate(325);

        using var coordinator = new AutoUpdateCoordinator(
            isAutoDownloadEnabled: () => false,
            isAppDirWritable: () => true,
            isPlaying: () => true,
            isSyncing: () => true,
            checkAsync: (manual, _) =>
            {
                Assert.True(manual);
                return Task.FromResult<UpdateInfo?>(update);
            },
            downloadAsync: (info, progress, _) =>
            {
                Interlocked.Increment(ref downloadCalls);
                progress?.Report(new UpdateDownloadProgress("CNB", 1, 2, 512, 1024, 1024 * 1024));
                return Task.FromResult(("C:\\staged\\v325\\JeekMusic.exe", "CNB", info));
            },
            tryGetStaged: _ => null,
            applyUpdate: path => appliedExe = path,
            idleDebounce: TimeSpan.FromSeconds(5),
            fileExists: _ => true);

        var result = await coordinator.RunManualUpdateAsync();

        Assert.Equal(ManualUpdateOutcome.Applied, result.Outcome);
        Assert.Equal(1, downloadCalls);
        Assert.Equal("C:\\staged\\v325\\JeekMusic.exe", appliedExe);
    }

    [Fact]
    public async Task ManualUpdateReusesAlreadyStagedPackageAndAppliesImmediately()
    {
        var downloadCalls = 0;
        string? appliedExe = null;
        var update = SampleUpdate(326);

        using var coordinator = new AutoUpdateCoordinator(
            isAutoDownloadEnabled: () => false,
            isAppDirWritable: () => true,
            isPlaying: () => true,
            isSyncing: () => false,
            checkAsync: (_, _) => Task.FromResult<UpdateInfo?>(update),
            downloadAsync: (info, _, _) =>
            {
                Interlocked.Increment(ref downloadCalls);
                return Task.FromResult(("C:\\staged\\unexpected.exe", "CNB", info));
            },
            tryGetStaged: info => info.Version == 326 ? ("C:\\staged\\cached\\JeekMusic.exe", "CNB") : null,
            applyUpdate: path => appliedExe = path,
            idleDebounce: TimeSpan.FromSeconds(5),
            fileExists: _ => true);

        var result = await coordinator.RunManualUpdateAsync();

        Assert.Equal(ManualUpdateOutcome.Applied, result.Outcome);
        Assert.Equal(0, downloadCalls);
        Assert.Equal("C:\\staged\\cached\\JeekMusic.exe", appliedExe);
    }

    [Fact]
    public async Task ManualUpdateAttachesToInFlightBackgroundDownloadWithoutDuplicating()
    {
        var downloadCalls = 0;
        var downloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? appliedExe = null;
        var update = SampleUpdate(327);

        using var coordinator = new AutoUpdateCoordinator(
            isAutoDownloadEnabled: () => true,
            isAppDirWritable: () => true,
            isPlaying: () => true,
            isSyncing: () => false,
            checkAsync: (_, _) => Task.FromResult<UpdateInfo?>(update),
            downloadAsync: async (info, _, ct) =>
            {
                Interlocked.Increment(ref downloadCalls);
                downloadStarted.TrySetResult();
                await finishDownload.Task.WaitAsync(ct);
                return ("C:\\staged\\v327\\JeekMusic.exe", "CNB", info);
            },
            tryGetStaged: _ => null,
            applyUpdate: path => appliedExe = path,
            idleDebounce: TimeSpan.FromSeconds(5),
            fileExists: _ => true);

        var autoTask = coordinator.RunAutoCheckAsync();
        await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var manualTask = coordinator.RunManualUpdateAsync();
        await Task.Delay(50);
        Assert.Equal(1, downloadCalls);

        finishDownload.SetResult();
        var manualResult = await manualTask;
        await autoTask;

        Assert.Equal(ManualUpdateOutcome.Applied, manualResult.Outcome);
        Assert.Equal(1, downloadCalls);
        Assert.Equal("C:\\staged\\v327\\JeekMusic.exe", appliedExe);
    }

    [Fact]
    public async Task AutoDownloadRetriesWithBackoffAfterTransientFailure()
    {
        var attempts = 0;
        var appliedSignal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var update = SampleUpdate(328);

        using var coordinator = new AutoUpdateCoordinator(
            isAutoDownloadEnabled: () => true,
            isAppDirWritable: () => true,
            isPlaying: () => false,
            isSyncing: () => false,
            checkAsync: (_, _) => Task.FromResult<UpdateInfo?>(update),
            downloadAsync: (info, _, _) =>
            {
                var n = Interlocked.Increment(ref attempts);
                if (n == 1)
                    throw new HttpRequestException("transient mirror error");
                return Task.FromResult(("C:\\staged\\v328\\JeekMusic.exe", "GitHub", info));
            },
            tryGetStaged: _ => null,
            applyUpdate: path => appliedSignal.TrySetResult(path),
            idleDebounce: TimeSpan.FromMilliseconds(20),
            idlePollInterval: TimeSpan.FromMilliseconds(30),
            retryBackoff: [TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(120)],
            fileExists: _ => true);

        await coordinator.RunAutoCheckAsync();
        Assert.Equal(1, attempts);
        Assert.Equal(AutoUpdatePhase.Failed, coordinator.Snapshot.Phase);

        var applied = await appliedSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("C:\\staged\\v328\\JeekMusic.exe", applied);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ManualUpdateReturnsUpToDateOrErrorClearly()
    {
        using var upToDate = new AutoUpdateCoordinator(
            isAutoDownloadEnabled: () => true,
            isAppDirWritable: () => true,
            isPlaying: () => false,
            isSyncing: () => false,
            checkAsync: (_, _) => Task.FromResult<UpdateInfo?>(null),
            downloadAsync: (_, _, _) => throw new InvalidOperationException("should not download"),
            tryGetStaged: _ => null,
            applyUpdate: _ => throw new InvalidOperationException("should not apply"),
            fileExists: _ => true);

        var res1 = await upToDate.RunManualUpdateAsync();
        Assert.Equal(ManualUpdateOutcome.UpToDate, res1.Outcome);
        Assert.Equal(AutoUpdatePhase.UpToDate, upToDate.Snapshot.Phase);

        using var failing = new AutoUpdateCoordinator(
            isAutoDownloadEnabled: () => true,
            isAppDirWritable: () => true,
            isPlaying: () => false,
            isSyncing: () => false,
            checkAsync: (_, _) => throw new HttpRequestException("network unreachable"),
            downloadAsync: (_, _, _) => throw new InvalidOperationException("should not download"),
            tryGetStaged: _ => null,
            applyUpdate: _ => throw new InvalidOperationException("should not apply"),
            fileExists: _ => true);

        var res2 = await failing.RunManualUpdateAsync();
        Assert.Equal(ManualUpdateOutcome.Failed, res2.Outcome);
        Assert.Contains("network unreachable", res2.ErrorMessage);
    }
}

[Collection("Avalonia UI")]
public sealed class AutoUpdateSettingsUiTests
{
    [Fact]
    public async Task AboutSectionShowsAutoDownloadToggleAndStatusBinding()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(() =>
        {
            using var h = new PlayingVisibilityTests.Harness();
            var update = new UpdateInfo(
                Version: 330,
                VersionName: "v330",
                Notes: "notes",
                DownloadUrl: "https://example.invalid/update.zip",
                Size: 1024,
                Sha256: "abc",
                Tag: "latest",
                ManifestSource: "CNB",
                Sources: UpdateSources.ForGitHubAndCnb("tifish/JeekMusic", "tifish-dev/JeekMusic", "latest", "desktop-latest.json", "JeekMusic-desktop-win-x64.zip"));
            using var coordinator = new AutoUpdateCoordinator(
                isAutoDownloadEnabled: () => h.App.Settings.Current.AutoDownloadUpdates,
                isAppDirWritable: () => true,
                isPlaying: () => true,
                isSyncing: () => false,
                checkAsync: (_, _) => Task.FromResult<UpdateInfo?>(update),
                downloadAsync: (info, _, _) => Task.FromResult(("C:\\staged\\JeekMusic.exe", "CNB", info)),
                tryGetStaged: _ => null,
                applyUpdate: _ => { },
                idleDebounce: TimeSpan.FromSeconds(5),
                fileExists: _ => true);
            h.App.UpdateCoordinator = coordinator;
            void OnSettingsChanged(string category)
            {
                if (category == "update") coordinator.NotifySettingsChanged();
            }
            h.App.Settings.Changed += OnSettingsChanged;

            var feature = new UpdateFeature();
            SettingsWindow.ShowFor(h.Window, activate: false);
            var settingsWin = Assert.IsType<SettingsWindow>(SettingsWindow.OpenInstance);
            var host = new Window
            {
                Width = 760,
                Height = 640,
                Content = feature.AboutSection(new SettingsWindow.SettingsContext(h.App, settingsWin, h.Window), shell: null),
            };
            try
            {
                host.Show();
                host.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var toggle = host.GetVisualDescendants()
                    .OfType<CheckBox>()
                    .FirstOrDefault(cb => cb.Name == "AutoDownloadUpdatesToggle");
                var status = host.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .FirstOrDefault(tb => tb.Name == "UpdateStatusText");
                Assert.NotNull(toggle);
                Assert.NotNull(status);
                Assert.True(toggle.IsChecked);
                Assert.True(h.App.Settings.Current.AutoDownloadUpdates);

                // Trigger background auto-check while playing -> ready pending playback idle.
                coordinator.RunAutoCheckAsync().GetAwaiter().GetResult();
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("v330", status.Text);

                // Toggle off -> updates AppSettings and switches coordinator to manual-only status.
                toggle.IsChecked = false;
                Dispatcher.UIThread.RunJobs();
                Assert.False(h.App.Settings.Current.AutoDownloadUpdates);
                Assert.Equal(AutoUpdatePhase.ReadyManualOnly, coordinator.Snapshot.Phase);
                Assert.Contains("v330", status.Text);
            }
            finally
            {
                host.Close();
                SettingsWindow.OpenInstance?.Close();
                h.App.Settings.Changed -= OnSettingsChanged;
            }
        }, CancellationToken.None);
    }
}
