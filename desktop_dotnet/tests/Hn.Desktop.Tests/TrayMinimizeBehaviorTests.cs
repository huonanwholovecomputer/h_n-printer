using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Hn.Desktop.Themes;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 托盘最小化回归：最小化（标题栏最小化按钮 / Win+D / Win+M / 桌面预览）一律保持普通最小化，
/// 留在任务栏可恢复，绝不隐藏到托盘；只有点关闭按钮才收进托盘（W4a 后台常驻）。
/// </summary>
public sealed class TrayMinimizeBehaviorTests
{
    private const int WmSysCommand = 0x0112;
    private const int ScMinimize = 0xF020;
    private const int SwMinimize = 6;
    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private static void PumpIdle() =>
        Dispatcher.CurrentDispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle);

    private static void EnsureWpfResources(Application app)
    {
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
        ThemeManager.ApplyDark(app, false);
    }

    private static void RunSta(Action action, int timeoutSeconds = 60)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(timeoutSeconds)), "STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    [Fact]
    public void Minimize_stays_in_taskbar_while_close_hides_to_tray()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-tray-min-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            RunSta(() =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                EnsureWpfResources(app);
                MainWindow? window = null;
                try
                {
                    window = new MainWindow(loadPreferences: false)
                    {
                        SprintDataDirectory = dir,
                        ShowInTaskbar = false,
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -20000,
                        Top = -20000,
                    };
                    window.Show();
                    PumpIdle();
                    var handle = new WindowInteropHelper(window).Handle;
                    Assert.NotEqual(IntPtr.Zero, handle);
                    Assert.True(window.IsVisible);
                    Assert.True(window.HasVisibleTrayForTest, "主窗 Loaded 后应已创建可见托盘图标");

                    // ① Win+D / Win+M / 桌面预览 / ShowWindow(SW_MINIMIZE) 走的路：
                    //    只产生 WM_WINDOWPOSCHANGED + WM_SIZE(SIZE_MINIMIZED)，没有 WM_SYSCOMMAND SC_MINIMIZE。
                    ShowWindow(handle, SwMinimize);
                    PumpIdle();
                    Assert.Equal(WindowState.Minimized, window.WindowState);
                    Assert.True(window.IsVisible, "Win+D 式系统最小化不应隐藏到托盘，必须留在任务栏");

                    // ② 再按 Win+D / 点任务栏按钮恢复 → 回到普通窗口。
                    ShowWindow(handle, SwRestore);
                    PumpIdle();
                    Assert.Equal(WindowState.Normal, window.WindowState);
                    Assert.True(window.IsVisible);

                    // ③ 显式最小化（标题栏最小化按钮 / 系统菜单 / 任务栏按钮发 SC_MINIMIZE）：
                    //    也必须只做普通最小化，不能隐藏到托盘（旧实现挂在 StateChanged 上会在这里 Hide()）。
                    SendMessage(handle, WmSysCommand, (IntPtr)ScMinimize, IntPtr.Zero);
                    PumpIdle();
                    Assert.Equal(WindowState.Minimized, window.WindowState);
                    Assert.True(window.IsVisible, "点最小化按钮不应隐藏到托盘，必须留在任务栏");

                    // ④ 点任务栏恢复后再点关闭按钮（X）：仍按 W4a 收进托盘，程序继续后台运行。
                    ShowWindow(handle, SwRestore);
                    PumpIdle();
                    Assert.Equal(WindowState.Normal, window.WindowState);
                    window.Close();
                    PumpIdle();
                    Assert.False(window.IsVisible, "关闭按钮应隐藏到托盘");
                    Assert.True(window.HasVisibleTrayForTest, "关闭到托盘后托盘图标仍在");
                }
                finally
                {
                    if (window is not null)
                    {
                        window.AllowCloseForShutdown();
                        window.DisposeForSelfTest();
                        try { window.Close(); } catch (InvalidOperationException) { }
                    }
                }
            });
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
