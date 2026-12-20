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
            window = new DefaultTaskOptionsWindow(configPath);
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

        var written = window.SaveDirtyOptions();
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            "duplex", "duplex_mode", "fit", "scale", "print_range", "selection", "worksheet", "dpi", "simplex_enabled", "simplex_pages",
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
        Check("scale gray again", !window.ScaleBox.IsEnabled);
        Check("duplex_mode gray again", !window.DuplexModeBox.IsEnabled);
        Check("selection gray when workbook", !window.SelectionBox.IsEnabled);
        Check("worksheet gray when workbook", !window.WorksheetBox.IsEnabled);
        Check("simplex pages gray again", !window.SimplexPagesBox.IsEnabled);

        var writtenSecond = window.SaveDirtyOptions();
        Check("second save excludes gray keys", !new[] { "scale", "duplex_mode", "selection", "worksheet", "simplex_pages" }.Any(writtenSecond.Contains));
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
        File.WriteAllText(configPath, "{\"default_task_options\":{\"duplex\":\"on\",\"duplex_mode\":\"long-edge\",\"paper\":\"A4\",\"orientation\":\"portrait\",\"margin_top_cm\":1,\"margin_bottom_cm\":1,\"margin_left_cm\":1,\"margin_right_cm\":1,\"header_cm\":0,\"footer_cm\":0,\"center_h\":true,\"center_v\":false,\"fit\":\"cols\",\"scale\":100,\"print_range\":\"active\",\"selection\":\"\",\"worksheet\":\"\",\"dpi\":0,\"image_orientation\":\"auto\",\"blank_tail\":true,\"simplex_enabled\":false,\"simplex_pages\":\"\",\"md_engine\":\"auto\"}}", new UTF8Encoding(false));
        try
        {
            if (dark)
            {
                ThemeManager.ApplyDark(Application.Current, true);
            }

            var window = new DefaultTaskOptionsWindow(configPath);
            const int width = 780;
            const int height = 810;
            if (window.Content is not FrameworkElement content)
            {
                throw new InvalidOperationException("默认任务参数窗口没有可渲染的内容树");
            }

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
            using (var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoder.Save(stream);
            }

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
