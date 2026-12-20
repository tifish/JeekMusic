using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using JeekMusic.Infrastructure;
using JeekMusic.Sync;
using JeekTools.Sync;

namespace JeekMusic.UI;

/// <summary>
/// Prompts the desktop user to confirm an incoming LAN pairing request by choosing the 2-digit
/// number shown on the requesting phone out of 3 distinct choices.
/// </summary>
public sealed class LanPairingRequestWindow : Window
{
    readonly LanSyncService _lanSync;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    readonly TextBlock _expiryText;
    readonly TextBlock _statusText;
    readonly Button[] _choiceButtons = new Button[3];
    readonly Button _rejectButton;
    readonly Button _closeButton;
    bool _decided;

    public LanPairingSessionSnapshot Session { get; }

    public LanPairingRequestWindow(LanSyncService lanSync, LanPairingSessionSnapshot session)
    {
        _lanSync = lanSync;
        Session = session;

        Title = L.T("局域网设备连接请求");
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;

        var title = new TextBlock
        {
            Text = L.T("是否允许此设备连接？"),
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
        };
        var deviceText = new TextBlock
        {
            Text = session.DeviceName,
            FontSize = 15,
            FontWeight = FontWeight.Medium,
        };
        var addrText = new TextBlock
        {
            Text = string.Format(L.T("来源地址：{0}"), session.RemoteAddress),
            Opacity = 0.72,
            FontSize = 12,
        };
        var hintText = new TextBlock
        {
            Text = L.T("请点击与手机上显示的 2 位数字相同的选项："),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        };
        _expiryText = new TextBlock
        {
            Opacity = 0.72,
            FontSize = 12,
        };
        _statusText = new TextBlock
        {
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.IndianRed,
        };

        var choicesGrid = new UniformGrid { Columns = 3, Margin = new Thickness(0, 8, 0, 4) };
        for (var i = 0; i < 3; i++)
        {
            var code = i < session.Choices.Count ? session.Choices[i] : "";
            var btn = new Button
            {
                Content = code,
                Tag = code,
                IsEnabled = !string.IsNullOrEmpty(code),
                FontSize = 24,
                FontWeight = FontWeight.Bold,
                Height = 56,
                Margin = new Thickness(4, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            btn.Click += (_, _) =>
            {
                if (btn.Tag is string selected)
                    SelectChoice(selected);
            };
            _choiceButtons[i] = btn;
            choicesGrid.Children.Add(btn);
        }

        _rejectButton = new Button
        {
            Content = L.T("拒绝"),
            MinWidth = 88,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        _rejectButton.Click += (_, _) => RejectRequest();

        _closeButton = new Button
        {
            Content = L.T("关闭"),
            MinWidth = 88,
            IsVisible = false,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        _closeButton.Click += (_, _) => Close();

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { _rejectButton, _closeButton },
        };

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 8,
            Children = { title, deviceText, addrText, hintText, choicesGrid, _expiryText, _statusText, footer },
        };

        UpdateExpiryText();
        _timer.Tick += (_, _) => OnTimerTick();
        _lanSync.LanPairing.SessionUpdated += OnSessionUpdated;
        Opened += (_, _) => _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            _lanSync.LanPairing.SessionUpdated -= OnSessionUpdated;
            if (!_decided)
            {
                _decided = true;
                _lanSync.LanPairing.Reject(Session.SessionId);
            }
        };
    }

    public LanPairDecisionResult<string> SelectChoice(string code)
    {
        if (_decided)
            return new LanPairDecisionResult<string>(false, LanPairingManager<string, System.Text.Json.Nodes.JsonObject>.StatusExpired, "already_decided");

        var result = _lanSync.LanPairing.SelectChoice(Session.SessionId, code);
        _decided = true;
        _timer.Stop();

        if (result.Approved)
        {
            Close();
            return result;
        }

        DisableChoices();
        _statusText.Text = result.Reason == LanPairingManager<string, System.Text.Json.Nodes.JsonObject>.ReasonWrongCode
            ? L.T("数字不匹配，本次连接请求已自动拒绝。请在手机端重新发起。")
            : result.Status == LanPairingManager<string, System.Text.Json.Nodes.JsonObject>.StatusExpired
                ? L.T("连接请求已超时失效。")
                : L.T("对方已取消连接请求。");
        _statusText.IsVisible = true;
        _rejectButton.IsVisible = false;
        _closeButton.IsVisible = true;
        return result;
    }

    public void RejectRequest()
    {
        if (!_decided)
        {
            _decided = true;
            _timer.Stop();
            _lanSync.LanPairing.Reject(Session.SessionId);
        }
        Close();
    }

    void OnTimerTick()
    {
        if (_decided) { _timer.Stop(); return; }
        if (Session.ExpiresAt - DateTimeOffset.UtcNow <= TimeSpan.Zero)
        {
            _decided = true;
            _timer.Stop();
            DisableChoices();
            _expiryText.Text = L.T("已过期");
            _statusText.Text = L.T("连接请求已超时失效。");
            _statusText.IsVisible = true;
            _rejectButton.IsVisible = false;
            _closeButton.IsVisible = true;
            return;
        }
        UpdateExpiryText();
    }

    void UpdateExpiryText()
    {
        var seconds = Math.Max(0, (int)Math.Ceiling((Session.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds));
        _expiryText.Text = string.Format(L.T("剩余 {0} 秒"), seconds);
    }

    void OnSessionUpdated(LanPairingSessionSnapshot updated)
    {
        if (!string.Equals(updated.SessionId, Session.SessionId, StringComparison.Ordinal))
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_decided) return;
            if (updated.Status == LanPairingManager<string, System.Text.Json.Nodes.JsonObject>.StatusCancelled)
            {
                _decided = true;
                _timer.Stop();
                Close();
            }
            else if (updated.Status == LanPairingManager<string, System.Text.Json.Nodes.JsonObject>.StatusExpired)
            {
                _decided = true;
                _timer.Stop();
                DisableChoices();
                _expiryText.Text = L.T("已过期");
                _statusText.Text = L.T("连接请求已超时失效。");
                _statusText.IsVisible = true;
                _rejectButton.IsVisible = false;
                _closeButton.IsVisible = true;
            }
        });
    }

    void DisableChoices()
    {
        foreach (var b in _choiceButtons)
            b.IsEnabled = false;
    }
}
