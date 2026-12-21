using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Cloud;
using Hn.Desktop.Cloud;
using Hn.Desktop.Themes;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// W2 云端任务窗的无头验证：
///   --cloud-tasks-probe &lt;工作目录&gt;：构造窗口、验证未配置态禁用按钮/不建运行时、注入演示行校验数据绑定；
///   --render-cloud-tasks &lt;png&gt; [--dark]：把窗口内容渲染为 PNG（演示数据，不连接真实云端）。
/// </summary>
internal static class CloudTasksDiagnosticsCommand
{
    private static readonly CloudTaskRow[] SampleRows =
    {
        new() { TaskId = 101, OrderNumber = "TEST-20261221-0001", FileName = "TEST-演示文档.pdf", Source = "wechat", Copies = 2, Duplex = "off", PageRange = "1-2", Status = "已下载" },
        new() { TaskId = 102, OrderNumber = "TEST-20261221-0002", FileName = "TEST-课堂讲义.docx", Source = "app", Copies = 1, Duplex = "on", PageRange = "", Status = "待下载" },
        new() { TaskId = 103, OrderNumber = "TEST-20261221-0003", FileName = "TEST-实验报告.txt", Source = "local", Copies = 3, Duplex = "off", PageRange = "2-4", Status = "下载失败" },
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
        Check("download disabled when unconfigured", !window.DownloadButton.IsEnabled);
        Check("list empty when unconfigured", window.TasksList.Items.Count == 0);

        window.LoadDiagnosticRows("已连接云端：https://cloud.example.test（演示数据，不联网）", SampleRows, "已加载 3 个演示任务；本窗口只下载，不自动打印。");
        Check("diagnostic rows bound", window.TasksList.Items.Count == 3);
        var rows = window.TasksList.Items.Cast<CloudTaskRow>().ToList();
        Check("task id preserved", rows[0].TaskId == 101 && rows[1].TaskId == 102 && rows[2].TaskId == 103);
        Check("source preserved", rows[0].Source == "wechat" && rows[1].Source == "app" && rows[2].Source == "local");
        Check("copies/duplex/page range preserved", rows[0].Copies == 2 && rows[0].Duplex == "off" && rows[2].PageRange == "2-4");
        Check("status column populated", rows[0].Status == "已下载" && rows[1].Status == "待下载" && rows[2].Status == "下载失败");
        Check("diagnostic disables action buttons", !window.RefreshButton.IsEnabled && !window.DownloadButton.IsEnabled);

        try
        {
            if (window.Content is FrameworkElement content)
            {
                content.Measure(new Size(930, 590));
                content.Arrange(new Rect(0, 0, 930, 590));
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
                "已连接云端：https://cloud.example.test（演示数据，不联网）",
                SampleRows,
                "已加载 3 个演示任务；本窗口只下载，不自动打印。");
            const int width = 930;
            const int height = 590;
            if (window.Content is not FrameworkElement content)
            {
                throw new InvalidOperationException("云端任务窗口没有可渲染的内容树");
            }

            content.Measure(new Size(width, height));
            content.Arrange(new Rect(0, 0, width, height));
            content.UpdateLayout();

            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            var background = new DrawingVisual();
            using (var dc = background.RenderOpen())
            {
                dc.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
            }

            bitmap.Render(background);
            bitmap.Render(content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoder.Save(stream);
            }

            Console.WriteLine($"CLOUD TASKS RENDER OK {fullPath} {width}x{height} dark={dark}");
            return 0;
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch (IOException) { }
        }
    }
}
