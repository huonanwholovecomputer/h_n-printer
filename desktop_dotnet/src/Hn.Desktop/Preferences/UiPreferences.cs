using System.IO;
using Hn.Persistence;

namespace Hn.Desktop.Preferences;

/// <summary>
/// 桌面端用户数据路径：默认 %APPDATA%\HN打印工具（与 Python master 的 paths.get_app_data_dir 一致）；
/// 可用环境变量 HN_DESKTOP_DATA_DIR 覆盖（仅用于自动化/隔离验证，必须显式设置才生效）。
/// 只做路径推导，不主动创建目录/写文件。
/// </summary>
public static class AppPaths
{
    public const string DataDirOverrideEnv = "HN_DESKTOP_DATA_DIR";

    public static string DataDirectory
    {
        get
        {
            var overrideDir = Environment.GetEnvironmentVariable(DataDirOverrideEnv);
            if (!string.IsNullOrWhiteSpace(overrideDir))
            {
                return Path.GetFullPath(overrideDir);
            }

            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "HN打印工具");
        }
    }

    public static string ThemeSettingsPath => ThemeSettingsStore.PathForConfigDirectory(DataDirectory);

    public static string WindowStatePath => WindowStateStore.PathForConfigDirectory(DataDirectory);

    public static string PrintConfigPath => Path.Combine(DataDirectory, "print_config.json");
}

/// <summary>W1 主题/窗口偏好的纯逻辑（可单元测试，不依赖 WPF 窗口/真实 %APPDATA%）。</summary>
public static class UiPreferences
{
    /// <summary>读取已保存主题模式（缺失 → system；损坏 → 由调用方捕获 InvalidDataException 并保持原文件）。</summary>
    public static string LoadThemeMode(string dataDirectory)
    {
        var path = ThemeSettingsStore.PathForConfigDirectory(dataDirectory);
        return ThemeSettingsStore.Read(path).ThemeMode;
    }

    /// <summary>mode(system/light/dark) + 系统当前是否深色 → 最终是否深色。</summary>
    public static bool ResolveDark(string mode, bool systemDark)
    {
        var normalized = ThemeSettingsStore.IsValidMode(mode) ? mode : ThemeSettingsStore.ModeSystem;
        return normalized == ThemeSettingsStore.ModeDark
            || (normalized == ThemeSettingsStore.ModeSystem && systemDark);
    }

    /// <summary>保存主题模式（走 ThemeSettingsStore：未知键保留/.bak 备份/原子写/损坏拒写）。</summary>
    public static string? SaveThemeMode(string dataDirectory, string mode)
    {
        var path = ThemeSettingsStore.PathForConfigDirectory(dataDirectory);
        var document = ThemeSettingsStore.Read(path);
        document.ThemeMode = mode;
        return ThemeSettingsStore.Save(path, document);
    }

    public static WindowPlacement? LoadWindowPlacement(string dataDirectory)
    {
        var path = WindowStateStore.PathForConfigDirectory(dataDirectory);
        return WindowStateStore.Read(path).MainWindow;
    }

    /// <summary>保存主窗口位置/大小/最大化（走 WindowStateStore：未知键保留/.bak 备份/原子写）。</summary>
    public static string? SaveWindowPlacement(string dataDirectory, WindowPlacement placement)
    {
        var path = WindowStateStore.PathForConfigDirectory(dataDirectory);
        var document = WindowStateStore.Read(path);
        document.SetMainWindow(placement);
        return WindowStateStore.Save(path, document);
    }

    /// <summary>
    /// 把保存的窗口矩形夹回虚拟屏幕（显示器拔掉/分辨率变化后不落到屏幕外）：
    /// 宽高夹到 [1, 屏幕尺寸]，left/top 夹到 [屏幕起点, 屏幕终点-宽高]；保留 Maximized 标志。
    /// 屏幕尺寸非法时原样返回（由窗口层使用默认值）。
    /// </summary>
    public static WindowPlacement ClampToVirtualScreen(
        WindowPlacement placement,
        double screenLeft,
        double screenTop,
        double screenWidth,
        double screenHeight)
    {
        if (double.IsNaN(screenWidth) || double.IsNaN(screenHeight) || screenWidth <= 0 || screenHeight <= 0)
        {
            return placement;
        }

        var width = Math.Max(1, Math.Min(placement.Width, (int)Math.Floor(screenWidth)));
        var height = Math.Max(1, Math.Min(placement.Height, (int)Math.Floor(screenHeight)));
        var minLeft = (int)Math.Ceiling(screenLeft);
        var minTop = (int)Math.Ceiling(screenTop);
        var maxLeft = (int)Math.Floor(screenLeft + screenWidth - width);
        var maxTop = (int)Math.Floor(screenTop + screenHeight - height);
        var left = Math.Max(minLeft, Math.Min(placement.Left, maxLeft));
        var top = Math.Max(minTop, Math.Min(placement.Top, maxTop));
        return new WindowPlacement(left, top, width, height, placement.Maximized);
    }

    /// <summary>保存的窗口矩形是否与屏幕工作区有交集（完全在屏幕外的离屏测试/拔掉显示器记录应忽略，回到默认居中）。</summary>
    public static bool PlacementIntersectsScreen(
        WindowPlacement placement,
        double screenLeft,
        double screenTop,
        double screenWidth,
        double screenHeight)
    {
        if (double.IsNaN(screenWidth) || double.IsNaN(screenHeight) || double.IsNaN(screenLeft) || double.IsNaN(screenTop)
            || screenWidth <= 0 || screenHeight <= 0)
        {
            return false;
        }

        var right = placement.Left + (double)placement.Width;
        var bottom = placement.Top + (double)placement.Height;
        return placement.Left < screenLeft + screenWidth
               && right > screenLeft
               && placement.Top < screenTop + screenHeight
               && bottom > screenTop;
    }
}
