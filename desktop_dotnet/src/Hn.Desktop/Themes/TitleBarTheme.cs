using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Hn.Desktop.Themes;

/// <summary>
/// 让 WPF 窗口的原生标题栏跟随应用深浅色主题（Windows 10 1809+ / Windows 11）：
///   · DWMWA_USE_IMMERSIVE_DARK_MODE = 20（旧版 1809/1909 回退到未公开的 19）；
///   · 所有 Window 在 Loaded 时通过类处理器统一套用，主题切换时由 ThemeManager.ApplyDark 调用 ApplyAll 重刷；
///   · 非 Windows / 无 HWND（未显示或已销毁）/ DWM 不可用时静默跳过，不影响功能。
/// </summary>
internal static class TitleBarTheme
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    public static void HookAllWindows()
    {
        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window window) Apply(window);
            }));
    }

    /// <summary>把当前主题的深/浅标题栏应用到所有已创建窗口（含主窗与已打开对话框）。</summary>
    public static void ApplyAll()
    {
        var app = Application.Current;
        if (app is null) return;
        // 主题切换可能在非 UI 线程（测试/后台）调用：只改本线程拥有的窗口，不跨线程访问 Application.Windows。
        if (!app.Dispatcher.CheckAccess()) return;
        foreach (Window window in app.Windows) Apply(window);
        // Application.Windows 不含尚未入列但已持有 HWND 的极少数窗口：遍历 PresentationSource 兜底。
        foreach (PresentationSource source in PresentationSource.CurrentSources)
        {
            if (source.RootVisual is Window window) Apply(window);
        }
    }

    public static void Apply(Window? window)
    {
        if (window is null || !OperatingSystem.IsWindows() || !window.Dispatcher.CheckAccess()) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var useDark = ThemeManager.IsDark ? 1 : 0;
        try
        {
            var hr = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
            if (hr != 0)
            {
                DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeBefore20H1, ref useDark, sizeof(int));
            }

            // 属性变更后请求一次非客户区重绘，确保已经显示着的窗口立即换成深/浅标题栏。
            SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }
}
