using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Cloud;
using Hn.Desktop.Cloud;
using Hn.Desktop.Themes;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// 云端任务窗的无头验证（按订单分组版）：
///   --cloud-tasks-probe &lt;工作目录&gt;：未配置态禁用按钮/不建运行时、注入演示行校验按单分组与中文映射；
///   --render-cloud-tasks &lt;png&gt; [--dark]：把窗口内容渲染为 PNG（演示数据，不连接真实云端）。
/// </summary>
internal static class CloudTasksDiagnosticsCommand
{
    private static readonly CloudTaskRow[] SampleRows =
    {
        new() { TaskId = 101, OrderNumber = "TEST-20261221-0001", FileName = "TEST-演示文档.pdf", Source = "wechat", Copies = 2, Duplex = "off", PageRange = "1-2", Status = "待下载" },
        new() { TaskId = 104, OrderNumber = "TEST-20261221-0001", FileName = "TEST-补充材料.docx", Source = "wechat", Copies = 1, Duplex = "on", PageRange = "", Status = "待下载" },
        new() { TaskId = 102, OrderNumber = "TEST-20261221-0002", FileName = "TEST-课堂讲义.docx", Source = "app", Copies = 1, Duplex = "on", PageRange = "", Status = "待下载" },
        new() { TaskId = 103, OrderNumber = "TEST-20261221-0003", FileName = "TEST-实验报告.txt", Source = "local", Copies = 3, Duplex = "off", PageRange = "2-4", Status = "待下载" },
    };

    private static CloudClientOptions Unconfigured(string dir) =>
        new() { Enabled = false, ApiUrl = "https://your-server.com", ClientId = "probe-client", DeviceName = "probe-host" };

    public static int RunProbe(string workDirectory)
    {
        var dir = Path.Combine(Path.GetFullPath(workDirectory), "cloud-tasks-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var checks = 0;
        var failures = new List<string>();
        void Check(string name, bool condition)
        {
            checks++;
            if (!condition)
            {
                failures.Add(name);
                Console.WriteLine("CLOUD TASKS PROBE FAIL " + name);
            }
        }

        CloudTasksWindow window;
        try
        {
            window = new CloudTasksWindow(Unconfigured(dir), dir);
            window.InitializeForDiagnostics();
        }
        catch (Exception exception)
        {
            Console.WriteLine("CLOUD TASKS PROBE FAIL construct: " + exception);
            return 1;
        }

        Check("unconfigured window has no runtime", window.Runtime is null);
        Check("unconfigured text", window.ConnectionText.Text.Contains("未启用"));
        Check("refresh disabled when unconfigured", !window.RefreshButton.IsEnabled);
        Check("add-all disabled when unconfigured", !window.AddAllButton.IsEnabled);
        Check("reject-all disabled when unconfigured", !window.RejectAllButton.IsEnabled);
        Check("order grid empty when unconfigured", window.OrdersGrid.Items.Count == 0);

        window.LoadDiagnosticRows("已连接云端：https://cloud.example.test（演示数据，不联网）", SampleRows, "已加载 4 个演示任务；本窗口只添加/打回，不自动打印。");
        var orders = window.OrdersGrid.Items.Cast<CloudOrderRow>().ToList();
        Check("orders grouped (4 tasks -> 3 orders)", orders.Count == 3);
        Check("same order grouped together", orders[0].FileCount == 2 && orders[0].Tasks.Count == 0);
        Check("order number preserved", orders[0].OrderNumber == "TEST-20261221-0001" && orders[1].OrderNumber == "TEST-20261221-0002");
        Check("source mapped to Chinese", orders[0].SourceText == "微信小程序" && orders[1].SourceText == "手机端" && orders[2].SourceText == "本机");
        Check("no raw english enum leaks", orders.All(o => o.SourceText is "微信小程序" or "手机端" or "本机" or "—"));
        Check("diagnostic enables action buttons", window.RefreshButton.IsEnabled && window.AddAllButton.IsEnabled && window.RejectAllButton.IsEnabled);
        Check("first order selected", window.OrdersGrid.SelectedIndex == 0);

        // 诊断态「添加」只改状态，不联网、不下载。
        orders[0].CanOperate = false;
        orders[0].StatusText = "✅ 已添加到标签页";
        Check("order status is notifiable", orders[0].StatusText.Contains("已添加"));

        try
        {
            if (window.Content is FrameworkElement content)
            {
                content.Measure(new Size(976, 590));
                content.Arrange(new Rect(0, 0, 976, 590));
                content.UpdateLayout();
                Check("content measured", content.ActualWidth > 0 && content.ActualHeight > 0);
            }
            else
            {
                Check("content exists", false);
            }
        }
        catch (Exception exception)
        {
            Check("layout exception: " + exception.Message, false);
        }

        Console.WriteLine($"CLOUD TASKS PROBE {checks - failures.Count}/{checks} OK");
        foreach (var failure in failures)
        {
            Console.WriteLine("  failed: " + failure);
        }

        Console.WriteLine(failures.Count == 0 ? "CLOUD TASKS PROBE OK" : $"CLOUD TASKS PROBE FAIL {failures.Count}");
        return failures.Count == 0 ? 0 : 1;
    }

    public static int RunRender(string outputPath, bool dark)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var workDir = Path.Combine(Path.GetTempPath(), "hn-cloud-tasks-render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            if (dark)
            {
                ThemeManager.ApplyDark(Application.Current, true);
            }

            var window = new CloudTasksWindow(Unconfigured(workDir), workDir);
            window.LoadDiagnosticRows(
                "☁ 已连接云端：https://cloud.example.test（演示数据，不联网）",
                SampleRows,
                "演示：3 个待确认订单（4 个文件）；「添加到新标签页」只下载并入列，不自动打印。");
            // ★ 星号列宽要真实窗口 Loaded + 调度器跑过布局后才分配；移屏 Show 一次再截图。
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000;
            window.Top = -20000;
            window.ShowInTaskbar = false;
            window.Show();
            window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            System.Threading.Thread.Sleep(120);
            window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            if (window.Content is not FrameworkElement content)
            {
                throw new InvalidOperationException("云端任务窗口没有可渲染的内容树");
            }
            var width = (int)Math.Round(window.ActualWidth);
            var height = (int)Math.Round(window.ActualHeight);

            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            var background = new DrawingVisual();
            using (var dc = background.RenderOpen())
            {
                dc.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
            }

            bitmap.Render(background);
            bitmap.Render(window);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoder.Save(stream);
            }

            window.Close();
            Console.WriteLine($"CLOUD TASKS RENDER OK {fullPath} {width}x{height} dark={dark}");
            return 0;
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch (IOException) { }
        }
    }
}
