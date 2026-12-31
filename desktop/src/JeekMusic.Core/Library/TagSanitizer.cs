using System.Text.RegularExpressions;

namespace JeekMusic.Core.Library;

/// <summary>
/// 识别明显为网址/广告的垃圾标签（移动端 data/scanner/TagSanitizer.kt，共用用例 shared/testcases/tag-sanitizer.json）。
/// 命中时标题直接回退为文件名，专辑与艺术家中的网址广告被忽略。
/// </summary>
public static partial class TagSanitizer
{
    public static bool IsUrlAdTag(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var normalized = FullwidthDot().Replace(value.Trim().Replace('：', ':').Replace('／', '/'), ".");
        return SchemeUrl().IsMatch(normalized)
            || WwwDomain().IsMatch(normalized)
            || CommonTldDomain().IsMatch(normalized)
            || ShortTldDomain().IsMatch(normalized);
    }

    public static string? Sanitize(string? value) => IsUrlAdTag(value) ? null : value;

    public static bool NeedsSanitize(string? title, string? album, string? albumArtist, string? artistDisplay) =>
        IsUrlAdTag(title) || IsUrlAdTag(album) || IsUrlAdTag(albumArtist) || IsUrlAdTag(artistDisplay);

    [GeneratedRegex(@"(?<=[A-Za-z0-9])[．。](?=[A-Za-z0-9])")]
    private static partial Regex FullwidthDot();

    [GeneratedRegex(@"\b(?:https?|ftp)://\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SchemeUrl();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])www\.[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?)+(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WwwDomain();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\.)*[A-Za-z0-9][A-Za-z0-9-]*[A-Za-z0-9]\.(?:com|net|org|vip|xyz|top|info|biz|mobi|wang|club|site|online|shop|store|icu|fun|live|pro|ltd|xin|ink|pub|work|asia|edu|gov|name|app)(?:\.(?:cn|hk|tw|uk|jp))?(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CommonTldDomain();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\.[A-Za-z0-9][A-Za-z0-9-]*[A-Za-z0-9]|[A-Za-z0-9][A-Za-z0-9-]+[A-Za-z0-9])\.(?:cn|cc|tv|me|co|fm|io|la|hk|tw|pw)(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShortTldDomain();
}
