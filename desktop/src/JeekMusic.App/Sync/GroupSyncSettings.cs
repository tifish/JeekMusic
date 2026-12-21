using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using JeekMusic.Infrastructure;
using JeekMusic.UI;
using System.Text.Json.Nodes;
using static JeekMusic.UI.SettingsWindow;

namespace JeekMusic.Sync;

/// <summary>
/// Unified Mesh network overview, pairing input, and complete Mesh device list (self + Windows PCs + Android devices)
/// with same-name disambiguation, bound folder tags, permanent revocation, and bulk cleanup.
/// </summary>
internal static class GroupSyncSettings
{
    internal sealed class View
    {
        public required TextBlock StatusText { get; init; }
        public required Button SyncAllButton { get; init; }
        public required Control PairSubCard { get; init; }
        public required IReadOnlyList<Control> PeerCards { get; init; }
        public required Button? BulkCleanupButton { get; init; }
        public required TextBlock ErrorText { get; init; }
    }

    static string S(JsonNode? node) => node?.GetValue<string>() ?? "";
    static long N(JsonNode? node) => JeekMusic.Core.Sync.SyncMerge.Number(node);

    static string FormatLastActive(long updatedAtMs)
    {
        if (updatedAtMs <= 0) return L.T("未知");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var diffMs = Math.Max(0L, now - updatedAtMs);
        if (diffMs < 60_000) return L.T("刚刚");
        if (diffMs < 3_600_000) return L.F($"{diffMs / 60_000} 分钟前");
        if (diffMs < 86_400_000) return L.F($"{diffMs / 3_600_000} 小时前");
        return DateTimeOffset.FromUnixTimeMilliseconds(updatedAtMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    }

    static string PlatformLabel(string platform) => platform switch
    {
        "android" => "Android",
        _ => "Windows",
    };

    static async Task ShowBulkCleanupDialog(SettingsContext context, IReadOnlyList<JsonObject> nonSelfDevices, Func<Func<Task>, Task> run)
    {
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var checkBoxes = new List<(string DeviceId, bool HasFolders, CheckBox Box)>();
        var list = new StackPanel { Spacing = 6 };

        var confirmBtn = DangerAction(L.T("移除并吊销所选"), () => { });
        confirmBtn.IsEnabled = false;
        void UpdateConfirmText()
        {
            confirmBtn.Content = selected.Count > 0
                ? L.F($"移除并吊销所选 ({selected.Count})")
                : L.T("移除并吊销所选");
            confirmBtn.IsEnabled = selected.Count > 0;
        }

        foreach (var dev in nonSelfDevices)
        {
            var deviceId = S(dev["deviceId"]);
            var shortId = S(dev["shortId"]);
            var name = S(dev["name"]);
            var platform = PlatformLabel(S(dev["platform"]));
            var updatedAt = N(dev["updatedAt"]);
            var folders = dev["folders"] as JsonArray ?? new JsonArray();
            var folderCount = folders.Count;
            var meta = $"{platform} · ID {shortId} · {L.T("最近活跃")}: {FormatLastActive(updatedAt)} · {L.F($"{folderCount} 个目录")}";

            var box = new CheckBox
            {
                Content = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = name, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                        Note(meta),
                    },
                },
            };
            box.IsCheckedChanged += (_, _) =>
            {
                if (box.IsChecked == true) selected.Add(deviceId);
                else selected.Remove(deviceId);
                UpdateConfirmText();
            };
            checkBoxes.Add((deviceId, folderCount > 0, box));
            list.Children.Add(SubCard(box));
        }

        var selectAllBtn = Action(L.T("全选"), () =>
        {
            foreach (var (_, _, box) in checkBoxes) box.IsChecked = true;
        });
        var selectUnboundBtn = Action(L.T("仅选无目录设备"), () =>
        {
            foreach (var (_, hasFolders, box) in checkBoxes) box.IsChecked = !hasFolders;
        });
        var clearSelBtn = Action(L.T("清空选择"), () =>
        {
            foreach (var (_, _, box) in checkBoxes) box.IsChecked = false;
        });
        var cancelBtn = Action(L.T("取消"), () => { });

        var scroll = new ScrollViewer
        {
            MaxHeight = 360,
            Content = list,
        };

        var root = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Note(L.T("选中的设备将被彻底移除并写入 Mesh 吊销墓碑，同步传播至全网其他设备，防止被再次同步回来。本机和远端音乐文件均不会被删除。")),
                ActionRow(selectAllBtn, selectUnboundBtn, clearSelBtn),
                scroll,
                ActionRow(confirmBtn, cancelBtn),
            },
        };

        var dialog = new Window
        {
            Title = L.T("批量清理 Mesh 设备"),
            Width = 520,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Border { Padding = new Thickness(20), Child = root },
        };

        bool confirmed = false;
        confirmBtn.Click += (_, _) => { confirmed = selected.Count > 0; dialog.Close(); };
        cancelBtn.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(context.Window);

        if (confirmed && selected.Count > 0)
        {
            var ids = selected.ToArray();
            await run(() => Task.Run(() => context.App.GroupSync.RevokeDevices(ids)));
        }
    }

    internal static View CreateView(SettingsContext context, Control lifetimeHost)
    {
        var service = context.App.GroupSync;
        var status = Note("");
        AutomationProperties.SetAutomationId(status, "mesh-sync-status");
        var error = ErrorNote("");

        void Refresh()
        {
            var state = service.Status();
            var devices = service.MeshDevices();
            var folderCount = state["meshFolderCount"]?.GetValue<int>() ?? 0;
            var registers = state["registers"]?.GetValue<long>() ?? 0;
            var err = S(state["lastError"]);
            status.Text =
                $"{L.T("Mesh 设备")}: {devices.Count} · " +
                $"{L.T("同步目录")}: {folderCount} · " +
                $"{L.T("同步数据项")}: {registers}" +
                (err.Length > 0 ? $" · {err}" : "");
        }

        async Task Run(Func<Task> operation)
        {
            try
            {
                await operation();
                SetFeedback(error, "");
                Refresh();
                context.Window.Build();
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or InvalidOperationException or System.Net.Sockets.SocketException)
            {
                SetFeedback(error, L.T("操作未完成") + ": " + (exception is JeekMusic.Core.Sync.GroupSyncException group ? group.Code : exception is LanPeerException peer ? peer.Code : exception.GetType().Name));
            }
        }

        var syncAllBtn = PrimaryAction(L.T("立即同步"), async () => await Run(async () =>
        {
            await service.Synchronize();
            context.App.WindowsReplicas.ReconcileAutoBindings();
        }));
        AutomationProperties.SetAutomationId(syncAllBtn, "mesh-sync-now");

        var invitation = new TextBox
        {
            PasswordChar = '●',
            PlaceholderText = L.T("粘贴另一台 PC 的一次性配对邀请"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(invitation, "mesh-pair-invitation");
        var pairBtn = Action(L.T("配对并接入网络"), async () => await Run(async () => { await service.Pair(invitation.Text ?? ""); invitation.Text = ""; }));
        AutomationProperties.SetAutomationId(pairBtn, "mesh-pair-submit");

        var pairInputRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        pairInputRow.Children.Add(invitation);
        pairInputRow.Children.Add(Col(pairBtn, 1));
        var pairSubCard = SubCard(
            new TextBlock { Text = L.T("接入另一台 PC"), FontWeight = FontWeight.SemiBold },
            new TextBlock { Text = L.T("粘贴对方生成的一次性配对邀请，自动加入同一对等同步网络，全网设备与同步目录列表自动共享。"), Classes = { "settings-card-desc" } },
            pairInputRow);

        var allDevices = service.MeshDevices().OfType<JsonObject>().ToArray();
        var nonSelfDevices = allDevices.Where(d => d["isSelf"]?.GetValue<bool>() != true).ToArray();
        var peerCards = new List<Control>();

        foreach (var dev in allDevices)
        {
            var deviceId = S(dev["deviceId"]);
            var shortId = S(dev["shortId"]);
            var name = S(dev["name"]).Length > 0 ? S(dev["name"]) : shortId;
            var platform = S(dev["platform"]);
            var isSelf = dev["isSelf"]?.GetValue<bool>() == true;
            var isDuplicate = dev["isDuplicateName"]?.GetValue<bool>() == true;
            var peerId = S(dev["peerId"]);
            var source = S(dev["source"]);
            var introducer = S(dev["introducedBy"]);
            var endpoint = S(dev["endpoint"]);
            var updatedAt = N(dev["updatedAt"]);
            var peerError = S(dev["lastError"]);
            var folders = dev["folders"] as JsonArray ?? new JsonArray();

            var titlePanel = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 4 };
            titlePanel.Children.Add(new TextBlock
            {
                Text = name,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            titlePanel.Children.Add(Badge(PlatformLabel(platform)));
            if (isSelf) titlePanel.Children.Add(Badge(L.T("本机")));
            if (isDuplicate) titlePanel.Children.Add(Badge($"ID {shortId}"));

            var statusBadgeText = isSelf
                ? L.T("在线")
                : peerId.Length > 0
                    ? (peerError.Length > 0 ? L.T("连接异常") : L.T("已接入"))
                    : L.T("Mesh 成员");

            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            header.Children.Add(titlePanel);
            header.Children.Add(Col(Badge(statusBadgeText), 1));

            var metaParts = new List<string> { $"ID {shortId}" };
            if (endpoint.Length > 0) metaParts.Add(endpoint);
            if (!isSelf)
            {
                var sourceLabel = source == "mesh"
                    ? (introducer.Length > 0 ? L.F($"经由 {introducer} 自动授权") : L.T("网络自动授权"))
                    : L.T("直接配对");
                metaParts.Add(sourceLabel);
                metaParts.Add($"{L.T("最近活跃")}: {FormatLastActive(updatedAt)}");
            }

            Control folderRow;
            if (folders.Count > 0)
            {
                var chips = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 4 };
                chips.Children.Add(new TextBlock
                {
                    Text = L.T("同步目录") + ":",
                    FontSize = 12,
                    Opacity = 0.72,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                foreach (var f in folders.OfType<JsonObject>())
                {
                    var fname = S(f["name"]);
                    var avail = f["available"]?.GetValue<bool>() ?? true;
                    chips.Children.Add(Badge(avail ? fname : $"{fname} ({L.T("离线")})"));
                }
                folderRow = chips;
            }
            else
            {
                folderRow = Note(L.T("尚未绑定同步目录"));
            }

            Control? actions = null;
            if (!isSelf)
            {
                Button? syncOne = null;
                if (peerId.Length > 0)
                {
                    syncOne = Action(L.T("立即同步此设备"), async () => await Run(async () => { await service.Synchronize(peerId); }));
                    AutomationProperties.SetAutomationId(syncOne, "mesh-peer-sync-" + peerId);
                }
                var revokeBtn = DangerAction(L.T("移除并吊销"), async () =>
                {
                    var msg = L.F($"确定要移除并吊销「{name}」（ID {shortId}）？将写入 Mesh 吊销记录并同步至全网设备，防止该设备再次被同步回来。不会删除任何本地音乐文件。");
                    if (!await Dialogs.Confirm(context.Window, L.T("移除并吊销设备"), msg, L.T("移除并吊销"), danger: true)) return;
                    await Run(() => Task.Run(() => service.RevokeDevice(deviceId)));
                });
                AutomationProperties.SetAutomationId(revokeBtn, "mesh-device-revoke-" + deviceId);
                actions = ActionRow(syncOne, revokeBtn);
            }

            peerCards.Add(SubCard(
                header,
                Note(string.Join(" · ", metaParts)),
                folderRow,
                peerError.Length > 0 ? ErrorNote(peerError) : null,
                actions));
        }

        Button? bulkCleanupBtn = null;
        if (nonSelfDevices.Length >= 2)
        {
            bulkCleanupBtn = Action(L.F($"批量清理设备 ({nonSelfDevices.Length})…"), async () =>
                await ShowBulkCleanupDialog(context, nonSelfDevices, Run));
            AutomationProperties.SetAutomationId(bulkCleanupBtn, "mesh-devices-bulk-cleanup");
        }

        Refresh();
        void Updated() => Dispatcher.UIThread.Post(Refresh);
        service.Changed += Updated;
        lifetimeHost.DetachedFromVisualTree += (_, _) => service.Changed -= Updated;

        return new View
        {
            StatusText = status,
            SyncAllButton = syncAllBtn,
            PairSubCard = pairSubCard,
            PeerCards = peerCards,
            BulkCleanupButton = bulkCleanupBtn,
            ErrorText = error,
        };
    }
}
