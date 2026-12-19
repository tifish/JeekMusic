using Avalonia.Markup.Xaml;
using Jeek.Avalonia.Localization;

namespace JeekMusic.UI;

public sealed class TrExtension(string text) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        L.EnsureInitialized();
        return new LocalizeExtension(text).ProvideValue(serviceProvider);
    }
}
