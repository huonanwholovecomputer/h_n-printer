using System.Windows;

namespace Hn.Desktop.Themes;

/// <summary>
/// 深浅色 token 的运行时切换：浅色（<c>Themes/Tokens.xaml</c>，App.xaml 默认合并）+
/// 深色覆盖层（<c>Themes/Tokens.Dark.xaml</c>，同名 key 追加到合并字典末尾）。
/// 控件全部用 <c>{DynamicResource ...}</c>，所以切换后即时生效；不做完整主题系统、不写盘。
/// </summary>
public static class ThemeManager
{
    private const string DarkDictionaryUri =
        "pack://application:,,,/Hn.Desktop;component/Themes/Tokens.Dark.xaml";

    private const string DarkDictionaryMarker = "Tokens.Dark.xaml";

    /// <summary>当前是否深色。</summary>
    public static bool IsDark { get; private set; }

    /// <summary>当前主题名（状态栏/日志用）。</summary>
    public static string DisplayName => IsDark ? "深色" : "浅色";

    /// <summary>切换/设置主题；返回切换后的 <see cref="IsDark"/>。重复调用同一值无副作用。</summary>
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
                merged.Add(new ResourceDictionary
                {
                    Source = new Uri(DarkDictionaryUri, UriKind.Absolute),
                });
            }
        }
        else if (existing is not null)
        {
            merged.Remove(existing);
        }

        IsDark = dark;
        return IsDark;
    }

    /// <summary>切换并返回新主题名。</summary>
    public static string Toggle(Application? application) =>
        ApplyDark(application, !IsDark) ? "深色" : "浅色";

    private static bool IsDarkDictionary(ResourceDictionary dictionary)
    {
        var source = dictionary.Source;
        if (source is null)
        {
            return false;
        }

        return source.OriginalString.Contains(DarkDictionaryMarker, StringComparison.OrdinalIgnoreCase);
    }
}
