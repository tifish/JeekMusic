using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using JeekMusic.Infrastructure;
using JeekMusic.UI;
using JeekTools.Update;

namespace JeekMusic.Update;

/// <summary>
/// 检查更新（需求 UP-2）：首帧之后的推迟任务最后再等 5 秒执行（同移动端）；发现新版本时提示更新说明，
/// "更新 / 跳过此版本 / 以后再说"。设置里的"关于"分区有手动检查和自动检查的开关。
/// </summary>
public sealed class UpdateFeature : IFeature
{
    AppServices? _app;
    UpdateService? _service;
    bool _checking;

    public void Start(AppServices app, Shell shell)
    {
        _app = app;
        _service = app.Updates;
        UpdateService.CleanUp();
        SettingsWindow.ExtraSections += () => SettingsWindow.Register(L.T("关于"), 1000, c => AboutSection(c, shell));
        DispatcherTimer.RunOnce(() =>
        {
            // 安装、更新或日常启动后自动保持本地手机端安装包最新（即使 PC 端自身没有更新）。
            _ = SyncCompanionApkQuietlyAsync();
            if (_service.DueForAutoCheck && UpdateService.CurrentVersion > 0) _ = Check(shell, manual: false);
        }, TimeSpan.FromSeconds(5));

        var periodicCompanionSync = new DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
        periodicCompanionSync.Tick += (_, _) => _ = SyncCompanionApkQuietlyAsync();
        periodicCompanionSync.Start();
        app.OnExit += periodicCompanionSync.Stop;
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

    async Task Check(Shell shell, bool manual, Action<string>? status = null, Action? onCompanionUpdated = null)
    {
        if (_checking || _service is null) return;
        _checking = true;
        try
        {
            status?.Invoke(L.T("正在检查…"));
            var companionTask = TrySyncCompanionApkAsync();
            UpdateInfo? info = null;
            Exception? desktopError = null;
            try
            {
                info = await _service.CheckAsync(manual);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                Log.Warn("update", "检查 PC 端更新失败", e);
                desktopError = e;
            }

            var companion = await companionTask;
            onCompanionUpdated?.Invoke();

            if (desktopError is not null)
            {
                var summary = companion switch
                {
                    { Downloaded: true } => L.F($"PC 端检查更新失败；手机端安装包已更新到 {companion.Release.VersionName}"),
                    { Release: var rel } => L.F($"PC 端检查更新失败；本地手机端安装包已是最新 {rel.VersionName}"),
                    _ => L.T("检查更新失败"),
                };
                status?.Invoke(summary);
                if (manual)
                {
                    var toast = companion is not null ? summary : L.T("检查更新失败：") + desktopError.Message;
                    shell.Main.ViewModel.ShowToast(toast);
                }
                return;
            }

            if (info is null)
            {
                var summary = companion switch
                {
                    { Downloaded: true } => L.F($"已是最新版本；手机端安装包已更新到 {companion.Release.VersionName}"),
                    { Release: var rel } => L.F($"已是最新版本；本地手机端安装包已是最新 {rel.VersionName}"),
                    _ => L.T("已是最新版本"),
                };
                status?.Invoke(summary);
                if (manual) shell.Main.ViewModel.ShowToast(summary);
                return;
            }
            status?.Invoke(L.F($"发现新版本 {info.VersionName}"));
            await Prompt(shell, info);
        }
        finally { _checking = false; }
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

    async Task Prompt(Shell shell, UpdateInfo info)
    {
        Window owner = shell.Main;
        var choice = await Dialogs.Choose(owner, L.T("发现新版本"), L.F($"Jeek Music {info.VersionName}（当前 {UpdateService.CurrentVersionName}）\n\n{Trim(info.Notes)}"),
            [L.T("更新"), L.T("跳过此版本"), L.T("以后再说")]);
        if (choice == 1) { _service!.Skip(info); return; }
        if (choice != 0) return;
        if (!UpdateService.AppDirWritable)
        {
            await Dialogs.Info(owner, L.T("更新"), L.T("程序所在的文件夹不可写（比如放在了 Program Files 里），请到 GitHub 或 CNB 发行版页面下载新版本手动替换。"));
            return;
        }
        var progressText = new TextBlock { Text = L.T("正在测速选择下载源…") };
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 6, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = L.T("取消"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var w = new Window
        {
            Title = L.T("更新"), Width = 420, SizeToContent = SizeToContent.Height, CanResize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(20), Children = { progressText, bar, cancel } },
        };
        using var cts = new CancellationTokenSource();
        cancel.Click += (_, _) => { cts.Cancel(); w.Close(); };
        w.Closed += (_, _) => cts.Cancel();
        _ = w.ShowDialog(owner);
        try
        {
            var (exe, _) = await _service!.DownloadAsync(info, new Progress<UpdateDownloadProgress>(p =>
            {
                var fraction = p.TotalBytes is > 0 ? Math.Clamp((double)p.ReceivedBytes / p.TotalBytes.Value, 0, 1) : 0;
                bar.Value = fraction;
                var speedText = FormatSpeed(p.BytesPerSecond);
                progressText.Text = L.F($"正在从 {p.SourceName} 下载… {fraction:P0}（{speedText}）");
            }), cts.Token);
            w.Close();
            if (await Dialogs.Confirm(owner, L.T("更新"), L.F($"新版本 {info.VersionName} 已下载，现在重新启动完成更新？"), L.T("重新启动"), L.T("稍后")))
            {
                UpdateService.LaunchInstaller(exe);
                shell.Exit();
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or InvalidDataException)
        {
            w.Close();
            Log.Warn("update", "下载更新失败", e);
            await Dialogs.Info(owner, L.T("更新"), L.T("下载失败：") + e.Message);
        }
    }

    static string Trim(string notes) => notes.Length > 1200 ? notes[..1200] + "…" : notes;

    static string FormatCompanionPackageNote(CompanionPackageRelease? companion) => companion is not null
        ? L.F($"本地手机端安装包：{companion.VersionName}（{companion.Size / (1024.0 * 1024.0):0.0} MB），可供手机扫码安装与已配对手机直接更新。")
        : L.T("本地手机端安装包将自动下载并保持最新，供手机扫码安装与已配对手机直接更新。");

    static string FormatSpeed(double bytesPerSecond) => bytesPerSecond >= 1024 * 1024
        ? $"{bytesPerSecond / (1024 * 1024):0.0} MB/s"
        : $"{bytesPerSecond / 1024:0} KB/s";

    Control AboutSection(SettingsWindow.SettingsContext c, Shell shell)
    {
        var status = new TextBlock { Opacity = 0.68, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var companionNote = SettingsWindow.Note(FormatCompanionPackageNote(_service!.CompanionApk.Current()));

        var versionCard = SettingsWindow.Card(
            L.F($"Jeek Music 桌面端 {UpdateService.CurrentVersionName}"),
            L.T("检查更新只请求版本信息（GitHub / CNB 镜像），不发送任何其他数据。除此之外，默认不联网（在线歌词、封面要自己开启）。"),
            SettingsWindow.ActionRow(
                SettingsWindow.PrimaryAction(L.T("检查更新"), () => _ = Check(
                    shell,
                    manual: true,
                    s => status.Text = s,
                    () => companionNote.Text = FormatCompanionPackageNote(_service!.CompanionApk.Current()))),
                status),
            SettingsWindow.Toggle(L.T("每天自动检查一次新版本"), c.S.AutoUpdateCheck, v => { c.S.AutoUpdateCheck = v; c.Save("update"); }));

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
                SettingsWindow.Note("Jeek Music：MIT\n" +
                    L.T("libmpv、FFmpeg：LGPL 2.1+（开发版附带的现成 libmpv 是 GPL）\n") +
                    "Avalonia、SkiaSharp、HarfBuzzSharp、CommunityToolkit.Mvvm：MIT\n" +
                    L.T("ATL .NET（标签读取）：MIT\n") +
                    L.T("Microsoft.Data.Sqlite、SQLitePCLRaw：MIT / Apache 2.0；SQLite：公有领域\n") +
                    L.T("ONNX Runtime：MIT；CLAP2 模型：Apache 2.0\n") +
                    L.T("拼音、繁简对照表：由 ICU 数据生成（Unicode License）") +
                    "\nUde.NetStandard: MPL 1.1")),
            SettingsWindow.ActionRow(SettingsWindow.Action(L.T("查看完整许可证"), () => Open(System.IO.Path.Combine(JeekMusic.Infrastructure.AppPaths.AppDir, "licenses")))));

        return SettingsWindow.Page(versionCard, downloadCard, dataCard, licenseCard);
    }

    static void Open(string target) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
}
