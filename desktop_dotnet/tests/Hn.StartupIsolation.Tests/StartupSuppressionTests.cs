using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Hn.Desktop.Preferences;
using Hn.Persistence;

namespace Hn.StartupIsolation.Tests;

public sealed class StartupSuppressionTests
{
    [Fact]
    public void SuppressStartup_skips_occupied_instance_activation_shutdown_main_window_and_startup_writes()
    {
        var tag = "startup-suppression-" + Guid.NewGuid().ToString("N");
        var pythonNames = PythonInstanceNames.ForTests(tag);
        using var pythonHolder = new LegacyPythonSingleInstance(pythonNames);
        Assert.True(pythonHolder.TryAcquire());
        Assert.True(new LegacyPythonSingleInstance(pythonNames).IsOtherInstanceRunning());

        var mutexName = @"Local\HN-Test-StartupMutex-" + Guid.NewGuid().ToString("N");
        using var csharpHolder = SingleInstanceGuard.TryAcquire(mutexName);
        Assert.NotNull(csharpHolder);

        var activateEventName = @"Local\HN-Test-StartupActivate-" + Guid.NewGuid().ToString("N");
        using var csharpActivate = new EventWaitHandle(false, EventResetMode.AutoReset, activateEventName);
        using var pythonActivate = new EventWaitHandle(false, EventResetMode.AutoReset, pythonNames.FrontEventNames[0]);

        var dataDir = Path.Combine(Path.GetTempPath(), "hn-startup-isolation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        var previousDataDir = Environment.GetEnvironmentVariable(AppPaths.DataDirOverrideEnv);
        Environment.SetEnvironmentVariable(AppPaths.DataDirOverrideEnv, dataDir);
        Exception? failure = null;
        var startupObserved = false;
        var shutdownStarted = true;
        var mainWindowIsNull = false;
        var csharpActivated = true;
        var pythonActivated = true;
        var startupFiles = -1;
        try
        {
            var thread = new Thread(() =>
            {
                try
                {
                    var app = new Hn.Desktop.App
                    {
                        SuppressStartup = true,
                        StartupInstanceMutexName = mutexName,
                        StartupActivateEventName = activateEventName,
                        StartupPythonInstanceNames = pythonNames,
                    };
                    // base.OnStartup(e) 会触发 Startup 事件；证明测试确实走到了目标启动路径。
                    app.Startup += (_, _) => startupObserved = true;
                    app.InitializeComponent();
                    app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

                    var deadline = Stopwatch.StartNew();
                    while (!startupObserved && deadline.Elapsed < TimeSpan.FromSeconds(5))
                    {
                        var frame = new DispatcherFrame();
                        Dispatcher.CurrentDispatcher.BeginInvoke(
                            DispatcherPriority.Background,
                            new Action(() => frame.Continue = false));
                        Dispatcher.PushFrame(frame);
                        Thread.Sleep(10);
                    }

                    shutdownStarted = app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished;
                    mainWindowIsNull = app.MainWindow is null;
                    csharpActivated = csharpActivate.WaitOne(0);
                    pythonActivated = pythonActivate.WaitOne(0);
                    startupFiles = Directory.GetFileSystemEntries(dataDir).Length;
                    if (!shutdownStarted)
                    {
                        app.Shutdown();
                    }
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "启动隔离 WPF 探针超时");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirOverrideEnv, previousDataDir);
            try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        Assert.Null(failure);
        Assert.True(startupObserved, "OnStartup 没有被触发，回归测试未覆盖目标路径");
        Assert.False(shutdownStarted, "SuppressStartup=true 时不应触发 Application.Shutdown");
        Assert.True(mainWindowIsNull, "SuppressStartup=true 时不应创建正式 MainWindow");
        Assert.False(csharpActivated, "SuppressStartup=true 时不应向 C# 单实例激活事件发信号");
        Assert.False(pythonActivated, "SuppressStartup=true 时不应向 Python 前端事件发信号");
        Assert.Equal(0, startupFiles);
    }
}
