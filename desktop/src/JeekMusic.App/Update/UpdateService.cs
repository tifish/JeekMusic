using System.Text.Json;
using System.Text.Json.Serialization;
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

public sealed record StagedUpdateRecord(
    int Version,
    string VersionName,
    long Size,
    string? Sha256,
    string ExeRelativePath,
    string SourceName);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StagedUpdateRecord))]
internal partial class StagedUpdateJsonContext : JsonSerializerContext;

/// <summary>
/// 程序内更新（基于公共库 JeekTools.Update）：
/// 从 CNB 与 GitHub 固定 latest Release 读取 desktop-latest.json，按数字版本号（AssemblyVersion.Major）比较；
/// 自动测速选择更快的下载源并支持慢速/失败回退，校验大小和 SHA-256，解压并记录缓存元数据，由新版本 exe 自替换重启。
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
    const string StagedMetadataFileName = "staged.json";

    internal static readonly string ReleasesPage = UpdateSources.GitHubReleasesPage(GitHubRepo, ReleaseTag);
    internal static readonly string MirrorReleasesPage = UpdateSources.CnbReleasesPage(CnbRepo, ReleaseTag);

    public static readonly IReadOnlyList<UpdateSource> AndroidDownloadSources =
        UpdateSources.ForGitHubAndCnb(GitHubRepo, CnbRepo, ReleaseTag, AndroidManifestFileName, AndroidApkFileName);

    readonly SettingsStore _settings;
    readonly AppUpdateClient _client;
    readonly string _stagingRoot;
    readonly int _currentVersion;
    public CompanionPackageSync CompanionApk { get; internal set; }

    public UpdateService(SettingsStore settings)
        : this(settings, CreateDefaultClient(), CreateDefaultCompanionSync(), AppPaths.UpdateDir, CurrentVersion)
    {
    }

    internal UpdateService(
        SettingsStore settings,
        AppUpdateClient client,
        CompanionPackageSync? companionApk = null,
        string? stagingRoot = null,
        int? currentVersion = null)
    {
        _settings = settings;
        _client = client;
        _stagingRoot = stagingRoot ?? AppPaths.UpdateDir;
        _currentVersion = currentVersion ?? client.CurrentVersion;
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

    /// <summary>检查新版本；没有新版本时返回 null。<paramref name="manual"/> 为 true 时允许开发版检查。网络错误抛出异常。</summary>
    public async Task<UpdateInfo?> CheckAsync(bool manual, CancellationToken ct = default)
    {
        _settings.Current.LastUpdateCheck = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _settings.Save("update");

        var result = await _client.CheckAsync(allowDevCheck: manual, cancellationToken: ct);
        return result is null ? null : ToUpdateInfo(result);
    }

    /// <summary>检查 staging 目录中是否已有与目标版本匹配的已校验更新包。</summary>
    public (string ExePath, string SourceName)? TryGetStagedUpdate(UpdateInfo info)
    {
        var record = ReadStagedRecord();
        if (record is null || record.Version != info.Version)
            return null;

        if (!string.IsNullOrWhiteSpace(info.Sha256))
        {
            if (!string.Equals(NormalizeSha256(record.Sha256), NormalizeSha256(info.Sha256), StringComparison.OrdinalIgnoreCase))
                return null;
        }
        else if (info.Size > 0 && record.Size != info.Size)
        {
            return null;
        }

        var exePath = ResolveStagedExePath(record.ExeRelativePath);
        if (exePath is null || !File.Exists(exePath))
            return null;

        return (exePath, record.SourceName);
    }

    /// <summary>下载并解压到 staging 目录（若已有同版本且校验信息一致的缓存包则直接复用）；返回新版本 exe 路径、下载源名称与最终生效的版本信息。</summary>
    public async Task<(string ExePath, string SourceName, UpdateInfo EffectiveInfo)> DownloadOrReuseAsync(
        UpdateInfo info,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken ct)
    {
        if (TryGetStagedUpdate(info) is { } staged)
        {
            Log.Info("update", $"Reusing staged update {info.VersionName}: {staged.ExePath}");
            return (staged.ExePath, staged.SourceName, info);
        }

        var effective = info;
        var check = new UpdateCheckResult(
            new ReleaseManifest(info.Version, info.VersionName, info.Tag, PackageFileName, info.Size, info.Sha256, info.Notes),
            info.Sources.FirstOrDefault(s => string.Equals(s.Name, info.ManifestSource, StringComparison.OrdinalIgnoreCase)) ?? info.Sources[0],
            info.Sources);

        var (exePath, winner) = await _client.DownloadAndStageAsync(
            check,
            progress,
            onManifestRefreshed: refreshed => effective = ToUpdateInfo(refreshed),
            cancellationToken: ct);

        WriteStagedRecord(effective, exePath, winner.Name);
        return (exePath, winner.Name, effective);
    }

    /// <summary>清理已过期或已应用完成的 staging 目录；若存在更新版本的完整缓存包则保留复用。</summary>
    public void CleanUpStaleStaging()
    {
        var record = ReadStagedRecord();
        if (record is not null
            && _currentVersion > 0
            && record.Version > _currentVersion
            && ResolveStagedExePath(record.ExeRelativePath) is { } exePath
            && File.Exists(exePath))
        {
            Log.Info("update", $"Keeping staged update {record.VersionName} for reuse: {exePath}");
            return;
        }

        SelfUpdateApplier.CleanUpStaging(_stagingRoot, AppDir);
    }

    /// <summary>程序目录是否可写（放在 Program Files 里时不可写，只能手动更新）。</summary>
    public static bool AppDirWritable => SelfUpdateApplier.IsDirectoryWritable(AppDir);

    /// <summary>启动新版本去替换文件（它等这个进程退出），然后由调用方退出程序。</summary>
    public static void LaunchInstaller(string newExe) =>
        SelfUpdateApplier.LaunchApplyUpdate(newExe, AppDir);

    /// <summary>新版本启动后清理 update\。</summary>
    public static void CleanUp() =>
        SelfUpdateApplier.CleanUpStaging(AppPaths.UpdateDir, AppDir);

    string StagedMetadataPath => Path.Combine(_stagingRoot, StagedMetadataFileName);

    StagedUpdateRecord? ReadStagedRecord()
    {
        try
        {
            if (!File.Exists(StagedMetadataPath))
                return null;
            return JsonSerializer.Deserialize(File.ReadAllBytes(StagedMetadataPath), StagedUpdateJsonContext.Default.StagedUpdateRecord);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    void WriteStagedRecord(UpdateInfo info, string exePath, string sourceName)
    {
        try
        {
            Directory.CreateDirectory(_stagingRoot);
            var relative = Path.GetRelativePath(_stagingRoot, exePath);
            var record = new StagedUpdateRecord(info.Version, info.VersionName, info.Size, info.Sha256, relative, sourceName);
            var tmp = StagedMetadataPath + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(record, StagedUpdateJsonContext.Default.StagedUpdateRecord));
            File.Move(tmp, StagedMetadataPath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("update", "写入更新缓存元数据失败", e);
        }
    }

    string? ResolveStagedExePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return null;

        try
        {
            var fullRoot = Path.GetFullPath(_stagingRoot).TrimEnd('\\', '/');
            var fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
            if (!fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return null;
            return fullPath;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    static string? NormalizeSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? trimmed[7..].Trim()
            : trimmed;
    }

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
