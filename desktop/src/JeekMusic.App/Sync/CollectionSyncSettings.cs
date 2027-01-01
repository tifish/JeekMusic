using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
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

    sealed record ConflictRowItem(
        string MappingId,
        string ConflictId,
        string Path,
        string PeerLabel,
        string LocalReplicaId,
        string RemoteReplicaId,
        string? LocalVersion,
        string? RemoteVersion,
        string CompactComparison,
        string FullTooltip,
        string ChosenReplicaId,
        string? ChosenLabel);

    sealed record MappingConflictSnapshot(
        string MappingId,
        string PeerLabel,
        int TotalCount,
        int UnresolvedCount,
        int ChosenCount,
        string Signature,
        IReadOnlyList<ConflictRowItem> Rows);

    sealed record FolderSnapshot(
        string CollectionId,
        string Name,
        bool LocalBound,
        bool LocalDisabled,
        long LocalFolderId,
        string LocalRoot,
        string Phase,
        string LastError,
        long TotalConflicts,
        long TotalPending,
        JsonArray Devices,
        JsonArray Mappings,
        JsonArray LocalNameConflicts,
        JsonArray ShadowedDuplicates,
        string StructureKey,
        IReadOnlyList<MappingConflictSnapshot> ConflictGroups);

    sealed class ConflictGroupView
    {
        public Border Root { get; }
        public TextBlock SummaryText { get; }
        public Button ToggleListButton { get; }
        public Button KeepAllLocalButton { get; }
        public Button KeepAllRemoteButton { get; }
        public ListBox ListBox { get; }
        public string LastSignature { get; set; } = "";
        public MappingConflictSnapshot Snapshot { get; set; }

        public ConflictGroupView(
            MappingConflictSnapshot initial,
            bool collapsed,
            Action<bool> onToggleCollapsed,
            Func<MappingConflictSnapshot, string, Task> onChooseAll,
            Func<ConflictRowItem, bool, Task> onChooseOne,
            Action<double> forwardWheel)
        {
            Snapshot = initial;
            SummaryText = new TextBlock
            {
                Classes = { "settings-error" },
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };

            ListBox = CreateVirtualizedConflictList(initial.MappingId, onChooseOne, forwardWheel);
            ListBox.IsVisible = !collapsed;

            Button? toggleBtn = null;
            toggleBtn = Action(collapsed ? L.T("展开列表") : L.T("收起列表"), () =>
            {
                var nextCollapsed = ListBox.IsVisible;
                ListBox.IsVisible = !nextCollapsed;
                if (toggleBtn is not null) toggleBtn.Content = nextCollapsed ? L.T("展开列表") : L.T("收起列表");
                onToggleCollapsed(nextCollapsed);
            });
            ToggleListButton = toggleBtn;
            AutomationProperties.SetAutomationId(ToggleListButton, "mesh-folder-conflicts-toggle-" + initial.MappingId);

            KeepAllLocalButton = Action(L.T("全部采用本机版本"), async () => await onChooseAll(Snapshot, "local"));
            AutomationProperties.SetAutomationId(KeepAllLocalButton, "mesh-folder-conflicts-keep-local-" + initial.MappingId);

            KeepAllRemoteButton = Action(L.F($"全部采用 {initial.PeerLabel} 版本"), async () => await onChooseAll(Snapshot, "remote"));
            AutomationProperties.SetAutomationId(KeepAllRemoteButton, "mesh-folder-conflicts-keep-remote-" + initial.MappingId);

            var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            headerGrid.Children.Add(SummaryText);
            headerGrid.Children.Add(Col(ToggleListButton, 1));

            Root = SubCard(
                headerGrid,
                ActionRow(KeepAllLocalButton, KeepAllRemoteButton),
                ListBox);

            Update(initial, collapsed);
        }

        public void Update(MappingConflictSnapshot snapshot, bool collapsed)
        {
            Snapshot = snapshot;
            SummaryText.Text = FormatConflictSummary(snapshot);
            KeepAllLocalButton.IsEnabled = snapshot.UnresolvedCount > 0;
            KeepAllRemoteButton.IsEnabled = snapshot.UnresolvedCount > 0;
            KeepAllRemoteButton.Content = L.F($"全部采用 {snapshot.PeerLabel} 版本");
            ListBox.IsVisible = !collapsed;
            ToggleListButton.Content = collapsed ? L.T("展开列表") : L.T("收起列表");

            if (!string.Equals(LastSignature, snapshot.Signature, StringComparison.Ordinal))
            {
                LastSignature = snapshot.Signature;
                ListBox.ItemsSource = snapshot.Rows;
            }
        }
    }

    sealed class FolderCardView
    {
        public string CollectionId { get; }
        public string StructureKey { get; }
        public Border Root { get; }
        public TextBlock PhaseBadgeText { get; }
        public TextBlock StatsText { get; }
        public TextBlock IssueNote { get; }
        public StackPanel ConflictsHost { get; }
        public Dictionary<string, ConflictGroupView> ConflictGroups { get; } = new(StringComparer.Ordinal);

        public FolderCardView(
            string collectionId,
            string structureKey,
            Border root,
            TextBlock phaseBadgeText,
            TextBlock statsText,
            TextBlock issueNote,
            StackPanel conflictsHost)
        {
            CollectionId = collectionId;
            StructureKey = structureKey;
            Root = root;
            PhaseBadgeText = phaseBadgeText;
            StatsText = statsText;
            IssueNote = issueNote;
            ConflictsHost = conflictsHost;
        }
    }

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
        "local_disabled" => "本机不同步",
        "unassigned" => "未指定本机路径",
        _ => "等待同步"
    });

    static string Problem(string? value) => value switch
    {
        null or "" => "",
        "unconfirmed_files" => L.T("有文件等待确认或处理冲突"),
        "peer_resolving_conflict" => L.T("对端正在同步已指定的冲突文件"),
        "local_directory_identity_changed" => L.T("目录已被替换，已停止写入。请恢复原目录或重新绑定。"),
        "local_directory_unavailable" => L.T("本机目录不可用，稍后重试。"),
        "peer_sync_disabled" => L.T("该设备的同步开关已关闭"),
        "folder_sync_disabled" => L.T("该文件夹的同步开关已关闭"),
        "cancelled" => L.T("同步已中断，检查点已保留"),
        "sync_timeout" => L.T("同步等待超时，检查点已保留，稍后自动重试。"),
        _ => L.T("文件或连接暂不可用，检查点已保留，稍后重试。")
    };

    static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return string.Format(CultureInfo.InvariantCulture, "{0:0.#} KB", bytes / 1024.0);
        if (bytes < 1024L * 1024 * 1024) return string.Format(CultureInfo.InvariantCulture, "{0:0.#} MB", bytes / (1024.0 * 1024.0));
        return string.Format(CultureInfo.InvariantCulture, "{0:0.##} GB", bytes / (1024.0 * 1024.0 * 1024.0));
    }

    static bool TryParseVersion(JsonNode? version, out long size, out long ns)
    {
        size = ns = 0;
        if (version is null) return false;
        var pieces = version.ToString().Split(':');
        return pieces.Length == 3 && long.TryParse(pieces[1], out size) && long.TryParse(pieces[2], out ns);
    }

    static string FormatCompactComparison(JsonNode? localVersion, JsonNode? remoteVersion, string peerLabel)
    {
        var localText = CompactVersion(localVersion);
        var remoteText = CompactVersion(remoteVersion);
        if (TryParseVersion(localVersion, out var ls, out _) && TryParseVersion(remoteVersion, out var rs, out _) && ls != rs)
        {
            var delta = ls - rs;
            var sign = delta > 0 ? "+" : "-";
            localText += $" ({sign}{FormatBytes(Math.Abs(delta))})";
        }
        return $"{L.T("本机")}: {localText}  |  {peerLabel}: {remoteText}";
    }

    static string CompactVersion(JsonNode? version)
    {
        if (version is null) return L.T("已删除");
        var pieces = version.ToString().Split(':');
        if (pieces.Length == 3 && long.TryParse(pieces[1], out var size) && long.TryParse(pieces[2], out var ns))
        {
            var dt = DateTime.UnixEpoch.AddTicks(ns / 100).ToLocalTime();
            return $"{FormatBytes(size)} · {dt:yyyy-MM-dd HH:mm}";
        }
        return L.T("文件状态未知");
    }

    static string FullVersion(JsonNode? version)
    {
        if (version is null) return L.T("已删除");
        var pieces = version.ToString().Split(':');
        return pieces.Length == 3 && long.TryParse(pieces[1], out var size) && long.TryParse(pieces[2], out var ns)
            ? $"{size:N0} bytes · {DateTime.UnixEpoch.AddTicks(ns / 100).ToLocalTime():yyyy-MM-dd HH:mm:ss.fffffff}"
            : L.T("文件状态未知");
    }

    static string FormatConflictSummary(MappingConflictSnapshot snapshot)
    {
        if (snapshot.UnresolvedCount == 0 && snapshot.ChosenCount > 0)
            return L.F($"文件冲突 ({snapshot.TotalCount}) · {snapshot.PeerLabel}（已全部指定，等待同步执行）");
        if (snapshot.ChosenCount > 0)
            return L.F($"文件冲突 ({snapshot.TotalCount}) · {snapshot.PeerLabel}（待指定 {snapshot.UnresolvedCount}，已指定 {snapshot.ChosenCount} 等待同步）");
        return L.F($"文件冲突 ({snapshot.TotalCount}) · {snapshot.PeerLabel}（待指定 {snapshot.UnresolvedCount}）");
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

    static ListBox CreateVirtualizedConflictList(
        string mappingId,
        Func<ConflictRowItem, bool, Task> onChooseOne,
        Action<double> forwardWheel)
    {
        var list = new ListBox
        {
            Classes = { "settings-conflict-list" },
            MaxHeight = 320,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<ConflictRowItem>((item, _) =>
            {
                if (item is null) return new Border();

                var pathBlock = new TextBlock
                {
                    Text = item.Path,
                    FontWeight = FontWeight.SemiBold,
                    FontSize = 12.5,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                ToolTip.SetTip(pathBlock, item.Path);

                var metaBlock = new TextBlock
                {
                    Text = item.CompactComparison,
                    FontSize = 11.5,
                    Opacity = 0.72,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                ToolTip.SetTip(metaBlock, item.FullTooltip);

                Control actions;
                if (item.ChosenReplicaId.Length > 0)
                {
                    var chosenBadge = Badge(L.F($"已选：{item.ChosenLabel ?? ""}"));
                    chosenBadge.HorizontalAlignment = HorizontalAlignment.Left;
                    actions = chosenBadge;
                }
                else
                {
                    var localBtn = Action(L.T("采用本机"), async () => await onChooseOne(item, true));
                    var remoteBtn = Action(L.F($"采用 {item.PeerLabel}"), async () => await onChooseOne(item, false));
                    actions = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        Children = { localBtn, remoteBtn },
                    };
                }

                var body = new StackPanel
                {
                    Spacing = 4,
                    Children = { pathBlock, metaBlock, actions },
                };
                return new Border
                {
                    Classes = { "settings-conflict-row" },
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Child = body,
                };
            }, supportsRecycling: false),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        AutomationProperties.SetAutomationId(list, "mesh-folder-conflicts-list-" + mappingId);

        ScrollViewer? innerScroll = null;
        list.AddHandler(InputElement.PointerWheelChangedEvent, (_, e) =>
        {
            innerScroll ??= list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            if (innerScroll is null) return;
            var maxY = Math.Max(0, innerScroll.Extent.Height - innerScroll.Viewport.Height);
            var atTopScrollingUp = e.Delta.Y > 0 && innerScroll.Offset.Y <= 0.5;
            var atBottomScrollingDown = e.Delta.Y < 0 && innerScroll.Offset.Y >= maxY - 0.5;
            if (maxY <= 0.5 || atTopScrollingUp || atBottomScrollingDown)
            {
                forwardWheel(e.Delta.Y);
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);

        return list;
    }

    static IReadOnlyList<FolderSnapshot> CaptureSnapshots(GroupSyncService group, WindowsReplicaService replicas)
    {
        var folders = group.MeshFolders().OfType<JsonObject>().ToArray();
        var result = new List<FolderSnapshot>(folders.Length);
        foreach (var folder in folders)
        {
            var collectionId = S(folder["collectionId"]);
            var name = S(folder["name"]);
            var localBound = folder["localBound"]?.GetValue<bool>() == true;
            var localDisabled = folder["localDisabled"]?.GetValue<bool>() == true;
            var localFolderId = folder["localFolderId"]?.GetValue<long>() ?? 0L;
            var localRoot = S(folder["localRoot"]);
            var phase = S(folder["phase"]);
            var lastError = S(folder["lastError"]);
            var totalConflicts = N(folder["conflicts"]);
            var totalPending = N(folder["pendingTransactions"]);
            var devices = folder["devices"] as JsonArray ?? new JsonArray();
            var mappings = folder["mappings"] as JsonArray ?? new JsonArray();
            var localNameConflicts = folder["localNameConflicts"] as JsonArray ?? new JsonArray();
            var shadowedDuplicates = folder["shadowedDuplicates"] as JsonArray ?? new JsonArray();

            var conflictGroups = new List<MappingConflictSnapshot>();
            foreach (var mapping in mappings.OfType<JsonObject>())
            {
                var mid = S(mapping["mappingId"]);
                if (mid.Length == 0) continue;
                var peerId = S(mapping["peerId"]);
                var peerLabel = S(mapping["peerName"]).Length > 0
                    ? S(mapping["peerName"])
                    : peerId[..Math.Min(8, peerId.Length)];
                IReadOnlyList<JsonObject> rawConflicts;
                try { rawConflicts = replicas.AllConflicts(mid); }
                catch (ArgumentException) { continue; }
                if (rawConflicts.Count == 0) continue;

                var rows = new List<ConflictRowItem>(rawConflicts.Count);
                int unresolved = 0, chosen = 0;
                var sigBuilder = new System.Text.StringBuilder(rawConflicts.Count * 24);
                sigBuilder.Append(mid).Append('|').Append(peerLabel).Append('|').Append(rawConflicts.Count);
                foreach (var conflict in rawConflicts)
                {
                    var conflictId = S(conflict["id"]);
                    var path = S(conflict["path"]);
                    var localReplicaId = S(conflict["localReplicaId"]);
                    var remoteReplicaId = S(conflict["remoteReplicaId"]);
                    var localVer = conflict["localVersion"]?.GetValue<string>();
                    var remoteVer = conflict["remoteVersion"]?.GetValue<string>();
                    var chosenReplicaId = S(conflict["choice"]);
                    var choiceSource = S(conflict["choiceSource"]);
                    string? chosenLabel = null;
                    if (chosenReplicaId.Length > 0)
                    {
                        chosen++;
                        var baseLabel = chosenReplicaId == localReplicaId ? L.T("本机") : peerLabel;
                        chosenLabel = choiceSource == "peer" ? $"{baseLabel} · {L.T("对端已指定")}" : baseLabel;
                    }
                    else
                    {
                        unresolved++;
                    }
                    var compact = FormatCompactComparison(conflict["localVersion"], conflict["remoteVersion"], peerLabel);
                    var tooltip = $"{path}\n{L.T("本机")}: {FullVersion(conflict["localVersion"])}\n{peerLabel}: {FullVersion(conflict["remoteVersion"])}";
                    rows.Add(new ConflictRowItem(
                        mid, conflictId, path, peerLabel,
                        localReplicaId, remoteReplicaId, localVer, remoteVer,
                        compact, tooltip, chosenReplicaId, chosenLabel));
                    sigBuilder.Append(';').Append(conflictId).Append(':').Append(chosenReplicaId).Append(':').Append(choiceSource);
                }

                conflictGroups.Add(new MappingConflictSnapshot(
                    mid, peerLabel, rawConflicts.Count, unresolved, chosen,
                    sigBuilder.ToString(), rows));
            }

            var structureKey = string.Join("\n",
                collectionId,
                name,
                localBound ? "1" : "0",
                localDisabled ? "1" : "0",
                localFolderId.ToString(CultureInfo.InvariantCulture),
                localRoot,
                devices.ToJsonString(),
                string.Join(",", mappings.OfType<JsonObject>().Select(m => S(m["mappingId"]) + ":" + S(m["peerName"]))),
                localNameConflicts.ToJsonString(),
                shadowedDuplicates.ToJsonString());

            result.Add(new FolderSnapshot(
                collectionId, name, localBound, localDisabled, localFolderId, localRoot, phase, lastError,
                totalConflicts, totalPending, devices, mappings,
                localNameConflicts, shadowedDuplicates, structureKey, conflictGroups));
        }
        return result;
    }

    internal static Control BuildContent(SettingsContext context, Control lifetimeHost)
    {
        var group = context.App.GroupSync;
        var replicas = context.App.WindowsReplicas;
        var container = new StackPanel { Spacing = 10 };
        var localFoldersHost = new StackPanel { Spacing = 6 };
        var foldersHost = new StackPanel { Spacing = 10 };
        var error = ErrorNote("");
        var feedback = Note("");
        feedback.IsVisible = false;

        var collapsedMappings = new HashSet<string>(StringComparer.Ordinal);
        var folderCards = new Dictionary<string, FolderCardView>(StringComparer.Ordinal);
        var detached = false;
        var refreshBusy = false;
        var refreshQueued = false;
        var debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };

        void SetStatusFeedback(string text)
        {
            feedback.Text = text;
            feedback.IsVisible = !string.IsNullOrWhiteSpace(text);
        }

        async Task RunWithFullRebuild(Func<Task> operation)
        {
            try
            {
                await operation();
                SetFeedback(error, "");
                SetStatusFeedback("");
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

        async Task RefreshFoldersAsync()
        {
            if (detached) return;
            if (refreshBusy)
            {
                refreshQueued = true;
                return;
            }
            refreshBusy = true;
            refreshQueued = false;
            try
            {
                var (snapshots, localFolders) = await Task.Run(() => (CaptureSnapshots(group, replicas), group.LocalFolders()));
                if (!detached)
                {
                    ApplyLocalFolders(localFolders);
                    ApplySnapshots(snapshots);
                }
            }
            catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException)
            {
                if (!detached) SetFeedback(error, L.T("操作未完成") + ": " + e.Message);
            }
            finally
            {
                refreshBusy = false;
                if (refreshQueued && !detached)
                    Dispatcher.UIThread.Post(() => _ = RefreshFoldersAsync());
            }
        }

        void ScheduleRefresh()
        {
            if (detached) return;
            debounceTimer.Stop();
            debounceTimer.Start();
        }

        debounceTimer.Tick += (_, _) =>
        {
            debounceTimer.Stop();
            if (!detached) _ = RefreshFoldersAsync();
        };

        async Task ChooseSingleConflictAsync(ConflictRowItem item, bool keepLocal)
        {
            try
            {
                var replicaId = keepLocal ? item.LocalReplicaId : item.RemoteReplicaId;
                var version = keepLocal ? item.LocalVersion : item.RemoteVersion;
                await Task.Run(() => replicas.Conflicts(item.MappingId, item.ConflictId, replicaId, version));
                SetFeedback(error, "");
                await RefreshFoldersAsync();
                _ = Task.Run(() => replicas.Synchronize(item.MappingId));
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or InvalidOperationException)
            {
                var detail = exception is LanFileDeferred deferred ? deferred.Reason
                    : exception is LanFileConflict conflict ? conflict.Reason
                    : exception.Message;
                SetFeedback(error, L.T("操作未完成") + ": " + detail);
                await RefreshFoldersAsync();
            }
        }

        async Task ChooseAllConflictsAsync(string folderName, MappingConflictSnapshot snapshot, string side)
        {
            if (snapshot.UnresolvedCount <= 0) return;
            var sideLabel = side == "local" ? L.T("本机") : snapshot.PeerLabel;
            var confirmMsg = L.F($"确定将「{folderName}」中全部 {snapshot.UnresolvedCount} 个未处理冲突文件统一采用「{sideLabel}」版本并立即同步？另一侧对应文件将被覆盖（原有版本会保留同步备份）。");
            if (!await Dialogs.Confirm(context.Window, L.T("批量指定同步版本"), confirmMsg, side == "local" ? L.T("全部采用本机版本") : L.F($"全部采用 {snapshot.PeerLabel} 版本")))
                return;

            try
            {
                var result = await Task.Run(() => replicas.ChooseAllConflicts(snapshot.MappingId, side));
                var chosen = (int)N(result["chosen"]);
                SetFeedback(error, "");
                if (chosen > 0)
                    SetStatusFeedback(L.F($"已为 {chosen} 个冲突文件指定采用「{sideLabel}」版本，正在同步…"));
                await RefreshFoldersAsync();
                _ = Task.Run(() => replicas.Synchronize(snapshot.MappingId));
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or InvalidOperationException)
            {
                var detail = exception is LanFileDeferred deferred ? deferred.Reason
                    : exception is LanFileConflict conflict ? conflict.Reason
                    : exception.Message;
                SetFeedback(error, L.T("操作未完成") + ": " + detail);
                await RefreshFoldersAsync();
            }
        }

        FolderCardView CreateFolderCard(FolderSnapshot folder)
        {
            var phaseBadgeText = new TextBlock
            {
                Text = PhaseBadge(folder.Phase),
                FontSize = 11.5,
                FontWeight = FontWeight.Medium,
            };
            var phaseBadge = new Border { Classes = { "settings-badge" }, Child = phaseBadgeText };

            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            header.Children.Add(new TextBlock
            {
                Text = folder.Name,
                FontWeight = FontWeight.SemiBold,
                FontSize = 13.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            });
            header.Children.Add(Col(phaseBadge, 1));

            Control devicesRow;
            if (folder.Devices.Count > 0)
            {
                var chips = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 4 };
                chips.Children.Add(new TextBlock
                {
                    Text = L.T("已绑定设备") + ":",
                    FontSize = 12,
                    Opacity = 0.72,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                foreach (var d in folder.Devices.OfType<JsonObject>())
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

            var pathText = folder.LocalBound
                ? Note($"{L.T("本机路径")}: {folder.LocalRoot}")
                : folder.LocalDisabled
                    ? Note(L.F($"本机路径: {folder.LocalRoot}（已关闭同步，不参与 Mesh 同步）"))
                    : Note(L.T("本机路径: 未指定（指定后自动加入曲库并互相同步）"));

            var statsText = Note("");
            statsText.IsVisible = false;
            var issueNote = ErrorNote("");

            Control? duplicateConflictPanel = null;
            if (folder.LocalNameConflicts.Count > 0)
            {
                var cPanel = new StackPanel { Spacing = 6 };
                cPanel.Children.Add(ErrorNote(L.F($"本机曲库存在多个同名文件夹「{folder.Name}」，请指定其中一个参与 Mesh 同步（或重命名文件夹）：")));
                foreach (var cand in folder.LocalNameConflicts.OfType<JsonObject>())
                {
                    var fid = N(cand["folderId"]);
                    var cRoot = S(cand["root"]);
                    var chooseBtn = Action(L.F($"使用此路径：{cRoot}"), async () =>
                        await RunWithFullRebuild(() => Task.Run(() => group.ResolveLocalFolderConflict(folder.CollectionId, fid))));
                    cPanel.Children.Add(ActionRow(chooseBtn));
                }
                duplicateConflictPanel = cPanel;
            }
            else if (folder.ShadowedDuplicates.Count > 0)
            {
                var otherPaths = string.Join("、", folder.ShadowedDuplicates.OfType<JsonObject>().Select(x => S(x["root"])));
                duplicateConflictPanel = Note(L.F($"提示：曲库中另有同名目录未参与此同步（{otherPaths}），可随时更改路径切换或重命名。"));
            }

            Button? pickOrChangeBtn;
            Button? enableLocalBtn = null;
            Button? clearBtn = null;
            Button? syncNowBtn = null;
            Button? showBackupsBtn = null;
            var backups = new StackPanel { Spacing = 6, IsVisible = false };

            if (!folder.LocalBound)
            {
                if (folder.LocalDisabled && folder.LocalFolderId > 0)
                {
                    var disabledFolderId = folder.LocalFolderId;
                    enableLocalBtn = PrimaryAction(L.T("开启本机同步"), async () =>
                        await RunWithFullRebuild(() => Task.Run(() => group.SetFolderSyncEnabled(disabledFolderId, true))));
                    AutomationProperties.SetAutomationId(enableLocalBtn, "mesh-folder-enable-" + folder.CollectionId);
                }
                pickOrChangeBtn = (enableLocalBtn is null ? PrimaryAction(L.T("指定本地路径…"), async () =>
                {
                    var path = await PickFolderPathAsync(context.Window, L.F($"为「{folder.Name}」选择本地路径"));
                    if (string.IsNullOrWhiteSpace(path)) return;
                    await RunWithFullRebuild(() => group.BindMeshFolderAsync(folder.Name, path));
                }) : Action(L.T("更改路径…"), async () =>
                {
                    var path = await PickFolderPathAsync(context.Window, L.F($"为「{folder.Name}」选择本地路径"));
                    if (string.IsNullOrWhiteSpace(path)) return;
                    await RunWithFullRebuild(() => group.BindMeshFolderAsync(folder.Name, path));
                }));
                AutomationProperties.SetAutomationId(pickOrChangeBtn, "mesh-folder-bind-" + folder.CollectionId);
            }
            else
            {
                pickOrChangeBtn = Action(L.T("更改路径…"), async () =>
                {
                    var path = await PickFolderPathAsync(context.Window, L.F($"更改「{folder.Name}」的本地路径"));
                    if (string.IsNullOrWhiteSpace(path)) return;
                    await RunWithFullRebuild(() => group.BindMeshFolderAsync(folder.Name, path));
                });
                AutomationProperties.SetAutomationId(pickOrChangeBtn, "mesh-folder-change-" + folder.CollectionId);

                clearBtn = DangerAction(L.T("清除路径"), async () =>
                {
                    var msg = L.F($"确定清除「{folder.Name}」的本机同步绑定？不会删除本地音乐文件；当全网无设备绑定该目录名时将自动从列表隐藏。");
                    if (!await Dialogs.Confirm(context.Window, L.T("清除本地路径"), msg, L.T("清除路径"), danger: true)) return;
                    await RunWithFullRebuild(() => Task.Run(() => group.ClearMeshFolderLocalPath(folder.CollectionId)));
                });
                AutomationProperties.SetAutomationId(clearBtn, "mesh-folder-clear-" + folder.CollectionId);

                if (folder.Devices.Count > 1 || folder.Mappings.Count > 0)
                {
                    syncNowBtn = Action(L.T("立即同步"), async () =>
                    {
                        try
                        {
                            await group.Synchronize();
                            replicas.ReconcileAutoBindings();
                            await replicas.SynchronizeCollection(folder.CollectionId);
                            SetFeedback(error, "");
                            await RefreshFoldersAsync();
                        }
                        catch (Exception exception) when (exception is IOException or ArgumentException or InvalidOperationException)
                        {
                            var detail = exception is GroupSyncException sync ? sync.Code
                                : exception is LanFileDeferred deferred ? deferred.Reason
                                : exception is LanFileConflict conflict ? conflict.Reason
                                : exception.Message;
                            SetFeedback(error, L.T("操作未完成") + ": " + detail);
                            await RefreshFoldersAsync();
                        }
                    });
                    AutomationProperties.SetAutomationId(syncNowBtn, "mesh-folder-sync-" + folder.CollectionId);
                }

                var firstMappingId = folder.Mappings.OfType<JsonObject>().Select(m => S(m["mappingId"])).FirstOrDefault(id => id.Length > 0);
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

            var conflictsHost = new StackPanel { Spacing = 8, IsVisible = false };
            var root = SubCard(
                header,
                devicesRow,
                pathText,
                statsText,
                issueNote,
                duplicateConflictPanel,
                ActionRow(enableLocalBtn, pickOrChangeBtn, clearBtn, syncNowBtn, showBackupsBtn),
                backups,
                conflictsHost);

            return new FolderCardView(
                folder.CollectionId,
                folder.StructureKey,
                root,
                phaseBadgeText,
                statsText,
                issueNote,
                conflictsHost);
        }

        void UpdateFolderCard(FolderCardView view, FolderSnapshot folder)
        {
            view.PhaseBadgeText.Text = PhaseBadge(folder.Phase);

            if (folder.TotalPending > 0 || folder.TotalConflicts > 0)
            {
                view.StatsText.Text = $"{L.T("待确认")}: {folder.TotalPending} · {L.T("冲突")}: {folder.TotalConflicts}";
                view.StatsText.IsVisible = true;
            }
            else
            {
                view.StatsText.Text = "";
                view.StatsText.IsVisible = false;
            }

            SetFeedback(view.IssueNote, Problem(folder.LastError));

            var activeMappingIds = new HashSet<string>(folder.ConflictGroups.Select(g => g.MappingId), StringComparer.Ordinal);
            foreach (var staleId in view.ConflictGroups.Keys.Where(k => !activeMappingIds.Contains(k)).ToArray())
            {
                var stale = view.ConflictGroups[staleId];
                view.ConflictsHost.Children.Remove(stale.Root);
                view.ConflictGroups.Remove(staleId);
            }

            foreach (var groupSnap in folder.ConflictGroups)
            {
                var isCollapsed = collapsedMappings.Contains(groupSnap.MappingId);
                if (view.ConflictGroups.TryGetValue(groupSnap.MappingId, out var groupView))
                {
                    groupView.Update(groupSnap, isCollapsed);
                }
                else
                {
                    var mid = groupSnap.MappingId;
                    var folderName = folder.Name;
                    groupView = new ConflictGroupView(
                        groupSnap,
                        isCollapsed,
                        collapsed =>
                        {
                            if (collapsed) collapsedMappings.Add(mid);
                            else collapsedMappings.Remove(mid);
                        },
                        (snap, side) => ChooseAllConflictsAsync(folderName, snap, side),
                        ChooseSingleConflictAsync,
                        deltaY => context.Window.ScrollByDeltaY(deltaY));
                    view.ConflictGroups[mid] = groupView;
                    view.ConflictsHost.Children.Add(groupView.Root);
                }
            }

            view.ConflictsHost.IsVisible = folder.ConflictGroups.Count > 0;
        }

        void ApplySnapshots(IReadOnlyList<FolderSnapshot> snapshots)
        {
            if (snapshots.Count == 0)
            {
                folderCards.Clear();
                foldersHost.Children.Clear();
                foldersHost.Children.Add(Note(L.T("当前 Mesh 网络暂无同步目录。在上方新建同步目录，或前往曲库添加音乐文件夹即可自动共享。")));
                foldersHost.Children.Add(ActionRow(Action(L.T("前往曲库添加音乐文件夹"), () => context.Window.Select(L.T("曲库")))));
                return;
            }

            var canReuseAll = snapshots.Count == folderCards.Count &&
                              foldersHost.Children.Count == snapshots.Count;
            if (canReuseAll)
            {
                for (var i = 0; i < snapshots.Count; i++)
                {
                    var snap = snapshots[i];
                    if (!folderCards.TryGetValue(snap.CollectionId, out var existing) ||
                        existing.StructureKey != snap.StructureKey ||
                        !ReferenceEquals(foldersHost.Children[i], existing.Root))
                    {
                        canReuseAll = false;
                        break;
                    }
                }
            }

            if (canReuseAll)
            {
                foreach (var snap in snapshots)
                    UpdateFolderCard(folderCards[snap.CollectionId], snap);
                return;
            }

            var nextCards = new Dictionary<string, FolderCardView>(snapshots.Count, StringComparer.Ordinal);
            foldersHost.Children.Clear();
            foreach (var snap in snapshots)
            {
                if (!folderCards.TryGetValue(snap.CollectionId, out var view) || view.StructureKey != snap.StructureKey)
                    view = CreateFolderCard(snap);
                UpdateFolderCard(view, snap);
                nextCards[snap.CollectionId] = view;
                foldersHost.Children.Add(view.Root);
            }
            folderCards.Clear();
            foreach (var kv in nextCards) folderCards[kv.Key] = kv.Value;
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
        var createFolderBtn = PrimaryAction(L.T("添加并同步"), async () => await RunWithFullRebuild(async () =>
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

        void ApplyLocalFolders(JsonArray localFolders)
        {
            localFoldersHost.Children.Clear();
            var rows = localFolders.OfType<JsonObject>().ToArray();
            if (rows.Length == 0)
            {
                localFoldersHost.Children.Add(Note(L.T("还没有添加音乐文件夹。")));
                return;
            }
            foreach (var row in rows)
            {
                var fid = row["folderId"]?.GetValue<long>() ?? 0L;
                var localRoot = S(row["localRoot"]).TrimEnd('\\');
                var meshName = S(row["meshName"]);
                var syncEnabled = row["syncEnabled"]?.GetValue<bool>() == true;
                var boundToMesh = row["boundToMesh"]?.GetValue<bool>() == true;
                var hasConflict = row["hasNameConflict"]?.GetValue<bool>() == true;
                var statusLabel = !syncEnabled
                    ? L.T("仅本机 · 不同步")
                    : hasConflict
                        ? L.T("同名路径冲突")
                        : boundToMesh
                            ? meshName
                            : L.T("等待同步");

                var toggle = new CheckBox
                {
                    Content = L.T("参与同步"),
                    IsChecked = syncEnabled,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetAutomationId(toggle, $"mesh-local-folder-sync-{fid}");
                var updating = false;
                toggle.IsCheckedChanged += async (_, _) =>
                {
                    if (updating) return;
                    var target = toggle.IsChecked == true;
                    toggle.IsEnabled = false;
                    try
                    {
                        await Task.Run(() => group.SetFolderSyncEnabled(fid, target));
                        SetFeedback(error, "");
                        await RefreshFoldersAsync();
                    }
                    catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
                    {
                        updating = true;
                        toggle.IsChecked = !target;
                        updating = false;
                        var detail = ex is LanFileDeferred { Reason: "confirm_transactions_before_unbind" }
                            ? L.T("存在未完成的同步事务，请等待或处理后再关闭该文件夹同步。")
                            : ex is LanFileDeferred deferred ? deferred.Reason
                            : ex.Message;
                        SetFeedback(error, L.T("操作未完成") + ": " + detail);
                    }
                    finally
                    {
                        toggle.IsEnabled = true;
                    }
                };

                var infoStack = new StackPanel
                {
                    Spacing = 2,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = localRoot, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeight.Medium },
                        new TextBlock { Text = statusLabel, FontSize = 11.5, Opacity = 0.68 },
                    },
                };
                var itemGrid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    ColumnSpacing = 12,
                    Children = { infoStack, Col(toggle, 1) },
                };
                localFoldersHost.Children.Add(new Border
                {
                    Classes = { "settings-subcard" },
                    Padding = new Thickness(10, 7),
                    Child = itemGrid,
                });
            }
        }

        container.Children.Add(SubCard(
            new TextBlock { Text = L.T("本机文件夹同步"), FontWeight = FontWeight.SemiBold },
            Note(L.T("按文件夹独立选择是否参与 Mesh 同步。仅存在于本机且关闭同步的文件夹不会出现在 Mesh 网络中；与其他设备同名的文件夹关闭同步后不会上传或下载，也不删除本地或对端文件。")),
            localFoldersHost));

        container.Children.Add(SubCard(
            new TextBlock { Text = L.T("新建同步目录"), FontWeight = FontWeight.SemiBold },
            Note(L.T("指定逻辑目录名与本机路径；其他设备在列表中为同名目录指定路径后即自动互相同步。Windows 曲库文件夹也会自动按末级目录名加入下方列表。")),
            createGrid,
            pickedNewPathNote));

        ApplyLocalFolders(group.LocalFolders());
        ApplySnapshots(CaptureSnapshots(group, replicas));
        container.Children.Add(foldersHost);
        container.Children.Add(feedback);
        container.Children.Add(error);

        void OnUpdated() => Dispatcher.UIThread.Post(ScheduleRefresh);
        replicas.Changed += OnUpdated;
        group.Changed += OnUpdated;
        lifetimeHost.DetachedFromVisualTree += (_, _) =>
        {
            detached = true;
            debounceTimer.Stop();
            replicas.Changed -= OnUpdated;
            group.Changed -= OnUpdated;
        };

        return container;
    }
}
