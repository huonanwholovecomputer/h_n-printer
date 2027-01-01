using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Desktop.Engine;
using Hn.Desktop.Interaction;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// <c>--render-stack &lt;png&gt;</c>：用**演示数据**（<see cref="InteractionSamples"/>）把攒批窗
/// 渲染成 PNG（无头，不 Show 窗口）。只写用户指定的这张图；不打印、不读真实账本、不改配置。
/// </summary>
internal static class StackRenderCommand
{
    public static int Run(string outputPath, bool minSize = false)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var gateway = EngineGateway.CreateDefault();
        var window = new StackWindow(gateway);
        try
        {
            window.ApplyResult(InteractionSamples.Stack());
            window.ApplyQueueResult(InteractionSamples.Queue());
            window.SelectEntry(0);

            if (window.Content is not FrameworkElement content)
            {
                throw new InvalidOperationException("攒批窗没有可渲染的内容树");
            }

            var width = minSize ? 760 : 980;
            var height = minSize ? 460 : 680;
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

            Console.WriteLine($"RENDER-STACK SAVED {fullPath} ({width}x{height}, demo data)");
            return 0;
        }
        finally
        {
            window.Close();
        }
    }
}
