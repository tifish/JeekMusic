using JeekMusic.Infrastructure;
using JeekTools.Update;

namespace JeekMusic.Update;

/// <summary>程序内更新替换入口（委托公共库 JeekTools.Update.SelfUpdateApplier）。</summary>
public static partial class Updater
{
    public static bool TryHandleApplyUpdate(string[] args, out int exitCode)
    {
        if (args.Length < 3 || !string.Equals(args[0], SelfUpdateApplier.ApplyUpdateArgument, StringComparison.Ordinal))
        {
            exitCode = 0;
            return false;
        }

        exitCode = ApplyUpdate(args[1], args[2]);
        return true;
    }

    /// <summary>
    /// 由新版本（解压在 update\new\ 里）以 --apply-update &lt;程序目录&gt; &lt;旧进程 ID&gt; 启动：等旧进程退出，
    /// 把自己目录里的文件复制到程序目录（覆盖），启动程序目录里的新版本，然后退出。
    /// </summary>
    public static int ApplyUpdate(string appDir, string pidText)
    {
        var portableTarget = File.Exists(Path.Combine(appDir, "portable.json"));
        int? waitPid = int.TryParse(pidText, out var pid) ? pid : null;
        return SelfUpdateApplier.ApplyUpdate(
            sourceDir: AppPaths.AppDir,
            targetAppDir: appDir,
            waitProcessId: waitPid,
            isPayloadFile: rel => IsPayloadFile(rel, portableTarget),
            targetExeName: "JeekMusic.exe",
            onError: (message, ex) =>
            {
                Log.Error("update", message, ex);
                Log.Flush();
            },
            launchUpdatedExe: true);
    }

    internal static bool IsPayloadFile(string relativePath, bool portableTarget)
    {
        // Legacy ZIPs used LocalAppData. Adding the portable marker would switch to an empty data directory.
        return SelfUpdateApplier.IsDefaultPayloadFile(relativePath)
            && (portableTarget || !relativePath.Equals("portable.json", StringComparison.OrdinalIgnoreCase));
    }
}
