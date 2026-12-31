using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Core.Batching;
using Hn.Desktop.Interaction;
using Hn.Desktop.Themes;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// 拆单打印常驻窗 6 阶段 × 深/浅主题离屏渲染（不碰打印机、不启动主窗口）：
/// <c>--render-split-dialogs &lt;out-dir&gt;</c>。
/// 主目录 = 深色主题 6 张；子目录 light/ = 浅色主题同名 6 张。套真实 ThemeManager / Tokens，
/// 数据与 Python render_split_dialogs.py 同一单（60 页单面 + 416 页双面 = 268 张里 60 张空白）。
/// </summary>
internal static class SplitDialogsRenderCommand
{
    private static readonly (string FileName, Action<SplitPrintDialog> Setup)[] Stages =
    {
        ("01_空白页拆单_询问.png", dialog => dialog.ShowBlankAsk(AskPayload())),
        ("02_空白页拆单_打印单面组.png", dialog =>
        {
            dialog.ShowBlankPrinting("simplex", new SplitBlankPrintingPayload(1, 60), TimeSpan.FromSeconds(18));
            dialog.SetProgress(34, 476);
        }),
        ("03_空白页拆单_取走确认.png", dialog =>
        {
            dialog.ShowBlankAsk(AskPayload());
            dialog.ShowBlankPrinting("simplex", new SplitBlankPrintingPayload(1, 60), TimeSpan.FromSeconds(60));
            dialog.SetProgress(60, 476);
            dialog.ShowBlankPickup(new SplitBlankPickupPayload(1, 60, ManualDuplex: true));
        }),
        ("04_空白页拆单_打印双面组.png", dialog =>
        {
            dialog.ShowBlankPrinting("rest", new SplitBlankPrintingPayload(1, 208), TimeSpan.FromSeconds(102));
            dialog.SetProgress(196, 476);
        }),
        ("05_大作业分块_第1块打印中.png", dialog =>
        {
            dialog.ShowBigJobPrinting(new SplitBigJobPrintingPayload(1, 6, 40, 220), TimeSpan.FromSeconds(12));
            dialog.SetProgress(18, 220);
        }),
        ("06_大作业分块_第1块出完_待确认第2块.png", dialog =>
        {
            dialog.ShowBigJobPrinting(new SplitBigJobPrintingPayload(1, 6, 40, 220), TimeSpan.FromSeconds(12));
            dialog.SetProgress(40, 220);
            dialog.ShowBigJobWait(new SplitBigJobWaitPayload(1, 6, 2, 40, 40, 220, Drained: true));
        }),
    };

    public static int Run(string outputDirectory)
    {
        var root = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(root);
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var darkDir = root;
        var lightDir = Path.Combine(root, "light");
        Directory.CreateDirectory(lightDir);
        RenderTheme(app, darkDir, dark: true);
        RenderTheme(app, lightDir, dark: false);
        Console.WriteLine($"SPLIT DIALOG RENDER OK {root} (6 stages x 2 themes)");
        return 0;
    }

    private static SplitBlankAskPayload AskPayload()
    {
        var stat = BlankSplit.Summarize(new[]
        {
            new FileEntry("课程设计报告_60页单面.pdf", Enumerable.Range(1, 60).ToArray(), duplex: false),
            new FileEntry("实验报告_416页双面.pdf", Enumerable.Range(1, 416).ToArray()),
        });
        return new SplitBlankAskPayload(
            Hint: BlankSplit.Describe(stat, 0.40, 30),
            Percent: stat.Percent,
            Sheets: stat.Sheets,
            Blanks: stat.Blanks,
            Singles: stat.SimplexLabels.Count,
            Duplex: stat.DuplexLabels.Count,
            ManualDuplex: true,
            Threshold: 0.40,
            MinBlanks: 30);
    }

    private static void RenderTheme(Application app, string outDir, bool dark)
    {
        ThemeManager.ApplyDark(app, dark);
        Pump();
        foreach (var (fileName, setup) in Stages)
        {
            var dialog = new SplitPrintDialog
            {
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
            };
            setup(dialog);
            dialog.Show();
            Pump();
            dialog.UpdateLayout();
            Pump();
            var width = Math.Max(1, (int)Math.Round(dialog.ActualWidth));
            var height = Math.Max(1, (int)Math.Round(dialog.ActualHeight));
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
            var path = Path.Combine(outDir, fileName);
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoder.Save(stream);
            }

            Console.WriteLine($"{path} {width}x{height} dark={(dark ? "true" : "false")}");
            dialog.CloseForShutdown();
            Pump();
        }
    }

    private static void Pump()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }
}
