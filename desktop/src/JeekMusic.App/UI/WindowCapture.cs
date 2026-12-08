using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;

namespace JeekMusic.UI;

/// <summary>无焦点干扰、无键鼠依赖的 Avalonia 窗口离屏渲染截图辅助。</summary>
internal static class WindowCapture
{
    static readonly IBrush DarkBackdrop = new SolidColorBrush(Color.Parse("#17191E"));
    static readonly IBrush LightBackdrop = new SolidColorBrush(Color.Parse("#F9FAFC"));

    internal static (int Width, int Height, double Scale) RenderToPng(Window window, string path, double? requestedScale = null)
    {
        var scale = requestedScale is { } custom && double.IsFinite(custom)
            ? Math.Clamp(custom, 0.5, 3.0)
            : (window.RenderScaling > 0 ? window.RenderScaling : 1.0);
        var dipWidth = window.Bounds.Width > 10 ? window.Bounds.Width : (double.IsFinite(window.Width) && window.Width > 10 ? window.Width : 1100);
        var dipHeight = window.Bounds.Height > 10 ? window.Bounds.Height : (double.IsFinite(window.Height) && window.Height > 10 ? window.Height : 700);
        if (window.Bounds.Width <= 10 || window.Bounds.Height <= 10)
        {
            var size = new Size(dipWidth, dipHeight);
            window.Measure(size);
            window.Arrange(new Rect(size));
        }
        window.UpdateLayout();
        var pixelWidth = Math.Clamp((int)Math.Ceiling(dipWidth * scale), 100, 4096);
        var pixelHeight = Math.Clamp((int)Math.Ceiling(dipHeight * scale), 100, 4096);
        using var bmp = new RenderTargetBitmap(new PixelSize(pixelWidth, pixelHeight), new Vector(96 * scale, 96 * scale));
        var previousBackground = window.Background;
        var needsBackdrop = previousBackground is null || (previousBackground is ISolidColorBrush solid && solid.Color.A < 255);
        try
        {
            if (needsBackdrop) window.Background = window.ActualThemeVariant == ThemeVariant.Dark ? DarkBackdrop : LightBackdrop;
            bmp.Render(window);
        }
        finally
        {
            if (needsBackdrop) window.Background = previousBackground;
        }
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        bmp.Save(fullPath, new PngBitmapEncoderOptions());
        return (pixelWidth, pixelHeight, scale);
    }
}
