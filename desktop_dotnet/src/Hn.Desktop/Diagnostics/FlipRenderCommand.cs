using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Desktop.Interaction;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// <c>--render-flip &lt;png&gt; [--at 秒]</c>：把「翻纸窗预演」按给定的第 1 趟已用秒数渲染成 PNG。
/// 用假时钟，所以截图可复现（默认 9 秒 = 按钮还锁着、倒计时 00:29 → 00:20 的那一刻）。
/// 不 Show 窗口、不打印、不写配置。
/// </summary>
internal static class FlipRenderCommand
{
    public static int Run(string outputPath, double atSeconds)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var now = 0.0;                      // 先让 announce 在 0 秒起跑，再把时钟拨到目标时刻
        var window = new FlipSimulatorWindow(() => now, autoTick: false);
        try
        {
            now = atSeconds;
            window.Refresh();
            if (window.Content is not FrameworkElement content)
            {
                throw new InvalidOperationException("翻纸窗没有可渲染的内容树");
            }

            const int width = 700;
            const int height = 410;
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

            Console.WriteLine($"RENDER-FLIP SAVED {fullPath} ({width}x{height}, at={atSeconds:0.###}s)");
            return 0;
        }
        finally
        {
            // 未 Show 的窗口直接丢给 GC；这里只停掉可能存在的定时器。
            window.Close();
        }
    }
}
