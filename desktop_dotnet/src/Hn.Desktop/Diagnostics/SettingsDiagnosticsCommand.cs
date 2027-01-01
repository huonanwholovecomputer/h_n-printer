using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Desktop.Preferences;
using Hn.Desktop.Settings;
using Hn.Desktop.Themes;
using Hn.Persistence;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// W1 设置页的无头验证：
///   --settings-probe &lt;工作目录&gt;：构造 SettingsWindow、模拟控件改动、验证只写脏键/灰控件不回写/未改动不写盘；
///   --render-settings &lt;png&gt; [--dark]：把设置窗渲染成 PNG（不展示窗口，不读写真实 %APPDATA%）。
/// </summary>
internal static class SettingsDiagnosticsCommand
{
    public static int RunProbe(string workDirectory)
    {
        var dir = Path.Combine(Path.GetFullPath(workDirectory), "settings-probe");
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
          "paper_size": "a4",
          "scale_mode": "fit",
          "scale_percent": 150,
          "blank_split_ask": true,
          "blank_split_threshold_manual": 0.4,
          "blank_split_threshold_auto": 60,
          "big_job_chunk_sides": 20,
          "big_job_chunk_threshold": 70,
          "big_job_chunk_pause_ms": 300,
          "printer_health_gate": false,
          "unknown_root": { "keep": [1, 2, 3] },
          "another_unknown": "中文"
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
                Console.WriteLine("SETTINGS PROBE FAIL " + name);
            }
        }

        SettingsWindow window;
        try
        {
            window = new SettingsWindow(configPath);
        }
        catch (Exception exception)
        {
            Console.WriteLine("SETTINGS PROBE FAIL construct: " + exception);
            return 1;
        }

        Check("paper initial", window.PaperSizeBox.SelectedItem as string == "A4");
        Check("scale mode initial", window.ScaleModeBox.SelectedValue as string == "fit");
        Check("scale percent gray when fit", !window.ScalePercentBox.IsEnabled);
        Check("blank manual normalized", window.BlankManualBox.Text == "0.4");
        Check("blank auto normalized", window.BlankAutoBox.Text == "0.6");
        Check("chunk sides initial", window.ChunkSidesBox.Text == "20");

        // 未改动：不写盘、不产生备份
        var noDirty = window.SaveDirtySettings();
        Check("no dirty -> no writes", noDirty.Count == 0);
        Check("no dirty -> file bytes unchanged", File.ReadAllText(configPath, Encoding.UTF8) == raw);
        Check("no dirty -> no backup created", !File.Exists(backupPath));

        // 灰控件中改文本不应标脏；切到 percent 后它不再灰，后续文本才会写
        window.ScalePercentBox.Text = "5";
        window.PaperSizeBox.SelectedItem = "A5";
        window.ScaleModeBox.SelectedValue = "percent";
        Check("percent box enabled after selecting percent", window.ScalePercentBox.IsEnabled);
        window.ScalePercentBox.Text = "150";
        window.BlankManualBox.Text = "45";
        window.ChunkThresholdBox.Text = "90";
        window.HealthGateBox.IsChecked = true;

        var written = window.SaveDirtySettings();
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            SettingKeys.PaperSize, SettingKeys.ScaleMode, SettingKeys.ScalePercent,
            SettingKeys.BlankSplitThresholdManual, SettingKeys.BigJobChunkThreshold, SettingKeys.PrinterHealthGate,
        };
        Check("dirty writes exact keys", expected.SetEquals(written));
        Check("backup created equals original", File.Exists(backupPath) && File.ReadAllText(backupPath, Encoding.UTF8) == raw);
        Check("no temp files left", Directory.GetFiles(dir, "*.tmp").Length == 0);

        using (var saved = JsonDocument.Parse(File.ReadAllText(configPath, Encoding.UTF8)))
        {
            var root = saved.RootElement;
            Check("paper saved normalized", root.GetProperty("paper_size").GetString() == "A5");
            Check("scale mode saved", root.GetProperty("scale_mode").GetString() == "percent");
            Check("scale percent saved", root.GetProperty("scale_percent").GetInt32() == 150);
            Check("manual threshold saved", Math.Abs(root.GetProperty("blank_split_threshold_manual").GetDouble() - 0.45) < 1e-9);
            Check("chunk threshold saved clamped", root.GetProperty("big_job_chunk_threshold").GetInt32() == 90);
            Check("health gate saved", root.GetProperty("printer_health_gate").GetBoolean());
            // 未改动的键保留原始旧值，不被归一后的 0.6/20/300 等回写覆盖
            Check("untouched blank auto stays raw 60", root.GetProperty("blank_split_threshold_auto").GetInt32() == 60);
            Check("untouched chunk sides stays raw 20", root.GetProperty("big_job_chunk_sides").GetInt32() == 20);
            Check("untouched chunk pause stays raw 300", root.GetProperty("big_job_chunk_pause_ms").GetInt32() == 300);
            Check("untouched blank ask stays raw true", root.GetProperty("blank_split_ask").GetBoolean());
            Check("unknown root preserved", root.GetProperty("unknown_root").GetProperty("keep")[2].GetInt32() == 3);
            Check("unknown chinese preserved", root.GetProperty("another_unknown").GetString() == "中文");
        }

        // 灰控件不回写：改了百分比但随后切回 fit（百分比框灰掉），保存不能把 300 写进去
        window.ScalePercentBox.Text = "300";
        window.ScaleModeBox.SelectedValue = "fit";
        Check("percent box gray again", !window.ScalePercentBox.IsEnabled);
        var writtenSecond = window.SaveDirtySettings();
        Check("second save excludes gray scale_percent", !writtenSecond.Contains(SettingKeys.ScalePercent));
        using (var after = JsonDocument.Parse(File.ReadAllText(configPath, Encoding.UTF8)))
        {
            var root = after.RootElement;
            Check("gray scale_percent kept 150", root.GetProperty("scale_percent").GetInt32() == 150);
            Check("scale mode updated to fit", root.GetProperty("scale_mode").GetString() == "fit");
            Check("paper remains A5", root.GetProperty("paper_size").GetString() == "A5");
        }

        Check("backup updated to previous version", File.ReadAllText(backupPath, Encoding.UTF8).Contains("\"paper_size\": \"A5\"", StringComparison.Ordinal));
        Console.WriteLine($"SETTINGS PROBE {(failures.Count == 0 ? "OK" : "FAIL")} checks={checks} failures={failures.Count}");
        return failures.Count == 0 ? 0 : 1;
    }

    public static int RunRender(string outputPath, bool dark, int page = 0, bool minSize = false)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var workDir = Path.Combine(Path.GetTempPath(), "hn-settings-render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var configPath = Path.Combine(workDir, "print_config.json");
        File.WriteAllText(configPath, "{\"paper_size\":\"A5\",\"scale_mode\":\"percent\",\"scale_percent\":125,\"blank_split_ask\":true,\"blank_split_threshold_manual\":0.4,\"blank_split_threshold_auto\":0.6,\"big_job_chunk_sides\":20,\"big_job_chunk_threshold\":70,\"big_job_chunk_pause_ms\":300,\"printer_health_gate\":false}", new UTF8Encoding(false));
        try
        {
            if (dark)
            {
                ThemeManager.ApplyDark(Application.Current, true);
            }

            var window = new SettingsWindow(configPath);
            window.ShowPageForRender(page);
            if (minSize)
            {
                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
            }

            // 真实窗口/真实调度器排版后截图，避免固定小尺寸导致 ScrollViewer 与底部按钮裁切。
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
                throw new InvalidOperationException("设置窗口没有可渲染的内容树");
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

            Console.WriteLine($"SETTINGS RENDER SAVED {fullPath} ({width}x{height})");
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
