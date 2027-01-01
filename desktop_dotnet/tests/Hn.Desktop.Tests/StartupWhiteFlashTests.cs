using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Hn.Desktop.Themes;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 启动闪白回归：WPF 原生窗口在首帧渲染前会露出系统白底。
/// 正式启动路径（App.ShowMainWindowWhenFirstFrameReady）必须先在 SourceInitialized 给窗口披上
/// DWM 披风（DWMWA_CLOAK），首帧渲染完成（ContentRendered）后再揭开。
/// </summary>
public sealed class StartupWhiteFlashTests
{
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
    public void Startup_window_stays_cloaked_until_first_frame_is_rendered()
    {
        RunSta(() =>
        {
            _ = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var window = new Window
            {
                Width = 320,
                Height = 200,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                Content = new Border { Background = Brushes.Black, Width = 300, Height = 180 },
            };
            var firstFrame = new DispatcherFrame();
            window.ContentRendered += (_, _) => firstFrame.Continue = false;
            try
            {
                App.ShowMainWindowWhenFirstFrameReady(window);
                Assert.True(window.IsVisible, "启动路径必须显示窗口");
                Assert.True(WindowCloak.IsCloaked(window), "首帧渲染前窗口必须处于 DWM 披风状态，否则会露出系统白底");

                Dispatcher.PushFrame(firstFrame);
                Assert.False(WindowCloak.IsCloaked(window), "首帧渲染完成后必须揭开披风，窗口才会显示");
            }
            finally
            {
                window.Close();
            }
        });
    }
}
