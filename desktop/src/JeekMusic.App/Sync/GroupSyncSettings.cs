using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using JeekMusic.Infrastructure;
using JeekMusic.UI;
using System.Text.Json.Nodes;
using static JeekMusic.UI.SettingsWindow;

namespace JeekMusic.Sync;

/// <summary>
/// Syncthing-style peer-to-peer mesh settings:
/// No sync groups or coordinator roles. Pairing with any device automatically authorizes
/// all devices in the mesh; each peer has an explicit local toggle to enable or disable syncing.
/// </summary>
internal static class GroupSyncSettings
{
    static string S(JsonNode? node) => node?.GetValue<string>() ?? "";

    static string PeerEndpointsSummary(JsonObject peer)
    {
        var host = S(peer["host"]);
        var port = peer["port"]?.GetValue<int>() ?? 0;
        if (host.Length > 0 && port > 0) return $"{host}:{port}";
        if (peer["lanEndpoints"] is JsonArray lan && lan.OfType<JsonObject>().FirstOrDefault() is { } first)
            return $"{S(first["host"])}:{first["port"]}";
        if (peer["externalEndpoint"] is JsonObject ext)
            return $"{S(ext["host"])}:{ext["port"]}";
        return L.T("等待地址");
    }

    internal static void Build(StackPanel panel, SettingsContext context)
    {
        var service = context.App.GroupSync;
        panel.Children.Add(SubHeading(L.T("对等同步网络")));
        panel.Children.Add(Note(L.T("所有参与同步的设备默认共享同一套歌单、标签、歌词偏移、学习数据与曲库，采用对等网状直连，无需同步组。接入网络中任意一台设备即可自动获得全网其他设备的授权与连接能力，下方可选择开启与哪些设备的同步。")));
        var status = Note("");
        AutomationProperties.SetAutomationId(status, "mesh-sync-status");
        panel.Children.Add(status);
        var error = Note("");

        void Refresh()
        {
            var state = service.Status();
            var paused = state["paused"]?.GetValue<bool>() == true;
            var totalPeers = state["peerCount"]?.GetValue<int>() ?? 0;
            var enabledPeers = state["syncEnabledPeerCount"]?.GetValue<int>() ?? 0;
            var registers = state["registers"]?.GetValue<long>() ?? 0;
            var err = S(state["lastError"]);
            status.Text =
                $"{L.T("状态")}: {(paused ? L.T("已暂停") : L.T("已启用"))} · " +
                $"{L.T("网络设备")}: {totalPeers}（{L.T("已开启同步")} {enabledPeers}） · " +
                $"{L.T("同步数据项")}: {registers}" +
                (err.Length > 0 ? $" · {err}" : "");
        }

        async Task Run(Func<Task> operation)
        {
            try
            {
                await operation();
                error.Text = "";
                Refresh();
                context.Window.Build();
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or InvalidOperationException or System.Net.Sockets.SocketException)
            {
                error.Text = L.T("操作未完成") + ": " + (exception is JeekMusic.Core.Sync.GroupSyncException group ? group.Code : exception is LanPeerException peer ? peer.Code : exception.GetType().Name);
            }
        }

        var pausedNow = service.Paused;
        var syncAllBtn = Action(L.T("立即同步已开启设备"), async () => await Run(async () => { await service.Synchronize(); }));
        AutomationProperties.SetAutomationId(syncAllBtn, "mesh-sync-now");
        var pauseBtn = Action(pausedNow ? L.T("恢复网络同步") : L.T("暂停网络同步"), async () => await Run(() => Task.Run(() => service.Pause(!service.Paused))));
        AutomationProperties.SetAutomationId(pauseBtn, "mesh-sync-pause");
        panel.Children.Add(Row(syncAllBtn, pauseBtn));

        var invitation = new TextBox { PasswordChar = '●', PlaceholderText = L.T("粘贴另一台 PC 的一次性配对邀请"), MinWidth = 320 };
        AutomationProperties.SetAutomationId(invitation, "mesh-pair-invitation");
        var pairBtn = Action(L.T("配对并接入网络"), async () => await Run(async () => { await service.Pair(invitation.Text ?? ""); invitation.Text = ""; }));
        AutomationProperties.SetAutomationId(pairBtn, "mesh-pair-submit");
        panel.Children.Add(invitation);
        panel.Children.Add(pairBtn);

        var peerList = service.Peers().OfType<JsonObject>().ToArray();
        panel.Children.Add(SubHeading(L.T("已授权的网络设备")));
        if (peerList.Length == 0)
        {
            panel.Children.Add(Note(L.T("暂未接入其他设备。粘贴另一台 PC 的邀请码，或让手机/其他 PC 扫描下方本机二维码即可加入同一同步网络。")));
        }
        else
        {
            foreach (var peer in peerList)
            {
                var peerId = S(peer["peerId"]);
                var name = S(peer["name"]).Length > 0 ? S(peer["name"]) : peerId[..Math.Min(8, peerId.Length)];
                var source = S(peer["source"]);
                var introducer = S(peer["introducedBy"]);
                var syncEnabled = peer["syncEnabled"]?.GetValue<bool>() == true;
                var peerError = S(peer["lastError"]);
                var sourceLabel = source == "mesh"
                    ? (introducer.Length > 0 ? L.F($"经由 {introducer} 自动授权") : L.T("网络自动授权"))
                    : L.T("直接配对");

                var card = new Border
                {
                    Classes = { "settings-card" },
                    Padding = new Avalonia.Thickness(12, 8),
                    Margin = new Avalonia.Thickness(0, 2, 0, 4),
                };
                var cardBody = new StackPanel { Spacing = 4 };
                cardBody.Children.Add(new TextBlock { Text = $"{name} · {PeerEndpointsSummary(peer)}", FontWeight = Avalonia.Media.FontWeight.SemiBold });
                cardBody.Children.Add(Note($"{sourceLabel} · {(syncEnabled ? L.T("已开启同步") : L.T("已授权，未开启同步"))}" + (peerError.Length > 0 ? $" · {peerError}" : "")));

                var toggle = Toggle(L.T("启用与此设备同步"), syncEnabled, async enabled =>
                {
                    await Run(() => Task.Run(() =>
                    {
                        if (!enabled) context.App.WindowsReplicas.CancelForPeer(peerId);
                        service.SetPeerSyncEnabled(peerId, enabled);
                    }));
                });
                AutomationProperties.SetAutomationId(toggle, "mesh-peer-toggle-" + peerId);
                cardBody.Children.Add(toggle);

                var actions = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
                if (syncEnabled)
                {
                    var syncOne = Action(L.T("立即同步此设备"), async () => await Run(async () => { await service.Synchronize(peerId); }));
                    AutomationProperties.SetAutomationId(syncOne, "mesh-peer-sync-" + peerId);
                    actions.Children.Add(syncOne);
                }
                var forgetBtn = Action(L.T("移除连接"), async () => await Run(() => Task.Run(() =>
                {
                    context.App.WindowsReplicas.CancelForPeer(peerId);
                    service.Forget(peerId);
                })));
                AutomationProperties.SetAutomationId(forgetBtn, "mesh-peer-forget-" + peerId);
                actions.Children.Add(forgetBtn);
                cardBody.Children.Add(actions);

                card.Child = cardBody;
                panel.Children.Add(card);
            }
        }

        CollectionSyncSettings.Build(panel, context);
        panel.Children.Add(error);
        Refresh();
        void Updated() => Dispatcher.UIThread.Post(Refresh);
        service.Changed += Updated;
        panel.DetachedFromVisualTree += (_, _) => service.Changed -= Updated;
    }
}
