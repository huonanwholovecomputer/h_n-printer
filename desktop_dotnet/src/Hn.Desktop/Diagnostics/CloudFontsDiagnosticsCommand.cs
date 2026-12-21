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
        new CloudFontRow("font-001", "思源黑体", "available", "可安装到当前用户", "TEST-SHA256-PLACEHOLDER", ".ttf"),
        new CloudFontRow("font-002", "方正书宋_gbk", "subset", "子集字体，仅含 12 个字形（不可安装）", "TEST-SHA256-PLACEHOLDER", ".ttf"),
        new CloudFontRow("font-003", "ArialMT", "mismatch", "名称与内容不符（不可安装）", "TEST-SHA256-PLACEHOLDER", ".ttf"),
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

            window.LoadDiagnosticRows(DemoRows(), "诊断清单：3 个字体（未联网）。");
            Check("diagnostic rows loaded", window.Rows.Count == 3);
            Check("grid items bound", window.FontsGrid.Items.Count == 3);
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
            window.LoadDiagnosticRows(DemoRows(), "清单来源：网络，共 3 个字体；本机已装 42 个字体族。");
            const int width = 940;
            const int height = 560;
            if (window.Content is not FrameworkElement content) throw new InvalidOperationException("云字体窗没有可渲染内容");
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
            Console.WriteLine($"CLOUD FONTS RENDER OK {fullPath} {width}x{height} dark={dark}");
            return 0;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch (IOException) { }
        }
    }
}
