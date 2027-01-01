using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Hn.Desktop.Preferences;
using Hn.Desktop.Themes;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 主窗口位置回归：离屏诊断/测试窗口关闭不得写 window_state.json；保存的 -20000,-20000 离屏记录
/// 启动时必须忽略，保持 XAML 默认 CenterScreen，而不是被夹到 (0,0) 贴左上角。
/// </summary>
public sealed class WindowPlacementStartupTests
{
    private static void PumpIdle() =>
        Dispatcher.CurrentDispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle);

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

    private static void EnsureWpfResources(Application app)
    {
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
        ThemeManager.ApplyDark(app, false);
    }

    [Fact]
    public void Offscreen_window_close_does_not_persist_corrupted_window_position()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-window-save-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "print_config.json"), "{}", new UTF8Encoding(false));
        try
        {
            RunSta(() =>
            {
                var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                EnsureWpfResources(app);
                var window = new MainWindow
                {
                    SprintDataDirectory = dir,
                    SuppressLoadedSideEffects = true,
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -20000,
                    Top = -20000,
                };
                try
                {
                    window.Show();
                    PumpIdle();
                    Assert.True(window.IsVisible);
                }
                finally
                {
                    window.Close();
                }

                Assert.False(File.Exists(Path.Combine(dir, "window_state.json")),
                    "离屏窗口关闭不应把 -20000 位置写进 window_state.json");
            });
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void Offscreen_saved_placement_is_ignored_so_startup_stays_centered()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-window-load-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "print_config.json"), "{}", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "window_state.json"),
            "{\"main_window\":{\"left\":-20000,\"top\":-20000,\"width\":1220,\"height\":900,\"maximized\":false}}",
            new UTF8Encoding(false));
        var oldOverride = Environment.GetEnvironmentVariable(AppPaths.DataDirOverrideEnv);
        try
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirOverrideEnv, dir);
            RunSta(() =>
            {
                var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                EnsureWpfResources(app);
                var window = new MainWindow
                {
                    SprintDataDirectory = dir,
                    SuppressLoadedSideEffects = true,
                    ShowInTaskbar = false,
                };
                try
                {
                    Assert.Equal(WindowStartupLocation.CenterScreen, window.WindowStartupLocation);
                    Assert.True(double.IsNaN(window.Left));
                    Assert.False(window.WindowState == WindowState.Maximized);
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirOverrideEnv, oldOverride);
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
