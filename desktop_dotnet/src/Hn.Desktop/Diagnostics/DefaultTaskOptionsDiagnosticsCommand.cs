using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Desktop.Preferences;
using Hn.Desktop.Settings;
using Hn.Desktop.Themes;
using Hn.Persistence;

namespace Hn.Desktop.Diagnostics;

/// <summary>W1 默认任务参数对话框的无头探针与渲染快照（不写真实 %APPDATA%）。</summary>
internal static class DefaultTaskOptionsDiagnosticsCommand
{
    private static void SelectTag(ComboBox box, string tag)
    {
        for (var i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item && (item.Tag as string ?? string.Empty) == tag)
            {
                box.SelectedIndex = i;
                return;
            }
        }

        throw new InvalidOperationException("找不到 Tag=" + tag + " 的选项");
    }

    private static string SelectedTag(ComboBox box) =>
        box.SelectedItem is ComboBoxItem item ? (item.Tag as string ?? string.Empty) : string.Empty;

    public static int RunProbe(string workDirectory)
    {
        var dir = Path.Combine(Path.GetFullPath(workDirectory), "task-options-probe");
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "print_config.json");
        var backupPath = PrintConfigStore.BackupPathFor(configPath);
        foreach (var stale in new[] { configPath, backupPath })
        {
            if (File.Exists(stale))
            {
                File.Delete(stale);
            }
        }

        const string raw = """
        {
          "paper_size": "A4",
          "root_unknown": { "x": 1 },
          "default_task_options": {
            "duplex": "off",
            "duplex_mode": "long-edge",
            "fit": "zoom",
            "scale": 500,
            "print_range": "active",
            "selection": "  A1:B2 , D5:E9  ",
            "worksheet": "  明细表  ",
            "simplex_enabled": false,
            "simplex_pages": "1,16-23",
            "unknown_future": { "keep": [1, 2, 3] }
          }
        }
        """;
        File.WriteAllText(configPath, raw, new UTF8Encoding(false));
        var checks = 0;
        var failures = new List<string>();

        void Check(string name, bool condition)
        {
            checks++;
            if (!condition)
            {
                failures.Add(name);
                Console.WriteLine("TASK OPTIONS PROBE FAIL " + name);
            }
        }

        DefaultTaskOptionsWindow window;
        try
        {
            window = new DefaultTaskOptionsWindow(
                configPath,
                new[] { "QueueColor", "QueueMono", "QueueUnknown" },
                queue => queue == "QueueColor" ? true : queue == "QueueMono" ? false : null);
        }
        catch (Exception exception)
        {
            Console.WriteLine("TASK OPTIONS PROBE FAIL construct: " + exception);
            return 1;
        }

        Check("duplex initial off", SelectedTag(window.DuplexBox) == "off");
        Check("duplex_mode gray when duplex off", !window.DuplexModeBox.IsEnabled);
        Check("fit invalid falls back cols", SelectedTag(window.FitBox) == "cols");
        Check("scale normalized display 400", window.ScaleBox.Text == "400");
        Check("scale gray when fit != none", !window.ScaleBox.IsEnabled);
        Check("selection normalized display", window.SelectionBox.Text == "A1:B2,D5:E9");
        Check("selection gray when range active", !window.SelectionBox.IsEnabled);
        Check("worksheet trimmed display", window.WorksheetBox.Text == "明细表");
        Check("worksheet enabled when range active", window.WorksheetBox.IsEnabled);
        Check("simplex pages gray when simplex disabled", !window.SimplexPagesBox.IsEnabled);
        Check("dpi default", window.DpiBox.Text == "0");
        Check("default color grayscale", SelectedTag(window.ColorModeBox) == "grayscale");
        Check("default pages_per_sheet 1", SelectedTag(window.PagesPerSheetBox) == "1");
        Check("default collate true", SelectedTag(window.CollateBox) == "true");
        Check("printer color rows 3", window.PrinterColorRows.Count == 3);
        Check("printer color cap true", window.CapabilityLabelFor("QueueColor").Contains("支持"));
        Check("printer color cap false", window.CapabilityLabelFor("QueueMono").Contains("不支持"));
        Check("printer color cap unknown", window.CapabilityLabelFor("QueueUnknown").Contains("未知"));
        Check("ppt default layout slides", SelectedTag(window.PptLayoutBox) == "slides");
        Check("ppt default slides_per_page 4", SelectedTag(window.PptSlidesPerPageBox) == "4");
        Check("ppt default handout_order horizontal", SelectedTag(window.PptHandoutOrderBox) == "horizontal");
        Check("ppt default orientation auto", SelectedTag(window.PptOrientationBox) == "auto");
        Check("ppt default frame false", window.PptFrameSlidesCheck.IsChecked != true);
        Check("ppt default hidden false", window.PptPrintHiddenCheck.IsChecked != true);
        Check("ppt spp gray when layout slides", !window.PptSlidesPerPageBox.IsEnabled && !window.PptSlidesPerPageLabel.IsEnabled);
        Check("ppt order gray when layout slides", !window.PptHandoutOrderBox.IsEnabled && !window.PptHandoutOrderLabel.IsEnabled);
        Check("ppt orientation gray when layout slides", !window.PptOrientationBox.IsEnabled && !window.PptOrientationLabel.IsEnabled);
        Check("ppt frame enabled when layout slides", window.PptFrameSlidesCheck.IsEnabled);
        Check("ppt hidden enabled when layout slides", window.PptPrintHiddenCheck.IsEnabled);

        var noDirty = window.SaveDirtyOptions();
        Check("no dirty -> no writes", noDirty.Count == 0);
        Check("no dirty -> bytes unchanged", File.ReadAllText(configPath, Encoding.UTF8) == raw);
        Check("no dirty -> no backup", !File.Exists(backupPath));

        // 模拟用户改动：打开双面（翻转轴可用）→ 改短边；适配方式改 none → 缩放可用 → 改 125；
        // 打印范围改 selection → 选区可用；改变工作表、DPI、封面单面并填封面页。
        SelectTag(window.DuplexBox, "on");
        Check("duplex_mode enabled after duplex on", window.DuplexModeBox.IsEnabled);
        SelectTag(window.DuplexModeBox, "short-edge");

        window.ScaleBox.Text = "999"; // 仍灰：不应标脏
        SelectTag(window.FitBox, "none");
        Check("scale enabled after fit none", window.ScaleBox.IsEnabled);
        window.ScaleBox.Text = "125";

        SelectTag(window.PrintRangeBox, "selection");
        Check("selection enabled after range selection", window.SelectionBox.IsEnabled);
        window.SelectionBox.Text = " A1:B2 , D5:E9 ! Sheet1!A1:C3 ";

        window.WorksheetBox.Text = "新工作表";
        window.DpiBox.Text = "300";
        window.SimplexEnabledBox.IsChecked = true;
        Check("simplex pages enabled after toggle", window.SimplexPagesBox.IsEnabled);
        window.SimplexPagesBox.Text = "1-3";
        SelectTag(window.ColorModeBox, "color");
        SelectTag(window.PagesPerSheetBox, "4");
        SelectTag(window.CollateBox, "false");
        SelectTag(window.PptLayoutBox, "handouts");
        Check("ppt spp enabled after handouts", window.PptSlidesPerPageBox.IsEnabled && window.PptSlidesPerPageLabel.IsEnabled);
        Check("ppt orientation enabled after handouts", window.PptOrientationBox.IsEnabled && window.PptOrientationLabel.IsEnabled);
        Check("ppt order enabled for default 4-up handouts", window.PptHandoutOrderBox.IsEnabled && window.PptHandoutOrderLabel.IsEnabled);
        SelectTag(window.PptSlidesPerPageBox, "2");
        Check("ppt order gray for handouts 2-up", !window.PptHandoutOrderBox.IsEnabled && !window.PptHandoutOrderLabel.IsEnabled);
        SelectTag(window.PptSlidesPerPageBox, "6");
        Check("ppt order enabled for handouts 6-up", window.PptHandoutOrderBox.IsEnabled && window.PptHandoutOrderLabel.IsEnabled);
        window.PptFrameSlidesCheck.IsChecked = true;
        window.PptPrintHiddenCheck.IsChecked = true;
        var colorRow = window.PrinterColorRows.First(row => row.QueueName == "QueueColor");
        for (var i = 0; i < colorRow.Combo.Items.Count; i++)
        {
            if ((colorRow.Combo.Items[i] as ComboBoxItem)?.Tag as string == "color") colorRow.Combo.SelectedIndex = i;
        }

        var written = window.SaveDirtyOptions();
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            "duplex", "duplex_mode", "fit", "scale", "print_range", "selection", "worksheet", "dpi", "simplex_enabled", "simplex_pages",
            "color_mode", "pages_per_sheet", "collate", "profiles:QueueColor.default_color_mode",
            "ppt_layout", "ppt_slides_per_page", "ppt_frame_slides", "ppt_print_hidden",
        };
        Check("dirty writes exact keys", expected.SetEquals(written));
        Check("backup created equals original", File.Exists(backupPath) && File.ReadAllText(backupPath, Encoding.UTF8) == raw);
        Check("no temp files left", Directory.GetFiles(dir, "*.tmp").Length == 0);

        using (var saved = JsonDocument.Parse(File.ReadAllText(configPath, Encoding.UTF8)))
        {
            var r = saved.RootElement;
            var to = r.GetProperty("default_task_options");
            Check("duplex saved", to.GetProperty("duplex").GetString() == "on");
            Check("duplex_mode saved", to.GetProperty("duplex_mode").GetString() == "short-edge");
            Check("fit saved", to.GetProperty("fit").GetString() == "none");
            Check("scale saved 125 not gray 999", to.GetProperty("scale").GetInt32() == 125);
            Check("range saved", to.GetProperty("print_range").GetString() == "selection");
            Check("selection saved normalized", to.GetProperty("selection").GetString() == "A1:B2,D5:E9!Sheet1!A1:C3");
            Check("worksheet saved", to.GetProperty("worksheet").GetString() == "新工作表");
            Check("dpi saved", to.GetProperty("dpi").GetInt32() == 300);
            Check("simplex enabled saved", to.GetProperty("simplex_enabled").GetBoolean());
            Check("simplex pages saved", to.GetProperty("simplex_pages").GetString() == "1-3");
            Check("color mode saved", to.GetProperty("color_mode").GetString() == "color");
            Check("pages per sheet saved", to.GetProperty("pages_per_sheet").GetInt32() == 4);
            Check("collate saved", to.GetProperty("collate").GetBoolean() == false);
            Check("ppt layout saved", to.GetProperty("ppt_layout").GetString() == "handouts");
            Check("ppt slides_per_page saved", to.GetProperty("ppt_slides_per_page").GetInt32() == 6);
            Check("ppt frame saved", to.GetProperty("ppt_frame_slides").GetBoolean());
            Check("ppt hidden saved", to.GetProperty("ppt_print_hidden").GetBoolean());
            Check("ppt unchanged order not created", !to.TryGetProperty("ppt_handout_order", out _));
            Check("ppt unchanged orientation not created", !to.TryGetProperty("ppt_handout_orientation", out _));
            Check("unknown nested preserved", to.GetProperty("unknown_future").GetProperty("keep")[2].GetInt32() == 3);
            Check("root unknown preserved", r.GetProperty("root_unknown").GetProperty("x").GetInt32() == 1);
            Check("unmodified paper not created", !to.TryGetProperty("paper", out _));
            Check("unmodified margin not created", !to.TryGetProperty("margin_top_cm", out _));
        }

        // 灰控件不回写（第二次）：改过缩放 300 后切回 cols，再把双面关掉/范围 workbook/关闭封面单面 → 灰掉的键不写
        window.ScaleBox.Text = "300";
        SelectTag(window.FitBox, "cols");
        SelectTag(window.DuplexBox, "off");
        SelectTag(window.PrintRangeBox, "workbook");
        window.SimplexEnabledBox.IsChecked = false;
        SelectTag(window.PptLayoutBox, "slides");
        SelectTag(window.PptSlidesPerPageBox, "9"); // 灰掉：不应写回
        window.PptFrameSlidesCheck.IsChecked = false;
        Check("scale gray again", !window.ScaleBox.IsEnabled);
        Check("duplex_mode gray again", !window.DuplexModeBox.IsEnabled);
        Check("selection gray when workbook", !window.SelectionBox.IsEnabled);
        Check("worksheet gray when workbook", !window.WorksheetBox.IsEnabled);
        Check("simplex pages gray again", !window.SimplexPagesBox.IsEnabled);
        Check("ppt spp gray again", !window.PptSlidesPerPageBox.IsEnabled);
        Check("ppt order gray again", !window.PptHandoutOrderBox.IsEnabled);
        Check("ppt orientation gray again", !window.PptOrientationBox.IsEnabled);
        Check("ppt frame still enabled in slides", window.PptFrameSlidesCheck.IsEnabled);

        var writtenSecond = window.SaveDirtyOptions();
        Check("second save excludes gray keys", !new[] { "scale", "duplex_mode", "selection", "worksheet", "simplex_pages" }.Any(writtenSecond.Contains));
        Check("second save excludes gray ppt keys", !new[] { "ppt_slides_per_page", "ppt_handout_order", "ppt_handout_orientation" }.Any(writtenSecond.Contains));
        using (var after = JsonDocument.Parse(File.ReadAllText(configPath, Encoding.UTF8)))
        {
            var to = after.RootElement.GetProperty("default_task_options");
            Check("gray scale kept 125", to.GetProperty("scale").GetInt32() == 125);
            Check("gray duplex_mode kept short-edge", to.GetProperty("duplex_mode").GetString() == "short-edge");
            Check("gray selection kept", to.GetProperty("selection").GetString() == "A1:B2,D5:E9!Sheet1!A1:C3");
            Check("gray worksheet kept", to.GetProperty("worksheet").GetString() == "新工作表");
            Check("gray simplex_pages kept", to.GetProperty("simplex_pages").GetString() == "1-3");
            Check("duplex now off", to.GetProperty("duplex").GetString() == "off");
            Check("fit now cols", to.GetProperty("fit").GetString() == "cols");
            Check("range now workbook", to.GetProperty("print_range").GetString() == "workbook");
            Check("simplex now disabled", !to.GetProperty("simplex_enabled").GetBoolean());
            Check("ppt layout now slides", to.GetProperty("ppt_layout").GetString() == "slides");
            Check("gray ppt slides_per_page kept 6", to.GetProperty("ppt_slides_per_page").GetInt32() == 6);
            Check("ppt frame now false", !to.GetProperty("ppt_frame_slides").GetBoolean());
            Check("ppt hidden still true", to.GetProperty("ppt_print_hidden").GetBoolean());
        }

        Console.WriteLine($"TASK OPTIONS PROBE {(failures.Count == 0 ? "OK" : "FAIL")} checks={checks} failures={failures.Count}");
        return failures.Count == 0 ? 0 : 1;
    }

    public static int RunRender(string outputPath, bool dark)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var workDir = Path.Combine(Path.GetTempPath(), "hn-task-options-render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var configPath = Path.Combine(workDir, "print_config.json");
        File.WriteAllText(configPath, "{\"default_task_options\":{\"duplex\":\"on\",\"duplex_mode\":\"long-edge\",\"color_mode\":\"color\",\"pages_per_sheet\":4,\"collate\":false,\"paper\":\"A4\",\"orientation\":\"portrait\",\"margin_top_cm\":1,\"margin_bottom_cm\":1,\"margin_left_cm\":1,\"margin_right_cm\":1,\"header_cm\":0,\"footer_cm\":0,\"center_h\":true,\"center_v\":false,\"fit\":\"cols\",\"scale\":100,\"print_range\":\"active\",\"selection\":\"\",\"worksheet\":\"\",\"dpi\":0,\"image_orientation\":\"auto\",\"blank_tail\":true,\"simplex_enabled\":false,\"simplex_pages\":\"\",\"md_engine\":\"auto\",\"ppt_layout\":\"handouts\",\"ppt_slides_per_page\":4,\"ppt_handout_order\":\"horizontal\",\"ppt_handout_orientation\":\"auto\",\"ppt_frame_slides\":true,\"ppt_print_hidden\":false}}", new UTF8Encoding(false));
        var sampleQueues = new[] { "示例彩色喷墨", "示例黑白激光", "示例未知设备" };
        PrinterProfileStore.WriteFile(
            PrinterProfileStore.ProfilesPathFor(configPath),
            new Dictionary<string, PrinterProfile>
            {
                ["示例彩色喷墨"] = new PrinterProfile { SupportsColor = true, DefaultColorMode = "color", Note = "诊断示例队列（临时配置）" },
                ["示例黑白激光"] = new PrinterProfile { SupportsColor = false, DefaultColorMode = "", Note = "诊断示例队列（临时配置）" },
                ["示例未知设备"] = new PrinterProfile { SupportsColor = null, DefaultColorMode = "grayscale", Note = "诊断示例队列（临时配置）" },
            });
        try
        {
            if (dark)
            {
                ThemeManager.ApplyDark(Application.Current, true);
            }

            var window = new DefaultTaskOptionsWindow(configPath, sampleQueues, _ => null);
            // 仅诊断截图临时设为 1084 高：需完整展示 M2 颜色/队列行 + M3 演示文稿默认版式卡 + 底部按钮；
            // 生产窗口默认高度保持 740（MinHeight 560），内部 ScrollViewer 负责滚动。
            window.Height = 1084;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000;
            window.Top = -20000;
            window.ShowInTaskbar = false;
            window.Show();
            window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            System.Threading.Thread.Sleep(120);
            window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            if (window.Content is not FrameworkElement)
            {
                throw new InvalidOperationException("默认任务参数窗口没有可渲染的内容树");
            }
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
            using (var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoder.Save(stream);
            }
            window.Close();

            Console.WriteLine($"TASK OPTIONS RENDER SAVED {fullPath} ({width}x{height})");
            return 0;
        }
        finally
        {
            try
            {
                Directory.Delete(workDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
