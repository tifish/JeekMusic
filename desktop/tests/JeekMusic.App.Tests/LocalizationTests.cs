using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
using JeekMusic.UI;

namespace JeekMusic.App.Tests;

[Collection("Avalonia UI")]
public sealed class LocalizationTests
{
    [Fact]
    public void TranslationsPreserveAllFormatArguments()
    {
        foreach (var (key, translated) in L.EnglishResources)
        {
            Assert.False(string.IsNullOrWhiteSpace(translated), key);
            var original = CompositeFormat.Parse(key);
            var english = CompositeFormat.Parse(translated);
            Assert.Equal(original.MinimumArgumentCount, english.MinimumArgumentCount);
            static IEnumerable<string> Arguments(string text) => Regex.Matches(text, @"\{(\d+)(?:[:},])")
                .Select(m => m.Groups[1].Value).Distinct().Order();
            Assert.Equal(Arguments(key), Arguments(translated));
        }
    }

    [Fact]
    public void InitializeSwitchesLanguagesAndFormatsStrings()
    {
        var previous = L.IsEnglish ? "en" : "zh-Hans";
        try
        {
            L.Initialize("zh-Hans");
            Assert.False(L.IsEnglish);
            Assert.Equal("zh", Localizer.Language);
            Assert.Equal("极客音乐", L.AppName);
            Assert.Equal("曲库", L.T("曲库"));
            Assert.Equal("未知键", L.T("未知键"));
            Assert.Equal("找到 3 项", L.F($"找到 {3} 项"));

            L.Initialize("en");
            Assert.True(L.IsEnglish);
            Assert.Equal("en", Localizer.Language);
            Assert.Equal("Jeek Music", L.AppName);
            Assert.Equal(L.EnglishResources["曲库"], L.T("曲库"));
            Assert.Equal("未知键", L.T("未知键"));
            Assert.Equal("3 results", L.F($"找到 {3} 项"));
        }
        finally
        {
            L.Initialize(previous);
        }
    }

    [Fact]
    public async Task TrExtensionUpdatesDynamicallyOnLanguageChange()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ShortcutTestApplication));
        await session.Dispatch(() =>
        {
            var previous = L.IsEnglish ? "en" : "zh-Hans";
            try
            {
                L.Initialize("zh-Hans");
                var textBlock = new TextBlock();
                var binding = Assert.IsAssignableFrom<BindingBase>(new TrExtension("曲库").ProvideValue(null!));
                using var subscription = textBlock.Bind(TextBlock.TextProperty, binding);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("曲库", textBlock.Text);

                L.Initialize("en");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(L.EnglishResources["曲库"], textBlock.Text);

                L.Initialize("zh-Hans");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("曲库", textBlock.Text);
            }
            finally
            {
                L.Initialize(previous);
            }
        }, CancellationToken.None);
    }
}
