using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using JeekMusic.Infrastructure;
using JeekMusic.Sync;
using JeekMusic.UI;
using JeekTools.Update;

namespace JeekMusic.Update;

/// <summary>
/// 手机端（Android）扫码安装弹窗：
/// 直接通过本机 PC 服务端口提供 APK 下载；打开时如本地尚无安装包则自动从 CNB/GitHub 同步最新版，
/// 已有安装包则立刻展示 PC 服务二维码并在后台检查是否需要刷新最新版本。
/// </summary>
public sealed class MobileDownloadWindow : Window
{
    static MobileDownloadWindow? _open;

    readonly AppServices _app;
    readonly TextBlock _headline;
    readonly TextBlock _versionBadge;
    readonly ProgressBar _progressBar;
    readonly TextBlock _statusNote;
    readonly StackPanel _serviceBlockedSection;
    readonly Button _startServiceButton;
    readonly Button _openSyncSettingsButton;
    readonly StackPanel _qrSection;
    readonly ComboBox _urlSelector;
    readonly Image _qrImage;
    readonly TextBlock _sourceSummary;
    readonly TextBox _urlBox;
    readonly Button _refreshApkButton;
    readonly Button _copyButton;
    readonly Button _openBrowserButton;
    readonly Button _closeButton;

    CancellationTokenSource? _syncCts;
    Bitmap? _qrBitmap;
    LanDownloadLinks? _links;
    IReadOnlyList<DownloadEndpointOption> _endpoints = [];
    string? _activeUrl;
    string _phase = "init";
    bool _updatingSelector;

    sealed record DownloadEndpointOption(string Label, string Url);

    public static MobileDownloadWindow? Current => _open;

    public static MobileDownloadWindow ShowFor(Window owner, AppServices app)
    {
        if (_open is not null)
        {
            if (_open.WindowState == WindowState.Minimized)
                _open.WindowState = WindowState.Normal;
            _open.Activate();
            return _open;
        }

        var w = new MobileDownloadWindow(app, owner);
        _open = w;
        w.Closed += (_, _) => { if (ReferenceEquals(_open, w)) _open = null; };
        w.Show(owner);
        return w;
    }

    MobileDownloadWindow(AppServices app, Window owner)
    {
        _app = app;
        Title = L.T("下载手机端 (Android)");
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Icon = owner.Icon;

        _headline = new TextBlock
        {
            Name = "HeadlineText",
            Text = L.T("正在准备本机下载服务…"),
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };

        _versionBadge = new TextBlock
        {
            Name = "VersionBadgeText",
            Opacity = 0.72,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };

        _progressBar = new ProgressBar
        {
            Name = "SyncProgressBar",
            Minimum = 0,
            Maximum = 1,
            Height = 6,
            IsIndeterminate = true,
            IsVisible = false,
            Margin = new Thickness(0, 6, 0, 4),
        };

        _statusNote = new TextBlock
        {
            Name = "StatusNoteText",
            FontSize = 12.5,
            Opacity = 0.85,
            TextWrapping = TextWrapping.Wrap,
        };

        var statusCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10),
            BorderThickness = new Thickness(1),
            Child = _statusNote,
        };
        statusCard[!Border.BackgroundProperty] = new DynamicResourceExtension("SurfacePanelBrush");
        statusCard[!Border.BorderBrushProperty] = new DynamicResourceExtension("SurfaceBorderSubtleBrush");

        _startServiceButton = new Button { Name = "StartServiceButton", Content = L.T("开启 PC 服务端口") };
        _startServiceButton.Click += async (_, _) => await StartServiceAndRefreshAsync();

        _openSyncSettingsButton = new Button { Name = "OpenSyncSettingsButton", Content = L.T("打开同步设置…") };
        _openSyncSettingsButton.Click += (_, _) => SettingsWindow.ShowFor(Shell.Current.Main, L.T("同步"));

        _serviceBlockedSection = new StackPanel
        {
            Name = "ServiceBlockedSection",
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            IsVisible = false,
            Margin = new Thickness(0, 4, 0, 0),
            Children = { _startServiceButton, _openSyncSettingsButton },
        };

        _urlSelector = new ComboBox
        {
            Name = "EndpointSelector",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsVisible = false,
        };
        _urlSelector.SelectionChanged += (_, _) =>
        {
            if (_updatingSelector) return;
            if (_urlSelector.SelectedIndex >= 0 && _urlSelector.SelectedIndex < _endpoints.Count)
                SelectEndpoint(_endpoints[_urlSelector.SelectedIndex]);
        };

        _qrImage = new Image
        {
            Name = "QrImage",
            Width = 228,
            Height = 228,
            Stretch = Stretch.Uniform,
        };
        RenderOptions.SetBitmapInterpolationMode(_qrImage, BitmapInterpolationMode.None);

        var qrCard = new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = _qrImage,
        };

        _sourceSummary = new TextBlock
        {
            Name = "SourceSummaryText",
            FontSize = 12,
            Opacity = 0.78,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };

        _urlBox = new TextBox
        {
            Name = "UrlBox",
            IsReadOnly = true,
            FontSize = 11.5,
            TextWrapping = TextWrapping.NoWrap,
        };

        _refreshApkButton = new Button { Name = "RefreshApkButton", Content = L.T("检查更新手机安装包") };
        _refreshApkButton.Click += (_, _) => StartSync(forceShowProgress: true);

        _copyButton = new Button { Name = "CopyButton", Content = L.T("复制链接") };
        _copyButton.Click += async (_, _) => await CopyActiveUrlAsync();

        _openBrowserButton = new Button { Name = "OpenBrowserButton", Content = L.T("浏览器打开") };
        _openBrowserButton.Click += (_, _) => OpenActiveUrl();

        var qrActions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            ItemSpacing = 8,
            LineSpacing = 8,
        };
        qrActions.Children.Add(_refreshApkButton);
        qrActions.Children.Add(_copyButton);
        qrActions.Children.Add(_openBrowserButton);

        _qrSection = new StackPanel
        {
            Name = "QrSection",
            Spacing = 10,
            IsVisible = false,
            Margin = new Thickness(0, 6, 0, 0),
            Children =
            {
                _urlSelector,
                qrCard,
                _sourceSummary,
                _urlBox,
                qrActions,
            },
        };

        _closeButton = new Button
        {
            Name = "CloseButton",
            Content = L.T("关闭"),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
        };
        _closeButton.Click += (_, _) => Close();

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 8,
            Children =
            {
                _headline,
                _versionBadge,
                _progressBar,
                statusCard,
                _serviceBlockedSection,
                _qrSection,
                _closeButton,
            },
        };

        _app.LanSync.Changed += OnExternalStateChanged;
        _app.Updates.CompanionApk.StateChanged += OnExternalStateChanged;
        Closed += (_, _) => Cleanup();
        Opened += (_, _) => InitializeView();
    }

    public string Phase => _phase;
    public string Headline => _headline.Text ?? "";
    public string VersionBadge => _versionBadge.Text ?? "";
    public string? ActiveUrl => _activeUrl;
    public bool QrVisible => _qrSection.IsVisible;

    bool _closed;

    void OnExternalStateChanged() => Dispatcher.UIThread.Post(RefreshView);

    void InitializeView()
    {
        RefreshView();
        var current = _app.Updates.CompanionApk.Current();
        // 本地没有安装包时前台显示进度；已有安装包时直接展示二维码并在后台静默确认最新。
        StartSync(forceShowProgress: current is null);
    }

    void RefreshView()
    {
        if (_closed) return;
        var current = _app.Updates.CompanionApk.Current();
        var syncing = _app.Updates.CompanionApk.IsSyncing;
        UpdateVersionBadge(current);

        if (_app.LanSync.Port == 0)
        {
            _links = null;
            _phase = "service_stopped";
            _qrSection.IsVisible = false;
            _serviceBlockedSection.IsVisible = true;
            _startServiceButton.IsVisible = true;
            _startServiceButton.IsEnabled = !_app.LanSync.Starting;
            _startServiceButton.Content = _app.LanSync.Starting ? L.T("正在开启…") : L.T("开启 PC 服务端口");
            _headline.Text = L.T("PC 服务端口未开启");
            _statusNote.Text = string.IsNullOrWhiteSpace(_app.LanSync.Problem)
                ? L.T("当前已手工关闭 PC 服务端口。开启后手机可直接扫码从本机高速下载安装，已配对手机也会自动从本机更新。")
                : _app.LanSync.Problem;
            ClearQr();
            return;
        }

        if (_links is null || _links.PreferredUrl is null)
            _links = _app.LanSync.CreateDownloadLinks();
        var links = _links;

        if (links.IsLoopbackOnly && links.ExternalUrl is null)
        {
            _phase = "loopback_only";
            _qrSection.IsVisible = false;
            _serviceBlockedSection.IsVisible = true;
            _startServiceButton.IsVisible = false;
            _headline.Text = L.T("PC 服务当前仅监听本机回环地址");
            _statusNote.Text = L.T("当前绑定地址为 127.0.0.1，手机无法访问。请在“同步”设置中改为 0.0.0.0 或本机局域网 IP 后重启服务。");
            ClearQr();
            return;
        }

        if (links.PreferredUrl is null)
        {
            _phase = "no_address";
            _qrSection.IsVisible = false;
            _serviceBlockedSection.IsVisible = true;
            _startServiceButton.IsVisible = false;
            _headline.Text = L.T("未检测到可用局域网地址");
            _statusNote.Text = L.T("请确认电脑已连接 Wi-Fi 或有线局域网，或配置外网连接地址。");
            ClearQr();
            return;
        }

        _serviceBlockedSection.IsVisible = false;

        if (current is null)
        {
            _phase = syncing ? "syncing" : "missing_apk";
            _qrSection.IsVisible = false;
            _progressBar.IsVisible = syncing;
            if (syncing)
            {
                _headline.Text = L.T("正在下载最新手机端安装包到本机…");
                _statusNote.Text = L.T("下载完成后将自动生成本机扫码地址，手机无需访问外网即可直接从电脑安装。");
            }
            else
            {
                _headline.Text = L.T("本机尚未缓存手机端安装包");
                _statusNote.Text = string.IsNullOrWhiteSpace(_app.Updates.CompanionApk.LastError)
                    ? L.T("点击下方按钮重试下载最新手机端安装包。")
                    : L.F($"自动下载手机端安装包失败：{_app.Updates.CompanionApk.LastError}");
                _serviceBlockedSection.IsVisible = true;
                _startServiceButton.IsVisible = true;
                _startServiceButton.IsEnabled = true;
                _startServiceButton.Content = L.T("重试下载安装包");
            }
            ClearQr();
            return;
        }

        _phase = "ready";
        _progressBar.IsVisible = syncing;
        _headline.Text = L.F($"直接从本机 PC 服务扫码安装（端口 {_app.LanSync.Port}）");
        _statusNote.Text = syncing
            ? L.T("正在后台检查手机端安装包是否有更新…")
            : L.T("手机与电脑连在同一局域网时，直接扫码即可从本机高速下载；配对后手机更新也会默认直接从本机获取。");

        var options = new List<DownloadEndpointOption>();
        foreach (var lanUrl in links.LanUrls)
            options.Add(new DownloadEndpointOption(L.F($"局域网：{lanUrl}"), lanUrl));
        if (links.ExternalUrl is { Length: > 0 } ext)
        {
            var expiry = links.ExternalExpiresAt?.ToLocalTime().ToString("MM-dd HH:mm") ?? "";
            options.Add(new DownloadEndpointOption(L.F($"外网临时链接（有效期至 {expiry}）：{ext}"), ext));
        }

        var previousUrl = _activeUrl;
        _endpoints = options;
        _updatingSelector = true;
        try
        {
            _urlSelector.ItemsSource = _endpoints.Select(e => e.Label).ToArray();
            _urlSelector.IsVisible = _endpoints.Count > 1;
            var selectedIndex = previousUrl is not null
                ? _endpoints.ToList().FindIndex(e => string.Equals(e.Url, previousUrl, StringComparison.Ordinal))
                : 0;
            if (selectedIndex < 0) selectedIndex = 0;
            _urlSelector.SelectedIndex = selectedIndex;
        }
        finally
        {
            _updatingSelector = false;
        }

        if (_endpoints.Count > 0)
        {
            var chosen = _endpoints[_urlSelector.SelectedIndex >= 0 ? _urlSelector.SelectedIndex : 0];
            SelectEndpoint(chosen);
        }
        _qrSection.IsVisible = true;
    }

    async Task StartServiceAndRefreshAsync()
    {
        if (_app.LanSync.Port == 0)
        {
            _startServiceButton.IsEnabled = false;
            try
            {
                await _app.LanSync.StartAsync();
                _links = _app.LanSync.CreateDownloadLinks();
            }
            catch (Exception ex)
            {
                Log.Warn("update", "开启 PC 服务端口失败", ex);
            }
            RefreshView();
            if (_app.LanSync.Port > 0 && _app.Updates.CompanionApk.Current() is null)
                StartSync(forceShowProgress: true);
        }
        else
        {
            StartSync(forceShowProgress: true);
        }
    }

    void StartSync(bool forceShowProgress)
    {
        CancelSync();
        var cts = new CancellationTokenSource();
        _syncCts = cts;
        _refreshApkButton.IsEnabled = false;
        if (forceShowProgress)
        {
            _progressBar.IsVisible = true;
            _progressBar.IsIndeterminate = true;
        }

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            if (cts.IsCancellationRequested) return;
            _progressBar.IsVisible = true;
            if (p.TotalBytes is > 0)
            {
                _progressBar.IsIndeterminate = false;
                _progressBar.Value = Math.Clamp((double)p.ReceivedBytes / p.TotalBytes.Value, 0, 1);
                var pct = (double)p.ReceivedBytes / p.TotalBytes.Value;
                _statusNote.Text = L.F($"正在从 {CompanionDownloadResolver.SourceDisplayName(p.SourceName)} 同步最新手机安装包… {pct:P0}（{FormatSpeed(p.BytesPerSecond)}）");
            }
            else
            {
                _progressBar.IsIndeterminate = true;
                _statusNote.Text = L.F($"正在从 {CompanionDownloadResolver.SourceDisplayName(p.SourceName)} 同步最新手机安装包…");
            }
        });

        _ = RunSyncAsync(progress, cts);
    }

    async Task RunSyncAsync(IProgress<UpdateDownloadProgress> progress, CancellationTokenSource cts)
    {
        try
        {
            var result = await _app.Updates.SyncCompanionApkAsync(progress, cts.Token);
            if (cts.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                _refreshApkButton.IsEnabled = true;
                _progressBar.IsVisible = false;
                RefreshView();
                if (result.Downloaded)
                    _statusNote.Text = L.F($"已自动更新本地手机端安装包到 {result.Release.VersionName}，手机扫码即可直接安装。");
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warn("update", "同步本地手机端安装包失败", ex);
            if (cts.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                _refreshApkButton.IsEnabled = true;
                _progressBar.IsVisible = false;
                RefreshView();
                if (_app.Updates.CompanionApk.Current() is not null)
                    _statusNote.Text = L.F($"检查线上最新版本失败（{ex.Message}），当前仍可扫码下载本机已缓存的安装包。");
            });
        }
    }

    void SelectEndpoint(DownloadEndpointOption option)
    {
        if (string.Equals(_activeUrl, option.Url, StringComparison.Ordinal) && _qrBitmap is not null)
            return;

        _activeUrl = option.Url;
        _urlBox.Text = option.Url;
        _sourceSummary.Text = L.T("请使用手机相机或浏览器扫描二维码，直接从本机 PC 服务下载并安装 Android 版 Jeek Music。");

        ClearQr();
        using var ms = new MemoryStream(CompanionDownloadResolver.EncodeQrPng(option.Url));
        _qrBitmap = new Bitmap(ms);
        _qrImage.Source = _qrBitmap;
    }

    async Task CopyActiveUrlAsync()
    {
        if (string.IsNullOrEmpty(_activeUrl)) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(_activeUrl);
        _copyButton.Content = L.T("已复制");
        DispatcherTimer.RunOnce(() => _copyButton.Content = L.T("复制链接"), TimeSpan.FromSeconds(1.5));
    }

    void OpenActiveUrl()
    {
        if (string.IsNullOrEmpty(_activeUrl)) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_activeUrl) { UseShellExecute = true });
    }

    void UpdateVersionBadge(CompanionPackageRelease? release)
    {
        if (release is null)
        {
            _versionBadge.IsVisible = false;
            return;
        }
        var sizeText = release.Size > 0 ? $" · {release.Size / (1024.0 * 1024.0):0.0} MB" : "";
        _versionBadge.Text = L.F($"本机提供版本：{release.VersionName}{sizeText}");
        _versionBadge.IsVisible = true;
    }

    static string FormatSpeed(double bytesPerSecond) => bytesPerSecond >= 1024 * 1024
        ? $"{bytesPerSecond / (1024 * 1024):0.0} MB/s"
        : $"{bytesPerSecond / 1024:0} KB/s";

    void CancelSync()
    {
        if (_syncCts is null) return;
        try { _syncCts.Cancel(); } catch { }
        _syncCts.Dispose();
        _syncCts = null;
    }

    void ClearQr()
    {
        _qrImage.Source = null;
        _qrBitmap?.Dispose();
        _qrBitmap = null;
    }

    void Cleanup()
    {
        _closed = true;
        _app.LanSync.Changed -= OnExternalStateChanged;
        _app.Updates.CompanionApk.StateChanged -= OnExternalStateChanged;
        CancelSync();
        ClearQr();
    }
}
