using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Hn.Desktop.Diagnostics;
using Hn.Desktop.Engine;
using Hn.Desktop.SelfTest;

namespace Hn.Desktop;

/// <summary>
/// 应用入口：
///   · 默认：显示一屏主窗口（无打印能力，只有引擎页序预演/页数读取）；
///   · <c>--selftest</c>：无头跑断言，exit code 判死（0 全过 / 1 任何一条失败）；
///   · <c>--engine-probe</c>：只 ping 引擎并打印人话结果（引擎缺失模拟用；可控失败也 exit 0）；
///   · <c>--render &lt;png&gt;</c>：真文件/真引擎把主窗口渲染成 PNG（夜间证据留档，不依赖屏幕）。
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args ?? Array.Empty<string>();

        if (HasArgument(args, "--selftest"))
        {
            RunSelfTest();
            return;
        }

        if (HasArgument(args, "--engine-probe"))
        {
            Environment.Exit(RunEngineProbe());
            return;
        }

        if (HasArgument(args, "--render"))
        {
            RunRender(args);
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private static bool HasArgument(IEnumerable<string> args, string expected) =>
        args.Any(arg => string.Equals(arg, expected, StringComparison.OrdinalIgnoreCase));

    private static string? ArgumentValue(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    /// <summary><c>--render docs\overnight_cs\ui-render2.png</c>：无头渲染一屏 UI 到 PNG。</summary>
    private void RunRender(IReadOnlyList<string> args)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        TryUseUtf8Console();
        var outputPath = ArgumentValue(args, "--render") ?? Path.Combine("docs", "overnight_cs", "ui-render2.png");

        var frame = new DispatcherFrame();
        var exitCode = 1;
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(async () =>
        {
            try
            {
                exitCode = await UiRenderCommand.RunAsync(outputPath).ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                Console.WriteLine("RENDER FAIL " + exception);
                exitCode = 1;
            }
            finally
            {
                frame.Continue = false;
            }
        }));

        Dispatcher.PushFrame(frame);
        try
        {
            Console.Out.Flush();
        }
        catch (Exception)
        {
            // 无控制台宿主时忽略
        }

        Environment.Exit(exitCode);
    }

    private void RunSelfTest()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        TryUseUtf8Console();

        // 无头：不 Show 窗口，但要让 WPF 消息循环继续泵，好让 await 的引擎调用回来。
        var frame = new DispatcherFrame();
        var exitCode = 1;
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(async () =>
        {
            try
            {
                exitCode = await SelfTestRunner.RunAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                Console.WriteLine("SELFTEST FAIL 未捕获异常: " + exception);
                exitCode = 1;
            }
            finally
            {
                frame.Continue = false;
            }
        }));

        Dispatcher.PushFrame(frame);
        try
        {
            Console.Out.Flush();
        }
        catch (Exception)
        {
            // 无控制台宿主时忽略
        }

        Environment.Exit(exitCode);
    }

    private static int RunEngineProbe()
    {
        TryUseUtf8Console();
        using var gateway = EngineGateway.CreateDefault();
        try
        {
            var ping = gateway.PingAsync().GetAwaiter().GetResult();
            Console.WriteLine(
                $"ENGINE OK engine={ping.Engine} version={ping.Version} apiVersion={ping.ApiVersion} pid={ping.Pid} ops={string.Join(",", ping.Ops)}");
            return 0;
        }
        catch (Exception exception)
        {
            Console.WriteLine("ENGINE HANDLED-FAILURE " + UiErrorText.Describe(exception));
            Console.WriteLine("（已捕获：没有崩溃、没有挂死；exit 0 表示这是一次可控失败）");
            return 0;
        }
    }

    private static void TryUseUtf8Console()
    {
        // WinExe 从管道/终端继承的 stdout 不一定算「控制台」，Console.OutputEncoding 可能不生效，
        // 所以直接给标准输出挂一个 UTF-8 writer（--selftest 的 PASS 文本要能原样读出来）。
        try
        {
            var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
            {
                AutoFlush = true,
            };
            Console.SetOut(writer);
        }
        catch (Exception)
        {
            // 没有可用的标准输出：忽略
        }

        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch (Exception)
        {
            // 某些无控制台宿主会抛，忽略
        }
    }
}
