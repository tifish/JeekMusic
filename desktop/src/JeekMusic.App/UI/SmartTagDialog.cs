using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using ToggleButton = Avalonia.Controls.Primitives.ToggleButton;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using JeekMusic.Core.Analysis;
using JeekMusic.Library;

namespace JeekMusic.UI;

/// <summary>四个二元分类与演唱语言在同一面板编辑；每项提供自动/可选值按钮，当前状态高亮，仅提交相对初始状态有变更的项。</summary>
internal sealed class SmartTagDialog : Window
{
    internal readonly record struct InitialChoice(bool HasUniform, Tag? Value);
    internal readonly record struct InitialLanguageChoice(bool HasUniform, string? Value);

    internal static readonly (string Label, string Code)[] LanguageChoices =
    [
        ("自动", "AUTO"), ("中文", "CHINESE"), ("英文", "ENGLISH"), ("中文和英文", "CHINESE_ENGLISH"),
        ("其他语种", "OTHER"), ("纯音乐", "INSTRUMENTAL"), ("未知语种", "UNKNOWN"),
    ];

    readonly Dictionary<TagDimension, Tag?> _changes = [];
    string? _languageChange;
    bool _saving;

    public SmartTagDialog(AppServices app, IReadOnlyList<Track> tracks,
        Func<IReadOnlyDictionary<TagDimension, Tag?>, Task>? save = null,
        Func<Task>? analyzeLanguage = null)
    {
        var targets = tracks.ToArray();
        var current = app.SmartTags.Read();
        var languageResults = targets.Select(app.SingingLanguages.Result).ToArray();
        Title = L.T("修正智能标签");
        Width = 560;
        MinWidth = 340;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 820;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = targets.Length == 1 ? targets[0].Title : L.F($"已选择 {targets.Length} 首歌曲"),
            FontSize = 16, FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap, MaxHeight = 52, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var apply = new Button { Name = "ApplyTags", Content = L.T("应用"), IsDefault = true, IsEnabled = false, MinWidth = 80,
            HorizontalContentAlignment = HorizontalAlignment.Center };
        apply.Classes.Add("accent");
        var cancel = new Button { Name = "CancelTags", Content = L.T("取消"), IsCancel = true, MinWidth = 80,
            HorizontalContentAlignment = HorizontalAlignment.Center };
        bool HasPendingChanges() => _changes.Count > 0 || _languageChange is not null;
        void UpdateApply() => apply.IsEnabled = HasPendingChanges() && !_saving;
        var buttonRows = new List<List<ToggleButton>>();
        ToggleButton? first = null;
        void AttachNav(ToggleButton button, int rowIndex, int colIndex)
        {
            button.KeyDown += (_, e) =>
            {
                if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
                if (e.Key is Key.Left or Key.Right)
                {
                    var flat = buttonRows.SelectMany(r => r).ToList();
                    var index = flat.IndexOf(button);
                    if (index < 0) return;
                    var next = (index + (e.Key == Key.Left ? -1 : 1) + flat.Count) % flat.Count;
                    flat[next].Focus();
                }
                else
                {
                    var nextRow = (rowIndex + (e.Key == Key.Up ? -1 : 1) + buttonRows.Count) % buttonRows.Count;
                    var targetRow = buttonRows[nextRow];
                    targetRow[Math.Min(colIndex, targetRow.Count - 1)].Focus();
                }
                e.Handled = true;
            };
        }
        foreach (var dimension in Enum.GetValues<TagDimension>())
        {
            var name = DimensionName(dimension);
            var summary = Summary(targets, current, dimension);
            var initial = InitialChoiceOf(targets, current, dimension);
            var group = new StackPanel { Spacing = 4 };
            group.Children.Add(new TextBlock { Text = name, FontWeight = FontWeight.SemiBold });
            group.Children.Add(new TextBlock { Name = "Current" + dimension, Text = summary,
                TextWrapping = TextWrapping.Wrap, Opacity = .7 });
            var options = new WrapPanel();
            var rowButtons = new List<(ToggleButton Button, Tag? Tag)>();
            var navRow = new List<ToggleButton>();
            var rowIndex = buttonRows.Count;
            buttonRows.Add(navRow);
            void SyncRow()
            {
                foreach (var (btn, opt) in rowButtons)
                    btn.IsChecked = _changes.TryGetValue(dimension, out var chosen) ? chosen == opt : initial.HasUniform && initial.Value == opt;
                UpdateApply();
            }
            void Add(string label, string suffix, Tag? tag)
            {
                var button = new ToggleButton
                {
                    Name = dimension + suffix,
                    Content = label,
                    IsChecked = initial.HasUniform && initial.Value == tag,
                    Padding = new Thickness(12, 4),
                    MinHeight = 30,
                    Margin = new Thickness(0, 0, 8, 4),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetAutomationId(button, button.Name);
                AutomationProperties.SetName(button, name + ": " + label);
                AutomationProperties.SetHelpText(button, summary);
                button.Click += (_, _) =>
                {
                    if (_saving) { SyncRow(); return; }
                    if (initial.HasUniform)
                    {
                        if (tag == initial.Value) _changes.Remove(dimension);
                        else _changes[dimension] = tag;
                    }
                    else
                    {
                        if (_changes.TryGetValue(dimension, out var prev) && prev == tag) _changes.Remove(dimension);
                        else _changes[dimension] = tag;
                    }
                    SyncRow();
                };
                var colIndex = navRow.Count;
                navRow.Add(button);
                AttachNav(button, rowIndex, colIndex);
                first ??= button;
                rowButtons.Add((button, tag));
                options.Children.Add(button);
            }
            Add(L.T("自动"), "Auto", null);
            foreach (var tag in Core.Analysis.Tags.Of(dimension)) Add(Text.TagName(tag.ToString()), tag.ToString(), tag);
            group.Children.Add(options);
            panel.Children.Add(new Border { Classes = { "settings-card" }, Child = group });
        }
        {
            var langName = L.T("演唱语言");
            var langSummary = LanguageSummaryOf(languageResults);
            var initialLang = InitialLanguageChoiceOf(languageResults);
            var group = new StackPanel { Spacing = 4 };
            group.Children.Add(new TextBlock { Text = langName, FontWeight = FontWeight.SemiBold });
            group.Children.Add(new TextBlock { Name = "CurrentLanguage", Text = langSummary,
                TextWrapping = TextWrapping.Wrap, Opacity = .7 });
            var options = new WrapPanel();
            var langButtons = new List<(ToggleButton Button, string Code)>();
            var navRow = new List<ToggleButton>();
            var rowIndex = buttonRows.Count;
            buttonRows.Add(navRow);
            void SyncLangRow()
            {
                foreach (var (btn, code) in langButtons)
                    btn.IsChecked = _languageChange is not null ? _languageChange == code : initialLang.HasUniform && initialLang.Value == code;
                UpdateApply();
            }
            foreach (var (labelKey, code) in LanguageChoices)
            {
                var label = L.T(labelKey);
                var button = new ToggleButton
                {
                    Name = "Language" + code,
                    Content = label,
                    IsChecked = initialLang.HasUniform && initialLang.Value == code,
                    Padding = new Thickness(12, 4),
                    MinHeight = 30,
                    Margin = new Thickness(0, 0, 8, 4),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetAutomationId(button, button.Name);
                AutomationProperties.SetName(button, langName + ": " + label);
                AutomationProperties.SetHelpText(button, langSummary);
                button.Click += (_, _) =>
                {
                    if (_saving) { SyncLangRow(); return; }
                    if (initialLang.HasUniform)
                        _languageChange = code == initialLang.Value ? null : code;
                    else
                        _languageChange = _languageChange == code ? null : code;
                    SyncLangRow();
                };
                var colIndex = navRow.Count;
                navRow.Add(button);
                AttachNav(button, rowIndex, colIndex);
                langButtons.Add((button, code));
                options.Children.Add(button);
            }
            group.Children.Add(options);
            if (analyzeLanguage is not null)
            {
                var reanalyze = new Button
                {
                    Name = "AnalyzeSelectedSingingLanguages",
                    Content = L.T("识别所选歌曲的演唱语言…"),
                    IsEnabled = !app.SingingLanguages.Busy && targets.Length > 0,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                reanalyze.Click += async (_, _) =>
                {
                    reanalyze.IsEnabled = false;
                    try { await analyzeLanguage(); }
                    finally { reanalyze.IsEnabled = !app.SingingLanguages.Busy && targets.Length > 0; }
                };
                group.Children.Add(reanalyze);
            }
            panel.Children.Add(new Border { Classes = { "settings-card" }, Child = group });
        }
        var error = new TextBlock { Name = "TagSaveError", TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var footer = new StackPanel { Spacing = 8, Margin = new Thickness(0, 12, 0, 0), Children = { error,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                Children = { apply, cancel } } } };
        DockPanel.SetDock(footer, Dock.Bottom);
        Content = new Border { Padding = new Thickness(20), Child = new DockPanel { Children = { footer,
            new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Content = panel } } } };
        Opened += (_, _) => first?.Focus();
        Closing += (_, e) => { if (_saving) e.Cancel = true; };
        cancel.Click += (_, _) => Close();
        apply.Click += async (_, _) =>
        {
            if (_saving || !HasPendingChanges()) return;
            _saving = true; apply.IsEnabled = false; cancel.IsEnabled = false; panel.IsEnabled = false; error.IsVisible = false;
            try
            {
                if (_changes.Count > 0)
                {
                    if (save is not null) await save(_changes);
                    else await app.SmartTags.Override(targets, _changes);
                    _changes.Clear();
                }
                if (_languageChange is { } language)
                {
                    await Task.Run(() => app.SingingLanguages.SetManual(targets, language));
                    _languageChange = null;
                }
                _saving = false;
                Close();
            }
            catch (Exception e)
            {
                Infrastructure.Log.Warn("analysis", "保存智能标签失败", e);
                error.Text = L.T("保存失败：") + e.Message; error.IsVisible = true;
            }
            finally
            {
                _saving = false; UpdateApply(); cancel.IsEnabled = true; panel.IsEnabled = true;
            }
        };
    }

    static string DimensionName(TagDimension dimension) => dimension switch
    {
        TagDimension.MOOD => L.T("运动"), TagDimension.VOICE => L.T("人声"), TagDimension.CALMNESS => L.T("平静程度"), _ => L.T("曲风"),
    };

    internal static string ManualLanguageCode(SingingLanguage? result)
    {
        if (result is null || result.Source != "MANUAL") return "AUTO";
        foreach (var (_, code) in LanguageChoices)
        {
            if (code == "AUTO") continue;
            var expected = SingingLanguage.Manual(code);
            if (result.State == expected.State && result.Languages.Order().SequenceEqual(expected.Languages.Order())) return code;
        }
        return "AUTO";
    }

    internal static InitialLanguageChoice InitialLanguageChoiceOf(IReadOnlyList<SingingLanguage?> results)
    {
        if (results.Count == 0) return new(false, null);
        var states = results.Select(ManualLanguageCode).Distinct().ToArray();
        return states.Length == 1 ? new(true, states[0]) : new(false, null);
    }

    internal static string LanguageSummaryOf(IReadOnlyList<SingingLanguage?> results)
    {
        var summaries = results.Select(LanguageSummary).Distinct().ToArray();
        return summaries.Length == 1 ? summaries[0] : L.T("多种演唱语言或来源");
    }

    static string LanguageSummary(SingingLanguage? result)
    {
        if (result is null) return L.T("演唱语种尚未识别");
        var text = result.State switch
        {
            "instrumental" => L.T("纯音乐"),
            "unknown" => L.T("未知语种"),
            _ => string.Join(" + ", result.Languages.Select(l => l is "zh" or "yue" ? L.T("中文") : l == "en" ? L.T("英文") : l == "other" ? L.T("其他语种") : l.ToUpperInvariant())),
        };
        return text + " · " + L.T(result.Source == "MANUAL" ? "手工标注" : "自动");
    }

    internal static InitialChoice InitialChoiceOf(IReadOnlyList<Track> tracks, IReadOnlyDictionary<string, SongTags> tags, TagDimension dimension)
    {
        if (tracks.Count == 0) return new(false, null);
        var states = tracks.Select(t =>
        {
            var state = tags.GetValueOrDefault(t.TrackKey);
            return Text.TagManual(state, dimension) ? Text.TagValue(state, dimension) : null;
        }).Distinct().ToArray();
        return states.Length == 1 ? new(true, states[0]) : new(false, null);
    }

    internal static string Summary(IReadOnlyList<Track> tracks, IReadOnlyDictionary<string, SongTags> tags, TagDimension dimension)
    {
        var states = tracks.Select(t =>
        {
            var state = tags.GetValueOrDefault(t.TrackKey);
            var value = Text.TagValue(state, dimension)?.ToString();
            var manual = Text.TagManual(state, dimension);
            return (value, manual);
        }).Distinct().ToArray();
        var values = states.Select(s => s.value).Distinct().ToArray();
        var sources = states.Select(s => s.manual).Distinct().ToArray();
        var label = values.Length != 1 ? L.T("多个值") : values[0] is { } value
            ? Text.TagName(Core.Analysis.Tags.Of(dimension, value)?.ToString()) : L.T("无分析结果");
        var source = sources.Length != 1 ? L.T("自动与手动混合") : sources[0] ? L.T("手动") : L.T("自动");
        return L.F($"当前：{label}（{source}）");
    }
}
