using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using JeekMusic.Core.Sync;
using JeekMusic.Infrastructure;
using JeekMusic.UI;
using static JeekMusic.UI.SettingsWindow;

namespace JeekMusic.Sync;

/// <summary>
/// Unified Mesh sync folder list UI:
/// Lists all logical sync folders across the entire Mesh (matched by normalized folder name).
/// Each device picks its own local path independently; once bound on two devices, syncing runs automatically.
/// Folders with 0 bound devices across the Mesh are automatically hidden.
/// </summary>
internal static class CollectionSyncSettings
{
    static string S(JsonNode? node) => node?.GetValue<string>() ?? "";
    static long N(JsonNode? node) => SyncMerge.Number(node);

    static string PhaseBadge(string? value) => L.T(value switch
    {
        "idle" => "已同步",
        "syncing" => "正在同步",
        "ready" => "自动同步就绪",
        "local_only" => "仅本机绑定",
        "waiting" => "等待重试",
        "paused" => "已暂停",
        "offline" => "本机目录离线",
        "conflict" => "存在冲突",
        "local_name_conflict" => "同名路径冲突",
        "unassigned" => "未指定本机路径",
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
        "sync_timeout" => L.T("同步等待超时，检查点已保留，稍后自动重试。"),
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

    static async Task<string?> PickFolderPathAsync(Window owner, string title)
    {
        var picked = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
        });
        return picked.FirstOrDefault()?.TryGetLocalPath();
    }

    internal static Control BuildContent(SettingsContext context, Control lifetimeHost)
    {
        var group = context.App.GroupSync;
        var replicas = context.App.WindowsReplicas;
        var container = new StackPanel { Spacing = 10 };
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
                var detail = exception is GroupSyncException sync ? sync.Code
                    : exception is LanFileDeferred deferred ? deferred.Reason
                    : exception is LanFileConflict conflict ? conflict.Reason
                    : exception.Message;
                SetFeedback(error, L.T("操作未完成") + ": " + detail);
            }
        }

        // ── 新建同步目录 ──
        var newNameBox = new TextBox
        {
            PlaceholderText = L.T("输入同步目录名（例如：古典、无损）"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(newNameBox, "mesh-new-folder-name");
        string pickedNewPath = "";
        var pickedNewPathNote = Note(L.T("未选择本地目录"));
        var pickNewPathBtn = Action(L.T("选择本地目录…"), async () =>
        {
            var path = await PickFolderPathAsync(context.Window, L.T("选择同步目录的本地路径"));
            if (string.IsNullOrWhiteSpace(path)) return;
            pickedNewPath = path;
            pickedNewPathNote.Text = path;
            if (string.IsNullOrWhiteSpace(newNameBox.Text))
                newNameBox.Text = MeshFolderCatalog.DeriveLocalFolderName(path);
        });
        AutomationProperties.SetAutomationId(pickNewPathBtn, "mesh-new-folder-pick");
        var createFolderBtn = PrimaryAction(L.T("添加并同步"), async () => await Run(async () =>
        {
            var name = newNameBox.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(pickedNewPath))
                throw new ArgumentException(L.T("请先选择本地目录"));
            if (string.IsNullOrWhiteSpace(name))
                name = MeshFolderCatalog.DeriveLocalFolderName(pickedNewPath);
            await group.BindMeshFolderAsync(name, pickedNewPath);
            newNameBox.Text = "";
            pickedNewPath = "";
        }));
        AutomationProperties.SetAutomationId(createFolderBtn, "mesh-new-folder-submit");

        var createGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        createGrid.Children.Add(newNameBox);
        createGrid.Children.Add(Col(pickNewPathBtn, 1));
        createGrid.Children.Add(Col(createFolderBtn, 2));

        container.Children.Add(SubCard(
            new TextBlock { Text = L.T("新建同步目录"), FontWeight = FontWeight.SemiBold },
            Note(L.T("指定逻辑目录名与本机路径；其他设备在列表中为同名目录指定路径后即自动互相同步。Windows 曲库文件夹也会自动按末级目录名加入下方列表。")),
            createGrid,
            pickedNewPathNote));

        var folders = group.MeshFolders().OfType<JsonObject>().ToArray();
        if (folders.Length == 0)
        {
            container.Children.Add(Note(L.T("当前 Mesh 网络暂无同步目录。在上方新建同步目录，或前往曲库添加音乐文件夹即可自动共享。")));
            container.Children.Add(ActionRow(Action(L.T("前往曲库添加音乐文件夹"), () => context.Window.Select(L.T("曲库")))));
        }

        foreach (var folder in folders)
        {
            var collectionId = S(folder["collectionId"]);
            var name = S(folder["name"]);
            var localBound = folder["localBound"]?.GetValue<bool>() == true;
            var localRoot = S(folder["localRoot"]);
            var phase = S(folder["phase"]);
            var lastError = S(folder["lastError"]);
            var totalConflicts = N(folder["conflicts"]);
            var totalPending = N(folder["pendingTransactions"]);
            var devices = folder["devices"] as JsonArray ?? new JsonArray();
            var mappings = folder["mappings"] as JsonArray ?? new JsonArray();
            var localNameConflicts = folder["localNameConflicts"] as JsonArray ?? new JsonArray();
            var shadowedDuplicates = folder["shadowedDuplicates"] as JsonArray ?? new JsonArray();

            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            header.Children.Add(new TextBlock
            {
                Text = name,
                FontWeight = FontWeight.SemiBold,
                FontSize = 13.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            });
            header.Children.Add(Col(Badge(PhaseBadge(phase)), 1));

            // Bound devices tags
            Control devicesRow;
            if (devices.Count > 0)
            {
                var chips = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 4 };
                chips.Children.Add(new TextBlock
                {
                    Text = L.T("已绑定设备") + ":",
                    FontSize = 12,
                    Opacity = 0.72,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                foreach (var d in devices.OfType<JsonObject>())
                {
                    var isSelf = d["isSelf"]?.GetValue<bool>() == true;
                    var dName = isSelf ? L.T("本机") : S(d["name"]);
                    var avail = d["available"]?.GetValue<bool>() ?? true;
                    chips.Children.Add(Badge(avail ? dName : $"{dName} ({L.T("离线")})"));
                }
                devicesRow = chips;
            }
            else
            {
                devicesRow = Note(L.T("暂无设备绑定"));
            }

            var pathText = localBound
                ? Note($"{L.T("本机路径")}: {localRoot}")
                : Note(L.T("本机路径: 未指定（指定后自动加入曲库并互相同步）"));

            var statsText = (totalPending > 0 || totalConflicts > 0)
                ? Note($"{L.T("待确认")}: {totalPending} · {L.T("冲突")}: {totalConflicts}")
                : null;

            var problemText = Problem(lastError);
            var issueNote = problemText.Length > 0 ? ErrorNote(problemText) : null;

            // Duplicate leaf-name conflict warning & resolution
            Control? duplicateConflictPanel = null;
            if (localNameConflicts.Count > 0)
            {
                var cPanel = new StackPanel { Spacing = 6 };
                cPanel.Children.Add(ErrorNote(L.F($"本机曲库存在多个同名文件夹「{name}」，请指定其中一个参与 Mesh 同步（或重命名文件夹）：")));
                foreach (var cand in localNameConflicts.OfType<JsonObject>())
                {
                    var fid = N(cand["folderId"]);
                    var cRoot = S(cand["root"]);
                    var chooseBtn = Action(L.F($"使用此路径：{cRoot}"), async () =>
                        await Run(() => Task.Run(() => group.ResolveLocalFolderConflict(collectionId, fid))));
                    cPanel.Children.Add(ActionRow(chooseBtn));
                }
                duplicateConflictPanel = cPanel;
            }
            else if (shadowedDuplicates.Count > 0)
            {
                var otherPaths = string.Join("、", shadowedDuplicates.OfType<JsonObject>().Select(x => S(x["root"])));
                duplicateConflictPanel = Note(L.F($"提示：曲库中另有同名目录未参与此同步（{otherPaths}），可随时更改路径切换或重命名。"));
            }

            // Action row
            Button? pickOrChangeBtn;
            Button? clearBtn = null;
            Button? syncNowBtn = null;
            Button? showBackupsBtn = null;
            var backups = new StackPanel { Spacing = 6, IsVisible = false };

            if (!localBound)
            {
                pickOrChangeBtn = PrimaryAction(L.T("指定本地路径…"), async () =>
                {
                    var path = await PickFolderPathAsync(context.Window, L.F($"为「{name}」选择本地路径"));
                    if (string.IsNullOrWhiteSpace(path)) return;
                    await Run(() => group.BindMeshFolderAsync(name, path));
                });
                AutomationProperties.SetAutomationId(pickOrChangeBtn, "mesh-folder-bind-" + collectionId);
            }
            else
            {
                pickOrChangeBtn = Action(L.T("更改路径…"), async () =>
                {
                    var path = await PickFolderPathAsync(context.Window, L.F($"更改「{name}」的本地路径"));
                    if (string.IsNullOrWhiteSpace(path)) return;
                    await Run(() => group.BindMeshFolderAsync(name, path));
                });
                AutomationProperties.SetAutomationId(pickOrChangeBtn, "mesh-folder-change-" + collectionId);

                clearBtn = DangerAction(L.T("清除路径"), async () =>
                {
                    var msg = L.F($"确定清除「{name}」的本机同步绑定？不会删除本地音乐文件；当全网无设备绑定该目录名时将自动从列表隐藏。");
                    if (!await Dialogs.Confirm(context.Window, L.T("清除本地路径"), msg, L.T("清除路径"), danger: true)) return;
                    await Run(() => Task.Run(() => group.ClearMeshFolderLocalPath(collectionId)));
                });
                AutomationProperties.SetAutomationId(clearBtn, "mesh-folder-clear-" + collectionId);

                if (devices.Count > 1 || mappings.Count > 0)
                {
                    syncNowBtn = Action(L.T("立即同步"), async () => await Run(async () =>
                    {
                        await group.Synchronize();
                        replicas.ReconcileAutoBindings();
                        await replicas.SynchronizeCollection(collectionId);
                    }));
                    AutomationProperties.SetAutomationId(syncNowBtn, "mesh-folder-sync-" + collectionId);
                }

                var firstMappingId = mappings.OfType<JsonObject>().Select(m => S(m["mappingId"])).FirstOrDefault(id => id.Length > 0);
                if (firstMappingId is not null)
                {
                    showBackupsBtn = Action(L.T("查看备份"), async () =>
                    {
                        try
                        {
                            var page = await replicas.Backups(firstMappingId);
                            backups.Children.Clear();
                            backups.IsVisible = true;
                            foreach (var backup in page["backups"]!.AsArray().OfType<JsonObject>())
                            {
                                backups.Children.Add(SubCard(Note($"{backup["path"]} · {backup["bytes"]} bytes · {backup["state"]}")));
                            }
                            if (page["backups"]!.AsArray().Count == 0) backups.Children.Add(Note(L.T("本页没有备份")));
                        }
                        catch (Exception exception) when (exception is IOException or ArgumentException)
                        {
                            SetFeedback(error, L.T("操作未完成") + ": " + exception.GetType().Name);
                        }
                    });
                }
            }

            // Conflict cards across mappings for this folder
            var conflictList = new StackPanel { Spacing = 6 };
            foreach (var mapping in mappings.OfType<JsonObject>())
            {
                var mid = S(mapping["mappingId"]);
                var peerLabel = S(mapping["peerName"]).Length > 0 ? S(mapping["peerName"]) : S(mapping["peerId"])[..Math.Min(8, S(mapping["peerId"]).Length)];
                foreach (var conflict in replicas.Conflicts(mid)["rows"]!.AsArray().OfType<JsonObject>())
                {
                    var chosenReplicaId = S(conflict["choice"]);
                    if (chosenReplicaId.Length > 0)
                    {
                        var chosenLabel = chosenReplicaId == S(conflict["localReplicaId"]) ? L.T("本机") : peerLabel;
                        conflictList.Children.Add(SubCard(
                            Note($"{L.T("文件冲突")}: {conflict["path"]}"),
                            Note(L.F($"已选择保留：{chosenLabel}，等待同步执行"))));
                        continue;
                    }
                    var localBtn = Action(L.T("保留此版本：本机"), async () => await Run(async () =>
                    {
                        replicas.Conflicts(mid, conflict["id"]!.GetValue<string>(), conflict["localReplicaId"]!.GetValue<string>(), conflict["localVersion"]?.GetValue<string>());
                        await replicas.Synchronize(mid);
                    }));
                    var remoteBtn = Action($"{L.T("保留此版本")}：{peerLabel}", async () => await Run(async () =>
                    {
                        replicas.Conflicts(mid, conflict["id"]!.GetValue<string>(), conflict["remoteReplicaId"]!.GetValue<string>(), conflict["remoteVersion"]?.GetValue<string>());
                        await replicas.Synchronize(mid);
                    }));
                    conflictList.Children.Add(SubCard(
                        ErrorNote($"{L.T("文件冲突")}: {conflict["path"]}"),
                        Note($"{L.T("本机")}: {Version(conflict["localVersion"])}\n{peerLabel}: {Version(conflict["remoteVersion"])}"),
                        ActionRow(localBtn, remoteBtn)));
                }
            }

            container.Children.Add(SubCard(
                header,
                devicesRow,
                pathText,
                statsText,
                issueNote,
                duplicateConflictPanel,
                ActionRow(pickOrChangeBtn, clearBtn, syncNowBtn, showBackupsBtn),
                backups,
                conflictList.Children.Count > 0 ? conflictList : null));
        }

        var detached = false;
        void OnUpdated() => Dispatcher.UIThread.Post(() =>
        {
            if (!detached) context.Window.Build();
        });
        replicas.Changed += OnUpdated;
        lifetimeHost.DetachedFromVisualTree += (_, _) =>
        {
            detached = true;
            replicas.Changed -= OnUpdated;
        };

        container.Children.Add(error);
        return container;
    }
}
