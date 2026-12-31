using JeekMusic.Platform;
using Microsoft.Win32;

namespace JeekMusic.App.Tests;

public sealed class FileAssociationsTests
{
    [Fact]
    public void RegisterAndRemovePreserveOtherApplicationsAndDefaults()
    {
        var testRoot = @"Software\JeekMusic.Tests\" + Guid.NewGuid().ToString("N");
        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(testRoot);
            using var extension = root.CreateSubKey(@"Software\Classes\.flac");
            extension.SetValue("", "OtherPlayer.Audio");
            using var others = extension.CreateSubKey("OpenWithProgids");
            others.SetValue("OtherPlayer.Audio", "");
            var previousLanguage = L.IsEnglish ? "en" : "zh-Hans";
            try
            {
                L.Initialize("zh-Hans");
                FileAssociations.Register(root, @"C:\音乐 播放器\JeekMusic.exe");
                using (var command = root.OpenSubKey(FileAssociations.ApplicationKey + @"\shell\open\command"))
                    Assert.Equal("\"C:\\音乐 播放器\\JeekMusic.exe\" \"%1\"", command?.GetValue(""));
                using (var appKey = root.OpenSubKey(FileAssociations.ApplicationKey))
                    Assert.Equal("极客音乐", appKey?.GetValue("FriendlyAppName"));
                using (var capKey = root.OpenSubKey(FileAssociations.Capabilities))
                    Assert.Equal("极客音乐", capKey?.GetValue("ApplicationName"));
                Assert.Equal("OtherPlayer.Audio", extension.GetValue(""));
                Assert.Contains(FileAssociations.ProgId, others.GetValueNames());

                // 切换英文后重复注册应更新为英文显示名称与新路径，重复注销也安全。
                L.Initialize("en");
                FileAssociations.Register(root, @"D:\Player\JeekMusic.exe");
                using (var appKey = root.OpenSubKey(FileAssociations.ApplicationKey))
                    Assert.Equal("Jeek Music", appKey?.GetValue("FriendlyAppName"));
                using (var capKey = root.OpenSubKey(FileAssociations.Capabilities))
                    Assert.Equal("Jeek Music", capKey?.GetValue("ApplicationName"));
                FileAssociations.Unregister(root);
                FileAssociations.Unregister(root);
                Assert.Equal("OtherPlayer.Audio", extension.GetValue(""));
                Assert.Equal(new[] { "OtherPlayer.Audio" }, others.GetValueNames());
                Assert.Null(root.OpenSubKey(FileAssociations.Capabilities));
            }
            finally { L.Initialize(previousLanguage); }
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(testRoot, throwOnMissingSubKey: false); }
    }
}
