using System.IO;
using Hn.Cloud;
using Microsoft.Win32;

namespace Hn.Desktop.Preferences;

/// <summary>
/// W4a Windows 已装字体采集：读 HKLM（系统级，先）与 HKCU（当前用户）下的
/// `SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts` 值名/值数据，交给 InstalledFontTable 归一/解析；
/// 任何注册表访问失败都返回已读到的部分（不抛），路径缺失/非文件由表过滤。
/// </summary>
public static class WindowsInstalledFonts
{
    private const string FontsRegistryPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts";

    public static InstalledFontTable Collect(string? windowsFontsDirectory = null, string? userFontsDirectory = null, string? systemRoot = null)
    {
        var entries = new List<(string Name, string Value)>();
        ReadRoot(Registry.LocalMachine, entries);
        ReadRoot(Registry.CurrentUser, entries);

        var windowsRoot = systemRoot ?? Environment.GetEnvironmentVariable("SystemRoot");
        if (string.IsNullOrWhiteSpace(windowsRoot)) windowsRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var windowsFonts = windowsFontsDirectory ?? Path.Combine(windowsRoot, "Fonts");
        var userFonts = userFontsDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts");
        return InstalledFontTable.Build(entries, windowsFonts, userFonts, windowsRoot);
    }

    private static void ReadRoot(RegistryKey root, List<(string Name, string Value)> entries)
    {
        try
        {
            using var key = root.OpenSubKey(FontsRegistryPath, writable: false);
            if (key is null) return;
            foreach (var name in key.GetValueNames())
            {
                var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(value)) continue;
                entries.Add((name, value!));
            }
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException or ArgumentException)
        {
        }
    }
}
