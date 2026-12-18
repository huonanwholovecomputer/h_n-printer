using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Hn.Desktop.SelfTest;

namespace Hn.SelfTestHost;

/// <summary>
/// 独立无头自检宿主（P0-03 从 Hn.Desktop 拆离）：
/// 加载 Hn.Desktop 的 App 资源字典后运行 SelfTestRunner，exit code 判死。
/// 正式发布产物（Hn.Desktop.exe）不再捆绑 SelfTestRunner/PdfFixtures。
/// 用法：dotnet run --project desktop_dotnet\tests\Hn.SelfTestHost
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        UseUtf8Console();
        var app = new Hn.Desktop.App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // 无头：不 Show 窗口，但要让 WPF 消息循环继续泵，好让 await 的引擎调用回来。
        var frame = new DispatcherFrame();
        var exitCode = 1;
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(async () =>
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

        return exitCode;
    }

    private static void UseUtf8Console()
    {
        try
        {
            var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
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
