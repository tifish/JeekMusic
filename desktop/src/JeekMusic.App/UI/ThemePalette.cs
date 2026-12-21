using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using JeekMusic.Settings;

namespace JeekMusic.UI;

internal sealed record ThemePalette(ThemeColor Id, string Label, Color Light, Color Dark)
{
    internal static ThemePalette For(ThemeColor id)
    {
        var (name, light, dark) = id switch
        {
            ThemeColor.Ocean => (L.T("海蓝"), "#175EAB", "#90C8FF"),
            ThemeColor.Iris => (L.T("鸢紫"), "#7044B3", "#C8ADFF"),
            ThemeColor.Rose => (L.T("玫红"), "#A73360", "#FFA9C1"),
            ThemeColor.Amber => (L.T("琥珀"), "#98500B", "#FFBF79"),
            ThemeColor.Graphite => (L.T("石墨"), "#445261", "#C1C9D3"),
            _ => (L.T("松绿"), "#006F5D", "#67E3C0"),
        };
        return new(id, name, Color.Parse(light), Color.Parse(dark));
    }

    internal static Color Mix(Color a, Color b, double amount)
    {
        byte Blend(byte x, byte y) => (byte)Math.Round(x + (y - x) * amount);
        return Color.FromArgb(Blend(a.A, b.A), Blend(a.R, b.R), Blend(a.G, b.G), Blend(a.B, b.B));
    }

    // Dynamic resources also update existing windows when the mode or palette changes.
    ResourceDictionary BrushesFor(bool dark)
    {
        var accent = dark ? Dark : Light;
        Color Tint(string lightBase, string darkBase, double amount) =>
            Mix(Color.Parse(dark ? darkBase : lightBase), accent, amount);
        var resources = new ResourceDictionary();
        static Color Alpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
        void Put(string key, Color value) => resources[key] = new ImmutableSolidColorBrush(value);
        foreach (var color in Enum.GetValues<ThemeColor>())
        {
            var swatch = For(color);
            Put("ThemeSwatch" + color, dark ? swatch.Dark : swatch.Light);
        }
        Put("AccentBrush", accent);
        Put("OnAccentBrush", dark ? Tint("#FFFFFF", "#0B0D11", .12) : Colors.White);
        Put("AccentHoverBrush", Mix(accent, dark ? Colors.White : Colors.Black, .16));
        Put("AccentPressedBrush", Mix(accent, Colors.Black, .22));
        var canvas = Tint("#FFFFFF", "#101114", .026);
        var panel = Tint("#FCFCFC", "#15161A", .05);
        var card = dark ? Tint("#FFFFFF", "#1B1C20", .06) : Colors.White;
        Put("CanvasBrush", canvas);
        Put("SurfacePanelBrush", panel);
        Put("NavSelectionBrush", Tint("#FFFFFF", "#14151A", .18));
        Put("SurfaceCardBrush", card);
        Put("SettingsSubCardBrush", dark ? Mix(card, Colors.White, .045) : Tint("#F6F8F7", "#181A1F", .04));
        var danger = Color.Parse(dark ? "#F97066" : "#B42318");
        Put("DangerBrush", danger);
        Put("DangerSubtleBrush", Alpha(danger, dark ? (byte)32 : (byte)20));
        Put("DangerBorderBrush", Alpha(danger, dark ? (byte)90 : (byte)72));
        Put("DisabledForegroundBrush", Color.Parse(dark ? "#8B949E" : "#6E7781"));
        // Keep the full-window washes separate from the opaque cards and dialogs.
        // Leave room for the bright night accent, especially where the glow meets the end stop.
        var field = Mix(canvas, Colors.Black, dark ? .30 : .035);
        resources["LibraryField"] = new GradientField(Mix(field, accent, dark ? .04 : .105), field,
            Mix(field, accent, dark ? .015 : .06), .48f, .2f, 1, Alpha(accent, dark ? (byte)12 : (byte)42));
        resources["LibraryWaves"] = RecordSleeve.Gradient(Alpha(accent, 0), Alpha(accent, 7), Alpha(accent, 20));
        Put("LibraryPaneBrush", Alpha(Mix(panel, Colors.Black, dark ? .24 : .035), 142));
        var player = dark ? canvas : field;
        resources["PlayerField"] = new GradientField(Mix(player, accent, dark ? .06 : .10), player,
            Mix(player, accent, dark ? .035 : .05), .5f, 1, .65f);
        Put("SurfaceInputBrush", dark ? Tint("#FFFFFF", "#222327", .07) : Colors.White);
        Put("SurfaceInputHoverBrush", dark ? Tint("#FFFFFF", "#2A2B30", .1) : Colors.White);
        Put("SurfaceBorderSubtleBrush", Alpha(dark ? Colors.White : Light, 30));
        Put("SubtleBadgeBackgroundBrush", Alpha(accent, 20));
        Put("SubtleHoverBrush", Alpha(accent, 26));
        Put("RowHoverBrush", Alpha(accent, 16));
        return resources;
    }

    internal static void Apply(Application application, ThemeColor id)
    {
        var palette = For(id);
        var fluent = application.Styles.OfType<FluentTheme>().First();
        fluent.Palettes[ThemeVariant.Light].Accent = palette.Light;
        fluent.Palettes[ThemeVariant.Dark].Accent = palette.Dark;
        var resources = application.Resources;
        resources.ThemeDictionaries[ThemeVariant.Light] = palette.BrushesFor(false);
        resources.ThemeDictionaries[ThemeVariant.Dark] = palette.BrushesFor(true);
        resources["SleeveField"] = RecordSleeve.Gradient(
            Mix(palette.Light, Colors.Black, .62), Mix(palette.Light, Colors.Black, .28), palette.Light);
        resources["SleeveButton"] = new ImmutableSolidColorBrush(palette.Dark);
        resources["SleeveButtonHover"] = new ImmutableSolidColorBrush(Mix(palette.Dark, Colors.White, .32));
        resources["SleeveInk"] = new ImmutableSolidColorBrush(Mix(palette.Light, Colors.Black, .64));
    }
}
