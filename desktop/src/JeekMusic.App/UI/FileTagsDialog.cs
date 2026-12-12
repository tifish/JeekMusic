using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using JeekMusic.Library;
using JeekMusic.Online;

namespace JeekMusic.UI;

internal sealed class FileTagsDialog : Window
{
    internal FileTagsDialog(AppServices app, Track track)
    {
        Title = L.T("编辑文件标签");
        Width = 510;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 660;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowSpacing = 10, ColumnSpacing = 16 };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var save = new Button { Content = L.T("保存"), IsDefault = true, IsEnabled = false, Classes = { "accent" },
            MinWidth = 84, HorizontalContentAlignment = HorizontalAlignment.Center };
        var cancel = new Button { Content = L.T("取消"), IsCancel = true, MinWidth = 84, HorizontalContentAlignment = HorizontalAlignment.Center };
        var changes = new Dictionary<FileTag, string>();
        var busy = false;
        foreach (var field in FileTag.All)
        {
            var row = fields.RowDefinitions.Count;
            fields.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = new TextBlock { Text = L.T(field.Label), VerticalAlignment = VerticalAlignment.Center };
            var original = field.Value(track);
            var box = new TextBox { Text = original, Name = field.Key, MinWidth = 100 };
            AutomationProperties.SetName(box, label.Text);
            Grid.SetRow(label, row);
            Grid.SetRow(box, row);
            Grid.SetColumn(box, 1);
            fields.Children.Add(label);
            fields.Children.Add(box);
            box.TextChanged += (_, _) =>
            {
                var value = box.Text?.Trim() ?? "";
                if (value == original) changes.Remove(field);
                else changes[field] = value;
                save.IsEnabled = !busy && changes.Count > 0;
                error.IsVisible = false;
            };
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10, Children = { cancel, save } };
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), RowSpacing = 12, Margin = new Thickness(22) };
        layout.Children.Add(new TextBlock { Text = track.FileName, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var scroll = new ScrollViewer { Content = fields };
        Grid.SetRow(scroll, 1);
        Grid.SetRow(error, 2);
        Grid.SetRow(actions, 3);
        layout.Children.Add(scroll);
        layout.Children.Add(error);
        layout.Children.Add(actions);
        Content = layout;
        Opened += (_, _) => fields.Children[1].Focus();
        Closing += (_, e) => e.Cancel = busy;
        cancel.Click += (_, _) => Close();
        save.Click += async (_, _) =>
        {
            if (busy || changes.Count == 0) return;
            busy = true;
            fields.IsEnabled = actions.IsEnabled = false;
            save.Content = L.T("正在保存…");
            try
            {
                await FileTag.SaveAsync(app, track, changes);
                busy = false;
                Close();
            }
            catch (Exception e)
            {
                busy = false;
                fields.IsEnabled = actions.IsEnabled = true;
                save.Content = L.T("保存");
                error.Text = e.Message;
                error.IsVisible = true;
            }
        };
    }
}
