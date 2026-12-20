using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Hn.Desktop.Preferences;

/// <summary>
/// W1/W4a 开机启动：只操作当前用户 HKCU\Software\Microsoft\Windows\CurrentVersion\Run 下本程序的值，
/// 不写 HKLM/不装服务、不改其它用户。BuildCommand/CommandTargetsExe 为纯函数（可单测，不触碰注册表）。
/// 只有用户在设置页勾选/取消且保存时才写注册表；读取失败按未启用显示。
/// </summary>
public static class StartupRegistration
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "HN打印工具";

    public static string CurrentExecutablePath()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath))
        {
            return Path.GetFullPath(processPath);
        }

        var main = Process.GetCurrentProcess().MainModule?.FileName;
        return string.IsNullOrWhiteSpace(main) ? string.Empty : Path.GetFullPath(main);
    }

    /// <summary>写入 Run 值用的命令行：完整 exe 路径加双引号（允许路径带空格）。</summary>
    public static string BuildCommand(string exePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exePath);
        return "\"" + Path.GetFullPath(exePath) + "\"";
    }

    /// <summary>Run 值指向的程序是否就是 <paramref name="exePath"/>：支持带引号/不带引号/带参数，大小写不敏感。</summary>
    public static bool CommandTargetsExe(string? command, string exePath)
    {
        if (string.IsNullOrWhiteSpace(command) || string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        var text = command.Trim();
        string target;
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            if (end <= 1)
            {
                return false;
            }

            target = text[1..end];
        }
        else
        {
            var space = text.IndexOf(' ');
            target = space > 0 && !text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? text[..space]
                : text;
        }

        try
        {
            return string.Equals(Path.GetFullPath(target), Path.GetFullPath(exePath), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(target.Trim(), exePath.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>读取当前用户 Run 值（缺失/读失败返回 null；不抛出）。</summary>
    public static string? ReadCommand()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) as string;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool IsEnabledFor(string exePath) => CommandTargetsExe(ReadCommand(), exePath);

    /// <summary>仅由设置页显式保存调用：enabled=true 写入当前 exe（带引号）；false 删除本程序的值（不存在不报错）。</summary>
    public static void SetEnabled(bool enabled, string exePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new InvalidOperationException("无法打开当前用户的开机启动注册表项");
        if (enabled)
        {
            key.SetValue(ValueName, BuildCommand(exePath), RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
