using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using JeekMusic.Infrastructure;
using JeekMusic.UI;
using System.Text.Json.Nodes;
using static JeekMusic.UI.SettingsWindow;

namespace JeekMusic.Sync;

internal static class LanSyncSettings
{
    internal sealed class View
    {
        public required Control ServiceStatusHeader { get; init; }
        public required CheckBox EnabledSwitch { get; init; }
        public required TextBlock ServiceProblemText { get; init; }
        public required Control PairingSubCard { get; init; }
        public required IReadOnlyList<Control> LegacyDeviceCards { get; init; }
        public required Control SharedFoldersContent { get; init; }
        public required Control ExternalAddressExpander { get; init; }
        public required Control NetworkDiagnosticsExpander { get; init; }
        public required Control FileBackupsExpander { get; init; }
    }

    internal static View CreateView(SettingsContext c, Control lifetimeHost)
    {
        var service = c.App.LanSync;
        var serviceBadgeText = new TextBlock { FontSize = 11.5, FontWeight = FontWeight.Medium };
        var serviceBadge = new Border { Classes = { "settings-badge" }, Child = serviceBadgeText };
        var activity = Note("");
        var problem = ErrorNote(service.Problem);
        var firewall = Note("");
        var sharing = new TextBlock { FontWeight = FontWeight.Medium };
        var guidance = Note("");
        var folders = new StackPanel { Spacing = 4 };
        var foldersCard = SubCard(folders);
        foldersCard.IsVisible = false;
        var addFolders = Action(L.T("前往曲库添加音乐文件夹"), () => c.Window.Select(L.T("曲库")));
        CheckBox? enabledSwitch = null;
        Button? inviteButton = null;
        bool refreshing = false;
        var detached = false;

        void Refresh()
        {
            if (detached) return;
            var status = service.Diagnostics();
            serviceBadgeText.Text = service.Port != 0
                ? L.F($"运行中 · 端口 {service.Port}")
                : service.Starting ? L.T("正在启动") : L.T("已停止");
            var lastOp = status["lastOperation"]?.GetValue<string>()?.Trim() ?? "";
            var activityParts = new List<string> { L.T("已传输") + " " + status["bytesServed"] + " bytes" };
            if (lastOp.Length > 0) activityParts.Add(lastOp);
            activityParts.Add(status["devices"]!.AsArray().Count + " " + L.T("已配对设备"));
            activity.Text = string.Join(" · ", activityParts);
            SetFeedback(problem, service.Problem);
            var fw = status["firewall"]!;
            firewall.Text = L.T("Windows 防火墙") + ": " + L.T(fw["state"]?.GetValue<string>() switch
            {
                "configured" => "已配置当前程序的精确 TCP 入站规则；外网可达性尚未验证。",
                "not_checked" or "not_required" => "服务关闭或仅回环监听，无需入站放行。",
                "pending" or "configuring" => "正在配置；Windows 可能请求管理员确认。",
                "uac_cancelled" => "管理员确认已取消，点击修复后重试。",
                "policy_blocked" => "组织策略禁止本地入站规则，请联系管理员。",
                _ => "防火墙未就绪。点击修复；若仍失败，请检查管理员权限、系统策略或第三方防火墙。"
            });
            sharing.Text = L.T("已共享音乐文件夹") + ": " + status["sharedFolderCount"]!.GetValue<int>();
            guidance.Text = service.Port == 0
                ? L.T("局域网服务已关闭。开启后会自动共享所有已添加的音乐文件夹。")
                : status["libraryFolderCount"]!.GetValue<int>() == 0
                    ? L.T("尚未添加音乐文件夹。请前往曲库添加，其他设备刷新共享文件夹即可看到，无需重新配对。")
                    : L.T("已添加的音乐文件夹会自动共享，新增文件夹也会自动纳入。网络中已开启同步的设备均可直接浏览和同步。");
            folders.Children.Clear();
            foreach (var folder in c.App.Db.Folders())
            {
                var available = folder.Available && Directory.Exists(folder.Root);
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                row.Children.Add(new TextBlock
                {
                    Text = folder.DisplayName + " — " + folder.Root,
                    FontSize = 12.5,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                if (!available) row.Children.Add(Col(Badge(L.T("离线")), 1));
                folders.Children.Add(row);
            }
            foldersCard.IsVisible = folders.Children.Count > 0;
            addFolders.IsVisible = status["libraryFolderCount"]!.GetValue<int>() == 0;
            if (inviteButton is not null) inviteButton.IsEnabled = service.Port != 0;
            refreshing = true;
            try { if (enabledSwitch is not null) enabledSwitch.IsChecked = service.Port != 0 || service.Starting; }
            finally { refreshing = false; }
        }

        void OnRefreshEvent() => Dispatcher.UIThread.Post(Refresh);
        service.Changed += OnRefreshEvent;
        c.App.Library.SnapshotChanged += OnRefreshEvent;

        enabledSwitch = Toggle(L.T("启用局域网服务"), service.Port != 0 || service.Starting, async enabled =>
        {
            if (refreshing) return;
            try { if (enabled) await service.StartAsync(); else service.Stop(); c.Window.Build(); }
            catch (Exception) { Refresh(); SetFeedback(problem, L.T("无法监听端口。请检查端口占用及网络权限；防火墙结果单独显示。")); }
        });

        var diagnostics = service.Diagnostics();

        // ── 高级：外网连接地址 ──
        var externalAddress = new TextBox
        {
            Text = service.ExternalAddress,
            PlaceholderText = "tls://music.example.com:39843",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(externalAddress, "LanExternalAddress");
        var externalFeedback = Note("");
        externalFeedback.IsVisible = false;
        var externalContent = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Note(L.T("填写域名:外网端口或 https://域名:外网端口。路由器需将该 TCP 端口转发到本机监听端口；使用 TLS TCP 透传，不支持网页路径或 HTTP 反向代理。保存后生成的二维码优先使用外网地址，留空恢复局域网连接。")),
                FieldStack(L.T("外网连接地址"), externalAddress),
                ActionRow(Action(L.T("保存外网地址"), () =>
                {
                    try
                    {
                        service.SetExternalAddress(externalAddress.Text ?? "");
                        externalAddress.Text = service.ExternalAddress;
                        SetFeedback(externalFeedback, L.T("外网地址已保存；请重新生成配对二维码。外网可达性尚未验证。"));
                    }
                    catch (ArgumentException)
                    {
                        SetFeedback(externalFeedback, L.T("请输入有效域名或 IPv4 和外网端口，不含路径、账号或查询参数；留空可清除。"));
                    }
                })),
                externalFeedback,
            },
        };
        var externalSummary = service.ExternalAddress.Length > 0
            ? service.ExternalAddress
            : L.T("未配置（默认使用局域网连接）");
        var externalExpander = CollapsibleCard(L.T("外网连接地址"), externalSummary, externalContent);

        // ── 高级：网络监听、防火墙与安全诊断 ──
        var bind = new TextBox { Text = diagnostics["bindAddress"]!.GetValue<string>(), PlaceholderText = "IPv4 bind", Width = 220 };
        var listenPort = new TextBox { Text = diagnostics["configuredPort"]!.ToString(), PlaceholderText = "TCP port", Width = 220 };
        var listenFeedback = ErrorNote("");
        var securitySummary = L.T("安全预算") + $": TLS/auth {LanSyncService.HandshakeTimeoutSeconds}s · {LanAdmission.MaxConnections} connections / {LanAdmission.MaxUnauthenticated} unauthenticated / {LanAdmission.MaxAuthenticated} authenticated · {diagnostics["authenticationFailures"]} auth failures · {diagnostics["connectionRejected"]} rejected · {diagnostics["rateLimited"]} limited";
        var networkContent = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                SubCard(
                    firewall,
                    ActionRow(Action(L.T("修复 Windows 防火墙"), async () => { await service.RepairFirewall(); Refresh(); }))),
                Divider(),
                Note(L.T("高级监听配置（先停服务；IPv4，新安装默认开启并监听 0.0.0.0:39843，可随时手动关闭）")),
                FieldRow(L.T("监听 IPv4 地址"), bind),
                FieldRow(L.T("监听 TCP 端口"), listenPort),
                Note(L.T("绑定 0.0.0.0 允许局域网手机扫码下载和同步；如仅本机调试可停服后改为 127.0.0.1。")),
                ActionRow(Action(L.T("保存监听配置"), () =>
                {
                    try
                    {
                        if (!int.TryParse(listenPort.Text, out var port)) throw new ArgumentException();
                        service.Configure(bind.Text?.Trim() ?? "", port);
                        c.Window.Build();
                    }
                    catch (Exception e) when (e is ArgumentException or InvalidOperationException)
                    {
                        SetFeedback(listenFeedback, L.T("先停止服务，再填写有效 IPv4 和 1–65535 端口。"));
                    }
                })),
                listenFeedback,
                Divider(),
                SubCard(
                    Note(L.T("连接采用 TLS TCP 透传。自动维护当前程序路径、实际 TCP 端口及绑定地址的 Windows 入站规则（所有网络配置文件、任意来源）；回环监听无需放行。不会修改路由、公网映射或 UPnP。")),
                    Note(securitySummary)),
            },
        };
        var networkExpander = CollapsibleCard(
            L.T("网络监听、防火墙与安全诊断"),
            $"{diagnostics["bindAddress"]}:{diagnostics["configuredPort"]}",
            networkContent);

        // ── 高级：文件恢复备份 ──
        var backupPanel = new StackPanel { Spacing = 6, IsVisible = false };
        int backupOffset = 0;
        var backupStatus = Note("");
        backupStatus.IsVisible = false;
        var backupsContent = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Note(L.T("文件恢复备份最多 32 GiB；达到预算时延期，不自动删除。恢复/清除前先停服务；恢复不改同步基线。")),
                ActionRow(Action(L.T("查看 / 下一页文件恢复备份"), async () =>
                {
                    try
                    {
                        var result = await Task.Run(() => service.FileBackups("list", offset: backupOffset));
                        backupPanel.Children.Clear();
                        backupPanel.IsVisible = true;
                        foreach (var row in result["backups"]!.AsArray().OfType<JsonObject>())
                        {
                            var receipt = row["receipt"]!.GetValue<string>();
                            var restoreBtn = Action(L.T("恢复原文件"), async () =>
                            {
                                if (!await Dialogs.Confirm(c.Window, L.T("恢复原文件"), L.T("只处理此已核验回执；其他文件保留。当前文件有后续修改时拒绝恢复。"), danger: false)) return;
                                try { await Task.Run(() => service.FileBackups("restore", receipt)); SetFeedback(backupStatus, L.T("已完成；刷新列表查看。")); }
                                catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException) { SetFeedback(backupStatus, L.T("未处理：请停服务，并确认文件未改变且备份已确认。") + " " + e.GetType().Name); }
                            });
                            var purgeBtn = DangerAction(L.T("删除此备份"), async () =>
                            {
                                if (!await Dialogs.Confirm(c.Window, L.T("删除此备份"), L.T("只处理此已核验回执；其他文件保留。当前文件有后续修改时拒绝恢复。"), danger: true)) return;
                                try { await Task.Run(() => service.FileBackups("purge", receipt)); SetFeedback(backupStatus, L.T("已完成；刷新列表查看。")); }
                                catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException) { SetFeedback(backupStatus, L.T("未处理：请停服务，并确认文件未改变且备份已确认。") + " " + e.GetType().Name); }
                            });
                            backupPanel.Children.Add(SubCard(
                                Note(row["path"] + " · " + row["bytes"] + " bytes · " + row["state"]),
                                ActionRow(restoreBtn, purgeBtn)));
                        }
                        if (backupPanel.Children.Count == 0) backupPanel.Children.Add(Note(L.T("本页没有备份")));
                        backupOffset = result["hasMore"]!.GetValue<bool>() ? result["next"]!.GetValue<int>() : 0;
                        SetFeedback(backupStatus, L.T("恢复备份保留字节") + ": " + result["retainedBytes"]);
                    }
                    catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException)
                    {
                        SetFeedback(backupStatus, L.T("文件任务忙或存储不可用，请稍后重试。"));
                    }
                })),
                backupStatus,
                backupPanel,
            },
        };
        var backupsExpander = CollapsibleCard(
            L.T("文件恢复备份"),
            L.T("同步覆盖或删除文件时保留的恢复备份（上限 32 GiB）"),
            backupsContent);

        // ── 配对：生成本机二维码 ──
        var addresses = diagnostics["addresses"]!.AsArray().Select(n => n!.GetValue<string>()).Distinct().ToArray();
        var host = new TextBox { Text = addresses.FirstOrDefault() ?? "", PlaceholderText = L.T("PC 局域网 IP 地址"), Width = 220 };
        Control? nicRow = null;
        if (addresses.Length > 0)
        {
            var choices = new ComboBox { ItemsSource = addresses, SelectedIndex = 0, Width = 220 };
            choices.SelectionChanged += (_, _) => host.Text = choices.SelectedItem as string;
            nicRow = FieldRow(L.T("选择本机网卡地址"), choices, L.T("选择手机可达的 PC 地址（多网卡请核对），也可在下方手动输入。"));
        }
        var configuredPortText = diagnostics["configuredPort"]?.ToString() ?? "";
        var externalPort = new TextBox
        {
            Text = service.Port != 0 ? service.Port.ToString() : configuredPortText,
            PlaceholderText = L.T("手机可达的 TCP 端口"),
            Width = 220,
        };
        var invitation = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, PlaceholderText = L.T("一次性配对邀请"), MinHeight = 60, HorizontalAlignment = HorizontalAlignment.Stretch };
        var qr = new Image { Width = 220, Height = 220 };
        var qrFrame = new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = qr,
            IsVisible = false,
        };
        var lifetime = Note("");
        lifetime.IsVisible = false;
        var inviteError = ErrorNote("");
        var inviteResultPanel = new StackPanel { Spacing = 8, IsVisible = false, Children = { qrFrame, lifetime, invitation } };

        bool generating = false;
        string? current = null;
        Bitmap? bitmap = null;
        void ClearInvitation()
        {
            current = null;
            invitation.Text = "";
            qr.Source = null;
            qrFrame.IsVisible = false;
            inviteResultPanel.IsVisible = false;
            bitmap?.Dispose();
            bitmap = null;
        }
        void CheckInvitation()
        {
            if (current is not null && !service.IsInvitationCurrent(current))
            {
                ClearInvitation();
                SetFeedback(lifetime, L.T("邀请已使用、过期或被替换。需要时重新生成。"));
                inviteResultPanel.IsVisible = true;
            }
        }
        var generate = PrimaryAction(L.T("生成 / 刷新配对二维码"), async () =>
        {
            if (generating) return;
            generating = true;
            ClearInvitation();
            SetFeedback(lifetime, "");
            SetFeedback(inviteError, "");
            try
            {
                if (LanPairingQr.NormalizeExternalAddress(externalAddress.Text ?? "") != service.ExternalAddress)
                    throw new ArgumentException("Save external address first");
                var endpoint = service.ExternalAddress.Length > 0 ? LanPairingQr.ParseExternalAddress(service.ExternalAddress) : ((string Host, int Port)?)null;
                var address = endpoint?.Host ?? host.Text?.Trim() ?? "";
                await LanPairingQr.ValidatePhoneHost(address);
                if (detached) return;
                if (!int.TryParse(externalPort.Text, out var reachablePort) && endpoint is null) throw new ArgumentException();
                reachablePort = endpoint?.Port ?? reachablePort;
                current = service.Invite(address, reachablePort);
                bitmap = new Bitmap(new MemoryStream(LanPairingQr.Encode(current)));
                invitation.Text = current;
                qr.Source = bitmap;
                qrFrame.IsVisible = true;
                SetFeedback(lifetime, L.T("用手机扫码，或复制下方邀请手动配对。刷新会使旧邀请失效。"));
                inviteResultPanel.IsVisible = true;
            }
            catch (Exception)
            {
                ClearInvitation();
                SetFeedback(inviteError, L.T("请先保存外网地址，再生成二维码；留空使用下方局域网地址。检查域名、端口、服务和网络，不能使用回环、广播或未指定地址。"));
            }
            finally { generating = false; }
        });
        inviteButton = generate;
        generate.IsEnabled = service.Port != 0;

        var pairingSubCard = SubCard(
            new TextBlock { Text = L.T("生成本机配对二维码"), FontWeight = FontWeight.SemiBold },
            new TextBlock { Text = L.T("手机扫码配对，或手动输入邀请。使用手机可达的 IPv4 或域名，可填写公网映射端口。邀请 5 分钟有效且只能使用一次；请勿截图或公开。"), Classes = { "settings-card-desc" } },
            service.ExternalAddress.Length > 0 ? Note(L.F($"当前将优先使用已保存的外网连接地址：{service.ExternalAddress}")) : null,
            new StackPanel
            {
                Spacing = 10,
                Margin = new Thickness(0, 4, 0, 2),
                Children =
                {
                    nicRow ?? new Border { IsVisible = false },
                    FieldRow(L.T("PC 局域网 IP 地址"), host),
                    FieldRow(L.T("手机可达的 TCP 端口"), externalPort),
                },
            },
            ActionRow(generate),
            inviteError,
            inviteResultPanel);

        void OnCheckInvitationEvent() => Dispatcher.UIThread.Post(() => { if (!detached) CheckInvitation(); });
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => CheckInvitation();
        service.Changed += OnCheckInvitationEvent;
        lifetimeHost.AttachedToVisualTree += (_, _) => { detached = false; timer.Start(); };
        lifetimeHost.DetachedFromVisualTree += (_, _) =>
        {
            detached = true;
            timer.Stop();
            service.Changed -= OnRefreshEvent;
            c.App.Library.SnapshotChanged -= OnRefreshEvent;
            service.Changed -= OnCheckInvitationEvent;
            ClearInvitation();
        };

        // ── 已配对局域网设备（凭证列表） ──
        var legacyDeviceCards = new List<Control>();
        foreach (var device in diagnostics["devices"]!.AsArray())
        {
            var id = device!["id"]!.GetValue<string>();
            var devName = device["name"]!.GetValue<string>();
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            header.Children.Add(new TextBlock
            {
                Text = devName + " · " + id[..Math.Min(8, id.Length)],
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            header.Children.Add(Col(DangerAction(L.T("撤销设备") + " — " + devName, () => { service.Revoke(id); c.Window.Build(); }), 1));
            legacyDeviceCards.Add(SubCard(
                header,
                Note(L.T("同步凭证长期有效，直到手动撤销或重新配对。"))));
        }

        // ── 共享音乐文件夹内容 ──
        var sharedFoldersContent = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                sharing,
                guidance,
                foldersCard,
                ActionRow(addFolders),
                Note(L.T("手机同步时完整核验所选内容，可检测大小和修改时间均未变化的文件。首次核验大目录可能较慢；连接失败时检查服务、网络及防火墙状态。")),
            },
        };

        // ── 总览状态头 ──
        var statusTop = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        statusTop.Children.Add(new TextBlock { Text = L.T("局域网音乐同步"), FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        statusTop.Children.Add(Col(serviceBadge, 1));
        var serviceStatusHeader = new StackPanel { Spacing = 4, Children = { statusTop, activity } };

        Refresh();

        return new View
        {
            ServiceStatusHeader = serviceStatusHeader,
            EnabledSwitch = enabledSwitch,
            ServiceProblemText = problem,
            PairingSubCard = pairingSubCard,
            LegacyDeviceCards = legacyDeviceCards,
            SharedFoldersContent = sharedFoldersContent,
            ExternalAddressExpander = externalExpander,
            NetworkDiagnosticsExpander = networkExpander,
            FileBackupsExpander = backupsExpander,
        };
    }
}
