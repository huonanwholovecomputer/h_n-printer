using System.Windows;
using Hn.Persistence;
using Microsoft.Win32;

namespace Hn.Desktop.Themes;

/// <summary>
/// 深浅色 token 的运行时切换：浅色（<c>Themes/Tokens.xaml</c>，App.xaml 默认合并）+
/// 深色覆盖层（<c>Themes/Tokens.Dark.xaml</c>，同名 key 追加到合并字典末尾）。
/// 控件全部用 <c>{DynamicResource ...}</c>，所以切换后即时生效。
/// W1：支持 system/light/dark 模式解析（system 读 Windows AppsUseLightTheme）；持久化由
/// MainWindow 通过 Hn.Persistence.ThemeSettingsStore 完成，本类不直接写盘。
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
        // 原生标题栏同步：所有已创建窗口（主窗/设置/对话框）立即跟随当前深色/浅色主题。
        TitleBarTheme.ApplyAll();
        return IsDark;
    }

    /// <summary>切换并返回新主题名。</summary>
    public static string Toggle(Application? application) =>
        ApplyDark(application, !IsDark) ? "深色" : "浅色";

    /// <summary>Windows 当前应用主题是否深色（HKCU AppsUseLightTheme==0）；读失败按浅色。</summary>
    public static bool ResolveSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            return value is int light && light == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 按持久化模式（system/light/dark）应用主题并返回生效的 IsDark。
    /// 非法模式回落 system；<paramref name="systemDark"/> 可注入（测试/快照）。
    /// </summary>
    public static bool ApplyMode(Application? application, string mode, bool? systemDark = null)
    {
        var normalized = ThemeSettingsStore.IsValidMode(mode) ? mode : ThemeSettingsStore.ModeSystem;
        var dark = normalized == ThemeSettingsStore.ModeDark
            || (normalized == ThemeSettingsStore.ModeSystem && (systemDark ?? ResolveSystemDark()));
        return ApplyDark(application, dark);
    }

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
