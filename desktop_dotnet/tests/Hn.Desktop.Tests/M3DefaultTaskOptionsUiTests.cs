using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Hn.Desktop.Diagnostics;
using Hn.Desktop.Settings;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// M3 默认任务参数窗「演示文稿默认版式」：默认值、Tag 选择映射、联动禁用灰、
/// 只写 dirty 且灰掉的控件不写回、恢复默认、滚轮守卫与 1084 诊断高度下的可见性。
/// </summary>
public class M3DefaultTaskOptionsUiTests
{
    private static void EnsureApp()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
    }

    private static void PumpIdle() =>
        Dispatcher.CurrentDispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle);

    private static void RunSta(Action action, int timeoutSeconds = 90)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                EnsureApp();
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(timeoutSeconds)), "STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static string NewTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string ComboTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    private static string[] ItemTags(ComboBox box) =>
        box.Items.Cast<ComboBoxItem>().Select(item => item.Tag as string ?? "").ToArray();

    private static void SelectComboTag(ComboBox box, string tag)
    {
        for (var i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item && ((item.Tag as string) ?? "") == tag)
            {
                box.SelectedIndex = i;
                return;
            }
        }

        throw new InvalidOperationException("找不到 Tag=" + tag);
    }

    private static void RaiseWheel(UIElement target)
    {
        var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
        {
            RoutedEvent = UIElement.PreviewMouseWheelEvent,
            Source = target,
        };
        target.RaiseEvent(args);
        Assert.True(args.Handled, "滚轮应被防误改处理器接管");
    }

    private static void AssertLabelGray(Window window, TextBlock label, bool enabled)
    {
        Assert.Equal(enabled, label.IsEnabled);
        var expected = ((SolidColorBrush)window.FindResource(enabled ? "ForegroundBrush" : "DisabledForegroundBrush")).Color;
        Assert.Equal(expected, ((SolidColorBrush)label.Foreground).Color);
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        for (var current = node; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T match) return match;
        }

        return null;
    }

    private static void ShowOffscreen(Window window)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000;
        window.Top = -20000;
        window.ShowInTaskbar = false;
        window.Show();
        PumpIdle();
    }

    [Fact]
    public void Default_task_options_window_ppt_controls_defaults_mapping_and_gray_rules()
    {
        var dir = NewTempDir("hn-m3-task-ppt");
        RunSta(() =>
        {
            try
            {
                var configPath = Path.Combine(dir, "print_config.json");
                File.WriteAllText(configPath, "{\"default_task_options\":{\"fit\":\"cols\"}}", new UTF8Encoding(false));
                var window = new DefaultTaskOptionsWindow(configPath, new[] { "TEST-QueueA" }, _ => null);
                try
                {
                    ShowOffscreen(window);
                    Assert.Equal(740, window.Height);
                    Assert.Equal(560, window.MinHeight);

                    // 控件与 Tag 键名
                    Assert.Equal("ppt_layout", window.PptLayoutBox.Tag);
                    Assert.Equal("ppt_slides_per_page", window.PptSlidesPerPageBox.Tag);
                    Assert.Equal("ppt_handout_order", window.PptHandoutOrderBox.Tag);
                    Assert.Equal("ppt_handout_orientation", window.PptOrientationBox.Tag);
                    Assert.Equal("ppt_frame_slides", window.PptFrameSlidesCheck.Tag);
                    Assert.Equal("ppt_print_hidden", window.PptPrintHiddenCheck.Tag);
                    Assert.Equal(new[] { "slides", "handouts", "notes", "outline" }, ItemTags(window.PptLayoutBox));
                    Assert.Equal(new[] { "1", "2", "3", "4", "6", "9" }, ItemTags(window.PptSlidesPerPageBox));
                    Assert.Equal(new[] { "horizontal", "vertical" }, ItemTags(window.PptHandoutOrderBox));
                    Assert.Equal(new[] { "auto", "portrait", "landscape" }, ItemTags(window.PptOrientationBox));

                    // 默认值（DefaultTaskOptions.Default 六字段）
                    Assert.Equal("slides", ComboTag(window.PptLayoutBox));
                    Assert.Equal("4", ComboTag(window.PptSlidesPerPageBox));
                    Assert.Equal("horizontal", ComboTag(window.PptHandoutOrderBox));
                    Assert.Equal("auto", ComboTag(window.PptOrientationBox));
                    Assert.False(window.PptFrameSlidesCheck.IsChecked == true);
                    Assert.False(window.PptPrintHiddenCheck.IsChecked == true);

                    // 默认 slides：只有加框/隐藏页启用；标签同步灰阶
                    Assert.True(window.PptLayoutBox.IsEnabled);
                    Assert.False(window.PptSlidesPerPageBox.IsEnabled);
                    Assert.False(window.PptHandoutOrderBox.IsEnabled);
                    Assert.False(window.PptOrientationBox.IsEnabled);
                    Assert.True(window.PptFrameSlidesCheck.IsEnabled);
                    Assert.True(window.PptPrintHiddenCheck.IsEnabled);
                    AssertLabelGray(window, window.PptLayoutLabel, enabled: true);
                    AssertLabelGray(window, window.PptSlidesPerPageLabel, enabled: false);
                    AssertLabelGray(window, window.PptHandoutOrderLabel, enabled: false);
                    AssertLabelGray(window, window.PptOrientationLabel, enabled: false);

                    // 全局滚轮守卫覆盖全部 PPT 下拉
                    foreach (var combo in new[] { window.PptLayoutBox, window.PptSlidesPerPageBox, window.PptHandoutOrderBox, window.PptOrientationBox })
                    {
                        var before = combo.SelectedIndex;
                        RaiseWheel(combo);
                        Assert.Equal(before, combo.SelectedIndex);
                    }

                    // 切到讲义：每页张数 / 顺序 / 方向可用；默认 4 张时顺序可用
                    SelectComboTag(window.PptLayoutBox, "handouts");
                    Assert.True(window.PptSlidesPerPageBox.IsEnabled);
                    Assert.True(window.PptHandoutOrderBox.IsEnabled);
                    Assert.True(window.PptOrientationBox.IsEnabled);
                    AssertLabelGray(window, window.PptSlidesPerPageLabel, enabled: true);
                    AssertLabelGray(window, window.PptHandoutOrderLabel, enabled: true);
                    AssertLabelGray(window, window.PptOrientationLabel, enabled: true);

                    // 1/2/3 张：讲义顺序灰；4/6/9 张：讲义顺序可用
                    foreach (var (spp, expected) in new[] { ("1", false), ("2", false), ("3", false), ("4", true), ("6", true), ("9", true) })
                    {
                        SelectComboTag(window.PptSlidesPerPageBox, spp);
                        Assert.Equal(expected, window.PptHandoutOrderBox.IsEnabled);
                        AssertLabelGray(window, window.PptHandoutOrderLabel, expected);
                    }

                    // 备注页：每页张数/顺序灰；方向/加框/隐藏可用
                    SelectComboTag(window.PptLayoutBox, "notes");
                    Assert.False(window.PptSlidesPerPageBox.IsEnabled);
                    Assert.False(window.PptHandoutOrderBox.IsEnabled);
                    Assert.True(window.PptOrientationBox.IsEnabled);
                    Assert.True(window.PptFrameSlidesCheck.IsEnabled);
                    Assert.True(window.PptPrintHiddenCheck.IsEnabled);
                    AssertLabelGray(window, window.PptSlidesPerPageLabel, enabled: false);
                    AssertLabelGray(window, window.PptHandoutOrderLabel, enabled: false);
                    AssertLabelGray(window, window.PptOrientationLabel, enabled: true);

                    // 大纲：方向可用；每页张数/顺序/加框/隐藏灰
                    SelectComboTag(window.PptLayoutBox, "outline");
                    Assert.False(window.PptSlidesPerPageBox.IsEnabled);
                    Assert.False(window.PptHandoutOrderBox.IsEnabled);
                    Assert.True(window.PptOrientationBox.IsEnabled);
                    Assert.False(window.PptFrameSlidesCheck.IsEnabled);
                    Assert.False(window.PptPrintHiddenCheck.IsEnabled);
                    AssertLabelGray(window, window.PptSlidesPerPageLabel, enabled: false);
                    AssertLabelGray(window, window.PptHandoutOrderLabel, enabled: false);
                    AssertLabelGray(window, window.PptOrientationLabel, enabled: true);

                    // 选回幻灯片：加框/隐藏恢复可用，方向灰
                    SelectComboTag(window.PptLayoutBox, "slides");
                    Assert.True(window.PptFrameSlidesCheck.IsEnabled);
                    Assert.True(window.PptPrintHiddenCheck.IsEnabled);
                    Assert.False(window.PptOrientationBox.IsEnabled);
                    AssertLabelGray(window, window.PptOrientationLabel, enabled: false);
                }
                finally
                {
                    window.Close();
                }

                // 已有配置回显：handouts / 6 / vertical / landscape / frame true / hidden true
                File.WriteAllText(configPath, """
                    {"default_task_options":{"ppt_layout":"handouts","ppt_slides_per_page":6,"ppt_handout_order":"vertical","ppt_handout_orientation":"landscape","ppt_frame_slides":true,"ppt_print_hidden":true}}
                    """, new UTF8Encoding(false));
                var window2 = new DefaultTaskOptionsWindow(configPath, new[] { "TEST-QueueA" }, _ => null);
                try
                {
                    Assert.Equal("handouts", ComboTag(window2.PptLayoutBox));
                    Assert.Equal("6", ComboTag(window2.PptSlidesPerPageBox));
                    Assert.Equal("vertical", ComboTag(window2.PptHandoutOrderBox));
                    Assert.Equal("landscape", ComboTag(window2.PptOrientationBox));
                    Assert.True(window2.PptFrameSlidesCheck.IsChecked == true);
                    Assert.True(window2.PptPrintHiddenCheck.IsChecked == true);
                    Assert.True(window2.PptLayoutBox.IsEnabled);
                    Assert.True(window2.PptSlidesPerPageBox.IsEnabled);
                    Assert.True(window2.PptHandoutOrderBox.IsEnabled);
                    Assert.True(window2.PptOrientationBox.IsEnabled);
                    Assert.True(window2.PptFrameSlidesCheck.IsEnabled);
                    Assert.True(window2.PptPrintHiddenCheck.IsEnabled);
                }
                finally
                {
                    window2.Close();
                }
            }
            finally { Cleanup(dir); }
        });
    }

    [Fact]
    public void Default_task_options_window_ppt_saves_only_dirty_enabled_keys_and_reset_defaults()
    {
        var dir = NewTempDir("hn-m3-task-ppt-save");
        RunSta(() =>
        {
            try
            {
                var configPath = Path.Combine(dir, "print_config.json");
                File.WriteAllText(configPath, "{\"root_keep\":1,\"default_task_options\":{\"duplex\":\"on\",\"unknown_nested\":{\"a\":1}}}", new UTF8Encoding(false));

                // 1) 灰掉的 spp/order/orientation 变更不写回；启用的加框/隐藏只写 dirty
                var window = new DefaultTaskOptionsWindow(configPath, new[] { "TEST-QueueA" }, _ => null);
                try
                {
                    SelectComboTag(window.PptSlidesPerPageBox, "6"); // slides 下灰
                    SelectComboTag(window.PptHandoutOrderBox, "vertical"); // 灰
                    SelectComboTag(window.PptOrientationBox, "landscape"); // 灰
                    window.PptFrameSlidesCheck.IsChecked = true;
                    window.PptPrintHiddenCheck.IsChecked = true;
                    var written = window.SaveDirtyOptions();
                    Assert.Equal(
                        new HashSet<string>(StringComparer.Ordinal) { "ppt_frame_slides", "ppt_print_hidden" },
                        new HashSet<string>(written, StringComparer.Ordinal));
                    var opts = JsonNode.Parse(File.ReadAllText(configPath))!["default_task_options"]!.AsObject();
                    Assert.True(opts["ppt_frame_slides"]!.GetValue<bool>());
                    Assert.True(opts["ppt_print_hidden"]!.GetValue<bool>());
                    Assert.False(opts.ContainsKey("ppt_layout"));
                    Assert.False(opts.ContainsKey("ppt_slides_per_page"));
                    Assert.False(opts.ContainsKey("ppt_handout_order"));
                    Assert.False(opts.ContainsKey("ppt_handout_orientation"));
                    Assert.Equal(1, opts["unknown_nested"]!["a"]!.GetValue<int>());
                }
                finally
                {
                    window.Close();
                }

                // 2) 六项都改：只写六个 ppt_* 键并落归一值，未改动的页边距等不创建
                var window2 = new DefaultTaskOptionsWindow(configPath, new[] { "TEST-QueueA" }, _ => null);
                try
                {
                    SelectComboTag(window2.PptLayoutBox, "handouts");
                    SelectComboTag(window2.PptSlidesPerPageBox, "6");
                    SelectComboTag(window2.PptHandoutOrderBox, "vertical");
                    SelectComboTag(window2.PptOrientationBox, "landscape");
                    window2.PptFrameSlidesCheck.IsChecked = false;
                    window2.PptPrintHiddenCheck.IsChecked = false;
                    var written = window2.SaveDirtyOptions();
                    Assert.Equal(
                        new HashSet<string>(StringComparer.Ordinal)
                        {
                            "ppt_layout", "ppt_slides_per_page", "ppt_handout_order", "ppt_handout_orientation",
                            "ppt_frame_slides", "ppt_print_hidden",
                        },
                        new HashSet<string>(written, StringComparer.Ordinal));
                    var opts = JsonNode.Parse(File.ReadAllText(configPath))!["default_task_options"]!.AsObject();
                    Assert.Equal("handouts", opts["ppt_layout"]!.GetValue<string>());
                    Assert.Equal(6, opts["ppt_slides_per_page"]!.GetValue<int>());
                    Assert.Equal("vertical", opts["ppt_handout_order"]!.GetValue<string>());
                    Assert.Equal("landscape", opts["ppt_handout_orientation"]!.GetValue<string>());
                    Assert.False(opts["ppt_frame_slides"]!.GetValue<bool>());
                    Assert.False(opts["ppt_print_hidden"]!.GetValue<bool>());
                    Assert.False(opts.ContainsKey("margin_top_cm"));
                    Assert.False(opts.ContainsKey("color_mode"));
                    Assert.Equal(1, opts["unknown_nested"]!["a"]!.GetValue<int>());
                    var root = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
                    Assert.Equal(1, root["root_keep"]!.GetValue<int>());
                }
                finally
                {
                    window2.Close();
                }

                // 3) 重开回显；大纲下灰掉的 spp/order/frame/hidden 不写
                var window3 = new DefaultTaskOptionsWindow(configPath, new[] { "TEST-QueueA" }, _ => null);
                try
                {
                    Assert.Equal("handouts", ComboTag(window3.PptLayoutBox));
                    Assert.Equal("6", ComboTag(window3.PptSlidesPerPageBox));
                    Assert.Equal("vertical", ComboTag(window3.PptHandoutOrderBox));
                    Assert.Equal("landscape", ComboTag(window3.PptOrientationBox));
                    Assert.False(window3.PptFrameSlidesCheck.IsChecked == true);
                    Assert.False(window3.PptPrintHiddenCheck.IsChecked == true);
                    SelectComboTag(window3.PptLayoutBox, "outline");
                    SelectComboTag(window3.PptSlidesPerPageBox, "2"); // 灰
                    SelectComboTag(window3.PptHandoutOrderBox, "horizontal"); // 灰
                    window3.PptFrameSlidesCheck.IsChecked = true; // 灰
                    window3.PptPrintHiddenCheck.IsChecked = true; // 灰
                    var written = window3.SaveDirtyOptions();
                    Assert.Equal(
                        new HashSet<string>(StringComparer.Ordinal) { "ppt_layout" },
                        new HashSet<string>(written, StringComparer.Ordinal));
                    var opts = JsonNode.Parse(File.ReadAllText(configPath))!["default_task_options"]!.AsObject();
                    Assert.Equal("outline", opts["ppt_layout"]!.GetValue<string>());
                    Assert.Equal(6, opts["ppt_slides_per_page"]!.GetValue<int>());
                    Assert.Equal("vertical", opts["ppt_handout_order"]!.GetValue<string>());
                    Assert.Equal("landscape", opts["ppt_handout_orientation"]!.GetValue<string>());
                    Assert.False(opts["ppt_frame_slides"]!.GetValue<bool>());
                    Assert.False(opts["ppt_print_hidden"]!.GetValue<bool>());

                    // 4) 恢复默认：六个控件回默认值；保存时只写启用项，灰掉的子项不写
                    window3.ResetDefaultsToDirty();
                    Assert.Equal("slides", ComboTag(window3.PptLayoutBox));
                    Assert.Equal("4", ComboTag(window3.PptSlidesPerPageBox));
                    Assert.Equal("horizontal", ComboTag(window3.PptHandoutOrderBox));
                    Assert.Equal("auto", ComboTag(window3.PptOrientationBox));
                    Assert.False(window3.PptFrameSlidesCheck.IsChecked == true);
                    Assert.False(window3.PptPrintHiddenCheck.IsChecked == true);
                    Assert.False(window3.PptSlidesPerPageBox.IsEnabled);
                    Assert.False(window3.PptHandoutOrderBox.IsEnabled);
                    Assert.False(window3.PptOrientationBox.IsEnabled);
                    Assert.True(window3.PptFrameSlidesCheck.IsEnabled);
                    Assert.True(window3.PptPrintHiddenCheck.IsEnabled);
                    var resetWritten = window3.SaveDirtyOptions();
                    Assert.Contains("ppt_layout", resetWritten);
                    Assert.Contains("ppt_frame_slides", resetWritten);
                    Assert.Contains("ppt_print_hidden", resetWritten);
                    Assert.DoesNotContain("ppt_slides_per_page", resetWritten);
                    Assert.DoesNotContain("ppt_handout_order", resetWritten);
                    Assert.DoesNotContain("ppt_handout_orientation", resetWritten);
                    var afterReset = JsonNode.Parse(File.ReadAllText(configPath))!["default_task_options"]!.AsObject();
                    Assert.Equal("slides", afterReset["ppt_layout"]!.GetValue<string>());
                    Assert.False(afterReset["ppt_frame_slides"]!.GetValue<bool>());
                    Assert.False(afterReset["ppt_print_hidden"]!.GetValue<bool>());
                    Assert.Equal(6, afterReset["ppt_slides_per_page"]!.GetValue<int>());
                    Assert.Equal("vertical", afterReset["ppt_handout_order"]!.GetValue<string>());
                    Assert.Equal("landscape", afterReset["ppt_handout_orientation"]!.GetValue<string>());
                }
                finally
                {
                    window3.Close();
                }
            }
            finally { Cleanup(dir); }
        });
    }

    [Fact]
    public void Default_task_options_window_ppt_card_is_visible_with_m2_color_at_1084_height()
    {
        var dir = NewTempDir("hn-m3-task-ppt-layout");
        RunSta(() =>
        {
            try
            {
                var configPath = Path.Combine(dir, "print_config.json");
                File.WriteAllText(configPath, """
                    {"default_task_options":{"duplex":"on","color_mode":"color","pages_per_sheet":4,"collate":false,"fit":"cols","scale":100,"margin_top_cm":1,"margin_bottom_cm":1,"margin_left_cm":1,"margin_right_cm":1,"header_cm":0,"footer_cm":0,"center_h":true,"center_v":false,"print_range":"active","dpi":0,"image_orientation":"auto","blank_tail":true,"simplex_enabled":false,"simplex_pages":"","md_engine":"auto","ppt_layout":"handouts","ppt_slides_per_page":4,"ppt_handout_order":"horizontal","ppt_handout_orientation":"auto","ppt_frame_slides":true,"ppt_print_hidden":false}}
                    """, new UTF8Encoding(false));
                var window = new DefaultTaskOptionsWindow(configPath, new[] { "TEST-展示彩色喷墨", "TEST-展示黑白激光", "TEST-展示未知设备" }, _ => null);
                try
                {
                    window.Height = 1084;
                    ShowOffscreen(window);
                    window.UpdateLayout();
                    var scroll = FindAncestor<ScrollViewer>(window.PptLayoutBox);
                    Assert.NotNull(scroll);
                    var pptTop = window.PptLayoutBox.TransformToAncestor(scroll!).Transform(new Point(0, 0)).Y;
                    Assert.True(pptTop >= 0 && pptTop + window.PptLayoutBox.ActualHeight <= scroll!.ViewportHeight + 1,
                        $"演示文稿版式卡应在 1084 高度视口内可见：top={pptTop:0.0}, bottom={pptTop + window.PptLayoutBox.ActualHeight:0.0}, viewport={scroll.ViewportHeight:0.0}");
                    var colorTop = window.ColorModeBox.TransformToAncestor(scroll).Transform(new Point(0, 0)).Y;
                    Assert.True(colorTop >= 0 && colorTop + window.ColorModeBox.ActualHeight <= scroll.ViewportHeight + 1,
                        "M2 颜色控件应在 1084 高度视口内可见");
                    Assert.Equal(3, window.PrinterColorRows.Count);
                    var queueTop = window.PrinterColorRows[^1].Combo.TransformToAncestor(scroll).Transform(new Point(0, 0)).Y;
                    Assert.True(queueTop + window.PrinterColorRows[^1].Combo.ActualHeight <= scroll.ViewportHeight + 1,
                        "M2 队列颜色行应在 1084 高度视口内可见");
                }
                finally
                {
                    window.Close();
                }
            }
            finally { Cleanup(dir); }
        });
    }

    [Fact]
    public void Default_task_options_diagnostics_probe_passes()
    {
        var dir = NewTempDir("hn-m3-task-probe");
        RunSta(() =>
        {
            try
            {
                Assert.Equal(0, DefaultTaskOptionsDiagnosticsCommand.RunProbe(dir));
            }
            finally { Cleanup(dir); }
        });
    }
}
