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

    /// <summary>
    /// 表格双击「打开/预览原文件」：只允许已添加的文档/图片类扩展名交给系统默认程序（ShellExecute open）；
    /// 可执行文件、脚本、快捷方式一律拒绝（白名单外返回 false）。
    /// </summary>
    public static bool TryOpenDocument(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        try
        {
            var full = Path.GetFullPath(filePath);
            if (!File.Exists(full)) return false;
            var ext = Path.GetExtension(full).ToLowerInvariant();
            var allowed = ext is ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".dps" or ".odp"
                or ".txt" or ".md" or ".markdown" or ".csv" or ".rtf" or ".odt"
                or ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" or ".tif" or ".tiff";
            if (!allowed) return false;
            var info = new ProcessStartInfo
            {
                FileName = full,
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

    /// <summary>
    /// W5：只有操作员在更新窗显式点击「立即安装更新」才调用。白名单严格限定为 updatesRoot 根下 update.cmd，
    /// 且内容必须是 UpdateStager 生成形态（@echo off + 静默安装参数）；不接受任意命令/参数。
    /// </summary>
    public static bool TryStartUpdateCommand(string cmdPath, string updatesRoot)
    {
        if (string.IsNullOrWhiteSpace(cmdPath) || string.IsNullOrWhiteSpace(updatesRoot)) return false;
        try
        {
            var root = Path.GetFullPath(updatesRoot);
            var full = Path.GetFullPath(cmdPath);
            if (!string.Equals(full, Path.Combine(root, "update.cmd"), StringComparison.OrdinalIgnoreCase)) return false;
            if (!File.Exists(full)) return false;
            var text = File.ReadAllText(full);
            if (!text.StartsWith("@echo off", StringComparison.OrdinalIgnoreCase) || !text.Contains("/VERYSILENT", StringComparison.Ordinal) || !text.Contains("/SP-", StringComparison.Ordinal)) return false;
            var info = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                Arguments = "/d /c \"\"" + full + "\"\"",
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(info);
            return process is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }
}
