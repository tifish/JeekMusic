using JeekMusic.Infrastructure;
using JeekMusic.Settings;
using JeekTools.Update;

namespace JeekMusic.Update;

public sealed record UpdateInfo(
    int Version,
    string VersionName,
    string Notes,
    string DownloadUrl,
    long Size,
    string? Sha256,
    string Tag,
    string ManifestSource,
    IReadOnlyList<UpdateSource> Sources);

/// <summary>
/// 程序内更新（基于公共库 JeekTools.Update）：
/// 从 CNB 与 GitHub 固定 latest Release 读取 desktop-latest.json，按数字版本号（AssemblyVersion.Major）比较；
/// 自动测速选择更快的下载源并支持慢速/失败回退，校验大小和 SHA-256，解压后由新版本 exe 自替换重启。
/// </summary>
public sealed class UpdateService
{
    public const string GitHubRepo = "tifish/JeekMusic";
    public const string CnbRepo = "tifish-dev/JeekMusic";
    public const string ReleaseTag = "latest";
    public const string ManifestFileName = "desktop-latest.json";
    public const string PackageFileName = "JeekMusic-desktop-win-x64.zip";
    public const string AndroidManifestFileName = "android-latest.json";
    public const string AndroidApkFileName = "JeekMusic-android.apk";
    public const string AndroidApplicationId = "com.tinyfish.jeekmusic";

    internal static readonly string ReleasesPage = UpdateSources.GitHubReleasesPage(GitHubRepo, ReleaseTag);
    internal static readonly string MirrorReleasesPage = UpdateSources.CnbReleasesPage(CnbRepo, ReleaseTag);

    public static readonly IReadOnlyList<UpdateSource> AndroidDownloadSources =
        UpdateSources.ForGitHubAndCnb(GitHubRepo, CnbRepo, ReleaseTag, AndroidManifestFileName, AndroidApkFileName);

    readonly SettingsStore _settings;
    readonly AppUpdateClient _client;
    public CompanionDownloadResolver MobileDownload { get; } = new(
        AndroidDownloadSources,
        userAgent: "JeekMusic-Desktop/" + UserAgentVersion);
    public CompanionPackageSync CompanionApk { get; internal set; }

    public UpdateService(SettingsStore settings)
        : this(settings, CreateDefaultClient(), CreateDefaultCompanionSync())
    {
    }

    internal UpdateService(SettingsStore settings, AppUpdateClient client, CompanionPackageSync? companionApk = null)
    {
        _settings = settings;
        _client = client;
        CompanionApk = companionApk ?? CreateDefaultCompanionSync();
    }

    static CompanionPackageSync CreateDefaultCompanionSync() => new(new CompanionPackageSyncOptions
    {
        Sources = AndroidDownloadSources,
        Directory = AppPaths.AndroidDir,
        ApplicationId = AndroidApplicationId,
        ApkFileName = AndroidApkFileName,
        UserAgent = "JeekMusic-Desktop/" + UserAgentVersion,
        PreferredSourceCachePath = Path.Combine(AppPaths.DataDir, "update-source.json"),
        LogInfo = message => Log.Info("update", message),
        LogWarning = (message, ex) => Log.Warn("update", message, ex),
    });

    /// <summary>同步最新的 Android 安装包到本地（供手机扫码安装与已配对手机直接更新）。</summary>
    public Task<CompanionSyncResult> SyncCompanionApkAsync(
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default) =>
        CompanionApk.SyncLatestAsync(progress, ct);

    static AppUpdateClient CreateDefaultClient() => new(new UpdateOptions
    {
        Sources = UpdateSources.ForGitHubAndCnb(GitHubRepo, CnbRepo, ReleaseTag, ManifestFileName, PackageFileName),
        AppExeName = "JeekMusic.exe",
        StagingRoot = AppPaths.UpdateDir,
        UserAgent = "JeekMusic-Desktop/" + UserAgentVersion,
        CurrentVersion = CurrentVersion,
        PreferredSourceCachePath = Path.Combine(AppPaths.DataDir, "update-source.json"),
        LogInfo = message => Log.Info("update", message),
        LogWarning = (message, ex) => Log.Warn("update", message, ex),
    });

    /// <summary>当前版本的提交数（AssemblyVersion.Major）；本地开发版为 0。</summary>
    public static int CurrentVersion => UpdateVersion.ReadMajor(typeof(UpdateService).Assembly);

    public static DateTimeOffset? BuildTime =>
        UpdateVersion.ReadBuildTime(typeof(UpdateService).Assembly) ?? ReadFallbackBuildTime();

    static DateTimeOffset? ReadFallbackBuildTime()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "JeekMusic.dll");
        if (!File.Exists(path))
            path = Environment.ProcessPath;
        return !string.IsNullOrEmpty(path) && File.Exists(path)
            ? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero)
            : null;
    }

    public static string? BuildTimeText => UpdateVersion.FormatBuildTime(BuildTime);

    static string UserAgentVersion => CurrentVersion > 0 ? $"v{CurrentVersion}" : "dev";

    public static string CurrentVersionName => UpdateVersion.FormatVersionDisplay(CurrentVersion, BuildTime);

    /// <summary>程序目录（更新时替换这里的文件）；不可写时（放在 Program Files）只能手动更新。</summary>
    public static string AppDir => AppPaths.AppDir;

    public string? PreferredSourceName => _client.PreferredSourceName;

    /// <summary>该自动检查了：开关打开、距上次超过 24 小时。</summary>
    public bool DueForAutoCheck =>
        _settings.Current.AutoUpdateCheck
        && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _settings.Current.LastUpdateCheck > 24 * 3600_000L;

    /// <summary>检查新版本；没有新版本时返回 null。<paramref name="manual"/> 为 true 时忽略"跳过此版本"并允许开发版检查。网络错误抛出异常。</summary>
    public async Task<UpdateInfo?> CheckAsync(bool manual, CancellationToken ct = default)
    {
        _settings.Current.LastUpdateCheck = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _settings.Save("update");

        var result = await _client.CheckAsync(allowDevCheck: manual, cancellationToken: ct);
        if (result is null)
            return null;

        var info = ToUpdateInfo(result);
        return !manual && info.Version == _settings.Current.SkippedUpdateVersion ? null : info;
    }

    public void Skip(UpdateInfo info)
    {
        _settings.Current.SkippedUpdateVersion = info.Version;
        _settings.Save("update");
    }

    /// <summary>下载并解压到 update\new\；返回新版本 exe 路径与实际使用的下载源名称。</summary>
    public async Task<(string ExePath, string SourceName)> DownloadAsync(
        UpdateInfo info,
        IProgress<UpdateDownloadProgress> progress,
        CancellationToken ct)
    {
        var check = new UpdateCheckResult(
            new ReleaseManifest(info.Version, info.VersionName, info.Tag, PackageFileName, info.Size, info.Sha256, info.Notes),
            info.Sources.FirstOrDefault(s => string.Equals(s.Name, info.ManifestSource, StringComparison.OrdinalIgnoreCase)) ?? info.Sources[0],
            info.Sources);

        var (exePath, winner) = await _client.DownloadAndStageAsync(check, progress, ct);
        return (exePath, winner.Name);
    }

    /// <summary>程序目录是否可写（放在 Program Files 里时不可写，只能手动更新）。</summary>
    public static bool AppDirWritable => SelfUpdateApplier.IsDirectoryWritable(AppDir);

    /// <summary>启动新版本去替换文件（它等这个进程退出），然后由调用方退出程序。</summary>
    public static void LaunchInstaller(string newExe) =>
        SelfUpdateApplier.LaunchApplyUpdate(newExe, AppDir);

    /// <summary>新版本启动后清理 update\。</summary>
    public static void CleanUp() =>
        SelfUpdateApplier.CleanUpStaging(AppPaths.UpdateDir, AppDir);

    static UpdateInfo ToUpdateInfo(UpdateCheckResult result)
    {
        var manifest = result.Manifest;
        return new UpdateInfo(
            Version: manifest.Version,
            VersionName: manifest.DisplayVersion,
            Notes: manifest.Notes,
            DownloadUrl: result.ManifestSource.PackageUrl,
            Size: manifest.Size,
            Sha256: manifest.Sha256,
            Tag: manifest.Tag,
            ManifestSource: result.ManifestSource.Name,
            Sources: result.Sources);
    }
}
