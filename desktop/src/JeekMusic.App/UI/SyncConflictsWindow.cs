using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using System.Text;
using System.Text.Json.Nodes;

namespace JeekMusic.UI;

internal sealed class SyncConflictsWindow : Window
{
    sealed record LanConflictRow(
        string Id,
        string Path,
        string DeviceName,
        string PhoneDetails,
        string PcDetails,
        string? Choice);

    readonly AppServices app;
    readonly ListBox list;
    readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap };
    readonly Button previous = new() { Content = L.T("上一页") };
    readonly Button next = new() { Content = L.T("下一页") };
    readonly Button keepAllRemote = new() { Content = L.T("全部采用电脑版本") };
    readonly Button keepAllLocal = new() { Content = L.T("全部采用手机版本") };
    int offset;
    bool busy;
    bool refreshPending;
    bool closed;
    string lastSignature = "";

    void OnSyncChanged() => Dispatcher.UIThread.Post(() => _ = Refresh());

    public SyncConflictsWindow(AppServices app)
    {
        this.app = app;
        Title = L.T("同步冲突");
        Width = 780;
        Height = 640;
        MinWidth = 480;
        MinHeight = 400;

        AutomationProperties.SetAutomationId(keepAllRemote, "lan-conflicts-keep-remote-all");
        AutomationProperties.SetAutomationId(keepAllLocal, "lan-conflicts-keep-local-all");

        var panel = new DockPanel { Margin = new Thickness(20) };
        var heading = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 12) };
        heading.Children.Add(new TextBlock { Text = Title, FontSize = 22, FontWeight = FontWeight.SemiBold });
        heading.Children.Add(new TextBlock
        {
            Text = L.T("选择要保留的版本；若该版本已删除，另一端也会删除。手机下次同步时会重新校验双方版本后执行。"),
            TextWrapping = TextWrapping.Wrap
        });
        var batchRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        batchRow.Children.Add(keepAllRemote);
        batchRow.Children.Add(keepAllLocal);
        heading.Children.Add(batchRow);
        heading.Children.Add(message);
        DockPanel.SetDock(heading, Dock.Top);
        panel.Children.Add(heading);

        var nav = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(0, 12, 0, 0) };
        nav.Children.Add(previous);
        nav.Children.Add(next);
        var refresh = new Button { Content = L.T("刷新") };
        nav.Children.Add(refresh);
        DockPanel.SetDock(nav, Dock.Bottom);
        panel.Children.Add(nav);

        list = new ListBox
        {
            Classes = { "settings-conflict-list" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<LanConflictRow>((row, _) => BuildRow(row), supportsRecycling: false),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        panel.Children.Add(list);
        Content = panel;

        previous.Click += async (_, _) => { offset = Math.Max(0, offset - 100); lastSignature = ""; await Refresh(); };
        next.Click += async (_, _) => { offset += 100; lastSignature = ""; await Refresh(); };
        refresh.Click += async (_, _) => { lastSignature = ""; await Refresh(); };
        keepAllRemote.Click += async (_, _) => await ChooseAllAsync("remote", L.T("电脑版本"));
        keepAllLocal.Click += async (_, _) => await ChooseAllAsync("local", L.T("手机版本"));

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += async (_, _) => await Refresh();
        Opened += async (_, _) => { app.LanSync.Changed += OnSyncChanged; await Refresh(); if (!closed) timer.Start(); };
        Closed += (_, _) => { closed = true; app.LanSync.Changed -= OnSyncChanged; timer.Stop(); };
    }

    Control BuildRow(LanConflictRow? row)
    {
        if (row is null) return new Border();
        var body = new StackPanel { Spacing = 6 };
        var pathText = new TextBlock
        {
            Text = row.Path,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTip.SetTip(pathText, row.Path);
        body.Children.Add(pathText);
        body.Children.Add(new TextBlock { Text = L.T("设备") + ": " + row.DeviceName, FontSize = 12, Opacity = 0.72 });
        body.Children.Add(new TextBlock { Text = L.T("手机版本") + ": " + row.PhoneDetails, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text = L.T("电脑版本") + ": " + row.PcDetails, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        if (row.Choice != null)
        {
            body.Children.Add(new TextBlock
            {
                Text = L.T("已选择") + ": " + L.T(row.Choice == "local" ? "手机版本" : "电脑版本") + " · " + L.T("等待手机同步并校验"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var (value, label) in new[] { ("local", L.T("保留手机版本")), ("remote", L.T("保留电脑版本")) })
        {
            var button = new Button { Content = label, IsEnabled = row.Choice == null };
            buttons.Children.Add(button);
            button.Click += async (_, _) =>
            {
                if (busy) return;
                busy = true;
                message.Text = "";
                try { await app.LanSync.FileConflicts("choose", row.Id, value); }
                catch (Exception) { message.Text = L.T("版本已变化或另一端已先选择，请刷新后重试。"); }
                finally { busy = false; lastSignature = ""; await Refresh(); }
            };
        }
        body.Children.Add(buttons);
        return new Border { Classes = { "settings-conflict-row" }, HorizontalAlignment = HorizontalAlignment.Stretch, Child = body };
    }

    async Task ChooseAllAsync(string choice, string label)
    {
        if (busy) return;
        var confirmMsg = L.F($"确定将当前全部未处理的同步冲突统一采用「{label}」？手机下次同步时将重新校验双方版本后执行（原有版本会保留同步备份）。");
        if (!await Dialogs.Confirm(this, L.T("批量指定同步冲突"), confirmMsg, choice == "remote" ? L.T("全部采用电脑版本") : L.T("全部采用手机版本")))
            return;

        busy = true;
        message.Text = "";
        try
        {
            var result = await app.LanSync.FileConflicts("choose_all", choice: choice);
            var chosen = result["chosen"]?.GetValue<int>() ?? 0;
            var skipped = (result["skipped"]?.GetValue<int>() ?? 0) + (result["stale"]?.GetValue<int>() ?? 0);
            var total = result["total"]?.GetValue<int>() ?? 0;
            message.Text = chosen > 0
                ? L.F($"已批量指定 {chosen} 个冲突采用「{label}」，等待手机同步执行。")
                : L.F($"共 {total} 个冲突，已跳过 {skipped} 个已变化或已选择的条目。");
        }
        catch (Exception)
        {
            message.Text = L.T("暂时无法读取冲突，请稍后刷新。");
        }
        finally
        {
            busy = false;
            lastSignature = "";
            await Refresh();
        }
    }

    static string FormatVersionDetails(JsonObject v)
    {
        if (v["exists"]?.GetValue<bool>() != true) return L.T("已删除／不存在");
        var ns = v["modifiedNs"]!.GetValue<long>();
        string time;
        try { time = DateTimeOffset.FromUnixTimeMilliseconds(ns / 1000000).AddTicks((ns % 1000000) / 100).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz"); }
        catch (ArgumentOutOfRangeException) { time = "—"; }
        var sizeHint = v["sizeComparison"]?.GetValue<string>() switch { "larger" => L.T("较大"), "smaller" => L.T("较小"), "equal" => L.T("大小相同"), _ => null };
        var timeHint = v["modifiedComparison"]?.GetValue<string>() switch { "newer" => L.T("较新"), "older" => L.T("较旧"), "equal" => L.T("时间相同"), _ => null };
        return v["size"] + " " + L.T("字节") + (sizeHint is null ? "" : " （" + sizeHint + "）")
             + " · " + time + (timeHint is null ? "" : " （" + timeHint + "）");
    }

    async Task Refresh()
    {
        if (closed) return;
        if (busy) { refreshPending = true; return; }
        busy = true;
        refreshPending = false;
        try
        {
            var page = await app.LanSync.FileConflicts(offset: offset);
            if (offset > 0 && page["total"]!.GetValue<long>() <= offset)
            {
                offset = Math.Max(0, ((int)page["total"]!.GetValue<long>() - 1) / 100 * 100);
                page = await app.LanSync.FileConflicts(offset: offset);
            }
            if (closed) return;
            var items = page["rows"]!.AsArray();
            previous.IsEnabled = offset > 0;
            next.IsEnabled = page["hasMore"]!.GetValue<bool>();

            var sig = new StringBuilder(items.Count * 24);
            sig.Append(offset).Append('|').Append(page["total"]?.GetValue<long>() ?? 0);
            var rows = new List<LanConflictRow>(items.Count);
            var hasUnresolved = false;
            foreach (var item in items)
            {
                var row = item!.AsObject();
                var id = row["id"]!.GetValue<string>();
                var choice = row["choice"]?.GetValue<string>();
                if (choice is null) hasUnresolved = true;
                sig.Append(';').Append(id).Append(':').Append(choice ?? "");
                rows.Add(new LanConflictRow(
                    id,
                    row["path"]!.GetValue<string>(),
                    row["deviceName"]?.GetValue<string>() ?? "",
                    FormatVersionDetails(row["local"]!.AsObject()),
                    FormatVersionDetails(row["remote"]!.AsObject()),
                    choice));
            }

            keepAllRemote.IsEnabled = hasUnresolved;
            keepAllLocal.IsEnabled = hasUnresolved;

            var signature = sig.ToString();
            if (signature != lastSignature)
            {
                lastSignature = signature;
                list.ItemsSource = rows.Count == 0 ? null : rows;
                if (rows.Count == 0 && string.IsNullOrEmpty(message.Text))
                    message.Text = L.T("没有同步冲突");
                else if (rows.Count > 0 && message.Text == L.T("没有同步冲突"))
                    message.Text = "";
            }
        }
        catch (Exception)
        {
            message.Text = L.T("暂时无法读取冲突，请稍后刷新。");
        }
        finally
        {
            busy = false;
            if (refreshPending && !closed) Dispatcher.UIThread.Post(async () => await Refresh());
        }
    }
}
