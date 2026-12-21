using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using JeekMusic.Infrastructure;
using JeekMusic.UI;
using static JeekMusic.UI.SettingsWindow;

namespace JeekMusic.Sync;

/// <summary>
/// Peer-to-peer music folder binding UI:
/// Any PC can bind its local library folders to any sync-enabled peer's shared library folders.
/// </summary>
internal static class CollectionSyncSettings
{
    static string S(JsonNode? node) => node?.GetValue<string>() ?? "";
    static string Phase(string? value) => L.T(value switch
    {
        "idle" => "已同步",
        "scanning" => "正在检查文件",
        "reconciling" => "正在同步文件",
        "paused" => "已暂停",
        "cancelled" => "已取消",
        "binding" => "正在绑定",
        "waiting" => "等待重试",
        _ => "等待同步"
    });
    static string Problem(string? value) => value switch
    {
        null or "" => "",
        "unconfirmed_files" => L.T("有文件等待确认或处理冲突"),
        "local_directory_identity_changed" => L.T("目录已被替换，已停止写入。请恢复原目录或重新绑定。"),
        "local_directory_unavailable" => L.T("本机目录不可用，稍后重试。"),
        "peer_sync_disabled" => L.T("该设备的同步开关已关闭"),
        "cancelled" => L.T("同步已中断，检查点已保留"),
        _ => L.T("文件或连接暂不可用，检查点已保留，稍后重试。")
    };
    static string Version(JsonNode? version)
    {
        if (version is null) return L.T("已删除");
        var pieces = version.ToString().Split(':');
        return pieces.Length == 3 && long.TryParse(pieces[1], out var size) && long.TryParse(pieces[2], out var ns)
            ? $"{size} bytes · {DateTime.UnixEpoch.AddTicks(ns / 100).ToLocalTime():yyyy-MM-dd HH:mm:ss.fffffff}"
            : L.T("文件状态未知");
    }

    internal static Control? BuildContent(SettingsContext context, Control lifetimeHost)
    {
        var group = context.App.GroupSync;
        var replicas = context.App.WindowsReplicas;
        var enabledPeers = group.Peers().OfType<JsonObject>()
            .Where(p => p["syncEnabled"]?.GetValue<bool>() == true)
            .ToArray();
        var activeMappings = replicas.Status()["mappings"]!.AsArray().OfType<JsonObject>()
            .Where(m => S(m["state"]) != "unbound")
            .ToArray();
        if (enabledPeers.Length == 0 && activeMappings.Length == 0) return null;

        var container = new StackPanel { Spacing = 10 };
        container.Children.Add(new TextBlock { Text = L.T("曲库文件对等同步"), Classes = { "settings-card-title" } });
        container.Children.Add(new TextBlock
        {
            Text = L.T("本机曲库文件夹开启局域网服务后自动对外共享。选择任意已开启同步的 PC 及其共享目录，绑定到本机曲库文件夹即可双向同步文件；同一本机目录可关联多台共享同一曲库的设备。"),
            Classes = { "settings-card-desc" },
        });
        var error = ErrorNote("");

        async Task Run(Func<Task> operation)
        {
            try
            {
                await operation();
                SetFeedback(error, "");
                context.Window.Build();
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or InvalidOperationException)
            {
                SetFeedback(error, L.T("操作未完成") + ": " + (exception is JeekMusic.Core.Sync.GroupSyncException sync ? sync.Code : exception is LanFileDeferred deferred ? deferred.Reason : exception is LanFileConflict conflict ? conflict.Reason : exception.GetType().Name));
            }
        }

        if (enabledPeers.Length > 0)
        {
            var folders = context.App.Db.Folders().ToArray();
            var peerChoice = new ComboBox
            {
                ItemsSource = enabledPeers.Select(p => $"{S(p["name"])} · {S(p["peerId"])[..Math.Min(8, S(p["peerId"]).Length)]}").ToArray(),
                SelectedIndex = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetAutomationId(peerChoice, "replica-peer-choice");

            var remoteRoots = new List<JsonObject>();
            var remoteChoice = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                PlaceholderText = L.T("选择对方共享曲库文件夹"),
            };
            AutomationProperties.SetAutomationId(remoteChoice, "collection-choice");

            void FillRemoteRoots()
            {
                remoteRoots.Clear();
                if (peerChoice.SelectedIndex >= 0 && peerChoice.SelectedIndex < enabledPeers.Length)
                {
                    var peerId = S(enabledPeers[peerChoice.SelectedIndex]["peerId"]);
                    remoteRoots.AddRange(group.CachedPeerRoots(peerId).OfType<JsonObject>());
                }
                remoteChoice.ItemsSource = remoteRoots.Select(r => $"{S(r["name"])} · {S(r["rootId"])[..Math.Min(8, S(r["rootId"]).Length)]}").ToArray();
                remoteChoice.SelectedIndex = remoteRoots.Count > 0 ? 0 : -1;
            }
            peerChoice.SelectionChanged += (_, _) => FillRemoteRoots();
            FillRemoteRoots();

            var fetchBtn = Action(L.T("读取对方共享曲库"), async () =>
            {
                if (peerChoice.SelectedIndex < 0) return;
                var peerId = S(enabledPeers[peerChoice.SelectedIndex]["peerId"]);
                try
                {
                    await group.FetchPeerRoots(peerId);
                    SetFeedback(error, "");
                    FillRemoteRoots();
                }
                catch (Exception exception) when (exception is IOException or ArgumentException or System.Net.Sockets.SocketException)
                {
                    SetFeedback(error, L.T("操作未完成") + ": " + (exception is LanPeerException pe ? pe.Code : exception.GetType().Name));
                }
            });
            AutomationProperties.SetAutomationId(fetchBtn, "replica-fetch-roots");

            var peerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            peerRow.Children.Add(peerChoice);
            peerRow.Children.Add(Col(fetchBtn, 1));

            var folderChoice = new ComboBox
            {
                ItemsSource = folders.Select(f => $"{f.DisplayName} · {f.Root}").ToArray(),
                SelectedIndex = folders.Length > 0 ? 0 : -1,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetAutomationId(folderChoice, "collection-folder");

            var bind = PrimaryAction(L.T("绑定本机曲库目录"), async () => await Run(() =>
            {
                if (peerChoice.SelectedIndex < 0 || remoteChoice.SelectedIndex < 0 || folderChoice.SelectedIndex < 0)
                    throw new ArgumentException("Select peer, remote folder and local folder");
                var peerId = S(enabledPeers[peerChoice.SelectedIndex]["peerId"]);
                var rootId = S(remoteRoots[remoteChoice.SelectedIndex]["rootId"]);
                var folderId = folders[folderChoice.SelectedIndex].Id;
                return Task.Run(() => Dispatcher.UIThread.Invoke(() => replicas.Bind(peerId, rootId, folderId)));
            }));
            AutomationProperties.SetAutomationId(bind, "replica-bind");

            container.Children.Add(SubCard(
                FieldStack(L.T("对方设备"), peerRow),
                FieldStack(L.T("对方共享曲库文件夹"), remoteChoice),
                FieldStack(L.T("本机曲库文件夹"), folderChoice),
                ActionRow(bind)));
        }

        foreach (var mapping in activeMappings)
        {
            var id = S(mapping["mappingId"]);
            var peerLabel = S(mapping["peerName"]).Length > 0 ? S(mapping["peerName"]) : S(mapping["peerId"])[..Math.Min(8, S(mapping["peerId"]).Length)];
            var titleText = new TextBlock { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
            var phaseBadgeText = new TextBlock { FontSize = 11.5, FontWeight = FontWeight.Medium };
            var phaseBadge = new Border { Classes = { "settings-badge" }, Child = phaseBadgeText };
            var detailText = Note("");
            var issueText = ErrorNote("");

            void Refresh()
            {
                var state = replicas.Status(id)["mappings"]![0]!;
                titleText.Text = $"[{peerLabel}] {state["name"]} ↔ {state["localRoot"]}";
                phaseBadgeText.Text = Phase(state["state"]?.ToString());
                detailText.Text = $"{L.T("待确认")}: {state["pendingTransactions"]} · {L.T("冲突")}: {state["conflicts"]}";
                SetFeedback(issueText, Problem(state["lastError"]?.ToString()));
            }
            Refresh();
            void Changed() => Dispatcher.UIThread.Post(Refresh);
            replicas.Changed += Changed;
            lifetimeHost.DetachedFromVisualTree += (_, _) => replicas.Changed -= Changed;

            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            header.Children.Add(titleText);
            header.Children.Add(Col(phaseBadge, 1));

            var paused = mapping["paused"]?.GetValue<bool>() == true;
            var toggle = Action(paused ? L.T("启动此曲库同步") : L.T("暂停此曲库同步"), async () => await Run(async () =>
            {
                replicas.Control(id, paused ? "resume" : "pause");
                context.Window.Build();
                if (paused) await replicas.Synchronize(id);
            }));
            AutomationProperties.SetAutomationId(toggle, "replica-toggle-" + id);
            var syncNowBtn = Action(L.T("立即同步此曲库"), async () => await Run(async () => { await replicas.Synchronize(id); }));
            var cancelBtn = Action(L.T("取消此曲库当前同步"), async () => await Run(() => { replicas.Control(id, "cancel"); return Task.CompletedTask; }));
            var unbindBtn = paused
                ? DangerAction(L.T("解除此曲库文件绑定"), async () => await Run(() => { replicas.Control(id, "unbind"); return Task.CompletedTask; }))
                : null;

            var backups = new StackPanel { Spacing = 6, IsVisible = false };
            var showBackupsBtn = Action(L.T("查看此曲库备份"), async () =>
            {
                try
                {
                    var page = await replicas.Backups(id);
                    backups.Children.Clear();
                    backups.IsVisible = true;
                    foreach (var backup in page["backups"]!.AsArray().OfType<JsonObject>())
                    {
                        var backupActions = paused
                            ? ActionRow(
                                Action(L.T("恢复此文件备份"), async () => await Run(async () => { await replicas.Backups(id, "restore", backup["receipt"]!.GetValue<string>()); })),
                                DangerAction(L.T("清理此文件备份"), async () => await Run(async () => { await replicas.Backups(id, "purge", backup["receipt"]!.GetValue<string>()); })))
                            : null;
                        backups.Children.Add(SubCard(Note($"{backup["path"]} · {backup["bytes"]} bytes · {backup["state"]}"), backupActions));
                    }
                    if (page["backups"]!.AsArray().Count == 0) backups.Children.Add(Note(L.T("本页没有备份")));
                }
                catch (Exception exception) when (exception is IOException or ArgumentException)
                {
                    SetFeedback(error, L.T("操作未完成") + ": " + exception.GetType().Name);
                }
            });

            var conflictList = new StackPanel { Spacing = 6 };
            foreach (var conflict in replicas.Conflicts(id)["rows"]!.AsArray().OfType<JsonObject>())
            {
                var localBtn = Action(L.T("保留此版本：本机"), async () => await Run(async () =>
                {
                    replicas.Conflicts(id, conflict["id"]!.GetValue<string>(), conflict["localReplicaId"]!.GetValue<string>(), conflict["localVersion"]?.GetValue<string>());
                    await replicas.Synchronize(id);
                }));
                var remoteBtn = Action($"{L.T("保留此版本")}：{peerLabel}", async () => await Run(async () =>
                {
                    replicas.Conflicts(id, conflict["id"]!.GetValue<string>(), conflict["remoteReplicaId"]!.GetValue<string>(), conflict["remoteVersion"]?.GetValue<string>());
                    await replicas.Synchronize(id);
                }));
                conflictList.Children.Add(SubCard(
                    ErrorNote($"{L.T("文件冲突")}: {conflict["path"]}"),
                    Note($"{L.T("本机")}: {Version(conflict["localVersion"])}\n{peerLabel}: {Version(conflict["remoteVersion"])}"),
                    ActionRow(localBtn, remoteBtn)));
            }

            container.Children.Add(SubCard(
                header,
                detailText,
                issueText,
                ActionRow(toggle, syncNowBtn, cancelBtn, showBackupsBtn, unbindBtn),
                backups,
                conflictList.Children.Count > 0 ? conflictList : null));
        }

        container.Children.Add(error);
        return container;
    }
}
