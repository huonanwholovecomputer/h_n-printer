using System.Windows;

namespace Hn.Station.Console;

/// <summary>
/// 深浅主题切换（对齐 M1 Themes/ThemeManager）：浅色资源常驻，深色覆盖字典
/// <c>Themes/Tokens.Dark.xaml</c> 追加到 Application.Resources.MergedDictionaries 末尾。
/// 所有窗口/控件均用 DynamicResource，切换后即时生效并同步原生标题栏。
/// </summary>
public static class ThemeService
{
    private const string DarkDictionaryMarker = "Tokens.Dark.xaml";

    private static readonly Uri DarkDictionaryUri =
        new("pack://application:,,,/Hn.Station.Console;component/Themes/Tokens.Dark.xaml", UriKind.Absolute);

    public static bool IsDark { get; private set; }

    public static string DisplayName => IsDark ? "深色" : "浅色";

    /// <summary>应用指定主题；返回生效后的 IsDark。</summary>
    public static bool ApplyDark(Application? application, bool dark)
    {
        application ??= Application.Current;
        if (application is null)
        {
            IsDark = dark;
            return IsDark;
        }

        var merged = application.Resources.MergedDictionaries;
        var existing = merged.FirstOrDefault(IsDarkDictionary);
        if (dark)
        {
            if (existing is null)
            {
                merged.Add(new ResourceDictionary { Source = DarkDictionaryUri });
            }
        }
        else if (existing is not null)
        {
            merged.Remove(existing);
        }

        IsDark = dark;
        TitleBarTheme.ApplyAll();
        return IsDark;
    }

    public static bool Toggle(Application? application) => ApplyDark(application, !IsDark);

    private static bool IsDarkDictionary(ResourceDictionary dictionary)
    {
        var source = dictionary.Source;
        return source is not null
               && source.OriginalString.Contains(DarkDictionaryMarker, StringComparison.OrdinalIgnoreCase);
    }
}
