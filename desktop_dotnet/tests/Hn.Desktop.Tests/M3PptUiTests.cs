using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Core.Presentation;
using Hn.Core.Printing;
using Hn.Desktop;
using Hn.Desktop.Batch;
using Hn.Desktop.Diagnostics;
using Hn.Desktop.Settings;
using Hn.Desktop.ViewModels;
using Hn.Documents.Conversion;
using Hn.Documents.Presentation;
using Hn.Persistence;
using Hn.Printing;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// M3 主窗演示文稿版式面板/引擎下拉/待应用闸门/转换路由与 H-10 隔离测试。
/// 不启动真实 Office：可用性用 PptAvailabilityProvider 注入，转换用 ConversionDelegate 注入。
/// </summary>
public class M3PptUiTests
{
    private sealed class RecordingSink : IPrintSprintSink
    {
        public List<PrintSprintEvent> Events { get; } = new();

        public Task HandleAsync(PrintSprintEvent printEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(printEvent);
            return Task.CompletedTask;
        }
    }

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

    private static void PumpUntil(Task task)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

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

    private static void RunStaAsync(Func<Task> action, int timeoutSeconds = 120) => RunSta(() => PumpUntil(action()), timeoutSeconds);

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

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static string WriteConfig(string dir, string json)
    {
        var path = Path.Combine(dir, "print_config.json");
        File.WriteAllText(path, json, new UTF8Encoding(false));
        return path;
    }

    private static string WriteDummyPresentation(string path)
    {
        // 最小空 ZIP 头：只用于行识别/面板演示，不触发转换。
        File.WriteAllBytes(path, new byte[] { 0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        return path;
    }

    private static string ComboTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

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

    private static void SelectRows(MainWindow window, params FileRow[] rows)
    {
        window.FileList.SelectedItems.Clear();
        foreach (var row in rows) window.FileList.SelectedItems.Add(row);
        PumpIdle();
    }

    private static Color DisabledColor(Window window) =>
        ((SolidColorBrush)window.FindResource("DisabledForegroundBrush")).Color;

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

    private static JsonObject FullPptJson(string layout, int spp, string order = "horizontal", string orientation = "auto",
        bool frame = false, bool hidden = false) => PptOptions.ToJson(new PptLayoutOptions
        {
            Layout = layout,
            SlidesPerPage = spp,
            HandoutOrder = order,
            HandoutOrientation = orientation,
            FrameSlides = frame,
            PrintHidden = hidden,
        });

    private static Func<FileRow, string, CloudPrintTask?, DocumentConversionOptions, CancellationToken, Task<DocumentConversionResult>>
        SuccessfulConversion(Action<FileRow, DocumentConversionOptions>? capture = null) =>
        (row, output, cloudTask, options, cancellationToken) =>
        {
            capture?.Invoke(row, options);
            File.Copy(Fixture("mixed_sizes.pdf"), output, overwrite: true);
            return Task.FromResult(new DocumentConversionResult(true, null, output, "libreoffice", PageCount: 6));
        };

    // ============================================================
    // (1) FileRow：演示文稿识别 / 引擎显示 / 有效签名与 pending
    // ============================================================
    [Fact]
    public void FileRow_ppt_options_presentation_detection_engine_and_pending_signature()
    {
        var row = new FileRow("TEST-deck.pptx");
        Assert.Equal("{}", row.AgentPptOptionsJson);
        Assert.True(row.IsPresentation);
        Assert.True(new FileRow("TEST-a.ppt").IsPresentation);
        Assert.True(new FileRow("TEST-a.dps").IsPresentation);
        Assert.True(new FileRow("TEST-a.odp").IsPresentation);
        Assert.False(new FileRow("TEST-a.docx").IsPresentation);

        Assert.Equal("PowerPoint", row.EngineText);
        Assert.Equal("PowerPoint", row.PptEngineDisplay);
        Assert.Contains("演示文稿", row.FormatNote);
        row.PptEngine = "wps";
        Assert.Equal("WPS 演示", row.EngineText);
        Assert.Contains("WPS 演示", row.FormatNote);
        row.AgentEngine = "libreoffice";
        Assert.Equal("LibreOffice", row.EngineText);
        Assert.Contains("LibreOffice", row.FormatNote);
        var dps = new FileRow("TEST-deck.dps");
        Assert.Equal("wps", dps.PptEngine);
        Assert.Equal("WPS 演示", dps.EngineText);
        Assert.Equal("wps", FileRow.NormalizePptEngine("powerpoint", "TEST-deck.dps"));

        // 每文件版式非默认 → 有效签名非空，初始 pending。
        var options = FullPptJson("handouts", 4, "vertical", "landscape", frame: true, hidden: true);
        row.AgentPptOptionsJson = options.ToJsonString();
        Assert.True(row.PptPendingReconvert);
        Assert.NotEqual("", row.PptEffectiveSignature);
        row.PptAppliedSignature = row.PptEffectiveSignature;
        Assert.False(row.PptPendingReconvert);

        // 全局默认补齐：自身选项为空时签名跟随全局默认（默认快照 → 空签名）。
        row.AgentPptOptionsJson = "{}";
        row.PptDefaults = DefaultTaskOptions.Default;
        Assert.Equal("", row.PptEffectiveSignature);
        Assert.True(row.PptPendingReconvert); // 与上一次已应用的 handouts 签名不同
        row.PptAppliedSignature = row.PptEffectiveSignature;
        Assert.False(row.PptPendingReconvert);

        var nonDefaultDefaults = DefaultTaskOptions.Default with
        {
            PptLayout = "handouts",
            PptSlidesPerPage = 6,
            PptHandoutOrder = "vertical",
            PptHandoutOrientation = "landscape",
            PptFrameSlides = true,
            PptPrintHidden = true,
        };
        row.PptDefaults = nonDefaultDefaults;
        Assert.True(row.PptPendingReconvert); // 全局默认变化 → 需重转
        Assert.Equal(
            PptOptions.Signature(PptOptions.FromJson(FullPptJson("handouts", 6, "vertical", "landscape", true, true))),
            row.PptEffectiveSignature);
        row.PptDefaults = DefaultTaskOptions.Default;
        Assert.False(row.PptPendingReconvert);

        // 引擎改选 → 当前已应用签名相同但引擎不同 → pending。
        row.MarkPptApplied(row.PptEffectiveSignature, "powerpoint");
        row.AgentEngine = "wps";
        row.PptEngine = "wps";
        row.MarkPptEngineChanged();
        Assert.True(row.PptPendingReconvert);
        row.AgentEngine = "powerpoint";
        row.PptEngine = "powerpoint";
        Assert.False(row.PptPendingReconvert);

        // 非演示文稿永远不 pending。
        var pdf = new FileRow("TEST-a.pdf") { AgentPptOptionsJson = options.ToJsonString() };
        Assert.False(pdf.IsPresentation);
        Assert.False(pdf.PptPendingReconvert);
        Assert.Equal("{}", new FileRow("TEST-a.docx").AgentPptOptionsJson);
    }

    // ============================================================
    // (2) 面板显隐 / 有效值映射 / 多选仅写 PPT / 跟随默认 / 冻结
    // ============================================================
    [Fact]
    public void Main_window_ppt_panel_visibility_mapping_follow_mixed_and_frozen()
    {
        var dir = NewTempDir("hn-m3-panel");
        RunSta(() =>
        {
            try
            {
                WriteConfig(dir,
                    "{\"simplex_price\":0.2,\"duplex_price\":0.3,\"color_simplex_price\":0.4,\"color_duplex_price\":0.6,"
                    + "\"default_task_options\":{\"ppt_layout\":\"handouts\",\"ppt_slides_per_page\":6,"
                    + "\"ppt_handout_order\":\"vertical\",\"ppt_handout_orientation\":\"landscape\","
                    + "\"ppt_frame_slides\":true,\"ppt_print_hidden\":false}}");
                var docx = Path.Combine(dir, "TEST-doc.docx");
                File.WriteAllText(docx, "TEST");
                var pptx = WriteDummyPresentation(Path.Combine(dir, "TEST-deck.pptx"));
                var pdf = Path.Combine(dir, "TEST-plain.pdf");
                File.Copy(Fixture("mixed_sizes.pdf"), pdf);

                var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                try
                {
                    window.PptAvailabilityProvider = () => new PptEngineAvailability(true, true, true);
                    window.PptAuthorEngineProvider = _ => "";
                    window.WindowStartupLocation = WindowStartupLocation.Manual;
                    window.Left = -20000;
                    window.Top = -20000;
                    window.ShowInTaskbar = false;
                    window.Show();
                    PumpIdle();

                    window.AddPaths(new[] { docx, pptx, pdf });
                    PumpIdle();
                    var docxRow = window.Files[0];
                    var pptRow = window.Files[1];
                    var pdfRow = window.Files[2];
                    Assert.True(pptRow.IsPresentation);
                    Assert.False(pptRow.PptPendingReconvert);
                    Assert.Equal(PptOptions.Signature(PptOptions.FromJson(FullPptJson("handouts", 6, "vertical", "landscape", true, false))),
                        pptRow.PptAppliedSignature);

                    // 无选中：面板隐藏。
                    SelectRows(window);
                    Assert.Equal(Visibility.Collapsed, window.PptLayoutGroup.Visibility);

                    // 选普通文档：PPT 面板隐藏（表格面板也不显示）。
                    SelectRows(window, docxRow);
                    Assert.Equal(Visibility.Collapsed, window.PptLayoutGroup.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.SheetLayoutGroup.Visibility);

                    // 选 PPT：面板显示，值按 resolve(global, own) 映射（handouts 6 → 幻灯片 + 6 张）。
                    SelectRows(window, pptRow);
                    Assert.Equal(Visibility.Visible, window.PptLayoutGroup.Visibility);
                    Assert.Equal("slides", ComboTag(window.PptLayoutCombo));
                    Assert.Equal("6", ComboTag(window.PptSlidesPerPageCombo));
                    Assert.Equal("vertical", ComboTag(window.PptOrderCombo));
                    Assert.Equal("landscape", ComboTag(window.PptOrientationCombo));
                    Assert.True(window.PptFrameSlidesCheck.IsChecked == true);
                    Assert.True(window.PptPrintHiddenCheck.IsChecked == false);
                    Assert.Equal(Visibility.Visible, window.PptOrderCombo.Visibility);
                    Assert.Equal(Visibility.Visible, window.PptOrientationCombo.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.PptHintText.Visibility);
                    Assert.True(window.PptApplyButton.IsEnabled);
                    Assert.True(window.PptFollowDefaultButton.IsEnabled);

                    // M1 滚轮守卫：滚轮落在新增下拉上不改选中项。
                    var beforeWheel = window.PptSlidesPerPageCombo.SelectedIndex;
                    RaiseWheel(window.PptSlidesPerPageCombo);
                    Assert.Equal(beforeWheel, window.PptSlidesPerPageCombo.SelectedIndex);

                    // 混合选中文档 + PPT：面板仍显示，改版式只写 PPT 行；幻灯片+2 张 → 内部 handouts。
                    SelectRows(window, docxRow, pptRow);
                    Assert.Equal(Visibility.Visible, window.PptLayoutGroup.Visibility);
                    SelectComboTag(window.PptSlidesPerPageCombo, "2");
                    PumpIdle();
                    Assert.Equal("2", ComboTag(window.PptSlidesPerPageCombo));
                    Assert.Equal(Visibility.Collapsed, window.PptOrderCombo.Visibility);
                    Assert.Equal(Visibility.Visible, window.PptOrientationCombo.Visibility);
                    Assert.Equal("{}", docxRow.AgentPptOptionsJson);
                    Assert.False(docxRow.PptPendingReconvert);
                    var mixed = JsonNode.Parse(pptRow.AgentPptOptionsJson)!.AsObject();
                    Assert.Equal("handouts", mixed["layout"]!.GetValue<string>());
                    Assert.Equal(2, mixed["slides_per_page"]!.GetValue<int>());
                    Assert.Equal("vertical", mixed["handout_order"]!.GetValue<string>());
                    Assert.Equal("landscape", mixed["handout_orientation"]!.GetValue<string>());
                    Assert.True(mixed["frame_slides"]!.GetValue<bool>());
                    Assert.False(mixed["print_hidden"]!.GetValue<bool>());
                    Assert.True(pptRow.PptPendingReconvert);
                    Assert.Equal(Visibility.Visible, window.PptHintText.Visibility);
                    Assert.Contains("应用并重新转换", window.PptHintText.Text);

                    // 切回单选并「跟随默认」：清空每文件选项、面板回显全局默认、不自动重转（pending 按签名自动算回）。
                    SelectRows(window, pptRow);
                    window.PptFollowDefaultButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    PumpIdle();
                    Assert.Equal("{}", pptRow.AgentPptOptionsJson);
                    Assert.Equal("slides", ComboTag(window.PptLayoutCombo));
                    Assert.Equal("6", ComboTag(window.PptSlidesPerPageCombo));
                    Assert.Equal("vertical", ComboTag(window.PptOrderCombo));
                    Assert.Equal("landscape", ComboTag(window.PptOrientationCombo));
                    Assert.True(window.PptFrameSlidesCheck.IsChecked == true);
                    Assert.False(pptRow.PptPendingReconvert);
                    Assert.Equal(Visibility.Collapsed, window.PptHintText.Visibility);

                    // 冻结标签页：控件禁用、关联标签灰显、程序化改控件不回写。
                    window.Tabs[0].IsFrozen = true;
                    PumpIdle();
                    Assert.False(window.PptLayoutCombo.IsEnabled);
                    Assert.False(window.PptSlidesPerPageCombo.IsEnabled);
                    Assert.False(window.PptSlidesPerPageLabel.IsEnabled);
                    Assert.Equal(DisabledColor(window), ((SolidColorBrush)window.PptSlidesPerPageLabel.Foreground).Color);
                    Assert.False(window.PptOrderCombo.IsEnabled);
                    Assert.False(window.PptFrameSlidesCheck.IsEnabled);
                    Assert.False(window.PptApplyButton.IsEnabled);
                    Assert.False(window.PptFollowDefaultButton.IsEnabled);
                    var before = pptRow.AgentPptOptionsJson;
                    SelectComboTag(window.PptSlidesPerPageCombo, "9");
                    PumpIdle();
                    Assert.Equal(before, pptRow.AgentPptOptionsJson);

                    window.Tabs[0].IsFrozen = false;
                    PumpIdle();
                    Assert.True(window.PptLayoutCombo.IsEnabled);
                }
                finally
                {
                    window.DisposeForSelfTest();
                }
            }
            finally { Cleanup(dir); }
        });
    }

    // ============================================================
    // (3) 控件联动显隐 / 引擎下拉可用性 / 无可用引擎警告
    // ============================================================
    [Fact]
    public void Main_window_ppt_control_linkage_and_engine_dropdown_availability()
    {
        var dir = NewTempDir("hn-m3-linkage");
        RunSta(() =>
        {
            try
            {
                WriteConfig(dir, "{}");
                var docx = Path.Combine(dir, "TEST-doc.docx");
                File.WriteAllText(docx, "TEST");
                var pptx = WriteDummyPresentation(Path.Combine(dir, "TEST-deck.pptx"));
                var dps = WriteDummyPresentation(Path.Combine(dir, "TEST-deck.dps"));
                var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                try
                {
                    var availability = new PptEngineAvailability(true, false, true);
                    window.PptAvailabilityProvider = () => availability;
                    window.PptAuthorEngineProvider = _ => "";
                    window.AddPaths(new[] { docx, pptx, dps });
                    PumpIdle();
                    var docxRow = window.Files[0];
                    var pptRow = window.Files[1];
                    var dpsRow = window.Files[2];
                    SelectRows(window, pptRow);
                    Assert.Equal(Visibility.Visible, window.PptLayoutGroup.Visibility);

                    // 幻灯片 + 1 张：显隐/启用按 Python _sync_ppt_controls。
                    Assert.Equal("slides", ComboTag(window.PptLayoutCombo));
                    Assert.Equal("1", ComboTag(window.PptSlidesPerPageCombo));
                    Assert.Equal(Visibility.Visible, window.PptSlidesPerPageCombo.Visibility);
                    Assert.True(window.PptSlidesPerPageCombo.IsEnabled);
                    Assert.Equal(Visibility.Collapsed, window.PptOrderCombo.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.PptOrderLabel.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.PptOrientationCombo.Visibility);
                    Assert.Equal(Visibility.Visible, window.PptFrameSlidesCheck.Visibility);
                    Assert.True(window.PptFrameSlidesCheck.IsEnabled);
                    Assert.Equal(Visibility.Visible, window.PptPrintHiddenCheck.Visibility);
                    Assert.True(window.PptPrintHiddenCheck.IsEnabled);

                    // 幻灯片 + 2/3 张：显示方向，隐藏顺序。
                    SelectComboTag(window.PptSlidesPerPageCombo, "2");
                    PumpIdle();
                    Assert.Equal(Visibility.Visible, window.PptOrientationCombo.Visibility);
                    Assert.True(window.PptOrientationCombo.IsEnabled);
                    Assert.Equal(Visibility.Visible, window.PptOrientationLabel.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.PptOrderCombo.Visibility);
                    SelectComboTag(window.PptSlidesPerPageCombo, "3");
                    PumpIdle();
                    Assert.Equal(Visibility.Visible, window.PptOrientationCombo.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.PptOrderCombo.Visibility);
                    Assert.Equal("handouts", JsonNode.Parse(pptRow.AgentPptOptionsJson)!["layout"]!.GetValue<string>());

                    // 幻灯片 + 4/6/9 张：全部显示。
                    foreach (var spp in new[] { "4", "6", "9" })
                    {
                        SelectComboTag(window.PptSlidesPerPageCombo, spp);
                        PumpIdle();
                        Assert.Equal(Visibility.Visible, window.PptSlidesPerPageCombo.Visibility);
                        Assert.Equal(Visibility.Visible, window.PptOrderCombo.Visibility);
                        Assert.True(window.PptOrderCombo.IsEnabled);
                        Assert.Equal(Visibility.Visible, window.PptOrientationCombo.Visibility);
                        Assert.True(window.PptOrientationCombo.IsEnabled);
                        Assert.Equal(Visibility.Visible, window.PptFrameSlidesCheck.Visibility);
                        Assert.Equal(Visibility.Visible, window.PptPrintHiddenCheck.Visibility);
                    }

                    // 备注页：隐藏页数/顺序，显示方向/加框/隐藏。
                    SelectComboTag(window.PptLayoutCombo, "notes");
                    PumpIdle();
                    Assert.Equal(Visibility.Collapsed, window.PptSlidesPerPageCombo.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.PptSlidesPerPageLabel.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.PptOrderCombo.Visibility);
                    Assert.Equal(Visibility.Visible, window.PptOrientationCombo.Visibility);
                    Assert.True(window.PptOrientationCombo.IsEnabled);
                    Assert.Equal(Visibility.Visible, window.PptFrameSlidesCheck.Visibility);
                    Assert.Equal(Visibility.Visible, window.PptPrintHiddenCheck.Visibility);

                    // 大纲：仅显示方向，其余隐藏。
                    SelectComboTag(window.PptLayoutCombo, "outline");
                    PumpIdle();
                    Assert.Equal(Visibility.Collapsed, window.PptSlidesPerPageCombo.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.PptOrderCombo.Visibility);
                    Assert.Equal(Visibility.Visible, window.PptOrientationCombo.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.PptFrameSlidesCheck.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.PptPrintHiddenCheck.Visibility);
                    Assert.Equal("outline", JsonNode.Parse(pptRow.AgentPptOptionsJson)!["layout"]!.GetValue<string>());

                    // 引擎下拉：PPT 3 项，WPS 不可用 → IsEnabled=false + 中文 ToolTip；提示列出可用性。
                    Assert.Equal(3, window.RowEngineCombo.Items.Count);
                    var items = window.RowEngineCombo.Items.Cast<ComboBoxItem>().ToList();
                    Assert.Equal(new[] { "PowerPoint", "WPS 演示", "LibreOffice" }, items.Select(i => i.Content as string).ToArray());
                    Assert.Equal(new[] { "powerpoint", "wps", "libreoffice" }, items.Select(i => i.Tag as string).ToArray());
                    Assert.True(items[0].IsEnabled);
                    Assert.False(items[1].IsEnabled);
                    Assert.True(items[2].IsEnabled);
                    Assert.Contains("WPS 演示", items[1].ToolTip?.ToString() ?? "");
                    Assert.Contains("不可用", items[1].ToolTip?.ToString() ?? "");
                    Assert.Equal("powerpoint", ComboTag(window.RowEngineCombo));
                    Assert.Contains("可用引擎", window.PptEngineHintText.Text);
                    Assert.Contains("PowerPoint", window.PptEngineHintText.Text);
                    Assert.Contains("LibreOffice", window.PptEngineHintText.Text);
                    Assert.Contains("WPS 演示", window.PptEngineHintText.Text);
                    Assert.Contains("不可用", window.PptEngineHintText.Text);

                    // 用户改选引擎 → 写 row.AgentEngine、清旧转换、标 pending（不自动重转）。
                    SelectComboTag(window.RowEngineCombo, "libreoffice");
                    PumpIdle();
                    Assert.Equal("libreoffice", pptRow.AgentEngine);
                    Assert.Equal("LibreOffice", pptRow.EngineText);
                    Assert.True(pptRow.PptPendingReconvert);
                    Assert.Equal(Visibility.Visible, window.PptHintText.Visibility);

                    // 非 PPT 选择：恢复原有 Word/Markdown 项，PPT 项移除。
                    SelectRows(window, docxRow);
                    Assert.Equal(Visibility.Collapsed, window.PptLayoutGroup.Visibility);
                    var baseItems = window.RowEngineCombo.Items.Cast<ComboBoxItem>().ToList();
                    Assert.Equal(new[] { "", "word", "libreoffice", "wkhtmltopdf", "browser", "pandoc" },
                        baseItems.Select(i => i.Tag as string).ToArray());
                    Assert.DoesNotContain(baseItems, i => (i.Tag as string) == "powerpoint");
                    Assert.DoesNotContain(baseItems, i => (i.Content as string) == "PowerPoint");

                    // 回到 PPT：恢复 3 项且回显用户改选的 LibreOffice。
                    SelectRows(window, pptRow);
                    Assert.Equal(3, window.RowEngineCombo.Items.Count);
                    Assert.Equal("libreoffice", ComboTag(window.RowEngineCombo));

                    // .dps：PowerPoint 项禁用（中文 ToolTip），默认 WPS 演示。
                    availability = new PptEngineAvailability(true, true, true);
                    SelectRows(window, dpsRow);
                    var dpsItems = window.RowEngineCombo.Items.Cast<ComboBoxItem>().ToList();
                    Assert.False(dpsItems[0].IsEnabled);
                    Assert.Contains(".dps", dpsItems[0].ToolTip?.ToString() ?? "");
                    Assert.True(dpsItems[1].IsEnabled);
                    Assert.Equal("wps", ComboTag(window.RowEngineCombo));
                    Assert.Equal("wps", dpsRow.PptEngine);
                    Assert.Contains(".dps", window.PptEngineHintText.Text);

                    // 全部不可用：面板仍显示、提示中文警告、项全禁用。
                    availability = new PptEngineAvailability(false, false, false);
                    SelectRows(window, pptRow);
                    Assert.Equal(Visibility.Visible, window.PptLayoutGroup.Visibility);
                    Assert.Contains("警告", window.PptEngineHintText.Text);
                    Assert.Contains("未检测到可用", window.PptEngineHintText.Text);
                    Assert.All(window.RowEngineCombo.Items.Cast<ComboBoxItem>(), i => Assert.False(i.IsEnabled));
                    Assert.True(window.PptApplyButton.IsEnabled);
                }
                finally
                {
                    window.DisposeForSelfTest();
                }
            }
            finally { Cleanup(dir); }
        });
    }

    // ============================================================
    // (4) 待应用闸门：修改→打印阻断、应用重转→放行、失败保持 pending、引擎改选
    // ============================================================
    [Fact]
    public void Main_window_ppt_pending_blocks_print_apply_reconvert_releases_and_failure_keeps_pending()
    {
        var dir = NewTempDir("hn-m3-gate");
        RunStaAsync(async () =>
        {
            try
            {
                WriteConfig(dir, "{\"simplex_price\":0.2,\"duplex_price\":0.3,\"color_simplex_price\":0.4,\"color_duplex_price\":0.6}");
                var pptx = WriteDummyPresentation(Path.Combine(dir, "TEST-deck.pptx"));
                var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                try
                {
                    window.PptAvailabilityProvider = () => new PptEngineAvailability(true, true, true);
                    window.PptAuthorEngineProvider = _ => "";
                    var conversions = 0;
                    var captured = new List<DocumentConversionOptions>();
                    var failConversions = false;
                    window.ConversionDelegate = (row, output, cloudTask, options, ct) =>
                    {
                        conversions++;
                        captured.Add(options);
                        if (failConversions)
                        {
                            return Task.FromResult(new DocumentConversionResult(false, "模拟转换失败", output, "none", "TEST_FAIL"));
                        }

                        File.Copy(Fixture("mixed_sizes.pdf"), output, overwrite: true);
                        return Task.FromResult(new DocumentConversionResult(true, null, output, "libreoffice", PageCount: 6));
                    };
                    var sink = new RecordingSink();
                    window.PrintSinkFactory = () => sink;
                    window.PrintBackendFactory = _ => new RecordOnlyBackend();
                    window.PrintThumbnailFactory = _ => null;

                    window.AddPaths(new[] { pptx });
                    PumpIdle();
                    var row = Assert.Single(window.Files);
                    row.ApplyInspect(6);
                    SelectRows(window, row);
                    Assert.False(row.PptPendingReconvert);

                    // 无 pending：正常打印（首次转换走注入委托）。
                    var gate = new PrintSafetyGate(PrinterName: "TEST-Queue");
                    var normal = await window.RunPrintSprintAsync(gate, (PrintSequenceMode?)null, CancellationToken.None, interactive: false);
                    Assert.Equal(PrintJobPhase.Completed, normal.Phase);
                    Assert.Equal(1, conversions);
                    Assert.NotEmpty(sink.Events);

                    // 修改版式 → pending（不自动重转）；提示可见。
                    SelectComboTag(window.PptSlidesPerPageCombo, "4");
                    PumpIdle();
                    Assert.True(row.PptPendingReconvert);
                    Assert.Equal(1, conversions);
                    Assert.Equal(Visibility.Visible, window.PptHintText.Visibility);
                    Assert.Contains("应用并重新转换", window.PptHintText.Text);

                    // 打印被拦截：不启动打印、不重用旧转换、中文提示写入状态栏与日志。
                    var blocked = await window.RunPrintSprintAsync(gate, (PrintSequenceMode?)null, CancellationToken.None, interactive: false);
                    Assert.Equal(PrintJobPhase.Failed, blocked.Phase);
                    Assert.Equal(MainWindow.PptPendingGateMessage, blocked.Error);
                    Assert.Equal(MainWindow.PptPendingGateMessage, window.StatusText);
                    Assert.Contains("应用并重新转换", window.StatusText);
                    Assert.Equal(1, conversions);
                    Assert.True(window.BlockedByPendingPptReconvert());
                    Assert.True(window.BlockedByPendingPptReconvert(new[] { row }));

                    // 「应用并重新转换」：清除旧转换 → 用新选项重转 → 更新 applied/pending。
                    await window.ApplyPptLayoutAsync();
                    Assert.Equal(2, conversions);
                    Assert.Equal("handouts", captured[^1].PptLayout!.Layout);
                    Assert.Equal(4, captured[^1].PptLayout!.SlidesPerPage);
                    Assert.False(row.PptPendingReconvert);
                    Assert.Equal(row.PptEffectiveSignature, row.PptAppliedSignature);
                    Assert.Equal(PptOptions.Signature(PptOptions.FromJson(FullPptJson("handouts", 4))), row.PptAppliedSignature);
                    Assert.Equal(Visibility.Collapsed, window.PptHintText.Visibility);

                    // 放行：重新打印成功，复用刚转换的预览（不再额外转换）。
                    var afterApply = await window.RunPrintSprintAsync(gate, (PrintSequenceMode?)null, CancellationToken.None, interactive: false);
                    Assert.Equal(PrintJobPhase.Completed, afterApply.Phase);
                    Assert.Equal(2, conversions);

                    // 失败：保持 pending + 中文错误。
                    SelectComboTag(window.PptSlidesPerPageCombo, "6");
                    PumpIdle();
                    Assert.True(row.PptPendingReconvert);
                    var appliedBeforeFailure = row.PptAppliedSignature;
                    failConversions = true;
                    await window.ApplyPptLayoutAsync();
                    Assert.True(row.PptPendingReconvert);
                    Assert.Equal(appliedBeforeFailure, row.PptAppliedSignature);
                    Assert.Contains("失败", window.StatusText);
                    Assert.Equal(Visibility.Visible, window.PptHintText.Visibility);
                    Assert.Equal(3, conversions);

                    // 恢复成功重转 → 清 pending。
                    failConversions = false;
                    await window.ApplyPptLayoutAsync();
                    Assert.False(row.PptPendingReconvert);
                    Assert.Equal(4, conversions);

                    // 引擎改选 → 清除旧转换并标记 pending；应用重转用新 OfficeEngine。
                    SelectComboTag(window.RowEngineCombo, "wps");
                    PumpIdle();
                    Assert.Equal("wps", row.AgentEngine);
                    Assert.True(row.PptPendingReconvert);
                    var blockedEngine = await window.RunPrintSprintAsync(gate, (PrintSequenceMode?)null, CancellationToken.None, interactive: false);
                    Assert.Equal(PrintJobPhase.Failed, blockedEngine.Phase);
                    Assert.Equal(4, conversions);
                    await window.ApplyPptLayoutAsync();
                    Assert.Equal(5, conversions);
                    Assert.Equal("wps", captured[^1].OfficeEngine);
                    Assert.False(row.PptPendingReconvert);
                }
                finally
                {
                    window.DisposeForSelfTest();
                }
            }
            finally { Cleanup(dir); }
        });
    }

    // ============================================================
    // (5) BuildConversionOptions 透传 + H-10 xlsx/PPT 隔离与合并
    // ============================================================
    [Fact]
    public void Main_window_build_conversion_options_and_h10_xlsx_ppt_layout_resolution()
    {
        var dir = NewTempDir("hn-m3-options");
        RunSta(() =>
        {
            try
            {
                WriteConfig(dir,
                    "{\"default_task_options\":{\"paper\":\"A3\",\"orientation\":\"landscape\",\"fit\":\"sheet\","
                    + "\"print_range\":\"workbook\",\"center_h\":false,\"worksheet\":\"汇总\","
                    + "\"ppt_layout\":\"handouts\",\"ppt_slides_per_page\":6,\"ppt_handout_order\":\"vertical\","
                    + "\"ppt_handout_orientation\":\"landscape\",\"ppt_frame_slides\":true,\"ppt_print_hidden\":true}}");
                var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                try
                {
                    window.PptAvailabilityProvider = () => new PptEngineAvailability(true, true, true);
                    window.PptAuthorEngineProvider = _ => "";

                    // xlsx：无 own → 全局默认补齐。
                    var xlsxRow = new FileRow(Path.Combine(dir, "TEST-book.xlsx"));
                    var xlsxOptions = window.BuildConversionOptions(xlsxRow, null);
                    Assert.Null(xlsxOptions.PptLayout);
                    Assert.NotNull(xlsxOptions.XlsxLayout);
                    Assert.Equal("A3", xlsxOptions.XlsxLayout!.PaperSize);
                    Assert.Equal("landscape", xlsxOptions.XlsxLayout.Orientation);
                    Assert.Equal("sheet", xlsxOptions.XlsxLayout.Fit);
                    Assert.Equal("workbook", xlsxOptions.XlsxLayout.PrintRange);
                    Assert.False(xlsxOptions.XlsxLayout.CenterH);
                    Assert.Equal("汇总", xlsxOptions.XlsxLayout.Sheet);
                    Assert.Equal(Path.Combine(dir, "pdf_cache"), xlsxOptions.ConversionCacheDirectory);
                    Assert.Null(MainWindow.ParsePptLayout(xlsxRow, window.ReadDefaultTaskOptions()));
                    Assert.Null(MainWindow.ParseXlsxLayout(new FileRow(Path.Combine(dir, "TEST-book2.xlsx"))));

                    // xlsx：own 覆盖优先，其余沿用全局默认。
                    xlsxRow.AgentXlsxOptionsJson = "{\"paper_size\":\"A5\",\"fit\":\"cols\",\"center_h\":true}";
                    var ownXlsx = window.BuildConversionOptions(xlsxRow, null).XlsxLayout;
                    Assert.NotNull(ownXlsx);
                    Assert.Equal("A5", ownXlsx!.PaperSize);
                    Assert.Equal("landscape", ownXlsx.Orientation);
                    Assert.Equal("cols", ownXlsx.Fit);
                    Assert.Equal("workbook", ownXlsx.PrintRange);
                    Assert.True(ownXlsx.CenterH);
                    Assert.Equal("汇总", ownXlsx.Sheet);

                    // PPT：无 own → 全局默认；xlsx 字段不干扰。
                    var pptRow = new FileRow(Path.Combine(dir, "TEST-deck.pptx")) { AgentEngine = "wps" };
                    var pptOptions = window.BuildConversionOptions(pptRow, null);
                    Assert.Null(pptOptions.XlsxLayout);
                    Assert.NotNull(pptOptions.PptLayout);
                    Assert.Equal("handouts", pptOptions.PptLayout!.Layout);
                    Assert.Equal(6, pptOptions.PptLayout.SlidesPerPage);
                    Assert.Equal("vertical", pptOptions.PptLayout.HandoutOrder);
                    Assert.Equal("landscape", pptOptions.PptLayout.HandoutOrientation);
                    Assert.True(pptOptions.PptLayout.FrameSlides);
                    Assert.True(pptOptions.PptLayout.PrintHidden);
                    Assert.Equal("wps", pptOptions.OfficeEngine);
                    Assert.Equal(Path.Combine(dir, "pdf_cache"), pptOptions.ConversionCacheDirectory);

                    // PPT：own 覆盖全局；稀疏覆盖只覆盖显式键。
                    pptRow.AgentPptOptionsJson = "{\"layout\":\"notes\",\"frame_slides\":false}";
                    var ownPpt = window.BuildConversionOptions(pptRow, null).PptLayout;
                    Assert.NotNull(ownPpt);
                    Assert.Equal("notes", ownPpt!.Layout);
                    Assert.False(ownPpt.FrameSlides);
                    Assert.Equal(6, ownPpt.SlidesPerPage);
                    Assert.Equal("vertical", ownPpt.HandoutOrder);
                    Assert.Equal("landscape", ownPpt.HandoutOrientation);
                    Assert.True(ownPpt.PrintHidden);

                    // 云任务/本地同一 BuildConversionOptions：布局解析输出一致。
                    var fullPpt = FullPptJson("handouts", 2, "horizontal", "auto", false, true).ToJsonString();
                    pptRow.AgentPptOptionsJson = fullPpt;
                    var cloudParsed = CloudPrintTaskParser.TryParse(JsonNode.Parse(
                        "{\"task_id\":91,\"order_number\":\"HN-TEST-91\",\"file_name\":\"TEST-deck.pptx\",\"file_id\":\"F91\","
                        + "\"options\":{\"ppt_options\":" + fullPpt + "}}"), out var cloudTask);
                    Assert.True(cloudParsed);
                    Assert.NotNull(cloudTask);
                    var localOptions = window.BuildConversionOptions(pptRow, null);
                    var cloudOptions = window.BuildConversionOptions(pptRow, cloudTask);
                    Assert.Equal(localOptions.PptLayout, cloudOptions.PptLayout);
                    Assert.Equal(localOptions.XlsxLayout, cloudOptions.XlsxLayout);
                    Assert.Equal(localOptions.OfficeEngine, cloudOptions.OfficeEngine);
                    Assert.Equal(localOptions.ConversionCacheDirectory, cloudOptions.ConversionCacheDirectory);
                    Assert.False(localOptions.FromCloud);
                    Assert.True(cloudOptions.FromCloud);
                }
                finally
                {
                    window.DisposeForSelfTest();
                }
            }
            finally { Cleanup(dir); }
        });

        // H-10 反向：只配置 PPT 默认时，xlsx 不产生版式；只配置 xlsx 默认时，PPT 仍用内置默认。
        var isolateDir = NewTempDir("hn-m3-isolate");
        RunSta(() =>
        {
            try
            {
                WriteConfig(isolateDir, "{\"default_task_options\":{\"ppt_layout\":\"outline\"}}");
                var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = isolateDir, SuppressLoadedSideEffects = true };
                try
                {
                    var xlsxRow = new FileRow(Path.Combine(isolateDir, "TEST-book.xlsx"));
                    var xlsxOptions = window.BuildConversionOptions(xlsxRow, null);
                    Assert.Null(xlsxOptions.XlsxLayout);

                    WriteConfig(isolateDir, "{\"default_task_options\":{\"paper\":\"A3\",\"orientation\":\"landscape\"}}");
                    var pptRow = new FileRow(Path.Combine(isolateDir, "TEST-other.pptx"));
                    var pptOptions = window.BuildConversionOptions(pptRow, null);
                    Assert.NotNull(pptOptions.PptLayout);
                    Assert.Equal("slides", pptOptions.PptLayout!.Layout);
                    Assert.Null(pptOptions.XlsxLayout);
                }
                finally
                {
                    window.DisposeForSelfTest();
                }
            }
            finally { Cleanup(isolateDir); }
        });
    }

    // ============================================================
    // (6) 工作区/本地订单/云端/Agent 载荷与清缓存
    // ============================================================
    [Fact]
    public void Main_window_ppt_workspace_cloud_agent_payload_and_cache_clean_maintenance()
    {
        var dir = NewTempDir("hn-m3-payload");
        RunStaAsync(async () =>
        {
            try
            {
                WriteConfig(dir, "{\"simplex_price\":0.2,\"duplex_price\":0.3,\"color_simplex_price\":0.4,\"color_duplex_price\":0.6}");
                var pptx = WriteDummyPresentation(Path.Combine(dir, "TEST-ws.pptx"));
                var savedJson = FullPptJson("handouts", 4, "vertical", "portrait", true, false).ToJsonString();
                var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                try
                {
                    window.PptAvailabilityProvider = () => new PptEngineAvailability(true, true, true);
                    window.PptAuthorEngineProvider = _ => "";
                    window.AddPaths(new[] { pptx });
                    PumpIdle();
                    var row = Assert.Single(window.Files);
                    row.AgentPptOptionsJson = savedJson;
                    row.PptDefaults = window.ReadDefaultTaskOptions();
                    row.MarkPptApplied(row.PptEffectiveSignature, "powerpoint");
                    Assert.False(row.PptPendingReconvert);

                    // 工作区持久化：ppt_options_json 落盘；恢复后 applied=当前、无 pending。
                    window.SaveWorkspaceState();
                    var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "workspace_state.json")))!;
                    var savedFile = saved["tabs"]![0]!["files"]![0]!.AsObject();
                    Assert.Equal(savedJson, savedFile["ppt_options_json"]!.GetValue<string>());

                    var restoredWindow = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                    try
                    {
                        restoredWindow.PptAvailabilityProvider = () => new PptEngineAvailability(true, true, true);
                        restoredWindow.PptAuthorEngineProvider = _ => "";
                        Assert.True(restoredWindow.RestoreWorkspaceState());
                        var restored = Assert.Single(restoredWindow.Files);
                        Assert.Equal(savedJson, restored.AgentPptOptionsJson);
                        Assert.False(restored.PptPendingReconvert);
                        Assert.Equal(restored.PptEffectiveSignature, restored.PptAppliedSignature);
                    }
                    finally
                    {
                        restoredWindow.DisposeForSelfTest();
                    }

                    // 本地订单 payload 文件对象带 ppt_options。
                    var payload = window.BuildLocalOrderPayload(window.Tabs[0]);
                    var payloadFile = payload["files"]![0]!.AsObject();
                    var payloadPpt = payloadFile["ppt_options"]!.AsObject();
                    Assert.Equal("handouts", payloadPpt["layout"]!.GetValue<string>());
                    Assert.Equal(4, payloadPpt["slides_per_page"]!.GetValue<int>());
                    Assert.Equal("vertical", payloadPpt["handout_order"]!.GetValue<string>());
                    Assert.True(payloadPpt["frame_slides"]!.GetValue<bool>());

                    // 云端任务导入：CloudPrintTask.PptOptionsJson → FileRow.AgentPptOptionsJson，applied=当前。
                    var conversions = 0;
                    var cloudConversionOptions = new List<DocumentConversionOptions>();
                    window.ConversionDelegate = (r, output, cloudTask, options, ct) =>
                    {
                        conversions++;
                        cloudConversionOptions.Add(options);
                        File.Copy(Fixture("mixed_sizes.pdf"), output, overwrite: true);
                        return Task.FromResult(new DocumentConversionResult(true, null, output, "libreoffice", PageCount: 5));
                    };
                    var cloudPptJson = FullPptJson("handouts", 6, "horizontal", "auto", false, true).ToJsonString();
                    var cloudParsed = CloudPrintTaskParser.TryParse(JsonNode.Parse(
                        "{\"task_id\":92,\"order_number\":\"HN-TEST-92\",\"file_name\":\"TEST-cloud.pptx\",\"file_id\":\"F92\","
                        + "\"copies\":1,\"options\":{\"duplex\":\"off\",\"ppt_options\":" + cloudPptJson + "}}"), out var cloudTask);
                    Assert.True(cloudParsed);
                    Assert.NotNull(cloudTask);
                    Assert.Equal(cloudPptJson, cloudTask!.PptOptionsJson);
                    var cloudPath = WriteDummyPresentation(Path.Combine(dir, "TEST-cloud.pptx"));
                    var cloudRow = await window.AddCloudTaskAsync(cloudTask!, cloudPath);
                    Assert.NotNull(cloudRow);
                    Assert.Equal(cloudPptJson, cloudRow!.AgentPptOptionsJson);
                    Assert.False(cloudRow.PptPendingReconvert);
                    Assert.Equal(cloudRow.PptEffectiveSignature, cloudRow.PptAppliedSignature);
                    Assert.True(conversions >= 1);
                    Assert.NotNull(cloudConversionOptions[0].PptLayout);
                    Assert.Equal("handouts", cloudConversionOptions[0].PptLayout!.Layout);
                    Assert.Equal(6, cloudConversionOptions[0].PptLayout!.SlidesPerPage);
                    Assert.True(cloudConversionOptions[0].PptLayout!.PrintHidden);

                    // Agent 主机映射：读取带 PptOptions（归一完整六键），回写更新 FileRow 且 applied=当前。
                    var jobs = window.ReadAgentHostJobs("TEST-TAB");
                    Assert.NotNull(jobs);
                    var cloudJob = jobs!.Single(j => string.Equals(j.Path, cloudRow.Path, StringComparison.OrdinalIgnoreCase));
                    Assert.Equal("handouts", cloudJob.PptOptions["layout"]!.GetValue<string>());
                    Assert.Equal(6, cloudJob.PptOptions["slides_per_page"]!.GetValue<int>());
                    cloudJob.PptOptions = new JsonObject
                    {
                        ["layout"] = "notes",
                        ["slides_per_page"] = 2,
                        ["handout_order"] = "horizontal",
                        ["handout_orientation"] = "portrait",
                        ["frame_slides"] = false,
                        ["print_hidden"] = true,
                    };
                    await window.ApplyAgentHostJobsOnUiAsync("TEST-TAB", jobs!, CancellationToken.None);
                    var updated = window.Files.Single(f => string.Equals(f.Path, cloudRow.Path, StringComparison.OrdinalIgnoreCase));
                    var updatedJson = JsonNode.Parse(updated.AgentPptOptionsJson)!.AsObject();
                    Assert.Equal("notes", updatedJson["layout"]!.GetValue<string>());
                    Assert.Equal("portrait", updatedJson["handout_orientation"]!.GetValue<string>());
                    Assert.False(updated.PptPendingReconvert);
                    Assert.Equal(updated.PptEffectiveSignature, updated.PptAppliedSignature);

                    // 清缓存：缩略图清理后调用 NupCacheCleaner.Prune 并写中文日志（过期非活跃缓存被删）。
                    var nupDir = Path.Combine(dir, "nup_cache");
                    Directory.CreateDirectory(nupDir);
                    var stale = Path.Combine(nupDir, "stale.pdf");
                    File.WriteAllBytes(stale, new byte[] { (byte)'%', (byte)'P', (byte)'D', (byte)'F' });
                    File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-30));
                    window.OnClearLocalCacheRequested(null, "TEST-CACHE");
                    Assert.False(File.Exists(stale));
                    Assert.Contains(window.Logs, line => line.Contains("N-up") || line.Contains("缓存清理"));
                }
                finally
                {
                    window.DisposeForSelfTest();
                }
            }
            finally { Cleanup(dir); }
        });
    }

    // ============================================================
    // (7) M3 渲染支撑：showcase 不触发 Office，输出非空 PNG
    // ============================================================
    [Fact]
    public void Ui_render_m3_showcase_outputs_png_without_real_office()
    {
        var dir = NewTempDir("hn-m3-render-test");
        RunStaAsync(async () =>
        {
            try
            {
                var png = Path.Combine(dir, "m3-showcase.png");
                var code = await UiRenderCommand.RunAsync(png, dark: false, runPreview: true, m2Showcase: false, m3Showcase: true);
                Assert.Equal(0, code);
                Assert.True(File.Exists(png));
                Assert.True(new FileInfo(png).Length > 4096);
            }
            finally { Cleanup(dir); }
        });
    }
}
