using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace JeekMusic.Core.Text;

/// <summary>
/// 排序键和字母索引：中文转拼音后按 A–Z 排序（需求 A-1、U-8，移动端 SortKeys.kt）。
/// 转写用 <see cref="Pinyin.Transliterate"/>（等价于移动端的 ICU "Han-Latin; Latin-ASCII"）；测试里可以传入别的转写函数。
/// </summary>
public static partial class SortKeys
{
    private const int CacheLimit = 65_536;
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);

    /// <summary>"周杰伦" → "zhou jie lun"：转写、小写（不变区域）、合并连续空白、去掉首尾空白。</summary>
    public static string SortKey(string name) => SortKey(name, Pinyin.Transliterate);

    /// <summary>有界缓存版排序键：用于快照重建、目录与专辑排序等热路径，避免对相同名称重复转写。</summary>
    public static string SortKeyCached(string name)
    {
        if (name.Length == 0) return "";
        if (Cache.TryGetValue(name, out var cached)) return cached;
        var key = SortKey(name, Pinyin.Transliterate);
        if (Cache.Count >= CacheLimit) Cache.Clear();
        Cache[name] = key;
        return key;
    }

    public static string SortKey(string name, Func<string, string> transliterate)
    {
        var raw = transliterate(name.Trim()).ToLowerInvariant();
        return NeedsWhitespaceCollapse(raw) ? Whitespace().Replace(raw, " ").Trim() : raw;
    }

    private static bool NeedsWhitespaceCollapse(string s)
    {
        if (s.Length == 0) return false;
        if (char.IsWhiteSpace(s[0]) || char.IsWhiteSpace(s[^1])) return true;
        var prevSpace = false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == ' ')
            {
                if (prevSpace) return true;
                prevSpace = true;
            }
            else if (char.IsWhiteSpace(c)) return true;
            else prevSpace = false;
        }
        return false;
    }

    /// <summary>排序键的第一个字母（A–Z），其他都归到 "#"。</summary>
    public static string IndexLetter(string sortKey)
    {
        if (sortKey.Length == 0) return "#";
        var first = char.ToUpperInvariant(sortKey[0]);
        return first is >= 'A' and <= 'Z' ? first.ToString() : "#";
    }

    // 移动端在手机上运行时 java.util.regex 由 ICU 实现，\s 匹配 Unicode 空白，和 .NET 的 \s 一致
    // （JVM 上的单元测试里 \s 只匹配 ASCII 空白；共用测试用例不依赖这个差别）
    [GeneratedRegex("\\s+")]
    private static partial Regex Whitespace();
}
