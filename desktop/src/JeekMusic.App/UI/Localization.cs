using System.Globalization;
using System.Text.Json;
using Jeek.Avalonia.Localization;

namespace JeekMusic;

/// <summary>Chinese source text is the resource key. Language changes apply on restart.</summary>
public static class L
{
    static readonly Lazy<IReadOnlyDictionary<string, string>> English = new(() =>
    {
        using var stream = typeof(L).Assembly.GetManifestResourceStream("JeekMusic.Strings.en.json")!;
        using var json = JsonDocument.Parse(stream);
        return json.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
    });

    static L()
    {
        Localizer.SetLocalizer(new JsonLocalizer(new Dictionary<string, Func<Stream>>
        {
            ["zh"] = () => new MemoryStream("{}"u8.ToArray()),
            ["en"] = () => typeof(L).Assembly.GetManifestResourceStream("JeekMusic.Strings.en.json")!
        })
        {
            FallbackLanguage = "zh",
            MissingKeyBehavior = MissingKeyBehavior.ReturnKey,
            UnescapeNewLines = false,
            Language = "zh"
        });
    }

    internal static void EnsureInitialized() { }
    public static bool IsEnglish => string.Equals(Localizer.Language, "en", StringComparison.OrdinalIgnoreCase);
    public static void Initialize(string language)
    {
        var isEnglish = language == "en" ||
            language == "auto" && !CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        Localizer.Language = isEnglish ? "en" : "zh";
    }
    public const string AppNameKey = "极客音乐";
    public static string AppName => T(AppNameKey);
    public static string T(string text) => Localizer.Get(text);
    public static string F(FormattableString text) => Localizer.Format(text);
    internal static IReadOnlyDictionary<string, string> EnglishResources => English.Value;
}
