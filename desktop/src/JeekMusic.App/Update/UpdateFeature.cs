using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using JeekMusic.Infrastructure;
using JeekMusic.UI;
using JeekTools.Update;

namespace JeekMusic.Update;

/// <summary>
/// 桌面端自动更新（需求 UP-2）：
/// - 启动后延迟检查并定期检查更新；开启“自动下载更新”（默认开启）时自动后台下载，
///   在未播放且未同步（空闲防抖）后自动重启应用更新；
/// - 设置页“关于”分区支持开关自动下载与手动一步到位更新（无二次确认弹窗）。
/// </summary>
public sealed class UpdateFeature : IFeature
{
    AppServices? _app;
    UpdateService? _service;
    AutoUpdateCoordinator? _coordinator;
    bool _manualRunning;

    public void Start(AppServices app, Shell shell)
    {
        _app = app;
        _service = app.Updates;
        _service.CleanUpStaleStaging();

        _coordinator = new AutoUpdateCoordinator(
            isAutoDownloadEnabled: () => app.Settings.Current.AutoDownloadUpdates,
            isAppDirWritable: () => UpdateService.AppDirWritable,
            isPlaying: () => app.Player.IsPlaying || app.Player.OutputPending,
            isSyncing: () => app.IsAnySyncActive,
            checkAsync: (manual, ct) => _service.CheckAsync(manual, ct),
            downloadAsync: (info, progress, ct) => _service.DownloadOrReuseAsync(info, progress, ct),
            tryGetStaged: info => _service.TryGetStagedUpdate(info),
            applyUpdate: exePath =>
            {
                app.Settings.WriteNow();
                UpdateService.LaunchInstaller(exePath);
                Dispatcher.UIThread.Post(shell.Exit);
            });
        app.UpdateCoordinator = _coordinator;

        void OnActivityChanged() => _coordinator?.NotifyActivityChanged();
        void OnSettingsChanged(string category)
        {
            if (string.Equals(category, "update", StringComparison.Ordinal))
                _coordinator?.NotifySettingsChanged();
        }

        app.Player.StateChanged += OnActivityChanged;
        app.SyncActivityChanged += OnActivityChanged;
        app.Settings.Changed += OnSettingsChanged;

        SettingsWindow.Register(L.T("关于"), 1000, c => AboutSection(c, shell));

        DispatcherTimer.RunOnce(() =>
        {
            // 安装、更新或日常启动后自动保持本地手机端安装包最新（即使 PC 端自身没有更新）。
            _ = SyncCompanionApkQuietlyAsync();
            if (_service.DueForAutoCheck && UpdateService.CurrentVersion > 0)
                _ = _coordinator.RunAutoCheckAsync();
        }, TimeSpan.FromSeconds(5));

        var periodicTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
        periodicTimer.Tick += (_, _) =>
        {
            _ = SyncCompanionApkQuietlyAsync();
            if (_service.DueForAutoCheck && UpdateService.CurrentVersion > 0)
                _ = _coordinator.RunAutoCheckAsync();
        };
        periodicTimer.Start();

        app.OnExit += () =>
        {
            periodicTimer.Stop();
            app.Player.StateChanged -= OnActivityChanged;
            app.SyncActivityChanged -= OnActivityChanged;
            app.Settings.Changed -= OnSettingsChanged;
            _coordinator.Dispose();
        };
    }

    async Task SyncCompanionApkQuietlyAsync()
    {
        if (_service is null) return;
        try
        {
            await _service.SyncCompanionApkAsync();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            Log.Warn("update", "后台同步手机端安装包失败", e);
        }
    }

    async Task ManualCheckAndUpdateAsync(
        Shell shell,
        Action<string> setStatus,
        Action onCompanionUpdated)
    {
        if (_manualRunning || _service is null || _coordinator is null) return;
        _manualRunning = true;
        try
        {
            var companionTask = TrySyncCompanionApkAsync();
            var desktopResult = await _coordinator.RunManualUpdateAsync();
            var companion = await companionTask;
            onCompanionUpdated();

            switch (desktopResult.Outcome)
            {
                case ManualUpdateOutcome.Applied:
                case ManualUpdateOutcome.AlreadyApplying:
                    return;

                case ManualUpdateOutcome.UpToDate:
                {
                    var summary = companion switch
                    {
                        { Downloaded: true } => L.F($"已是最新版本；手机端安装包已更新到 {companion.Release.VersionName}"),
                        { Release: var rel } => L.F($"已是最新版本；本地手机端安装包已是最新 {rel.VersionName}"),
                        _ => L.T("已是最新版本"),
                    };
                    setStatus(summary);
                    shell.Main.ViewModel.ShowToast(summary);
                    return;
                }

                case ManualUpdateOutcome.NotWritable:
                {
                    var message = L.T("程序所在的文件夹不可写（比如放在了 Program Files 里），请到 GitHub 或 CNB 发行版页面下载新版本手动替换。");
                    setStatus(message);
                    shell.Main.ViewModel.ShowToast(message);
                    return;
                }

                case ManualUpdateOutcome.Failed:
                {
                    var summary = companion switch
                    {
                        { Downloaded: true } => L.F($"PC 端检查更新失败；手机端安装包已更新到 {companion.Release.VersionName}"),
                        { Release: var rel } => L.F($"PC 端检查更新失败；本地手机端安装包已是最新 {rel.VersionName}"),
                        _ => string.IsNullOrWhiteSpace(desktopResult.ErrorMessage)
                            ? L.T("检查更新失败")
                            : L.T("检查更新失败：") + desktopResult.ErrorMessage,
                    };
                    setStatus(summary);
                    shell.Main.ViewModel.ShowToast(summary);
                    return;
                }
            }
        }
        finally
        {
            _manualRunning = false;
        }
    }

    async Task<CompanionSyncResult?> TrySyncCompanionApkAsync()
    {
        if (_service is null) return null;
        try { return await _service.SyncCompanionApkAsync(); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            Log.Warn("update", "检查手机端安装包失败", e);
            return null;
        }
    }

    static string FormatSnapshotStatus(AutoUpdateSnapshot snapshot)
    {
        var version = snapshot.ReadyVersionName ?? snapshot.Update?.VersionName ?? "";
        return snapshot.Phase switch
        {
            AutoUpdatePhase.Checking => L.T("正在检查…"),
            AutoUpdatePhase.Downloading when snapshot.Progress is { TotalBytes: > 0 } p =>
                L.F($"正在从 {p.SourceName} 下载 {version}… {Math.Clamp((double)p.ReceivedBytes / p.TotalBytes.Value, 0, 1):P0}（{FormatSpeed(p.BytesPerSecond)}）"),
            AutoUpdatePhase.Downloading => L.F($"正在准备下载 {version}…"),
            AutoUpdatePhase.ReadyPendingIdle when snapshot.WaitingForPlayback && snapshot.WaitingForSync =>
                L.F($"新版本 {version} 已下载，等待播放和同步结束后自动更新"),
            AutoUpdatePhase.ReadyPendingIdle when snapshot.WaitingForPlayback =>
                L.F($"新版本 {version} 已下载，等待停止播放后自动更新"),
            AutoUpdatePhase.ReadyPendingIdle when snapshot.WaitingForSync =>
                L.F($"新版本 {version} 已下载，等待同步完成后自动更新"),
            AutoUpdatePhase.ReadyPendingIdle =>
                L.F($"新版本 {version} 已下载，即将自动重启更新…"),
            AutoUpdatePhase.ReadyManualOnly =>
                L.F($"新版本 {version} 已下载，点击“检查更新”立即安装"),
            AutoUpdatePhase.Available =>
                L.F($"发现新版本 {version}，点击“检查更新”立即下载并更新"),
            AutoUpdatePhase.Applying =>
                L.F($"正在重启并应用更新 {version}…"),
            AutoUpdatePhase.UpToDate => L.T("已是最新版本"),
            AutoUpdatePhase.Failed when string.Equals(snapshot.ErrorMessage, "app_dir_not_writable", StringComparison.Ordinal) =>
                L.T("程序所在的文件夹不可写（比如放在了 Program Files 里），请到 GitHub 或 CNB 发行版页面下载新版本手动替换。"),
            AutoUpdatePhase.Failed when !string.IsNullOrWhiteSpace(snapshot.ErrorMessage) =>
                L.T("检查更新失败：") + snapshot.ErrorMessage,
            AutoUpdatePhase.Failed => L.T("检查更新失败"),
            _ => "",
        };
    }

    static string FormatCompanionPackageNote(CompanionPackageRelease? companion) => companion is not null
        ? L.F($"本地手机端安装包：{companion.VersionName}（{companion.Size / (1024.0 * 1024.0):0.0} MB），可供手机扫码安装与已配对手机直接更新。")
        : L.T("本地手机端安装包将自动下载并保持最新，供手机扫码安装与已配对手机直接更新。");

    static string FormatSpeed(double bytesPerSecond) => bytesPerSecond >= 1024 * 1024
        ? $"{bytesPerSecond / (1024 * 1024):0.0} MB/s"
        : $"{bytesPerSecond / 1024:0} KB/s";

    internal Control AboutSection(SettingsWindow.SettingsContext c, Shell? shell)
    {
        _app ??= c.App;
        _service ??= c.App.Updates;
        var coordinator = _coordinator ?? c.App.UpdateCoordinator;
        var status = new TextBlock
        {
            Name = "UpdateStatusText",
            Opacity = 0.68,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        var progressBar = new ProgressBar
        {
            Name = "UpdateProgressBar",
            Minimum = 0,
            Maximum = 1,
            Height = 6,
            IsVisible = false,
        };
        var companionNote = SettingsWindow.Note(FormatCompanionPackageNote(_service.CompanionApk.Current()));

        Button checkButton = null!;
        checkButton = SettingsWindow.PrimaryAction(L.T("检查更新"), () =>
        {
            if (shell is null) return;
            _ = ManualCheckAndUpdateAsync(
                shell,
                text => status.Text = text,
                () => companionNote.Text = FormatCompanionPackageNote(_service.CompanionApk.Current()));
        });
        checkButton.Name = "CheckUpdateButton";

        void ApplySnapshot(AutoUpdateSnapshot snapshot)
        {
            var busy = snapshot.Phase is AutoUpdatePhase.Checking or AutoUpdatePhase.Downloading or AutoUpdatePhase.Applying;
            checkButton.IsEnabled = !busy;
            if (snapshot.Phase == AutoUpdatePhase.Downloading)
            {
                progressBar.IsVisible = true;
                if (snapshot.Progress is { TotalBytes: > 0 } p)
                {
                    progressBar.IsIndeterminate = false;
                    progressBar.Value = Math.Clamp((double)p.ReceivedBytes / p.TotalBytes.Value, 0, 1);
                }
                else
                {
                    progressBar.IsIndeterminate = true;
                }
            }
            else
            {
                progressBar.IsVisible = false;
                progressBar.IsIndeterminate = false;
            }

            // 手动检查收尾时可能由伴随包组合状态覆盖，避免 Idle/UpToDate/Failed 冲掉组合提示。
            if (!_manualRunning || busy)
            {
                var text = FormatSnapshotStatus(snapshot);
                if (!string.IsNullOrEmpty(text) || snapshot.Phase == AutoUpdatePhase.Idle)
                    status.Text = text;
            }
        }

        void OnCoordinatorStateChanged(AutoUpdateSnapshot snapshot) =>
            Dispatcher.UIThread.Post(() => ApplySnapshot(snapshot));

        var autoCheckToggle = SettingsWindow.Toggle(
            L.T("每天自动检查一次新版本"),
            c.S.AutoUpdateCheck,
            v => { c.S.AutoUpdateCheck = v; c.Save("update"); });
        autoCheckToggle.Name = "AutoUpdateCheckToggle";

        var autoDownloadToggle = SettingsWindow.Toggle(
            L.T("自动下载更新（未播放且未同步时自动重启更新）"),
            c.S.AutoDownloadUpdates,
            v => { c.S.AutoDownloadUpdates = v; c.Save("update"); });
        autoDownloadToggle.Name = "AutoDownloadUpdatesToggle";
        AutomationProperties.SetName(autoDownloadToggle, L.T("自动下载更新（未播放且未同步时自动重启更新）"));

        var versionCard = SettingsWindow.Card(
            L.F($"极客音乐 桌面端 {UpdateService.CurrentVersionName}"),
            L.T("检查更新只请求版本信息（GitHub / CNB 镜像），不发送任何其他数据。除此之外，默认不联网（在线歌词、封面要自己开启）。"),
            SettingsWindow.ActionRow(checkButton, status),
            progressBar,
            autoCheckToggle,
            autoDownloadToggle);

        var downloadCard = SettingsWindow.Card(
            L.T("源代码与下载"),
            null,
            SettingsWindow.SubCard(companionNote),
            SettingsWindow.ActionRow(
                SettingsWindow.PrimaryAction(L.T("下载手机端"), () => MobileDownloadWindow.ShowFor(c.Window, _app!)),
                SettingsWindow.Action("GitHub", () => Open("https://github.com/tifish/JeekMusic")),
                SettingsWindow.Action(L.T("国内下载镜像 (CNB)"), () => Open(UpdateService.MirrorReleasesPage))));

        var dataCard = SettingsWindow.Card(
            L.T("数据"),
            null,
            SettingsWindow.ActionRow(
                SettingsWindow.Action(L.T("打开数据目录"), () => Open(AppPaths.DataDir)),
                SettingsWindow.Action(L.T("打开日志目录"), () => Open(AppPaths.LogsDir))));

        var licenseCard = SettingsWindow.Card(
            L.T("开源许可"),
            null,
            SettingsWindow.SubCard(
                SettingsWindow.Note(L.T("极客音乐：MIT\n") +
                    L.T("libmpv、FFmpeg：LGPL 2.1+（开发版附带的现成 libmpv 是 GPL）\n") +
                    "Avalonia、SkiaSharp、HarfBuzzSharp、CommunityToolkit.Mvvm：MIT\n" +
                    L.T("ATL .NET（标签读取）：MIT\n") +
                    L.T("Microsoft.Data.Sqlite、SQLitePCLRaw：MIT / Apache 2.0；SQLite：公有领域\n") +
                    L.T("ONNX Runtime：MIT；CLAP2 模型：Apache 2.0\n") +
                    L.T("拼音、繁简对照表：由 ICU 数据生成（Unicode License）") +
                    "\nUde.NetStandard: MPL 1.1")),
            SettingsWindow.ActionRow(SettingsWindow.Action(L.T("查看完整许可证"), () => Open(System.IO.Path.Combine(JeekMusic.Infrastructure.AppPaths.AppDir, "licenses")))));

        var page = SettingsWindow.Page(versionCard, downloadCard, dataCard, licenseCard);
        if (coordinator is not null)
        {
            ApplySnapshot(coordinator.Snapshot);
            page.AttachedToVisualTree += (_, _) =>
            {
                coordinator.StateChanged += OnCoordinatorStateChanged;
                ApplySnapshot(coordinator.Snapshot);
            };
            page.DetachedFromVisualTree += (_, _) => coordinator.StateChanged -= OnCoordinatorStateChanged;
        }

        return page;
    }

    static void Open(string target) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
}
