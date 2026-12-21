using System.IO;
using System.Runtime.InteropServices;
using Hn.Cloud;
using Microsoft.Win32;

namespace Hn.Desktop.Preferences;

/// <summary>
/// W4a Windows 用户级字体安装环境（对齐 Python font_install.py 四步）：
///   · 目标目录 %LOCALAPPDATA%\Microsoft\Windows\Fonts（当前用户，不写 HKLM、不需 UAC）；
///   · CopyFile → AddFontResourceW（本次会话可用）→ HKCU\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts
///     写 "{name} (TrueType)"=目标路径 → Broadcast WM_FONTCHANGE（HWND_BROADCAST，SMTO_ABORTIFHUNG，1s 超时）；
///   · 所有系统调用失败都转成 false/忽略，绝不抛到调用方。
/// </summary>
public sealed class WindowsFontInstallEnvironment : IUserFontInstallEnvironment
{
    private const uint WmFontChange = 0x001D;
    private const uint SmtoAbortIfHung = 0x0002;
    private static readonly IntPtr HwndBroadcast = new(0xFFFF);

    public WindowsFontInstallEnvironment(string? fontsDirectory = null)
    {
        FontsDirectory = string.IsNullOrWhiteSpace(fontsDirectory)
            ? FontInstallPlanner.DefaultFontsDirectory()
            : fontsDirectory!;
    }

    public string FontsDirectory { get; }

    public bool CopyFile(string source, string destination)
    {
        try
        {
            var dir = Path.GetDirectoryName(destination);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.Copy(source, destination, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public bool AddFontResource(string path)
    {
        try
        {
            return AddFontResourceW(path) > 0;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            return false;
        }
    }

    public bool Register(string path, string name)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts", writable: true);
            if (key is null) return false;
            key.SetValue((string.IsNullOrWhiteSpace(name) ? "font" : name) + " (TrueType)", path, RegistryValueKind.String);
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or System.Security.SecurityException or ArgumentException)
        {
            return false;
        }
    }

    public void BroadcastFontChange()
    {
        try
        {
            SendMessageTimeoutW(HwndBroadcast, WmFontChange, IntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung, 1000, out _);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int AddFontResourceW(string lpFileName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
}
