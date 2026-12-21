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
/// Syncthing-style peer-to-peer mesh settings:
/// No sync groups or coordinator roles. Pairing with any device automatically authorizes
/// all devices in the mesh; each peer has an explicit local toggle to enable or disable syncing.
/// </summary>
internal static class GroupSyncSettings
{
    internal sealed class View
    {
        public required TextBlock StatusText { get; init; }
        public required Button SyncAllButton { get; init; }
        public required Control PairSubCard { get; init; }
        public required IReadOnlyList<Control> PeerCards { get; init; }
        public required TextBlock ErrorText { get; init; }
    }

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

    internal static View CreateView(SettingsContext context, Control lifetimeHost)
    {
        var service = context.App.GroupSync;
        var status = Note("");
        AutomationProperties.SetAutomationId(status, "mesh-sync-status");
        var error = ErrorNote("");

        void Refresh()
        {
            var state = service.Status();
            var totalPeers = state["peerCount"]?.GetValue<int>() ?? 0;
            var enabledPeers = state["syncEnabledPeerCount"]?.GetValue<int>() ?? 0;
            var registers = state["registers"]?.GetValue<long>() ?? 0;
            var err = S(state["lastError"]);
            status.Text =
                $"{L.T("网络设备")}: {totalPeers}（{L.T("已开启同步")} {enabledPeers}） · " +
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

        var syncAllBtn = PrimaryAction(L.T("立即同步已开启设备"), async () => await Run(async () => { await service.Synchronize(); }));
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
            new TextBlock { Text = L.T("粘贴对方生成的一次性配对邀请，自动加入同一对等同步网络。"), Classes = { "settings-card-desc" } },
            pairInputRow);

        var peerCards = new List<Control>();
        foreach (var peer in service.Peers().OfType<JsonObject>())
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

            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            header.Children.Add(new TextBlock
            {
                Text = $"{name} · {PeerEndpointsSummary(peer)}",
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            });
            header.Children.Add(Col(Badge(syncEnabled ? L.T("已开启同步") : L.T("已授权，未开启同步")), 1));

            var toggle = Toggle(L.T("启用与此设备同步"), syncEnabled, async enabled =>
            {
                await Run(() => Task.Run(() =>
                {
                    if (!enabled) context.App.WindowsReplicas.CancelForPeer(peerId);
                    service.SetPeerSyncEnabled(peerId, enabled);
                }));
            });
            AutomationProperties.SetAutomationId(toggle, "mesh-peer-toggle-" + peerId);

            Button? syncOne = null;
            if (syncEnabled)
            {
                syncOne = Action(L.T("立即同步此设备"), async () => await Run(async () => { await service.Synchronize(peerId); }));
                AutomationProperties.SetAutomationId(syncOne, "mesh-peer-sync-" + peerId);
            }
            var forgetBtn = DangerAction(L.T("移除连接"), async () => await Run(() => Task.Run(() =>
            {
                context.App.WindowsReplicas.CancelForPeer(peerId);
                service.Forget(peerId);
            })));
            AutomationProperties.SetAutomationId(forgetBtn, "mesh-peer-forget-" + peerId);

            peerCards.Add(SubCard(
                header,
                Note(sourceLabel),
                peerError.Length > 0 ? ErrorNote(peerError) : null,
                toggle,
                ActionRow(syncOne, forgetBtn)));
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
            ErrorText = error,
        };
    }
}
