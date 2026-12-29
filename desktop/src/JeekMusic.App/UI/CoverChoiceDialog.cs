using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using JeekMusic.Covers;
using JeekMusic.Infrastructure;
using JeekMusic.Library;

namespace JeekMusic.UI;

internal static class CoverChoiceDialog
{
    internal sealed record Selection(long? TrackId, string? ImagePath = null);

    internal static Task<Selection?> Show(Window owner, ArtistInfo artist, CoverService covers) =>
        Show(owner, L.T("选择艺术家封面"), artist.DisplayName, covers, covers.ArtistChoice(artist), covers.ArtistCandidates(artist).ToList());

    internal static async Task<Selection?> Show(Window owner, string title, string name, CoverService covers,
        string? choice, List<Track> candidates, bool allowImage = false)
    {
        var window = new Window
        {
            Title = title, Width = 420, Height = 152 + 88 * Math.Min(5, candidates.Count),
            MinWidth = 320, MinHeight = 260, Background = owner.Background,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            Text = name, FontSize = 19, FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 12),
        });
        var list = new ListBox { ItemsSource = candidates, CornerRadius = new CornerRadius(10) };
        list[!ListBox.BackgroundProperty] = new DynamicResourceExtension("SurfaceCardBrush");
        list.ItemTemplate = new FuncDataTemplate<Track>((track, _) =>
        {
            // 虚拟化列表回收行时会清空内容，并用 null 再次调用模板。
            if (track is null) return null;

            var image = new Image { Width = 54, Height = 54, Stretch = Stretch.UniformToFill };
            var subtitle = new TextBlock { Classes = { "secondary" }, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0) };
            labels.Children.Add(new TextBlock { Text = track.Title, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            labels.Children.Add(subtitle);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            var art = new Panel { Children = { new RecordSleeve { TrackTitle = track.Title }, image } };
            row.Children.Add(new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = art });
            Grid.SetColumn(labels, 1);
            row.Children.Add(labels);
            if (choice == track.TrackKey)
            {
                var check = new TextBlock { Text = "✓", FontSize = 20, VerticalAlignment = VerticalAlignment.Center };
                check[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("ArtistAccentBrush");
                Grid.SetColumn(check, 2);
                row.Children.Add(check);
            }
            var button = new Button
            {
                Content = row, Classes = { "artist-cover-option" }, IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent,
                BorderThickness = new Thickness(0), Padding = new Thickness(6),
            };
            button.Click += (_, _) => window.Close(new Selection(track.Id));
            // 虚拟化列表滚出视口就停止读取，不保留整位艺术家的缩略图。
            void SetImageSource(Avalonia.Media.Imaging.Bitmap? bitmap)
            {
                var previous = image.Source as Avalonia.Media.Imaging.Bitmap;
                if (ReferenceEquals(previous, bitmap)) return;
                covers.SwapActiveBitmap(previous, bitmap);
                image.Source = bitmap;
            }
            CancellationTokenSource? request = null;
            button.Unloaded += (_, _) => { request?.Cancel(); SetImageSource(null); button.IsEnabled = false; };
            button.Loaded += async (_, _) =>
            {
                using var load = new CancellationTokenSource();
                request = load;
                try
                {
                    var bitmap = await covers.BitmapAsync(track, large: false, load.Token);
                    if (load.IsCancellationRequested) return;
                    SetImageSource(bitmap);
                    button.IsEnabled = bitmap is not null;
                    subtitle.Text = bitmap is null ? L.T("暂无封面") : track.Album ?? track.FileName;
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Log.Warn("cover", "加载歌曲封面失败", ex); }
                finally { if (request == load) request = null; }
            };
            return button;
        });
        Grid.SetRow(list, 1);
        root.Children.Add(list);
        var auto = new Button { Content = L.T("自动选择"), IsEnabled = choice is not null };
        var cancel = new Button { Content = L.T("取消"), IsCancel = true };
        auto.Click += (_, _) => window.Close(new Selection(null));
        cancel.Click += (_, _) => window.Close();
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Margin = new Thickness(0, 12, 0, 0), Children = { auto, cancel },
        };
        if (allowImage)
        {
            var local = new Button { Content = L.T("本地图片…") };
            local.Click += async (_, _) =>
            {
                var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = title,
                    FileTypeFilter = [new FilePickerFileType("JPEG, PNG, WebP") { Patterns = ["*.jpg", "*.jpeg", "*.png", "*.webp"] }],
                });
                if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) window.Close(new Selection(null, path));
            };
            actions.Children.Insert(0, local);
        }
        Grid.SetRow(actions, 2);
        root.Children.Add(actions);
        window.Content = root;
        return await window.ShowDialog<Selection?>(owner);
    }
}
