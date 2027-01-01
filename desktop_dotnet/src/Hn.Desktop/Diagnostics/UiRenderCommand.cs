using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Core.Presentation;
using Hn.Desktop.Batch;
using Hn.Desktop.Engine;
using Hn.Desktop.Themes;
using Hn.Documents.Presentation;
using Hn.Persistence;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// <c>--render &lt;png 路径&gt;</c>：用真引擎、真 PDF 样本把整屏 UI 渲染成 PNG（无头，不 Show 窗口）。
/// 可选 <c>--dark</c>（深色主题）与 <c>--no-preview</c>（不跑预演，渲染默认折叠状态）。
/// 不打印、不写配置；只写用户指定的这张图。
/// </summary>
internal static class UiRenderCommand
{
    public static async Task<int> RunAsync(string outputPath, bool dark = false, bool runPreview = true, bool m2Showcase = false, bool m3Showcase = false, bool minSize = false)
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
        string? tempDataDir = null;
        if (dark)
        {
            ThemeManager.ApplyDark(Application.Current, true);
        }

        // 渲染快照固定使用当前默认主题/默认窗口几何，不读取用户的主题/窗口状态（--dark 仍由参数控制）。
        var window = new MainWindow(loadPreferences: false);
        try
        {
            if (m2Showcase && !m3Showcase)
            {
                tempDataDir = Path.Combine(Path.GetTempPath(), "hn-m2-render-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDataDir);
                var configPath = Path.Combine(tempDataDir, "print_config.json");
                File.WriteAllText(configPath,
                    "{\"simplex_price\":0.2,\"duplex_price\":0.3,\"color_simplex_price\":0.4,\"color_duplex_price\":0.6,"
                    + "\"default_task_options\":{\"color_mode\":\"color\",\"pages_per_sheet\":4,\"collate\":false}}",
                    new UTF8Encoding(false));
                PrinterProfileStore.WriteFile(
                    PrinterProfileStore.ProfilesPathFor(configPath),
                    new Dictionary<string, PrinterProfile>
                    {
                        ["示例黑白激光"] = new PrinterProfile { SupportsColor = false, DefaultColorMode = "", Note = "渲染示例（临时配置）" },
                    });
                window.SprintDataDirectory = tempDataDir;
                window.PrinterBox.ItemsSource = new[] { "（系统默认打印机）", "示例黑白激光" };
                window.PrinterBox.SelectedIndex = 1;
                // 仅 M2 展示图：临时加高并收起备注区，保证「彩色 / 每版 4 页 / 多份对照 / 灰显封面单面」同屏可见。
                window.Height = 1045;
                window.NotesPanelBorder.Visibility = Visibility.Collapsed;
                window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }

            if (m3Showcase)
            {
                // M3 展示图：演示文稿版式面板（幻灯片 + 每版 4 页=讲义 + 水平 + 自动 + 加框/隐藏），
                // 不启动任何真实 Office 转换：直接构造 FileRow、回填页数、置 applied=当前（无待应用红字）。
                tempDataDir = Path.Combine(Path.GetTempPath(), "hn-m3-render-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDataDir);
                var configPath = Path.Combine(tempDataDir, "print_config.json");
                File.WriteAllText(configPath,
                    "{\"simplex_price\":0.2,\"duplex_price\":0.3,\"color_simplex_price\":0.4,\"color_duplex_price\":0.6,"
                    + "\"default_task_options\":{\"ppt_layout\":\"slides\",\"ppt_slides_per_page\":4,"
                    + "\"ppt_handout_order\":\"horizontal\",\"ppt_handout_orientation\":\"auto\"}}",
                    new UTF8Encoding(false));
                window.SprintDataDirectory = tempDataDir;
                // 展示图使用固定可用性（仅探测/展示，不启动 Office）；确保引擎提示为中文可用列表。
                window.PptAvailabilityProvider = () => new PptEngineAvailability(true, true, true);
                window.PptAuthorEngineProvider = _ => "";
                window.PrinterBox.ItemsSource = new[] { "（系统默认打印机）" };
                window.PrinterBox.SelectedIndex = 0;
                window.Height = 1100;
                window.NotesPanelBorder.Visibility = Visibility.Collapsed;

                var showcasePath = Path.Combine(tempDataDir, "示例演示文稿.pptx");
                // 最小空 ZIP 头（不是可打印 PPT，仅用于行显示/面板演示；不会触发 Office 转换）。
                File.WriteAllBytes(showcasePath, new byte[] { 0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
                var pptRow = new FileRow(showcasePath, showcasePath)
                {
                    CopiesText = "1",
                    AgentDuplex = "on",
                    ColorMode = "color",
                };
                pptRow.AgentPptOptionsJson = PptOptions.ToJson(new PptLayoutOptions
                {
                    Layout = PptOptions.LayoutHandouts,
                    SlidesPerPage = 4,
                    HandoutOrder = PptOptions.OrderHorizontal,
                    HandoutOrientation = PptOptions.OrientationAuto,
                    FrameSlides = true,
                    PrintHidden = true,
                }).ToJsonString();
                pptRow.PptDefaults = window.ReadDefaultTaskOptions();
                pptRow.PptEngine = PptOptions.EnginePowerPoint;
                pptRow.ApplyInspect(6);
                pptRow.MarkPptApplied(pptRow.PptEffectiveSignature, PptOptions.EnginePowerPoint);
                window.Files.Add(pptRow);
                window.FileList.SelectedItems.Clear();
                window.FileList.SelectedItem = pptRow;
                window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            else
            {
                // 真文件、真页数（pdf.inspect）、真两趟预演（plan.duplex）——图里不放假数据。
                await window.AddPathsAsync(new[]
                {
                    fixtures.OnePagePath,
                    fixtures.SevenPagePath,
                    fixtures.ThirtyOnePagePath,
                }).ConfigureAwait(true);
                if (m2Showcase && window.Files.Count >= 2)
                {
                    // M2 示例：彩色 + N-up 4 + 份数 2 + 非对照（7 页 → 2 版，非对照可用且已选）；
                    // 选中的行让右侧面板展示颜色/每版页数/多份对照与 N-up>1 时灰显的封面单面区。
                    var showcaseRow = window.Files[1];
                    showcaseRow.CopiesText = "2";
                    showcaseRow.AgentDuplex = "on";
                    showcaseRow.ColorMode = "color";
                    showcaseRow.PagesPerSheet = 4;
                    showcaseRow.Collate = false;
                    window.FileList.SelectedItems.Clear();
                    window.FileList.SelectedItems.Add(showcaseRow);
                }
            }

            if (runPreview)
            {
                await window.RunPreviewAsync().ConfigureAwait(true);
            }

            // 与 MainWindow 默认窗口（1220×900）一致。星号列宽要等窗口真实 Loaded /
            // 调度器跑过布局后才分配，否则无头测量会把 * 列压成 20px；这里移屏 Show 一次再截图。
            window.SuppressLoadedSideEffects = true;
            if (minSize)
            {
                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
            }

            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000;
            window.Top = -20000;
            window.ShowInTaskbar = false;
            window.Show();
            window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            System.Threading.Thread.Sleep(120);
            window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            if (m3Showcase)
            {
                // M3 展示图：右侧参数较长，滚动到演示文稿版式面板，确保 PPT 控件/引擎提示同屏可见。
                window.PptLayoutGroup.BringIntoView();
                window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var scroll = FindAncestor<System.Windows.Controls.ScrollViewer>(window.PptLayoutGroup);
                if (scroll is not null)
                {
                    var anchor = window.PptLayoutGroup.TranslatePoint(new Point(0, 0), scroll);
                    scroll.ScrollToVerticalOffset(scroll.VerticalOffset + anchor.Y - 6);
                }
                window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
            }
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
            if (tempDataDir is not null)
            {
                try { Directory.Delete(tempDataDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>
    /// <c>--render-readme &lt;png 路径&gt; [--dark|--light]</c>：用真实 WPF 主窗口 + 一组虚构订单数据离屏渲染 README 演示图。
    /// 不连云端、不打印、不触碰真实 %APPDATA% 配置。
    /// </summary>
    public static Task<int> RunReadmeAsync(string outputPath, bool dark = true)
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

        var tempDataDir = Path.Combine(Path.GetTempPath(), "hn-readme-render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDataDir);

        ThemeManager.ApplyDark(Application.Current, dark);
        var window = new MainWindow(loadPreferences: false);
        try
        {
            var configPath = Path.Combine(tempDataDir, "print_config.json");
            File.WriteAllText(configPath,
                "{\"simplex_price\":0.3,\"duplex_price\":0.4,\"color_simplex_price\":0.6,\"color_duplex_price\":0.9,"
                + "\"cover_page_price\":0.1,\"cloud_members\":[\"张伟\",\"李娜\",\"王芳\"],\"cloud_owner_name\":\"张伟\","
                + "\"delivery_locations\":[\"1号楼北楼\",\"2号楼南楼\"],\"delivery_percentages\":{\"1号楼北楼\":0,\"2号楼南楼\":5},"
                + "\"urgency_prices\":{\"低\":0,\"中\":1,\"高\":2}}",
                new UTF8Encoding(false));
            PrinterProfileStore.WriteFile(
                PrinterProfileStore.ProfilesPathFor(configPath),
                new Dictionary<string, PrinterProfile>
                {
                    ["HP LaserJet 1020"] = new PrinterProfile
                    {
                        AutoDuplex = false,
                        CapabilitySource = "manual",
                        ManualDuplex = true,
                        SupportsColor = false,
                        DefaultColorMode = "",
                        Note = "README 演示档案（手动双面黑白激光）",
                    },
                });

            window.SprintDataDirectory = tempDataDir;
            window.ApplyCloudPricingJson(new JsonObject
            {
                ["simplex_price"] = 0.3,
                ["duplex_price"] = 0.4,
                ["color_simplex_price"] = 0.6,
                ["color_duplex_price"] = 0.9,
                ["cover_page_price"] = 0.1,
                ["delivery_percentages"] = new JsonObject { ["1号楼北楼"] = 0, ["2号楼南楼"] = 5 },
                ["urgency_prices"] = new JsonObject { ["低"] = 0, ["中"] = 1, ["高"] = 2 },
            }, refreshUi: true);
            window.ApplyCloudMembers(new[] { "张伟", "李娜", "王芳" }, saveToConfig: false, preferredOwner: "张伟");

            window.PrinterBox.ItemsSource = new[] { "HP LaserJet 1020" };
            window.PrinterBox.SelectedIndex = 0;

            var today = DateTime.Now;
            var todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var orderNo = $"HN{today:yyyyMMdd}-0007";

            var specs = new (string Name, int Pages, int Copies, string Duplex, string ColorMode, string Engine)[]
            {
                ("高等数学作业1.pdf", 30, 5, "on", "grayscale", "直接打印"),
                ("实验报告模板.docx", 12, 2, "off", "grayscale", "word"),
                ("课件图表.png", 1, 3, "off", "color", "image"),
                ("报名统计表.xlsx", 7, 1, "on", "grayscale", "excel"),
                ("离散数学作业2.pdf", 10, 5, "on", "grayscale", "直接打印"),
                ("社团招新海报.png", 1, 6, "off", "color", "image"),
                ("毕业论文初稿.docx", 48, 1, "on", "grayscale", "wps"),
                ("会议纪要.txt", 3, 2, "off", "grayscale", "text"),
                ("英语听力原文.pdf", 16, 2, "on", "grayscale", "直接打印"),
                ("课程设计说明书.docx", 22, 1, "on", "grayscale", "word"),
                ("期末复习提纲.pdf", 36, 3, "on", "grayscale", "直接打印"),
                ("实验数据表.xlsx", 5, 4, "off", "grayscale", "excel"),
            };

            window.Files.Clear();
            foreach (var spec in specs)
            {
                var displayPath = Path.Combine(@"D:\打印订单", todayStr, spec.Name);
                var row = new FileRow(displayPath, displayPath)
                {
                    CopiesText = spec.Copies.ToString(CultureInfo.InvariantCulture),
                    AgentDuplex = spec.Duplex,
                    ColorMode = spec.ColorMode,
                    AgentEngine = spec.Engine == "直接打印" ? "" : spec.Engine,
                };
                row.ApplyInspect(spec.Pages);
                window.Files.Add(row);
            }

            window.ActiveTab.OrderNumber = orderNo;
            window.ActiveTab.OwnerName = "张伟";
            window.ActiveTab.DeliveryEnabled = true;
            window.ActiveTab.DeliveryLocation = "1号楼北楼";
            window.ActiveTab.Remark = "宿舍 5 人合并打印，打完放前台";
            window.ActiveTab.FirstAddedAt = new DateTime(today.Year, today.Month, today.Day, 15, 40, 7);

            window.DeliveryBox.SelectedIndex = 1;
            window.DeliveryLocationBox.Items.Clear();
            window.DeliveryLocationBox.Items.Add(new ComboBoxItem { Content = "1号楼北楼", Tag = "1号楼北楼" });
            window.DeliveryLocationBox.Items.Add(new ComboBoxItem { Content = "2号楼南楼", Tag = "2号楼南楼" });
            window.DeliveryLocationBox.SelectedIndex = 0;
            window.NotesBox.Text = window.ActiveTab.Remark;
            window.OrderNumberText.Text = orderNo;
            window.TabFirstAddedText.Text = $"首次添加：{todayStr} 15:40:07";

            window.StackModeCheck.Visibility = Visibility.Visible;
            window.CloudStatusText.Visibility = Visibility.Visible;
            window.CloudStatusText.Text = "已连接（接单中）";
            window.CloudStatusText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
            window.ConnectCloudButton.Visibility = Visibility.Visible;
            window.ConnectCloudButton.Content = "断开云端";

            window.FileList.SelectedItems.Clear();
            if (window.Files.Count > 0)
            {
                window.FileList.SelectedItem = window.Files[0];
            }

            // 取景尺寸：适配桌面高度上限（1084），保持 3 行日志与 2 行备注完整显示且右侧底部不半裁
            window.Width = 1500;
            window.Height = 1084;
            if (window.Content is Grid rootGrid && rootGrid.RowDefinitions.Count >= 4)
            {
                rootGrid.RowDefinitions[3].Height = new GridLength(82);
            }

            if (FindSplitGrid(window) is Grid splitGrid && splitGrid.ColumnDefinitions.Count >= 3)
            {
                splitGrid.ColumnDefinitions[2].Width = new GridLength(286);
            }

            if (VisualTreeHelper.GetParent(window.NotesPanelBorder) is Grid rightGrid && rightGrid.RowDefinitions.Count >= 4)
            {
                rightGrid.RowDefinitions[3].Height = new GridLength(120);
            }

            window.SuppressLoadedSideEffects = true;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000;
            window.Top = -20000;
            window.ShowInTaskbar = false;
            window.Show();
            window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            var totalDisplay = window.TotalCostText.Text.Replace("合计：", "", StringComparison.Ordinal).Trim();
            window.Logs.Clear();
            window.Logs.Add("[15:39:58] 已连接到云端服务器 · 本机正在接单（桌面端 v5.0.0）");
            window.Logs.Add($"[15:40:07] 已添加 {specs.Length} 个文件（工作副本已暂存），合计 {totalDisplay}");
            window.Logs.Add("[15:40:15] 本批含双面文件，HP LaserJet 1020 无自动双面器，将分两趟并提示翻纸");

            window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            System.Threading.Thread.Sleep(150);
            window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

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

            Console.WriteLine($"README RENDER SAVED {fullPath} ({width}x{height})");
            return Task.FromResult(0);
        }
        finally
        {
            window.DisposeForSelfTest();
            try { Directory.Delete(tempDataDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static Grid? FindSplitGrid(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Grid g && g.ColumnDefinitions.Count == 3 && g.ColumnDefinitions[1].Width.IsAuto)
            {
                return g;
            }

            var nested = FindSplitGrid(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match)
            {
                return match;
            }

            node = System.Windows.Media.VisualTreeHelper.GetParent(node);
        }

        return null;
    }
}
