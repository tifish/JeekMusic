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

/// <summary>四个二元分类在同一面板编辑；每维提供自动/正值/负值三个状态按钮，当前状态高亮，仅提交相对初始状态有变更的维度。</summary>
internal sealed class SmartTagDialog : Window
{
    internal readonly record struct InitialChoice(bool HasUniform, Tag? Value);

    readonly Dictionary<TagDimension, Tag?> _changes = [];
    bool _saving;

    public SmartTagDialog(AppServices app, IReadOnlyList<Track> tracks,
        Func<IReadOnlyDictionary<TagDimension, Tag?>, Task>? save = null)
    {
        var targets = tracks.ToArray();
        var current = app.SmartTags.Read();
        Title = L.T("修正智能标签");
        Width = 560;
        MinWidth = 340;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 720;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Spacing = 12 };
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
        var allButtons = new List<ToggleButton>();
        ToggleButton? first = null;
        foreach (var dimension in Enum.GetValues<TagDimension>())
        {
            var name = DimensionName(dimension);
            var summary = Summary(targets, current, dimension);
            var initial = InitialChoiceOf(targets, current, dimension);
            var group = new StackPanel { Spacing = 6 };
            group.Children.Add(new TextBlock { Text = name, FontWeight = FontWeight.SemiBold });
            group.Children.Add(new TextBlock { Name = "Current" + dimension, Text = summary,
                TextWrapping = TextWrapping.Wrap, Opacity = .7 });
            var options = new WrapPanel();
            var rowButtons = new List<(ToggleButton Button, Tag? Tag)>();
            void SyncRow()
            {
                foreach (var (btn, opt) in rowButtons)
                    btn.IsChecked = _changes.TryGetValue(dimension, out var chosen) ? chosen == opt : initial.HasUniform && initial.Value == opt;
                apply.IsEnabled = _changes.Count > 0 && !_saving;
            }
            void Add(string label, string suffix, Tag? tag)
            {
                var button = new ToggleButton
                {
                    Name = dimension + suffix,
                    Content = label,
                    IsChecked = initial.HasUniform && initial.Value == tag,
                    Padding = new Thickness(12, 6),
                    MinHeight = 32,
                    Margin = new Thickness(0, 0, 8, 8),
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
                button.KeyDown += (_, e) =>
                {
                    if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
                    var index = allButtons.IndexOf(button);
                    if (index < 0) return;
                    var nextIndex = e.Key switch
                    {
                        Key.Left => index - 1,
                        Key.Right => index + 1,
                        Key.Up => index - 3,
                        Key.Down => index + 3,
                        _ => index,
                    };
                    var wrapped = (nextIndex % allButtons.Count + allButtons.Count) % allButtons.Count;
                    allButtons[wrapped].Focus();
                    e.Handled = true;
                };
                first ??= button;
                rowButtons.Add((button, tag));
                allButtons.Add(button);
                options.Children.Add(button);
            }
            Add(L.T("自动"), "Auto", null);
            foreach (var tag in Core.Analysis.Tags.Of(dimension)) Add(Text.TagName(tag.ToString()), tag.ToString(), tag);
            group.Children.Add(options);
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
            if (_saving || _changes.Count == 0) return;
            _saving = true; apply.IsEnabled = false; cancel.IsEnabled = false; panel.IsEnabled = false; error.IsVisible = false;
            try
            {
                if (save is not null) await save(_changes);
                else await app.SmartTags.Override(targets, _changes);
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
                _saving = false; apply.IsEnabled = _changes.Count > 0; cancel.IsEnabled = true; panel.IsEnabled = true;
            }
        };
    }

    static string DimensionName(TagDimension dimension) => dimension switch
    {
        TagDimension.MOOD => L.T("运动"), TagDimension.VOICE => L.T("人声"), TagDimension.CALMNESS => L.T("平静程度"), _ => L.T("曲风"),
    };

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
