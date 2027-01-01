using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Desktop.Batch;
using Hn.Desktop.Cloud;
using Hn.Desktop.Themes;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// M2 下单工作台无头真渲染：<c>--render-publisher &lt;png&gt; [--dark]</c>。
/// 使用临时数据目录与合成样例行（不访问网络、不写真实 %APPDATA%）：
///   1) 彩色 + 每版 2 页 + 2 份非对照；
///   2) 纯黑白 + 每版 4 页 + 3 份对照；
///   3) 页数尚未确定 → 复制价格/复制计费明细按钮禁用（中文 tooltip 由回归测试覆盖）。
/// </summary>
internal static class PublisherDiagnosticsCommand
{
    public static int RunRender(string outputPath, bool dark, bool minSize = false)
    {
        var fullPath = Path.IsPathRooted(outputPath)
            ? outputPath
            : Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), outputPath));
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var workDir = Path.Combine(Path.GetTempPath(), "hn-m2-publisher-render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            if (dark)
            {
                ThemeManager.ApplyDark(Application.Current, true);
            }

            var colorPdf = Path.Combine(workDir, "TEST-彩色海报.pdf");
            File.WriteAllBytes(colorPdf, PdfFixtures.BuildMinimalPdf(8, Array.Empty<int>()));
            var monoPdf = Path.Combine(workDir, "TEST-会议资料.pdf");
            File.WriteAllBytes(monoPdf, PdfFixtures.BuildMinimalPdf(12, Array.Empty<int>()));
            var pendingPdf = Path.Combine(workDir, "TEST-等待测页.pdf");
            File.WriteAllBytes(pendingPdf, "%PDF-1.4\n% not a complete document\n"u8.ToArray());

            var rows = new[]
            {
                new FileRow(colorPdf)
                {
                    PageCountText = "8", CopiesText = "2", AgentDuplex = "on",
                    ColorMode = "color", PagesPerSheet = 2, Collate = false,
                },
                new FileRow(monoPdf)
                {
                    PageCountText = "12", CopiesText = "3", AgentDuplex = "on",
                    ColorMode = "bw", PagesPerSheet = 4, Collate = true,
                },
                new FileRow(pendingPdf)
                {
                    CopiesText = "1", AgentDuplex = "off",
                    ColorMode = "grayscale", PagesPerSheet = 1, Collate = true,
                },
            };

            var dialog = new PublisherSubmitWindow(workDir, rows, new BatchOptions(), initialPage: 0, suppressNetwork: true);
            try
            {
                dialog.ConfigureTestIdentity(cloudEnabled: true, clientId: "SELF-PC", token: "TEST-TOKEN", ownerName: "示例门店");
                dialog.SaveLastTargetId("");
                dialog.ApplyServerLoaded(
                    new JsonObject
                    {
                        ["server_time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                        ["tz"] = "Asia/Shanghai",
                    },
                    new[]
                    {
                        new JsonObject { ["client_id"] = "SELF-PC", ["label"] = "本机工作台", ["online"] = true, ["auto_duplex"] = true, ["sched_proto"] = 1 },
                        new JsonObject { ["client_id"] = "HOST-COLOR", ["label"] = "彩色激光主机", ["online"] = true, ["auto_duplex"] = true, ["sched_proto"] = 1 },
                    },
                    new JsonObject { ["owner_name"] = "示例门店" },
                    new JsonObject
                    {
                        ["simplex_price"] = 0.30,
                        ["duplex_price"] = 0.40,
                        ["color_simplex_price"] = 0.40,
                        ["color_duplex_price"] = 0.60,
                        ["cover_page_price"] = 0.10,
                    });

                if (minSize)
                {
                    dialog.Width = dialog.MinWidth;
                    dialog.Height = dialog.MinHeight;
                }

                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Left = -20000;
                dialog.Top = -20000;
                dialog.ShowInTaskbar = false;
                dialog.Show();
                dialog.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                System.Threading.Thread.Sleep(120);
                dialog.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                dialog.UpdateLayout();

                if (dialog.Content is not FrameworkElement)
                {
                    throw new InvalidOperationException("下单工作台没有可渲染的内容");
                }

                var width = (int)Math.Round(dialog.ActualWidth);
                var height = (int)Math.Round(dialog.ActualHeight);
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                var background = new DrawingVisual();
                using (var dc = background.RenderOpen())
                {
                    dc.DrawRectangle(dialog.Background, null, new Rect(0, 0, width, height));
                }

                bitmap.Render(background);
                bitmap.Render(dialog);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    encoder.Save(stream);
                }

                Console.WriteLine($"PUBLISHER RENDER SAVED {fullPath} ({width}x{height})");
                return 0;
            }
            finally
            {
                dialog.Close();
            }
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
