using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using JeekMusic.Library;

namespace JeekMusic.UI;

/// <summary>迷你播放器、桌面歌词、打开文件（需求 PC-4、PC-5、PC-7）。</summary>
public sealed partial class Shell
{
    MiniPlayerWindow? _mini;
    DesktopLyricsWindow? _desktopLyrics;

    // ── 迷你播放器 ──

    void SyncMiniTopmost() => _mini?.SetTopmost(_app.Settings.Current.MiniPlayerTopmost);

    bool IsPointOnAnyScreen(PixelPoint pos) =>
        _main.Screens.All.Any(s => s.WorkingArea.Contains(pos + new PixelPoint(40, 40)));

    public void ShowMiniPlayer()
    {
        if (_mini is null)
        {
            _mini = new MiniPlayerWindow(_main.ViewModel.Player, _app.Settings.Current.MiniPlayerTopmost);
            _mini.RestoreRequested += ShowMainWindow;
            _mini.TopmostChanged += v => { _app.Settings.Current.MiniPlayerTopmost = v; _app.Settings.Save("mini"); };
            _mini.Closing += (_, e) => { if (!_main.ExitRequested) { e.Cancel = true; ShowMainWindow(); } };
            if (_ui.MiniX is { } x && _ui.MiniY is { } y && IsPointOnAnyScreen(new PixelPoint((int)x, (int)y)))
            {
                _mini.WindowStartupLocation = WindowStartupLocation.Manual;
                _mini.Position = new PixelPoint((int)x, (int)y);
            }
            else _mini.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            _mini.PositionChanged += (_, _) => { _ui.MiniX = _mini.Position.X; _ui.MiniY = _mini.Position.Y; };
        }
        _main.MiniPlayerVisible = true;
        _main.Hide();
        _mini.Show();
        _main.ViewModel.Player.ProgressVisible = true;
    }

    partial void HideMiniPlayer()
    {
        if (_mini is null || !_mini.IsVisible) return;
        _main.MiniPlayerVisible = false;
        _mini.Hide();
    }

    // ── 桌面歌词 ──

    public bool DesktopLyricsVisible => _desktopLyrics?.IsVisible == true;

    public void SetDesktopLyrics(bool visible)
    {
        _app.Settings.Current.DesktopLyricsVisible = visible;
        _app.Settings.Save("lyrics-window");
        if (!visible) { _desktopLyrics?.Hide(); RebuildTrayMenu(); return; }
        if (_desktopLyrics is null)
        {
            _desktopLyrics = new DesktopLyricsWindow(_app.Player, _app.Lyrics, _app.Settings);
            _desktopLyrics.VisibilityChanged += SetDesktopLyrics;
            _desktopLyrics.Closing += (_, e) => { if (!_main.ExitRequested) { e.Cancel = true; SetDesktopLyrics(false); } };
            _desktopLyrics.Closed += (_, _) => { _desktopLyrics = null; };
            var screen = _main.Screens.Primary?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
            var scale = _main.Screens.Primary?.Scaling ?? 1;
            _desktopLyrics.Width = _ui.LyricsBarWidth ?? Math.Min(1000, screen.Width / scale * 0.6);
            _desktopLyrics.WindowStartupLocation = WindowStartupLocation.Manual;
            _desktopLyrics.Position = _ui.LyricsX is { } x && _ui.LyricsY is { } y && IsPointOnAnyScreen(new PixelPoint((int)x, (int)y))
                ? new PixelPoint((int)x, (int)y)
                : new PixelPoint(screen.X + (int)((screen.Width - _desktopLyrics.Width * scale) / 2), screen.Y + screen.Height - (int)(140 * scale));
            _desktopLyrics.PositionChanged += (_, _) => { _ui.LyricsX = _desktopLyrics.Position.X; _ui.LyricsY = _desktopLyrics.Position.Y; };
            _desktopLyrics.SizeChanged += (_, _) => { if (_desktopLyrics.Width > 0) _ui.LyricsBarWidth = _desktopLyrics.Width; };
        }
        _desktopLyrics.Show();
        RebuildTrayMenu();
    }

    public void ToggleDesktopLyricsLock()
    {
        if (_desktopLyrics is null || !_desktopLyrics.IsVisible) { SetDesktopLyrics(true); return; }
        _desktopLyrics.SetLocked(!_desktopLyrics.Locked);
        RebuildTrayMenu();
    }

    partial void AddTrayExtras(NativeMenu menu)
    {
        var lyrics = new NativeMenuItem(L.T("桌面歌词")) { ToggleType = MenuItemToggleType.CheckBox, IsChecked = DesktopLyricsVisible };
        lyrics.Click += (_, _) => SetDesktopLyrics(!DesktopLyricsVisible);
        menu.Add(lyrics);
        if (DesktopLyricsVisible)
        {
            var locked = new NativeMenuItem(L.T("锁定桌面歌词")) { ToggleType = MenuItemToggleType.CheckBox, IsChecked = _desktopLyrics!.Locked };
            locked.Click += (_, _) => ToggleDesktopLyricsLock();
            menu.Add(locked);
        }
        var mini = new NativeMenuItem(L.T("迷你播放器"));
        mini.Click += (_, _) => ShowMiniPlayer();
        menu.Add(mini);
        menu.Add(new NativeMenuItemSeparator());
    }

    partial void OnExtraHotkey(string action)
    {
        switch (action)
        {
            case "DesktopLyrics": SetDesktopLyrics(!DesktopLyricsVisible); break;
            case "LockLyrics": ToggleDesktopLyricsLock(); break;
            case "ShowWindow": ShowMainWindow(); break;
        }
    }

    // ── 打开文件（需求 PC-7、§3.7）──

    /// <summary>
    /// 播放外部文件；曲库外的文件使用临时队列，不自动添加音乐文件夹。
    /// </summary>
    partial void OpenFiles(IReadOnlyList<string> files)
    {
        if (!_app.Args.Contains("--background")) ShowMainWindow();
        foreach (var path in files.Where(Directory.Exists)) _ = _main.AddFolder(path);
        var audio = files.Where(path => !Directory.Exists(path)).ToArray();
        if (audio.Length > 0) _ = _app.ExternalFiles!.OpenAsync(audio);
    }

    public void Open(IReadOnlyList<string> files) => OpenFiles(files);

    partial void BeforeExit()
    {
        _app.ExternalFiles?.Dispose();
        _mini?.Close();
        _desktopLyrics?.Close();
    }

    partial void AfterStartup()
    {
        // 命令行里的文件和文件夹：文件直接播放，文件夹添加为音乐文件夹（需求 PC-7）
        var paths = _app.Args.Where(a => !a.StartsWith("--", StringComparison.Ordinal) && (File.Exists(a) || Directory.Exists(a))).ToList();
        if (paths.Count > 0) OpenFiles(paths);
        if (_app.Settings.Current.DesktopLyricsVisible) SetDesktopLyrics(true);
        Features.StartAll(_app, this);
        if (_app.Args.Contains("--memory-diagnostics")) DispatcherTimer.RunOnce(() =>
        {
            Infrastructure.Log.Info("memory", $"Before collection: managed={GC.GetTotalMemory(false) / 1048576.0:F1} MB; committed={GC.GetGCMemoryInfo().TotalCommittedBytes / 1048576.0:F1} MB");
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            Infrastructure.Log.Info("memory", $"After collection: managed={GC.GetTotalMemory(false) / 1048576.0:F1} MB; committed={GC.GetGCMemoryInfo().TotalCommittedBytes / 1048576.0:F1} MB");
        }, TimeSpan.FromSeconds(10));
    }
}
