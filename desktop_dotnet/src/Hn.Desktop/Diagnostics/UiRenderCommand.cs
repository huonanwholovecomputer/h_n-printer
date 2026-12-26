using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Desktop.Engine;
using Hn.Desktop.Themes;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// <c>--render &lt;png 路径&gt;</c>：用真引擎、真 PDF 样本把整屏 UI 渲染成 PNG（无头，不 Show 窗口）。
/// 可选 <c>--dark</c>（深色主题）与 <c>--no-preview</c>（不跑预演，渲染默认折叠状态）。
/// 不打印、不写配置；只写用户指定的这张图。
/// </summary>
internal static class UiRenderCommand
{
    public static async Task<int> RunAsync(string outputPath, bool dark = false, bool runPreview = true)
    {
        var repositoryRoot = Directory.GetCurrentDirectory();
        var fullPath = Path.IsPathRooted(outputPath)
            ? outputPath
            : Path.GetFullPath(Path.Combine(repositoryRoot, outputPath));
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var fixtures = PdfFixtures.Create();
        if (dark)
        {
            ThemeManager.ApplyDark(Application.Current, true);
        }

        // 渲染快照固定使用当前默认主题/默认窗口几何，不读取用户的主题/窗口状态（--dark 仍由参数控制）。
        var window = new MainWindow(loadPreferences: false);
        try
        {
            // 真文件、真页数（pdf.inspect）、真两趟预演（plan.duplex）——图里不放假数据。
            await window.AddPathsAsync(new[]
            {
                fixtures.OnePagePath,
                fixtures.SevenPagePath,
                fixtures.ThirtyOnePagePath,
            }).ConfigureAwait(true);
            if (runPreview)
            {
                await window.RunPreviewAsync().ConfigureAwait(true);
            }

            // 与 MainWindow 默认窗口（1220×900）一致。星号列宽要等窗口真实 Loaded /
            // 调度器跑过布局后才分配，否则无头测量会把 * 列压成 20px；这里移屏 Show 一次再截图。
            window.SuppressLoadedSideEffects = true;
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
                throw new InvalidOperationException("窗口没有可渲染的内容树");
            }
            var width = (int)Math.Round(window.ActualWidth);
            var height = (int)Math.Round(window.ActualHeight);

            // 先铺窗口底色再叠内容：只渲染 window.Content 时未绘制区域是透明的，
            // 浅色主题下看图器会把透明显示成黑色（一部分黑一部分白）。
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

            Console.WriteLine($"RENDER SAVED {fullPath} ({width}x{height})");
            return 0;
        }
        finally
        {
            window.DisposeForSelfTest();
        }
    }
}
