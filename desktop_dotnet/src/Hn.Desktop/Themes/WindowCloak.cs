using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Hn.Desktop.Themes;

/// <summary>
/// 用 DWM 披风（DWMWA_CLOAK）把窗口在首帧渲染前完全隐藏：
/// WPF 原生窗口在首帧画出前会露出系统白底（深色主题下即启动「闪白」）。
/// 在 SourceInitialized（HWND 刚创建、尚未显示）披上、首帧渲染完成（ContentRendered）再揭开，
/// 窗口一出现就是画好的界面。DWM 不支持或调用失败时静默降级（窗口照常显示，不影响功能）。
/// </summary>
internal static class WindowCloak
{
    /// <summary>DWMWA_CLOAK（未公开常量，Win8 起稳定可用）。</summary>
    private const int DwmwaCloak = 13;

    /// <summary>DWMWA_CLOAKED（只读查询窗口当前是否被披风隐藏）。</summary>
    private const int DwmwaCloaked = 14;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int valueSize);

    /// <summary>切换窗口披风状态；返回是否设置成功。非 Windows / 无 HWND / DWM 不可用时返回 false。</summary>
    public static bool Set(Window window, bool cloaked)
    {
        if (window is null || !OperatingSystem.IsWindows() || !window.Dispatcher.CheckAccess()) return false;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return false;
        var value = cloaked ? 1 : 0;
        try
        {
            return DwmSetWindowAttribute(handle, DwmwaCloak, ref value, sizeof(int)) == 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>读取窗口当前是否处于 DWM 披风状态（回归测试/诊断用）。</summary>
    public static bool IsCloaked(Window window)
    {
        if (window is null || !OperatingSystem.IsWindows() || !window.Dispatcher.CheckAccess()) return false;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return false;
        try
        {
            return DwmGetWindowAttribute(handle, DwmwaCloaked, out var value, sizeof(int)) == 0 && value != 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }
}
