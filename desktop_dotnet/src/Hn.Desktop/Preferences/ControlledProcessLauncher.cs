using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace Hn.Desktop.Preferences;

/// <summary>
/// 受控外部启动器（架构守卫唯一允许 Desktop 使用 ProcessStartInfo 的白名单文件）：
///   · 仅提供系统资源管理器打开目录与浏览器打开 http/https URL 两类白名单操作；
///   · 不接受任意可执行文件名/命令行参数，不调用 python、engine_cli、cmd 或脚本宿主；
///   · W5 真正执行安装需由用户显式点击；届时也只允许在这里增加受控的 update.cmd 启动方法并单独审计。
/// </summary>
public static class ControlledProcessLauncher
{
    public static bool TryOpenDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        try
        {
            var full = Path.GetFullPath(directory);
            if (!Directory.Exists(full)) return false;
            var info = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + full.Replace("\"", "") + "\"",
                UseShellExecute = true,
            };
            using var process = Process.Start(info);
            return process is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool TryOpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (uri.UserInfo.Length > 0) return false;
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            };
            using var process = Process.Start(info);
            return process is not null;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException or ArgumentException)
        {
            return false;
        }
    }
}
