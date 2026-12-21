using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Desktop.Preferences;
using Hn.Desktop.Settings;
using Hn.Desktop.Themes;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// W4a 日志管理窗的无头验证：
///   --logs-probe &lt;工作目录&gt;：写演示日志、构造 LogsWindow、校验文件列表/内容/汇总；
///   --render-logs &lt;png&gt; [--dark]：渲染日志管理窗（演示日志，不读真实 %APPDATA%）。
/// </summary>
internal static class LogsDiagnosticsCommand
{
    private static string Prepare(string root)
    {
        var dir = Path.Combine(Path.GetFullPath(root), "logs-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var day1 = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.FromHours(8));
        var day2 = new DateTimeOffset(2026, 12, 21, 10, 15, 0, TimeSpan.FromHours(8));
        DesktopLog.Append(dir, "TEST-日志内容-旧 启动：设置已加载", day1);
        DesktopLog.Append(dir, "TEST-日志内容-最新 云端已连接", day2);
        DesktopLog.Append(dir, "token=SECRET-SHOULD-NOT-APPEAR 已脱敏", day2);
        var old = DesktopLog.FileForDay(dir, day1);
        File.SetLastWriteTimeUtc(old, day2.UtcDateTime.AddDays(-40));
        return dir;
    }

    public static int RunProbe(string workDirectory)
    {
        var dir = Prepare(workDirectory);
        var checks = 0;
        var failures = new List<string>();
        void Check(string name, bool condition)
        {
            checks++;
            if (!condition)
            {
                failures.Add(name);
                Console.WriteLine("LOGS PROBE FAIL " + name);
            }
        }

        LogsWindow window;
        try
        {
            window = new LogsWindow(dir);
            window.InitializeForDiagnostics();
        }
        catch (Exception exception)
        {
            Console.WriteLine("LOGS PROBE FAIL construct: " + exception);
            return 1;
        }

        Check("two daily logs listed", window.Rows.Count == 2);
        Check("newest log selected", window.LogFilesList.SelectedIndex == 0);
        Check("newest content shown", window.LogContentBox.Text.Contains("TEST-日志内容-最新"));
        Check("secret scrubbed in displayed content", !window.LogContentBox.Text.Contains("SECRET-SHOULD-NOT-APPEAR") && window.LogContentBox.Text.Contains("token=***"));
        Check("summary shows directory and count", window.SummaryText.Text.Contains("logs") && window.SummaryText.Text.Contains("共 2 个文件"));
        Check("list bound two rows", window.LogFilesList.Items.Count == 2);
        Check("status text present", window.StatusText.Text.Contains("仅保存在本机"));
        try
        {
            if (window.Content is FrameworkElement content)
            {
                content.Measure(new Size(870, 520));
                content.Arrange(new Rect(0, 0, 870, 520));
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

        Console.WriteLine($"LOGS PROBE {checks - failures.Count}/{checks} OK");
        Console.WriteLine(failures.Count == 0 ? "LOGS PROBE OK" : $"LOGS PROBE FAIL {failures.Count}");
        return failures.Count == 0 ? 0 : 1;
    }

    public static int RunRender(string outputPath, bool dark)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var tempRoot = Path.Combine(Path.GetTempPath(), "hn-logs-render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            if (dark) ThemeManager.ApplyDark(Application.Current, true);
            var dir = Prepare(tempRoot);
            var window = new LogsWindow(dir);
            window.InitializeForDiagnostics();
            const int width = 870;
            const int height = 520;
            if (window.Content is not FrameworkElement content)
            {
                throw new InvalidOperationException("日志窗没有可渲染内容");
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
            using var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
            encoder.Save(stream);
            Console.WriteLine($"LOGS RENDER OK {fullPath} {width}x{height} dark={dark}");
            return 0;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch (IOException) { }
        }
    }
}
