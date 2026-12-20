using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Desktop.Settings;
using Hn.Desktop.Themes;
using Hn.Persistence;

namespace Hn.Desktop.Diagnostics;

/// <summary>W1 双面能力与速度标定窗口的无头探针/渲染（不写真实 %APPDATA%）。</summary>
internal static class PrinterProfilesDiagnosticsCommand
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
        var dir = Path.Combine(Path.GetFullPath(workDirectory), "profiles-probe");
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "print_config.json");
        var profilesPath = PrinterProfileStore.ProfilesPathFor(configPath);
        foreach (var stale in new[] { configPath, profilesPath, profilesPath + ".bak" })
        {
            if (File.Exists(stale))
            {
                File.Delete(stale);
            }
        }

        const string configRaw = "{\"paper_size\":\"A4\"}";
        const string profilesRaw = """
        {
          "version": 1,
          "top_unknown": { "keep": [1, 2] },
          "profiles": {
            "HP LaserJet 1020": {
              "auto_duplex": false,
              "capability_source": "manual",
              "manual_duplex": true,
              "first": "odd",
              "reverse_second": true,
              "second_rotate_180": true,
              "verified_at": "2026-12-19",
              "verified_by": "operator",
              "note": "keep-note",
              "speed_samples": [[1, 2.5], [2, 3.5]],
              "stack_capacity": 90,
              "stack_warn_after_sec": 1800,
              "speed_manual_a": 0,
              "speed_manual_b": 0,
              "gate_ratio": 0.5,
              "flip_ready_sec": 8,
              "landscape_fill": true,
              "next_order_gate": false,
              "unknown_profile": { "keep": [1, 2, 3] }
            },
            "M232 预置占位": {
              "auto_duplex": true,
              "capability_source": "probe",
              "manual_duplex": false,
              "first": "odd",
              "reverse_second": true,
              "second_rotate_180": true,
              "note": "probe-only",
              "unknown_other": "keep"
            }
          }
        }
        """;
        File.WriteAllText(configPath, configRaw, new UTF8Encoding(false));
        File.WriteAllText(profilesPath, profilesRaw, new UTF8Encoding(false));
        var backupPath = profilesPath + ".bak";

        var checks = 0;
        var failures = new List<string>();
        void Check(string name, bool condition)
        {
            checks++;
            if (!condition)
            {
                failures.Add(name);
                Console.WriteLine("PROFILES PROBE FAIL " + name);
            }
        }

        PrinterProfilesWindow window;
        try
        {
            window = new PrinterProfilesWindow(configPath);
        }
        catch (Exception exception)
        {
            Console.WriteLine("PROFILES PROBE FAIL construct: " + exception);
            return 1;
        }

        Check("two queues loaded", window.ProfileBox.Items.Count == 2);
        Check("selected HP queue", window.CurrentQueue == "HP LaserJet 1020");
        Check("info shows manual and 2 samples", window.ProfileInfoBlock.Text.Contains("manual") && window.ProfileInfoBlock.Text.Contains("2 条"));
        Check("initial speed A 0", window.SpeedManualABox.Text == "0");
        Check("initial gate ratio 0.5", window.GateRatioBox.Text == "0.5");
        Check("initial manual duplex true", window.ManualDuplexBox.IsChecked == true);

        var noDirty = window.SaveDirtyProfiles();
        Check("no dirty -> no writes", noDirty.Count == 0);
        Check("no dirty -> bytes unchanged", File.ReadAllText(profilesPath, Encoding.UTF8) == profilesRaw);
        Check("no dirty -> no backup", !File.Exists(backupPath));

        // A：只改速度A、闸门比例(超界→夹1)、下一单前闸门、攒批容量(过小→夹10)、备注
        window.SpeedManualABox.Text = "1.5";
        window.GateRatioBox.Text = "1.5";
        window.NextOrderGateBox.IsChecked = true;
        window.StackCapacityBox.Text = "5";
        window.NoteBox.Text = "更新备注";
        var written = window.SaveDirtyProfiles();
        var expectedA = new HashSet<string>(StringComparer.Ordinal)
        {
            "speed_manual_a", "gate_ratio", "next_order_gate", "stack_capacity", "note",
        };
        Check("A writes exact keys", expectedA.SetEquals(written));
        Check("A backup created equals original", File.Exists(backupPath) && File.ReadAllText(backupPath, Encoding.UTF8) == profilesRaw);
        Check("A no temp files left", Directory.GetFiles(dir, "*.tmp").Length == 0);
        using (var saved = JsonDocument.Parse(File.ReadAllText(profilesPath, Encoding.UTF8)))
        {
            var root = saved.RootElement;
            Check("A top unknown preserved", root.GetProperty("top_unknown").GetProperty("keep")[1].GetInt32() == 2);
            var hp = root.GetProperty("profiles").GetProperty("HP LaserJet 1020");
            Check("A speed A saved", Math.Abs(hp.GetProperty("speed_manual_a").GetDouble() - 1.5) < 1e-9);
            Check("A gate ratio clamped 1", Math.Abs(hp.GetProperty("gate_ratio").GetDouble() - 1.0) < 1e-9);
            Check("A next order gate saved", hp.GetProperty("next_order_gate").GetBoolean());
            Check("A stack capacity clamped 10", hp.GetProperty("stack_capacity").GetInt32() == 10);
            Check("A note saved", hp.GetProperty("note").GetString() == "更新备注");
            Check("A untouched speed B stays 0", hp.GetProperty("speed_manual_b").GetDouble() == 0);
            Check("A untouched flip ready stays 8", hp.GetProperty("flip_ready_sec").GetDouble() == 8);
            Check("A speed samples preserved", hp.GetProperty("speed_samples").GetArrayLength() == 2);
            Check("A manual capability unchanged", hp.GetProperty("manual_duplex").GetBoolean()
                && hp.GetProperty("capability_source").GetString() == "manual" && !hp.GetProperty("auto_duplex").GetBoolean());
            Check("A profile unknown preserved", hp.GetProperty("unknown_profile").GetProperty("keep")[2].GetInt32() == 3);
            var m232 = root.GetProperty("profiles").GetProperty("M232 预置占位");
            Check("A other probe profile untouched", m232.GetProperty("capability_source").GetString() == "probe"
                && m232.GetProperty("auto_duplex").GetBoolean() && m232.GetProperty("note").GetString() == "probe-only");
        }

        // B：切到探测值来源的队列：人工结论保持原值；显式人工确认不支持 → auto_duplex=false + source=manual
        var beforeB = File.ReadAllText(profilesPath, Encoding.UTF8);
        window.ProfileBox.SelectedItem = "M232 预置占位";
        Check("B switched queue", window.CurrentQueue == "M232 预置占位");
        Check("B probe source shown as keep", SelectedTag(window.AutoCapabilityBox) == "keep");
        Check("B info shows probe", window.ProfileInfoBlock.Text.Contains("probe"));
        SelectTag(window.AutoCapabilityBox, "false");
        var writtenB = window.SaveDirtyProfiles();
        Check("B writes only auto_capability", writtenB.Count == 1 && writtenB[0] == "auto_capability");
        Check("B backup equals previous live", File.ReadAllText(backupPath, Encoding.UTF8) == beforeB);
        using (var afterB = JsonDocument.Parse(File.ReadAllText(profilesPath, Encoding.UTF8)))
        {
            var m232 = afterB.RootElement.GetProperty("profiles").GetProperty("M232 预置占位");
            Check("B auto_duplex now false", !m232.GetProperty("auto_duplex").GetBoolean());
            Check("B source now manual", m232.GetProperty("capability_source").GetString() == "manual");
            Check("B other fields preserved", m232.GetProperty("note").GetString() == "probe-only" && m232.GetProperty("unknown_other").GetString() == "keep");
            var hp = afterB.RootElement.GetProperty("profiles").GetProperty("HP LaserJet 1020");
            Check("B HP section unchanged", hp.GetProperty("note").GetString() == "更新备注" && Math.Abs(hp.GetProperty("speed_manual_a").GetDouble() - 1.5) < 1e-9);
        }

        // C：选了人工支持又选回保持原值 → 不写（auto_duplex 仍 false，source manual）
        var beforeC = File.ReadAllText(profilesPath, Encoding.UTF8);
        SelectTag(window.AutoCapabilityBox, "true");
        SelectTag(window.AutoCapabilityBox, "keep");
        var noWriteC = window.SaveDirtyProfiles();
        Check("C keep selected -> no writes", noWriteC.Count == 0);
        Check("C file bytes unchanged", File.ReadAllText(profilesPath, Encoding.UTF8) == beforeC);

        // D：非法数字 → 抛中文错误，不写盘
        window.SpeedManualABox.Text = "abc";
        var threw = false;
        try
        {
            window.SaveDirtyProfiles();
        }
        catch (InvalidOperationException exception)
        {
            threw = exception.Message.Contains("必须是数字");
        }

        Check("D invalid speed throws chinese error", threw);
        Check("D file bytes unchanged", File.ReadAllText(profilesPath, Encoding.UTF8) == beforeC);

        // E：printer_profiles.json 缺失 → 从 print_config.json 镜像兜底并能在保存时创建独立文件
        var mirrorDir = Path.Combine(dir, "mirror");
        Directory.CreateDirectory(mirrorDir);
        var mirrorConfig = Path.Combine(mirrorDir, "print_config.json");
        File.WriteAllText(mirrorConfig, "{\"paper_size\":\"A4\",\"printer_profiles\":{\"镜像队列\":{\"manual_duplex\":true,\"capability_source\":\"manual\",\"auto_duplex\":false,\"note\":\"mirror\"}}}", new UTF8Encoding(false));
        var mirrorWindow = new PrinterProfilesWindow(mirrorConfig);
        Check("E mirror fallback queue loaded", mirrorWindow.ProfileBox.Items.Count == 1 && mirrorWindow.CurrentQueue == "镜像队列");
        mirrorWindow.NoteBox.Text = "mirror-edit";
        var mirrorWritten = mirrorWindow.SaveDirtyProfiles();
        var mirrorProfilesPath = PrinterProfileStore.ProfilesPathFor(mirrorConfig);
        Check("E mirror edit writes note only", mirrorWritten.Count == 1 && mirrorWritten[0] == "note");
        Check("E independent profile file created", File.Exists(mirrorProfilesPath));
        using (var mirrorSaved = JsonDocument.Parse(File.ReadAllText(mirrorProfilesPath, Encoding.UTF8)))
        {
            var q = mirrorSaved.RootElement.GetProperty("profiles").GetProperty("镜像队列");
            Check("E mirror profile saved", q.GetProperty("note").GetString() == "mirror-edit" && q.GetProperty("manual_duplex").GetBoolean());
        }

        Console.WriteLine($"PROFILES PROBE {(failures.Count == 0 ? "OK" : "FAIL")} checks={checks} failures={failures.Count}");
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

        var workDir = Path.Combine(Path.GetTempPath(), "hn-profiles-render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var configPath = Path.Combine(workDir, "print_config.json");
        var profilesPath = PrinterProfileStore.ProfilesPathFor(configPath);
        File.WriteAllText(configPath, "{\"paper_size\":\"A4\"}", new UTF8Encoding(false));
        File.WriteAllText(profilesPath, "{\"version\":1,\"profiles\":{\"HP LaserJet 1020\":{\"auto_duplex\":false,\"capability_source\":\"manual\",\"manual_duplex\":true,\"first\":\"odd\",\"reverse_second\":true,\"second_rotate_180\":true,\"verified_at\":\"2026-12-19\",\"verified_by\":\"operator\",\"note\":\"演示档案\",\"speed_samples\":[[1,2.5],[2,3.5]],\"stack_capacity\":90,\"stack_warn_after_sec\":1800,\"speed_manual_a\":0,\"speed_manual_b\":0,\"gate_ratio\":0.5,\"flip_ready_sec\":8,\"landscape_fill\":true,\"next_order_gate\":false}}}", new UTF8Encoding(false));
        try
        {
            if (dark)
            {
                ThemeManager.ApplyDark(Application.Current, true);
            }

            var window = new PrinterProfilesWindow(configPath);
            const int width = 760;
            const int height = 770;
            if (window.Content is not FrameworkElement content)
            {
                throw new InvalidOperationException("双面能力与速度标定窗口没有可渲染的内容树");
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

            Console.WriteLine($"PROFILES RENDER SAVED {fullPath} ({width}x{height})");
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
