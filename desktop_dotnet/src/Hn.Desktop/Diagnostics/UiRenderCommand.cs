using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Desktop.Engine;
using Hn.Desktop.SelfTest;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// <c>--render &lt;png 路径&gt;</c>：用真引擎、真 PDF 样本把整屏 UI 渲染成 PNG（无头，不 Show 窗口）。
/// 不打印、不写配置；只写用户指定的这张图。
/// </summary>
internal static class UiRenderCommand
{
    public static async Task<int> RunAsync(string outputPath)
    {
        var repositoryRoot = EngineGateway.FindRepositoryRoot() ?? Directory.GetCurrentDirectory();
        var fullPath = Path.IsPathRooted(outputPath)
            ? outputPath
            : Path.GetFullPath(Path.Combine(repositoryRoot, outputPath));
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var fixtures = PdfFixtures.Create();
        var window = new MainWindow();
        try
        {
            // 真文件、真页数（pdf.inspect）、真两趟预演（plan.duplex）——图里不放假数据。
            await window.AddPathsAsync(new[]
            {
                fixtures.OnePagePath,
                fixtures.SevenPagePath,
                fixtures.ThirtyOnePagePath,
            }).ConfigureAwait(true);
            await window.RunPreviewAsync().ConfigureAwait(true);

            const int width = 1220;
            const int height = 788;
            if (window.Content is not FrameworkElement content)
            {
                throw new InvalidOperationException("窗口没有可渲染的内容树");
            }

            content.Measure(new Size(width, height));
            content.Arrange(new Rect(0, 0, width, height));
            content.UpdateLayout();

            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
            encoder.Save(stream);

            Console.WriteLine($"RENDER SAVED {fullPath} ({width}x{height})");
            return 0;
        }
        finally
        {
            window.DisposeForSelfTest();
        }
    }
}
