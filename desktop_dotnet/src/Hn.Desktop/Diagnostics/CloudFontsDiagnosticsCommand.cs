using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Cloud;
using Hn.Desktop.Fonts;
using Hn.Desktop.Themes;

namespace Hn.Desktop.Diagnostics;

/// <summary>W4a 云字体库窗口无头验证与渲染（--cloud-fonts-probe / --render-cloud-fonts）。</summary>
internal static class CloudFontsDiagnosticsCommand
{
    private static CloudFontRow[] DemoRows() => new[]
    {
        new CloudFontRow("font-001", "思源黑体", "available", "名字对得上，可一键安装", "TEST-SHA256-PLACEHOLDER", ".ttf", 5_242_880, "seed", 0, false, true),
        new CloudFontRow("font-002", "方正书宋_gbk", "subset", "只有 12 个字形（从 PDF 抽的子集），装了可能仍缺字", "TEST-SHA256-PLACEHOLDER", ".ttf", 1_310_720, "seed", 12, false, false),
        new CloudFontRow("font-003", "ArialMT", "mismatch", "名字对不上（实为 ArialMT），装上也救不了", "TEST-SHA256-PLACEHOLDER", ".ttf", 921_600, "user", 0, false, false),
        new CloudFontRow("", "TEST-未收录字体", "missing", "云端还没有，已上报（等别的设备装上）", "", ".ttf", 0, "", 0, false, false),
        new CloudFontRow("", "TEST-无法修复字体", "unfixable", "云端标记为无法修复", "", ".ttf", 0, "", 0, false, false),
        new CloudFontRow("font-006", "等线", "installed", "本机已经装了这个字体，不用再下", "TEST-SHA256-PLACEHOLDER", ".ttf", 5_452_595, "user", 0, true, false),
    };

    public static int RunProbe(string workDirectory)
    {
        var dir = Path.Combine(Path.GetFullPath(workDirectory), "fonts-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var checks = 0;
        var failures = new List<string>();
        void Check(string name, bool condition)
        {
            checks++;
            if (!condition) failures.Add(name);
            Console.WriteLine((condition ? "OK " : "FAIL ") + name);
        }

        try
        {
            var options = CloudClientOptions.FromConfig(null, dir);
            var window = new CloudFontsWindow(options, dir);
            Check("unconfigured disables refresh", !window.RefreshButton.IsEnabled);
            Check("unconfigured disables install", !window.InstallButton.IsEnabled);
            Check("unconfigured disables report", !window.ReportButton.IsEnabled);
            Check("unconfigured explains no network", window.ConnectionText.Text.Contains("未配置") && window.ConnectionText.Text.Contains("未发起"));
            Check("unconfigured has no rows", window.Rows.Count == 0);

            window.LoadDiagnosticRows(DemoRows(), "诊断清单：6 个字体（未联网）。");
            Check("diagnostic rows loaded", window.Rows.Count == 6);
            Check("grid items bound", window.FontsGrid.Items.Count == 6);
            Check("first row selected", window.FontsGrid.SelectedIndex == 0);
            Check("diagnostic enables actions", window.RefreshButton.IsEnabled && window.InstallButton.IsEnabled && window.ReportButton.IsEnabled);
            Check("diagnostic status visible", window.StatusText.Text.Contains("诊断模式"));
            if (window.Content is FrameworkElement content)
            {
                content.Measure(new Size(940, 560));
                content.Arrange(new Rect(0, 0, 940, 560));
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
            failures.Add("exception: " + exception.Message);
            Console.WriteLine("EXCEPTION " + exception);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }

        Console.WriteLine($"CLOUD FONTS PROBE {checks - failures.Count}/{checks} OK");
        if (failures.Count > 0) Console.WriteLine("FAILURES: " + string.Join("; ", failures));
        return failures.Count == 0 ? 0 : 1;
    }

    public static int RunRender(string outputPath, bool dark)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tempRoot = Path.Combine(Path.GetTempPath(), "hn-fonts-render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            if (dark) ThemeManager.ApplyDark(Application.Current, true);
            var window = new CloudFontsWindow(CloudClientOptions.FromConfig(null, tempRoot), tempRoot);
            window.LoadDiagnosticRows(DemoRows(), "清单来源：网络，共 6 个字体；本机已装 42 个字体族。");
            // ★ 星号列宽（*）要等真实窗口 Loaded + 调度器跑过布局后才会分配；
            //   无头测量/排列（不 Show）只会得到最小宽 20px。这里把窗口移到屏幕外 Show 一次再截图。
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000;
            window.Top = -20000;
            window.ShowInTaskbar = false;
            window.Show();
            window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            System.Threading.Thread.Sleep(120);
            window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            if (window.Content is not FrameworkElement content) throw new InvalidOperationException("云字体窗没有可渲染内容");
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
            using var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
            encoder.Save(stream);
            window.Close();
            Console.WriteLine($"CLOUD FONTS RENDER OK {fullPath} {width}x{height} dark={dark}");
            return 0;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch (IOException) { }
        }
    }
}
