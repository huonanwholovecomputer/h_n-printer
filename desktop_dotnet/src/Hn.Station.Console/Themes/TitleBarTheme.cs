using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Hn.Station.Console;

/// <summary>
/// 让 WPF 原生标题栏跟随深浅主题（DWM immersive dark mode），所有控制台窗口（主窗/设置/日志）
/// 在 Loaded 时自动套用；切换主题时由 ThemeService 调用 ApplyAll 立即刷新。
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

    public static void ApplyAll()
    {
        var app = Application.Current;
        if (app is null || !app.Dispatcher.CheckAccess()) return;
        foreach (Window window in app.Windows) Apply(window);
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
        var useDark = ThemeService.IsDark ? 1 : 0;
        try
        {
            var hr = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
            if (hr != 0)
            {
                DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeBefore20H1, ref useDark, sizeof(int));
            }

            SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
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
