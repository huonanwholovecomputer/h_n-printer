using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Hn.Desktop.Engine;
using Hn.Desktop.SelfTest;

namespace Hn.Desktop;

/// <summary>
/// 应用入口：
///   · 默认：显示一屏主窗口（无打印能力，只有引擎页序预演）；
///   · <c>--selftest</c>：无头跑断言，exit code 判死（0 全过 / 1 任何一条失败）；
///   · <c>--engine-probe</c>：只 ping 引擎并打印人话结果（引擎缺失模拟用；可控失败也 exit 0）；
///   · <c>--render &lt;png&gt;</c>：把主窗口渲染成 PNG（不依赖屏幕是否可见，用于夜间证据留档）。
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

        if (TryGetArgumentValue(args, "--render", out var renderPath))
        {
            RenderSnapshot(renderPath);
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private static bool HasArgument(IEnumerable<string> args, string expected) =>
        args.Any(arg => string.Equals(arg, expected, StringComparison.OrdinalIgnoreCase));

    private static bool TryGetArgumentValue(IEnumerable<string> args, string name, out string value)
    {
        value = string.Empty;
        var list = args as string[] ?? args.ToArray();
        for (var i = 0; i < list.Length - 1; i++)
        {
            if (string.Equals(list[i], name, StringComparison.OrdinalIgnoreCase))
            {
                value = list[i + 1];
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 把主窗口用 <see cref="RenderTargetBitmap"/> 渲染成 PNG。
    /// 用途：夜间无人值守时留一眼「布局是不是真的搭起来了」的证据 —— 屏幕锁屏/黑屏也能出图，
    /// 因为渲染走的是 WPF 自己的视觉树，不依赖桌面合成器。不是验收判据。
    /// </summary>
    private void RenderSnapshot(string path)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        TryUseUtf8Console();

        try
        {
            var window = new MainWindow { Width = 1280, Height = 820, WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
            MainWindow = window;
            window.Show();
            window.UpdateLayout();

            // 等一轮布局/绑定 settle（ApplicationIdle 之后视觉树才是最终状态）。
            var frame = new DispatcherFrame();
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);

            var width = (int)Math.Ceiling(window.ActualWidth <= 0 ? window.Width : window.ActualWidth);
            var height = (int)Math.Ceiling(window.ActualHeight <= 0 ? window.Height : window.ActualHeight);
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            var fullPath = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using (var stream = File.Create(fullPath))
            {
                encoder.Save(stream);
            }

            Console.WriteLine($"RENDER OK {width}x{height} -> {fullPath}");
            window.Close();
            Environment.Exit(0);
        }
        catch (Exception exception)
        {
            Console.WriteLine("RENDER FAIL " + exception.GetType().Name + ": " + exception.Message);
            Environment.Exit(1);
        }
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
