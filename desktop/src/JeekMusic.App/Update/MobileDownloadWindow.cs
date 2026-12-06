using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using JeekMusic.Infrastructure;
using JeekMusic.UI;
using JeekTools.Update;

namespace JeekMusic.Update;

/// <summary>
/// 手机端（Android）扫码下载弹窗：
/// 打开后立即并行测速腾讯 CNB 与 GitHub 并实时展示每个源的测试进展，
/// 测速完成后自动选择更快源生成二维码，并支持手动切换源、重测与复制链接。
/// </summary>
public sealed class MobileDownloadWindow : Window
{
    static MobileDownloadWindow? _open;

    readonly CompanionDownloadResolver _service;
    readonly TextBlock _headline;
    readonly TextBlock _versionBadge;
    readonly ProgressBar _progressBar;
    readonly StackPanel _probeRows;
    readonly StackPanel _qrSection;
    readonly Image _qrImage;
    readonly TextBlock _sourceSummary;
    readonly TextBox _urlBox;
    readonly Button _switchSourceButton;
    readonly Button _reprobeButton;
    readonly Button _copyButton;
    readonly Button _openBrowserButton;
    readonly Button _closeButton;

    CancellationTokenSource? _probeCts;
    Bitmap? _qrBitmap;
    CompanionDownloadResolution? _resolution;
    UpdateSource? _activeSource;

    public static void ShowFor(Window owner, CompanionDownloadResolver service)
    {
        if (_open is not null)
        {
            _open.Activate();
            return;
        }

        var w = new MobileDownloadWindow(service, owner);
        _open = w;
        w.Closed += (_, _) => { if (ReferenceEquals(_open, w)) _open = null; };
        w.Show(owner);
    }

    MobileDownloadWindow(CompanionDownloadResolver service, Window owner)
    {
        _service = service;
        Title = L.T("下载手机端 (Android)");
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Icon = owner.Icon;

        _headline = new TextBlock
        {
            Text = L.T("正在测试下载源速度，自动选择更快的扫码地址…"),
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };

        _versionBadge = new TextBlock
        {
            Opacity = 0.7,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };

        _progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 1,
            Height = 6,
            IsIndeterminate = true,
            Margin = new Thickness(0, 6, 0, 4),
        };

        _probeRows = new StackPanel { Spacing = 4 };
        var probeCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10),
            BorderThickness = new Thickness(1),
            Child = _probeRows,
        };
        probeCard[!Border.BackgroundProperty] = new DynamicResourceExtension("SurfacePanelBrush");
        probeCard[!Border.BorderBrushProperty] = new DynamicResourceExtension("SurfaceBorderSubtleBrush");

        _qrImage = new Image
        {
            Width = 228,
            Height = 228,
            Stretch = Stretch.Uniform,
        };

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
            FontSize = 12,
            Opacity = 0.78,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };

        _urlBox = new TextBox
        {
            IsReadOnly = true,
            FontSize = 11.5,
            TextWrapping = TextWrapping.NoWrap,
        };

        _switchSourceButton = new Button { Content = L.T("切换下载源") };
        _switchSourceButton.Click += (_, _) => SwitchSource();

        _reprobeButton = new Button { Content = L.T("重新测速") };
        _reprobeButton.Click += (_, _) => StartProbe();

        _copyButton = new Button { Content = L.T("复制链接") };
        _copyButton.Click += async (_, _) => await CopyActiveUrlAsync();

        _openBrowserButton = new Button { Content = L.T("浏览器打开") };
        _openBrowserButton.Click += (_, _) => OpenActiveUrl();

        var qrActions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            ItemSpacing = 8,
            LineSpacing = 8,
        };
        qrActions.Children.Add(_switchSourceButton);
        qrActions.Children.Add(_reprobeButton);
        qrActions.Children.Add(_copyButton);
        qrActions.Children.Add(_openBrowserButton);

        _qrSection = new StackPanel
        {
            Spacing = 10,
            IsVisible = false,
            Margin = new Thickness(0, 6, 0, 0),
            Children =
            {
                qrCard,
                _sourceSummary,
                _urlBox,
                qrActions,
            },
        };

        _closeButton = new Button
        {
            Content = L.T("取消"),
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
                probeCard,
                _qrSection,
                _closeButton,
            },
        };

        Closed += (_, _) => Cleanup();
        Opened += (_, _) => StartProbe();
    }

    void StartProbe()
    {
        CancelProbe();
        _resolution = null;
        _activeSource = null;
        ClearQr();

        _qrSection.IsVisible = false;
        _progressBar.IsVisible = true;
        _progressBar.IsIndeterminate = true;
        _versionBadge.IsVisible = false;
        _closeButton.Content = L.T("取消");
        _headline.Text = L.T("正在测试腾讯 CNB 与 GitHub 下载速度，自动选择更快的扫码地址…");

        var cts = new CancellationTokenSource();
        _probeCts = cts;
        var progress = new Progress<CompanionDownloadProbeProgress>(UpdateProbeProgress);

        _ = RunProbeAsync(progress, cts);
    }

    async Task RunProbeAsync(IProgress<CompanionDownloadProbeProgress> progress, CancellationTokenSource cts)
    {
        try
        {
            var result = await _service.ResolveAsync(progress, probe: true, cts.Token);
            if (cts.IsCancellationRequested)
                return;

            Dispatcher.UIThread.Post(() => ApplyResolution(result));
        }
        catch (OperationCanceledException)
        {
            // Closed or restarted.
        }
        catch (Exception ex)
        {
            Log.Warn("update", "手机端下载测速失败", ex);
            if (cts.IsCancellationRequested)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                var fallback = new CompanionDownloadResolution(
                    _service.Sources[0],
                    _service.Sources,
                    _service.Sources.Select(s => new CompanionSourceProbeStatus(s.Name, "failed", false, 0, 0, false, ex.Message)).ToArray(),
                    Manifest: null,
                    AnyReachable: false);
                ApplyResolution(fallback);
            });
        }
    }

    void UpdateProbeProgress(CompanionDownloadProbeProgress p)
    {
        RenderProbeRows(p.Sources, selectedSourceName: null);
        if (p.CompletedSources > 0 && p.TotalSources > 0)
        {
            _progressBar.IsIndeterminate = false;
            _progressBar.Value = (double)p.CompletedSources / p.TotalSources;
            _headline.Text = L.F($"正在测试下载源速度（已完成 {p.CompletedSources}/{p.TotalSources}）…");
        }
        UpdateVersionBadge(p.Manifest);
    }

    void ApplyResolution(CompanionDownloadResolution result)
    {
        _resolution = result;
        _progressBar.IsVisible = false;
        _closeButton.Content = L.T("关闭");
        UpdateVersionBadge(result.Manifest);
        SelectSource(result.Recommended);
        _qrSection.IsVisible = true;
    }

    void SelectSource(UpdateSource source)
    {
        _activeSource = source;
        if (_resolution is not null)
            RenderProbeRows(_resolution.Probes, selectedSourceName: source.Name);

        var sourceLabel = L.T(CompanionDownloadResolver.SourceDisplayName(source.Name));
        var probe = _resolution?.Probes.FirstOrDefault(p => string.Equals(p.SourceName, source.Name, StringComparison.OrdinalIgnoreCase));

        if (_resolution is { AnyReachable: false })
        {
            _headline.Text = L.F($"两个下载源当前均测速失败，已默认展示 {sourceLabel} 二维码");
        }
        else if (probe is { Ok: true })
        {
            _headline.Text = L.F($"已选择更快的下载源：{sourceLabel}（{FormatSpeed(probe.BytesPerSecond)}）");
        }
        else
        {
            _headline.Text = L.F($"当前下载源：{sourceLabel}");
        }

        _sourceSummary.Text = L.T("请使用手机浏览器或扫码工具扫描二维码下载 Android 安装包（APK）");
        _urlBox.Text = source.PackageUrl;

        var other = _resolution?.Sources.FirstOrDefault(s => !string.Equals(s.Name, source.Name, StringComparison.OrdinalIgnoreCase));
        if (other is not null)
        {
            _switchSourceButton.IsVisible = true;
            _switchSourceButton.Content = L.F($"切换到 {L.T(CompanionDownloadResolver.SourceDisplayName(other.Name))}");
        }
        else
        {
            _switchSourceButton.IsVisible = false;
        }

        ClearQr();
        using var ms = new MemoryStream(CompanionDownloadResolver.EncodeQrPng(source.PackageUrl));
        _qrBitmap = new Bitmap(ms);
        _qrImage.Source = _qrBitmap;
    }

    void SwitchSource()
    {
        if (_resolution is null || _activeSource is null) return;
        var next = _resolution.Sources.FirstOrDefault(s => !string.Equals(s.Name, _activeSource.Name, StringComparison.OrdinalIgnoreCase));
        if (next is not null)
            SelectSource(next);
    }

    async Task CopyActiveUrlAsync()
    {
        if (_activeSource is null) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(_activeSource.PackageUrl);
        _copyButton.Content = L.T("已复制");
        DispatcherTimer.RunOnce(() => _copyButton.Content = L.T("复制链接"), TimeSpan.FromSeconds(1.5));
    }

    void OpenActiveUrl()
    {
        if (_activeSource is null) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_activeSource.PackageUrl) { UseShellExecute = true });
    }

    void UpdateVersionBadge(ReleaseManifest? manifest)
    {
        if (manifest is null) return;
        var sizeText = manifest.Size > 0 ? $" · {manifest.Size / (1024.0 * 1024.0):0.1} MB" : "";
        _versionBadge.Text = L.F($"Android 最新版本：{manifest.DisplayVersion}{sizeText}");
        _versionBadge.IsVisible = true;
    }

    void RenderProbeRows(IReadOnlyList<CompanionSourceProbeStatus> rows, string? selectedSourceName)
    {
        _probeRows.Children.Clear();
        foreach (var row in rows)
        {
            var isSelected = selectedSourceName is not null && string.Equals(row.SourceName, selectedSourceName, StringComparison.OrdinalIgnoreCase);
            var name = L.T(CompanionDownloadResolver.SourceDisplayName(row.SourceName));
            var statusText = row.State switch
            {
                "probing" => L.T("正在测速…"),
                "done" => FormatSpeed(row.BytesPerSecond),
                "failed" when row.TimedOut => L.T("连接超时"),
                "failed" when !string.IsNullOrWhiteSpace(row.Error) => L.F($"不可用（{row.Error}）"),
                _ => L.T("不可用"),
            };

            var line = new TextBlock
            {
                Text = isSelected ? $"● {name}：{statusText}（{L.T("当前")}）" : $"○ {name}：{statusText}",
                FontSize = 12.5,
                FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Normal,
                Opacity = isSelected || row.State == "probing" ? 1.0 : 0.72,
            };
            _probeRows.Children.Add(line);
        }
    }

    static string FormatSpeed(double bytesPerSecond) => bytesPerSecond >= 1024 * 1024
        ? $"{bytesPerSecond / (1024 * 1024):0.1} MB/s"
        : $"{bytesPerSecond / 1024:0} KB/s";

    void CancelProbe()
    {
        if (_probeCts is null) return;
        try { _probeCts.Cancel(); } catch { }
        _probeCts.Dispose();
        _probeCts = null;
    }

    void ClearQr()
    {
        _qrImage.Source = null;
        _qrBitmap?.Dispose();
        _qrBitmap = null;
    }

    void Cleanup()
    {
        CancelProbe();
        ClearQr();
    }
}
