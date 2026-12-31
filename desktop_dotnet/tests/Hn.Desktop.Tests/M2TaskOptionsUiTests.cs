using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Core.Printing;
using Hn.Desktop;
using Hn.Desktop.Batch;
using Hn.Desktop.Cloud;
using Hn.Desktop.Diagnostics;
using Hn.Desktop.Settings;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// M2 主窗/设置/计价契约：颜色默认与队列覆盖、N-up/对照/封面单面联动、
/// 物理页数计费、云端/本地 payload、工作区持久化与默认任务参数窗。
/// </summary>
public class M2TaskOptionsUiTests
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

    private sealed class FakeCloudRuntime : ICloudPrintRuntime
    {
        public List<(int TaskId, CloudTaskSuccessData Data)> Completed { get; } = new();
        public List<(int TaskId, CloudTaskSuccessData Data)> UncheckedCompleted { get; } = new();

        public Task<CloudReportSubmission?> CompleteTaskAsync(int taskId, CloudTaskSuccessData data, CancellationToken cancellationToken = default)
        {
            Completed.Add((taskId, data));
            return Task.FromResult<CloudReportSubmission?>(new CloudReportSubmission(CloudReportResult.SentPendingAck, new JsonObject()));
        }

        public Task<CloudReportSubmission?> FailTaskAsync(int taskId, string error, CancellationToken cancellationToken = default) =>
            Task.FromResult<CloudReportSubmission?>(new CloudReportSubmission(CloudReportResult.QueuedOffline, new JsonObject()));

        public Task<CloudReportSubmission> ReportTaskSuccessUncheckedAsync(int taskId, CloudTaskSuccessData data, CancellationToken cancellationToken = default)
        {
            UncheckedCompleted.Add((taskId, data));
            return Task.FromResult(new CloudReportSubmission(CloudReportResult.QueuedOffline, new JsonObject()));
        }

        public Task<CloudReportSubmission> ReportTaskFailureUncheckedAsync(int taskId, string error, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CloudReportSubmission(CloudReportResult.QueuedOffline, new JsonObject()));

        public Task<CloudThumbnailResult> UploadCloudThumbAsync(string fileId, int page, string size, string fmt, byte[] data, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CloudThumbnailResult(true, null));

        public Task<CloudThumbnailResult> UploadLocalOrderThumbAsync(string orderNumber, string fileName, int page, string fmt, byte[] data, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CloudThumbnailResult(true, null));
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

    private static void RunStaAsync(Func<Task> action, int timeoutSeconds = 120)
    {
        RunSta(() => PumpUntil(action()), timeoutSeconds);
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

    private static string Fixture(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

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

    private static void SelectComboIndexForTag(ComboBox box, string tag)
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

    private static Color DisabledColor(Window window) =>
        ((SolidColorBrush)window.FindResource("DisabledForegroundBrush")).Color;

    // ============================================================
    // (a) 行模型：颜色/N-up/对照、物理页数、单页硬闸门、计价
    // ============================================================
    [Fact]
    public void FileRow_color_nup_collate_physical_pages_pricing_and_collate_rules()
    {
        Assert.Equal(new[] { 1, 2, 4, 6, 8, 16 }, NupLayout.Choices);
        Assert.Equal("grayscale", ColorModes.Normalize(""));
        Assert.Equal("bw", ColorModes.Normalize("BW"));
        Assert.Equal("color", ColorModes.Normalize("color"));
        Assert.Equal("grayscale", ColorModes.Normalize("nonsense"));
        Assert.Null(PrinterColorProbe.Probe("HN-TEST-NO-SUCH-QUEUE-" + Guid.NewGuid().ToString("N")));

        var row = new FileRow("TEST-m2.pdf")
        {
            PageCountText = "7",
            AgentDuplex = "on",
            CopiesText = "2",
            ColorMode = "color",
        };
        row.SetPrices(0.2m, 0.3m, 0.4m, 0.6m);
        Assert.Equal("grayscale", new FileRow("TEST-default.pdf").ColorMode);
        Assert.Equal(1, new FileRow("TEST-default.pdf").PagesPerSheet);
        Assert.True(new FileRow("TEST-default.pdf").Collate);
        Assert.True(row.NupApplies);
        Assert.Equal(7, row.PhysicalPageCount);
        Assert.Equal("on", row.EffectiveDuplex);
        Assert.Equal("(3张×0.60+1张×0.40)×2份=¥4.40", row.CostText);
        Assert.Equal(4.4m, row.CostValue);

        // N-up 4：7 页 → 2 版；颜色 + 双面 → 每份 1 张彩双，2 份 = ¥1.20。
        row.PagesPerSheet = 4;
        Assert.Equal(4, row.PagesPerSheet);
        Assert.Equal(4, row.EffectivePagesPerSheet);
        Assert.Equal(2, row.PhysicalPageCount);
        Assert.Equal("on", row.EffectiveDuplex);
        Assert.Equal("(1张×0.60)×2份=¥1.20", row.CostText);
        Assert.Equal(1.2m, row.CostValue);

        // N-up > 1：封面单面页不参与计费且写入被清空（恢复 1 不自动勾回）。
        row.SimplexPages = "1";
        Assert.Equal("", row.SimplexPages);
        row.PagesPerSheet = 1;
        Assert.Equal("", row.SimplexPages);
        Assert.Equal(7, row.PhysicalPageCount);
        Assert.Equal("(3张×0.60+1张×0.40)×2份=¥4.40", row.CostText);

        // 非 N-up 适用格式：强制 1。
        var png = new FileRow("TEST-photo.png") { PageCountText = "4", AgentDuplex = "off" };
        Assert.False(png.NupApplies);
        png.PagesPerSheet = 4;
        Assert.Equal(1, png.PagesPerSheet);
        Assert.Equal(1, png.EffectivePagesPerSheet);
        Assert.Equal(4, png.PhysicalPageCount);

        // 单页硬闸门按物理页数：7 页 N-up 8 → 1 版 ⇒ 强制单面，按彩单计费。
        var single = new FileRow("TEST-single-physical.pdf")
        {
            PageCountText = "7",
            AgentDuplex = "on",
            CopiesText = "1",
            ColorMode = "color",
            PagesPerSheet = 8,
        };
        single.SetPrices(0.2m, 0.3m, 0.4m, 0.6m);
        Assert.Equal(1, single.PhysicalPageCount);
        Assert.Equal("off", single.EffectiveDuplex);
        Assert.Equal("单面", single.DuplexDisplay);
        Assert.Equal("1张×0.40=¥0.40", single.CostText);

        // 封面单面页（N-up=1）：6 页双面 + 第 1 页单面 = 2 双面张 + 2 单面张（¥2.00）；无色差。
        var simplex = new FileRow("TEST-simplex.pdf")
        {
            PageCountText = "6",
            AgentDuplex = "on",
            CopiesText = "1",
            ColorMode = "color",
            SimplexPages = "1",
        };
        simplex.SetPrices(0.2m, 0.3m, 0.4m, 0.6m);
        Assert.Equal("2张×0.60+2张×0.40=¥2.00", simplex.CostText);
        simplex.ColorMode = "bw";
        Assert.Equal("2张×0.30+2张×0.20=¥1.00", simplex.CostText);
        simplex.ColorMode = "grayscale";
        Assert.Equal("2张×0.30+2张×0.20=¥1.00", simplex.CostText);

        // 页码范围先折算有效页，再按 N-up 折叠物理页数。
        var ranged = new FileRow("TEST-ranged.pdf")
        {
            PageCountText = "10",
            PageRange = "1-3",
            AgentDuplex = "on",
            CopiesText = "2",
            ColorMode = "color",
            PagesPerSheet = 2,
        };
        ranged.SetPrices(0.2m, 0.3m, 0.4m, 0.6m);
        Assert.Equal(2, ranged.PhysicalPageCount);
        Assert.True(ranged.CollateUsable);
        Assert.Equal("(1张×0.60)×2份=¥1.20", ranged.CostText);

        // 对照：仅份数 > 1 且物理页数 > 1 时生效；不可用时有效值强制 true（原始偏好保留）。
        Assert.False(simplex.CollateUsable); // copies = 1
        Assert.True(simplex.EffectiveCollate);
        simplex.Collate = false;
        Assert.False(simplex.Collate);
        Assert.True(simplex.EffectiveCollate);
        simplex.CopiesText = "2";
        Assert.True(simplex.CollateUsable);
        Assert.False(simplex.EffectiveCollate);
        simplex.CopiesText = "1";
        Assert.False(simplex.CollateUsable);
        Assert.True(simplex.EffectiveCollate);

        // 物理页数 = 1 时对照不可用（即使份数 > 1）。
        var oneSheet = new FileRow("TEST-one-sheet.pdf")
        {
            PageCountText = "3",
            CopiesText = "2",
            PagesPerSheet = 4,
            Collate = false,
        };
        Assert.Equal(1, oneSheet.PhysicalPageCount);
        Assert.False(oneSheet.CollateUsable);
        Assert.True(oneSheet.EffectiveCollate);
    }

    // ============================================================
    // (a) 主窗：默认颜色优先级、新文件继承、切换打印机保留已有行
    // ============================================================
    [Fact]
    public void Main_window_new_files_inherit_effective_defaults_and_printer_switch_keeps_existing_rows()
    {
        var dir = NewTempDir("hn-m2-defaults");
        RunSta(() =>
        {
            try
            {
                var configPath = Path.Combine(dir, "print_config.json");
                File.WriteAllText(configPath,
                    "{\"default_task_options\":{\"color_mode\":\"bw\",\"pages_per_sheet\":4,\"collate\":false},\"simplex_price\":0.2,\"duplex_price\":0.3,\"color_simplex_price\":0.4,\"color_duplex_price\":0.6}",
                    new UTF8Encoding(false));
                PrinterProfileStore.WriteFile(
                    PrinterProfileStore.ProfilesPathFor(configPath),
                    new Dictionary<string, PrinterProfile>
                    {
                        ["TEST-QueueColor"] = new PrinterProfile { SupportsColor = true, DefaultColorMode = "color" },
                        ["TEST-QueueMono"] = new PrinterProfile { SupportsColor = false, DefaultColorMode = "" },
                    });
                var options = DefaultTaskOptions.Read(PrintConfigStore.Read(configPath));
                Assert.Equal("bw", PrinterColorPolicy.EffectiveDefaultColorMode(options, null));
                Assert.Equal("color", PrinterColorPolicy.EffectiveDefaultColorMode(options, new PrinterProfile { DefaultColorMode = "color" }));
                Assert.Equal("bw", PrinterColorPolicy.EffectiveDefaultColorMode(options, new PrinterProfile { DefaultColorMode = "invalid" }));

                var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir };
                try
                {
                    window.PrinterBox.ItemsSource = new[] { "（系统默认打印机）", "TEST-QueueColor", "TEST-QueueMono" };
                    window.PrinterBox.SelectedIndex = 1;
                    PumpIdle();
                    Assert.Equal("color", window.EffectiveDefaultColorModeForActivePrinter());

                    var pdf1 = Path.Combine(dir, "TEST-a.pdf");
                    File.Copy(Fixture("mixed_sizes.pdf"), pdf1);
                    var png = Path.Combine(dir, "TEST-b.png");
                    File.WriteAllBytes(png, new byte[] { 1, 2, 3 });
                    window.AddPaths(new[] { pdf1, png });
                    PumpIdle();
                    Assert.Equal(2, window.Files.Count);
                    var pdfRow = window.Files[0];
                    var pngRow = window.Files[1];

                    // 队列覆盖 > 全局（color 覆盖 bw）。
                    Assert.Equal("color", pdfRow.ColorMode);
                    Assert.Equal(4, pdfRow.PagesPerSheet);
                    Assert.False(pdfRow.Collate); // 行保留默认偏好；份数=1 时 EffectiveCollate 仍为 true
                    Assert.True(pdfRow.EffectiveCollate);
                    Assert.Equal("color", pngRow.ColorMode);
                    Assert.Equal(1, pngRow.PagesPerSheet); // 图片不支持 N-up，强制 1
                    Assert.False(pngRow.NupApplies);

                    // 切到无覆盖的队列：新文件跟随全局 bw，已有行保留行值（不覆盖）。
                    window.PrinterBox.SelectedIndex = 2;
                    PumpIdle();
                    Assert.Equal("bw", window.EffectiveDefaultColorModeForActivePrinter());
                    var pdf2 = Path.Combine(dir, "TEST-c.pdf");
                    File.Copy(Fixture("mixed_sizes.pdf"), pdf2);
                    window.AddPaths(new[] { pdf2 });
                    PumpIdle();
                    var newRow = window.Files[2];
                    Assert.Equal("bw", newRow.ColorMode);
                    Assert.Equal("color", pdfRow.ColorMode);
                    Assert.Equal(4, pdfRow.PagesPerSheet);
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
    // (b)(c) 工作区持久化、旧 workspace 兼容、价格读取、Ctrl+= 对照刷新
    // ============================================================
    [Fact]
    public void Main_window_workspace_roundtrip_old_workspace_price_and_ctrl_copies_collate_refresh()
    {
        var dir = NewTempDir("hn-m2-workspace");
        RunSta(() =>
        {
            try
            {
                var configPath = Path.Combine(dir, "print_config.json");
                File.WriteAllText(configPath,
                    "{\"simplex_price\":0.2,\"duplex_price\":0.3,\"color_simplex_price\":0.5,\"color_duplex_price\":0.8}",
                    new UTF8Encoding(false));
                var source = Path.Combine(dir, "TEST-ws.pdf");
                File.Copy(Fixture("mixed_sizes.pdf"), source);

                var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir };
                try
                {
                    window.AddPaths(new[] { source });
                    var row = Assert.Single(window.Files);
                    row.ApplyInspect(7);
                    row.CopiesText = "2";
                    row.AgentDuplex = "on";
                    row.ColorMode = "color";
                    row.PagesPerSheet = 4;
                    row.Collate = false;
                    Assert.True(row.CollateUsable);
                    Assert.False(row.EffectiveCollate);
                    Assert.Equal(1.6m, row.CostValue);
                    Assert.Equal("(1张×0.80)×2份=¥1.60", row.CostText);

                    window.SaveWorkspaceState();
                    var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "workspace_state.json")))!;
                    var fileNode = saved["tabs"]![0]!["files"]![0]!.AsObject();
                    Assert.Equal("color", fileNode["color_mode"]!.GetValue<string>());
                    Assert.False(fileNode["collate"]!.GetValue<bool>());
                    Assert.Equal(4, fileNode["pages_per_sheet"]!.GetValue<int>());

                    var restoredWindow = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir };
                    try
                    {
                        Assert.True(restoredWindow.RestoreWorkspaceState());
                        var restored = Assert.Single(restoredWindow.Files);
                        Assert.Equal("color", restored.ColorMode);
                        Assert.Equal(4, restored.PagesPerSheet);
                        Assert.False(restored.Collate);
                        Assert.False(restored.EffectiveCollate);
                        Assert.Equal(2, restored.PhysicalPageCount);
                        Assert.Equal("(1张×0.80)×2份=¥1.60", restored.CostText);

                        // 云端价格 JSON 也要刷新彩打单价并重算行费用。
                        restoredWindow.ApplyCloudPricingJson(new JsonObject
                        {
                            ["simplex_price"] = 0.35,
                            ["duplex_price"] = 0.50,
                            ["color_simplex_price"] = 0.45,
                            ["color_duplex_price"] = 0.75,
                        });
                        Assert.Contains("0.45", restoredWindow.PriceInfoText.Text);
                        Assert.Contains("0.75", restoredWindow.PriceInfoText.Text);
                        Assert.Equal("(1张×0.75)×2份=¥1.50", restored.CostText);

                        // Ctrl+=/- 改份数时刷新对照启用状态（启用后回显真实偏好，禁用时显示强制对照）。
                        restoredWindow.FileList.SelectedItems.Clear();
                        restoredWindow.FileList.SelectedItems.Add(restored);
                        PumpIdle();
                        Assert.True(restoredWindow.RowCollateCombo.IsEnabled);
                        Assert.Equal("false", ComboTag(restoredWindow.RowCollateCombo));
                        restoredWindow.AdjustSelectedCopiesFromShortcut(-1);
                        PumpIdle();
                        Assert.Equal("1", restored.CopiesText);
                        Assert.False(restoredWindow.RowCollateCombo.IsEnabled);
                        Assert.Equal("true", ComboTag(restoredWindow.RowCollateCombo));
                        restoredWindow.AdjustSelectedCopiesFromShortcut(1);
                        PumpIdle();
                        Assert.Equal("2", restored.CopiesText);
                        Assert.True(restoredWindow.RowCollateCombo.IsEnabled);
                        Assert.Equal("false", ComboTag(restoredWindow.RowCollateCombo));
                    }
                    finally
                    {
                        restoredWindow.DisposeForSelfTest();
                    }
                }
                finally
                {
                    window.DisposeForSelfTest();
                }
            }
            finally { Cleanup(dir); }
        });

        // 旧 workspace（缺 color_mode/collate/pages_per_sheet）回落默认值且仍可加载。
        var oldDir = NewTempDir("hn-m2-old-workspace");
        RunSta(() =>
        {
            try
            {
                File.WriteAllText(Path.Combine(oldDir, "print_config.json"), "{}", new UTF8Encoding(false));
                var fixture = Fixture("mixed_sizes.pdf");
                var oldJson = new JsonObject
                {
                    ["version"] = 1,
                    ["active_tab_index"] = 0,
                    ["tabs"] = new JsonArray(new JsonObject
                    {
                        ["title"] = "旧标签页",
                        ["files"] = new JsonArray(new JsonObject
                        {
                            ["path"] = fixture,
                            ["staged_path"] = fixture,
                            ["copies"] = "2",
                            ["duplex"] = "on",
                            ["page_count"] = 6,
                            ["landscape_pages"] = new JsonArray(),
                        }),
                    }),
                };
                File.WriteAllText(Path.Combine(oldDir, "workspace_state.json"), oldJson.ToJsonString(), new UTF8Encoding(false));
                var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = oldDir };
                try
                {
                    Assert.True(window.RestoreWorkspaceState());
                    var row = Assert.Single(window.Files);
                    Assert.Equal("grayscale", row.ColorMode);
                    Assert.Equal(1, row.PagesPerSheet);
                    Assert.True(row.Collate);
                    Assert.Equal(6, row.PhysicalPageCount);
                    Assert.Equal("(3张×0.30)×2份=¥1.80", row.CostText);
                }
                finally
                {
                    window.DisposeForSelfTest();
                }
            }
            finally { Cleanup(oldDir); }
        });
    }

    // ============================================================
    // (d)(e)(h) 主窗右侧面板：N-up/对照/封面单面禁用灰显、多选、滚轮防误改
    // ============================================================
    [Fact]
    public void Main_window_panel_disables_nup_collate_and_simplex_with_gray_labels_and_wheel_guard()
    {
        var dir = NewTempDir("hn-m2-panel");
        RunSta(() =>
        {
            try
            {
                File.WriteAllText(Path.Combine(dir, "print_config.json"), "{}", new UTF8Encoding(false));
                var source = Path.Combine(dir, "TEST-panel.pdf");
                File.Copy(Fixture("mixed_sizes.pdf"), source);
                var png = Path.Combine(dir, "TEST-panel.png");
                File.WriteAllBytes(png, new byte[] { 1, 2, 3 });
                var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                try
                {
                    window.AddPaths(new[] { source, png });
                    PumpIdle();
                    var pdfRow = window.Files[0];
                    var pngRow = window.Files[1];
                    pdfRow.ApplyInspect(7);
                    pdfRow.AgentDuplex = "on";
                    pdfRow.CopiesText = "1";
                    pdfRow.SimplexPages = "1";
                    pdfRow.PagesPerSheet = 4;
                    window.FileList.SelectedItems.Clear();
                    window.FileList.SelectedItems.Add(pdfRow);
                    PumpIdle();

                    window.WindowStartupLocation = WindowStartupLocation.Manual;
                    window.Left = -20000;
                    window.Top = -20000;
                    window.ShowInTaskbar = false;
                    window.Show();
                    PumpIdle();

                    Assert.True(window.RowPagesPerSheetCombo.IsEnabled);
                    Assert.True(window.PagesPerSheetLabel.IsEnabled);
                    Assert.Equal("4", ComboTag(window.RowPagesPerSheetCombo));
                    Assert.Equal("", pdfRow.SimplexPages);
                    Assert.False(window.RowCollateCombo.IsEnabled);
                    Assert.False(window.CollateLabel.IsEnabled);
                    Assert.Equal("true", ComboTag(window.RowCollateCombo));
                    Assert.Equal(DisabledColor(window), ((SolidColorBrush)window.CollateLabel.Foreground).Color);
                    Assert.False(window.SimplexEnabledCheck.IsEnabled);
                    Assert.False(window.SimplexEnabledCheck.IsChecked == true);
                    Assert.Equal(Visibility.Visible, window.SimplexPagesRow.Visibility);
                    Assert.False(window.SimplexPagesRow.IsEnabled);
                    Assert.False(window.SimplexPagesBox.IsEnabled);
                    Assert.Equal(DisabledColor(window), ((SolidColorBrush)window.SimplexPagesBox.Foreground).Color);

                    // 滚轮落在新下拉上不改选中项。
                    var beforeNup = window.RowPagesPerSheetCombo.SelectedIndex;
                    RaiseWheel(window.RowPagesPerSheetCombo);
                    Assert.Equal(beforeNup, window.RowPagesPerSheetCombo.SelectedIndex);
                    var beforeColor = window.RowColorModeCombo.SelectedIndex;
                    RaiseWheel(window.RowColorModeCombo);
                    Assert.Equal(beforeColor, window.RowColorModeCombo.SelectedIndex);

                    // 恢复每版 1 页：封面单面恢复可用但保持未勾选（不自动勾回）。
                    SelectComboTag(window.RowPagesPerSheetCombo, "1");
                    PumpIdle();
                    Assert.Equal(1, pdfRow.PagesPerSheet);
                    Assert.True(window.SimplexEnabledCheck.IsEnabled);
                    Assert.False(window.SimplexEnabledCheck.IsChecked == true);
                    Assert.Equal(Visibility.Collapsed, window.SimplexPagesRow.Visibility);

                    // 份数 2 且物理页数 > 1：对照启用；UI 可改成非对照。
                    pdfRow.CopiesText = "2";
                    PumpIdle();
                    Assert.True(window.RowCollateCombo.IsEnabled);
                    Assert.True(window.CollateLabel.IsEnabled);
                    SelectComboTag(window.RowCollateCombo, "false");
                    PumpIdle();
                    Assert.False(pdfRow.Collate);
                    Assert.False(pdfRow.EffectiveCollate);
                    pdfRow.CopiesText = "1";
                    PumpIdle();
                    Assert.False(window.RowCollateCombo.IsEnabled);
                    Assert.Equal("true", ComboTag(window.RowCollateCombo));
                    Assert.False(pdfRow.Collate);
                    Assert.True(pdfRow.EffectiveCollate);

                    // 非适用格式：每版页数禁用并说明原因，标签同步灰阶。
                    window.FileList.SelectedItems.Clear();
                    window.FileList.SelectedItems.Add(pngRow);
                    PumpIdle();
                    Assert.False(window.RowPagesPerSheetCombo.IsEnabled);
                    Assert.False(window.PagesPerSheetLabel.IsEnabled);
                    Assert.Equal(DisabledColor(window), ((SolidColorBrush)window.PagesPerSheetLabel.Foreground).Color);
                    Assert.Contains("不支持每版多页", window.RowPagesPerSheetCombo.ToolTip?.ToString() ?? "");
                    pngRow.PagesPerSheet = 4;
                    Assert.Equal(1, pngRow.PagesPerSheet);

                    // 多选混合格式：N-up 整片禁用；切回单 PDF 恢复显示原值。
                    window.FileList.SelectedItems.Add(pdfRow);
                    PumpIdle();
                    Assert.False(window.RowPagesPerSheetCombo.IsEnabled);
                    // 多选时颜色批量应用（不依赖启用状态）。
                    SelectComboTag(window.RowColorModeCombo, "bw");
                    PumpIdle();
                    Assert.Equal("bw", pdfRow.ColorMode);
                    Assert.Equal("bw", pngRow.ColorMode);
                    window.FileList.SelectedItems.Clear();
                    window.FileList.SelectedItems.Add(pdfRow);
                    PumpIdle();
                    Assert.True(window.RowPagesPerSheetCombo.IsEnabled);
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
    // (f) 主窗构造 job 字段透传、本地订单 payload、云端任务导入
    // ============================================================
    [Fact]
    public void Main_window_job_fields_local_order_payload_and_cloud_task_import_cover_color_nup_collate()
    {
        var dir = NewTempDir("hn-m2-job");
        RunStaAsync(async () =>
        {
            try
            {
                var configPath = Path.Combine(dir, "print_config.json");
                File.WriteAllText(configPath,
                    "{\"simplex_price\":0.2,\"duplex_price\":0.3,\"color_simplex_price\":0.4,\"color_duplex_price\":0.6}",
                    new UTF8Encoding(false));
                using var fixtures = PdfFixtures.Create();
                var source = Path.Combine(dir, "TEST-job.pdf");
                File.Copy(fixtures.SevenPagePath, source);
                var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                try
                {
                    var sink = new RecordingSink();
                    window.PrintSinkFactory = () => sink;
                    window.PrintBackendFactory = _ => new RecordOnlyBackend();
                    window.PrintThumbnailFactory = _ => null;
                    await window.AddPathsAsync(new[] { source });
                    var row = Assert.Single(window.Files);
                    Assert.Equal(7, row.PageCount);
                    row.CopiesText = "2";
                    row.AgentDuplex = "on";
                    row.ColorMode = "color";
                    row.PagesPerSheet = 4;
                    row.Collate = false;
                    row.SimplexPages = "1";
                    Assert.Equal("", row.SimplexPages);

                    var snapshot = await window.RunPrintSprintAsync(new PrintSafetyGate(PrinterName: "TEST-Queue"), modeOverride: null, interactive: false);
                    Assert.Equal(PrintJobPhase.Completed, snapshot.Phase);
                    Assert.NotEmpty(sink.Events);
                    var job = sink.Events[^1].Job;
                    Assert.Equal("color", job.ColorMode);
                    Assert.Equal("color", job.EffectiveColorMode);
                    Assert.Equal(4, job.PagesPerSheet);
                    Assert.False(job.Collate);
                    Assert.Equal("", job.SimplexPages);
                    Assert.Equal(7, job.SourcePageCount);
                    Assert.Equal(7, job.Pages.Count);
                    Assert.Equal(2, job.Copies);
                    Assert.False(job.Monochrome); // 兼容字段同步取 !IsColor；颜色真相以 ColorMode 为主

                    var payload = window.BuildLocalOrderPayload(window.ActiveTab);
                    var fileNode = payload["files"]![0]!.AsObject();
                    Assert.Equal("color", fileNode["color_mode"]!.GetValue<string>());
                    Assert.Equal(4, fileNode["pages_per_sheet"]!.GetValue<int>());
                    Assert.False(fileNode["collate"]!.GetValue<bool>());
                    Assert.Equal("", fileNode["simplex_pages"]!.GetValue<string>());
                    Assert.Equal(7, fileNode["page_count"]!.GetValue<int>());
                    Assert.Equal(4, payload["color_pages"]!.GetValue<int>());
                    Assert.Equal(2, payload["color_sheets"]!.GetValue<int>());
                    Assert.Equal(4, payload["total_page_count"]!.GetValue<int>());
                    Assert.Equal(2, payload["total_sheet_count"]!.GetValue<int>());
                    Assert.True(payload["has_color"]!.GetValue<bool>());

                    // 云端任务导入：color_mode/pages_per_sheet/collate 落到 FileRow。
                    var parsed = CloudPrintTaskParser.TryParse(JsonNode.Parse("""
                        {
                          "task_id": 91,
                          "order_number": "HN-TEST-91",
                          "file_name": "TEST-cloud.pdf",
                          "file_id": "TEST-FILE-91",
                          "copies": 2,
                          "options": {"duplex":"on","page_range":"","color_mode":"color","pages_per_sheet":4,"collate":false}
                        }
                        """), out var cloudTask);
                    Assert.True(parsed);
                    Assert.NotNull(cloudTask);
                    var cloudPath = Path.Combine(dir, "TEST-cloud.pdf");
                    File.Copy(fixtures.SevenPagePath, cloudPath);
                    var cloudRow = await window.AddCloudTaskAsync(cloudTask!, cloudPath);
                    Assert.NotNull(cloudRow);
                    Assert.Equal("color", cloudRow!.ColorMode);
                    Assert.Equal(4, cloudRow.PagesPerSheet);
                    Assert.False(cloudRow.Collate);
                    Assert.Equal("2", cloudRow.CopiesText);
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
    // (f) DesktopPrintSink 回执字段与原始页数、补救颜色
    // ============================================================
    [Fact]
    public async Task Desktop_print_sink_reports_color_nup_collate_original_pages_and_remedy_color()
    {
        var runtime = new FakeCloudRuntime();
        var sink = new DesktopPrintSink(() => runtime, _ => { });
        var job = new PrintSprintJob
        {
            SourcePath = "TEST-dummy.pdf",
            StagedPath = "TEST-dummy.pdf",
            DisplayName = "TEST-dummy.pdf",
            CloudTaskId = 77,
            OrderNumber = "HN20261230-TEST77",
            OwnerName = "TEST-Owner",
            PageRange = "1-7",
            Pages = Enumerable.Range(1, 7).ToList(),
            SourcePageCount = 7,
            Copies = 2,
            Mode = PrintSequenceMode.AutoDuplex,
            ColorMode = "color",
            PagesPerSheet = 4,
            Collate = false,
        };
        var snapshot = new PrintSprintSnapshot(PrintJobPhase.Completed, job.Id, job.DisplayName, true, false, false, null, null, 7, 0, null, null);
        await sink.HandleAsync(new PrintSprintEvent(PrintSprintEventKind.Printed, job, snapshot));
        var completed = Assert.Single(runtime.Completed);
        Assert.Equal(77, completed.TaskId);
        Assert.Equal(7, completed.Data.PageCount);
        Assert.Equal("color", completed.Data.ColorMode);
        Assert.Equal(4, completed.Data.PagesPerSheet);
        Assert.False(completed.Data.Collate);
        var report = CloudTaskReportPayloads.BuildSuccess(77, completed.Data);
        Assert.Equal("color", report["color_mode"]!.GetValue<string>());
        Assert.Equal(4, report["pages_per_sheet"]!.GetValue<int>());
        Assert.False(report["collate"]!.GetValue<bool>());
        Assert.Equal(7, report["page_count"]!.GetValue<int>());

        // 补救重打成功：沿用 record color_mode / collate / pages_per_sheet（缺省回退 grayscale/true/1）。
        var record = new DuplexRemedyRecord
        {
            Id = "TEST-REMEDY-COLOR",
            State = DuplexRemedyLedger.StatePending,
            Stage = DuplexRemedyLedger.StagePass1Done,
            Printer = "TEST-Queue",
            TotalSides = 4,
            FilePlans = new List<DuplexRemedyFilePlan>
            {
                new() { Label = "TEST-dummy.pdf", Pages = new List<int> { 1, 2 }, Duplex = true },
            },
            Items = new List<DuplexRemedyItem>
            {
                new() { Idx = 0, TaskId = 88, DisplayName = "TEST-dummy.pdf", Copies = 2, Duplex = "on", PageCount = 7, OwnerName = "TEST-Owner" },
            },
            ExtensionData =
            {
                ["color_mode"] = JsonSerializer.SerializeToElement("color"),
                ["pages_per_sheet"] = JsonSerializer.SerializeToElement(1),
                ["collate"] = JsonSerializer.SerializeToElement(false),
            },
        };
        var remedyJob = job with { Id = record.Id, CloudTaskId = 88 };
        await sink.HandleAsync(new PrintSprintEvent(PrintSprintEventKind.RemedyReprintCompleted, remedyJob, snapshot, Remedy: record));
        var remedy = Assert.Single(runtime.UncheckedCompleted);
        Assert.Equal(88, remedy.TaskId);
        Assert.Equal("color", remedy.Data.ColorMode);
        Assert.False(remedy.Data.Collate);
        Assert.Equal(1, remedy.Data.PagesPerSheet);
        Assert.Equal(7, remedy.Data.PageCount);

        // 旧记录缺 color_mode：回退 grayscale。
        var legacy = new DuplexRemedyRecord
        {
            Id = "TEST-REMEDY-LEGACY",
            State = DuplexRemedyLedger.StatePending,
            Stage = DuplexRemedyLedger.StagePass1Done,
            Printer = "TEST-Queue",
            TotalSides = 2,
            FilePlans = new List<DuplexRemedyFilePlan> { new() { Label = "TEST-dummy.pdf", Pages = new List<int> { 1 }, Duplex = true } },
            Items = new List<DuplexRemedyItem> { new() { Idx = 0, TaskId = 89, DisplayName = "TEST-dummy.pdf", Copies = 1, Duplex = "on", PageCount = 2 } },
        };
        await sink.HandleAsync(new PrintSprintEvent(PrintSprintEventKind.RemedyReprintCompleted, remedyJob with { CloudTaskId = 89 }, snapshot, Remedy: legacy));
        var legacyData = runtime.UncheckedCompleted[^1].Data;
        Assert.Equal("grayscale", legacyData.ColorMode);
        Assert.True(legacyData.Collate);
        Assert.Equal(1, legacyData.PagesPerSheet);
    }

    // ============================================================
    // (g) 默认任务参数窗：草稿、只写改动项、按队列覆盖保存、未知键保留
    // ============================================================
    [Fact]
    public void Default_task_options_window_saves_only_dirty_controls_and_per_queue_color_overrides()
    {
        var dir = NewTempDir("hn-m2-task-options");
        RunSta(() =>
        {
            try
            {
                var configPath = Path.Combine(dir, "print_config.json");
                var rawConfig = """
                    {
                      "keep_root": "TEST-KEEP",
                      "printer_name": "TEST-QueueA",
                      "default_task_options": {
                        "duplex": "on",
                        "fit": "cols",
                        "scale": 100,
                        "unknown_nested": {"a": 1}
                      }
                    }
                    """;
                File.WriteAllText(configPath, rawConfig, new UTF8Encoding(false));
                var profilesPath = PrinterProfileStore.ProfilesPathFor(configPath);
                File.WriteAllText(profilesPath, """
                    {
                      "version": 1,
                      "top_extra": {"keep": true},
                      "profiles": {
                        "TEST-QueueA": {
                          "auto_duplex": true,
                          "supports_color": true,
                          "default_color_mode": "",
                          "note": "TEST-NOTE-A",
                          "future_key": {"x": 1}
                        },
                        "TEST-QueueB": {
                          "auto_duplex": false,
                          "supports_color": false,
                          "default_color_mode": "",
                          "note": "KEEP-B"
                        }
                      }
                    }
                    """, new UTF8Encoding(false));
                var probeCalls = new List<string>();
                var window = new DefaultTaskOptionsWindow(
                    configPath,
                    new[] { "TEST-QueueA", "TEST-QueueB", "TEST-QueueC" },
                    queue => { probeCalls.Add(queue); return null; });
                try
                {
                    Assert.Equal("grayscale", ComboTag(window.ColorModeBox));
                    Assert.Equal("1", ComboTag(window.PagesPerSheetBox));
                    Assert.Equal("true", ComboTag(window.CollateBox));
                    Assert.Equal(3, window.PrinterColorRows.Count);
                    Assert.Equal(new[] { "TEST-QueueC" }, probeCalls.ToArray());
                    Assert.Contains("支持彩色", window.CapabilityLabelFor("TEST-QueueA"));
                    Assert.Contains("不支持彩色", window.CapabilityLabelFor("TEST-QueueB"));
                    Assert.Contains("未知", window.CapabilityLabelFor("TEST-QueueC"));
                    Assert.False(window.ScaleBox.IsEnabled);
                    Assert.Equal("slides", ComboTag(window.PptLayoutBox));
                    Assert.Equal("4", ComboTag(window.PptSlidesPerPageBox));
                    Assert.Equal("horizontal", ComboTag(window.PptHandoutOrderBox));
                    Assert.Equal("auto", ComboTag(window.PptOrientationBox));
                    Assert.False(window.PptFrameSlidesCheck.IsChecked == true);
                    Assert.False(window.PptPrintHiddenCheck.IsChecked == true);
                    Assert.False(window.PptSlidesPerPageBox.IsEnabled);
                    Assert.False(window.PptHandoutOrderBox.IsEnabled);
                    Assert.False(window.PptOrientationBox.IsEnabled);
                    Assert.True(window.PptFrameSlidesCheck.IsEnabled);
                    Assert.True(window.PptPrintHiddenCheck.IsEnabled);

                    // 灰掉的控件改动不写回，也不标脏。
                    window.ScaleBox.Text = "999";
                    Assert.Empty(window.SaveDirtyOptions());
                    using (var unchanged = JsonDocument.Parse(File.ReadAllText(configPath)))
                    {
                        Assert.Equal(100, unchanged.RootElement.GetProperty("default_task_options").GetProperty("scale").GetInt32());
                    }

                    SelectComboTag(window.ColorModeBox, "color");
                    SelectComboTag(window.PagesPerSheetBox, "4");
                    SelectComboTag(window.CollateBox, "false");
                    var rowA = window.PrinterColorRows.Single(r => r.QueueName == "TEST-QueueA");
                    var rowB = window.PrinterColorRows.Single(r => r.QueueName == "TEST-QueueB");
                    var rowC = window.PrinterColorRows.Single(r => r.QueueName == "TEST-QueueC");
                    SelectComboIndexForTag(rowA.Combo, "color");
                    SelectComboIndexForTag(rowB.Combo, "color");
                    Assert.Equal("color", rowA.SelectedOverride);
                    Assert.Equal("color", rowB.SelectedOverride);
                    Assert.Equal("", rowC.SelectedOverride);
                    // 不支持彩色的队列选彩色：保留选择并给出提示（不强制改回）。
                    Assert.Contains("不支持彩色", window.CapabilityLabelFor("TEST-QueueB"));
                    Assert.Contains("灰度", window.CapabilityLabelFor("TEST-QueueB"));

                    var written = window.SaveDirtyOptions();
                    Assert.Equal(
                        new HashSet<string>(StringComparer.Ordinal)
                        {
                            "color_mode", "pages_per_sheet", "collate",
                            "profiles:TEST-QueueA.default_color_mode",
                            "profiles:TEST-QueueB.default_color_mode",
                        },
                        new HashSet<string>(written, StringComparer.Ordinal));

                    var savedConfig = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
                    Assert.Equal("TEST-KEEP", savedConfig["keep_root"]!.GetValue<string>());
                    var opts = savedConfig["default_task_options"]!.AsObject();
                    Assert.Equal("color", opts["color_mode"]!.GetValue<string>());
                    Assert.Equal(4, opts["pages_per_sheet"]!.GetValue<int>());
                    Assert.False(opts["collate"]!.GetValue<bool>());
                    Assert.Equal("on", opts["duplex"]!.GetValue<string>());
                    Assert.Equal("cols", opts["fit"]!.GetValue<string>());
                    Assert.Equal(100, opts["scale"]!.GetValue<int>());
                    Assert.Equal(1, opts["unknown_nested"]!["a"]!.GetValue<int>());
                    Assert.False(opts.ContainsKey("ppt_layout"));
                    Assert.False(opts.ContainsKey("ppt_slides_per_page"));
                    Assert.False(opts.ContainsKey("ppt_handout_order"));
                    Assert.False(opts.ContainsKey("ppt_handout_orientation"));
                    Assert.False(opts.ContainsKey("ppt_frame_slides"));
                    Assert.False(opts.ContainsKey("ppt_print_hidden"));

                    var savedProfiles = JsonNode.Parse(File.ReadAllText(profilesPath))!.AsObject();
                    Assert.True(savedProfiles["top_extra"]!["keep"]!.GetValue<bool>());
                    var profA = savedProfiles["profiles"]!["TEST-QueueA"]!.AsObject();
                    Assert.Equal("color", profA["default_color_mode"]!.GetValue<string>());
                    Assert.True(profA["supports_color"]!.GetValue<bool>());
                    Assert.Equal("TEST-NOTE-A", profA["note"]!.GetValue<string>());
                    Assert.Equal(1, profA["future_key"]!["x"]!.GetValue<int>());
                    var profB = savedProfiles["profiles"]!["TEST-QueueB"]!.AsObject();
                    Assert.Equal("color", profB["default_color_mode"]!.GetValue<string>());
                    Assert.False(profB["supports_color"]!.GetValue<bool>());
                    Assert.False(profB["auto_duplex"]!.GetValue<bool>());
                    Assert.Equal("KEEP-B", profB["note"]!.GetValue<string>());
                    Assert.False(savedProfiles["profiles"]!.AsObject().ContainsKey("TEST-QueueC"));
                }
                finally
                {
                    window.Close();
                }

                // 重新打开：回显已保存值；恢复默认只把控件复位，保存时把覆盖清回“跟随全局”。
                var window2 = new DefaultTaskOptionsWindow(
                    configPath,
                    new[] { "TEST-QueueA", "TEST-QueueB", "TEST-QueueC" },
                    _ => null);
                try
                {
                    Assert.Equal("color", ComboTag(window2.ColorModeBox));
                    Assert.Equal("4", ComboTag(window2.PagesPerSheetBox));
                    Assert.Equal("false", ComboTag(window2.CollateBox));
                    Assert.Equal("slides", ComboTag(window2.PptLayoutBox));
                    Assert.Equal("4", ComboTag(window2.PptSlidesPerPageBox));
                    Assert.Equal("horizontal", ComboTag(window2.PptHandoutOrderBox));
                    Assert.Equal("auto", ComboTag(window2.PptOrientationBox));
                    Assert.False(window2.PptFrameSlidesCheck.IsChecked == true);
                    Assert.False(window2.PptPrintHiddenCheck.IsChecked == true);
                    Assert.Equal("color", window2.OverrideLabelFor("TEST-QueueA"));
                    Assert.Equal("color", window2.OverrideLabelFor("TEST-QueueB"));
                    window2.ResetDefaultsToDirty();
                    Assert.Equal("grayscale", ComboTag(window2.ColorModeBox));
                    Assert.Equal("1", ComboTag(window2.PagesPerSheetBox));
                    Assert.Equal("true", ComboTag(window2.CollateBox));
                    Assert.Equal("slides", ComboTag(window2.PptLayoutBox));
                    Assert.Equal("4", ComboTag(window2.PptSlidesPerPageBox));
                    Assert.Equal("horizontal", ComboTag(window2.PptHandoutOrderBox));
                    Assert.Equal("auto", ComboTag(window2.PptOrientationBox));
                    Assert.False(window2.PptFrameSlidesCheck.IsChecked == true);
                    Assert.False(window2.PptPrintHiddenCheck.IsChecked == true);
                    Assert.All(window2.PrinterColorRows, row => Assert.Equal("", row.SelectedOverride));
                    var resetWritten = window2.SaveDirtyOptions();
                    Assert.Contains("color_mode", resetWritten);
                    Assert.Contains("pages_per_sheet", resetWritten);
                    Assert.Contains("collate", resetWritten);
                    Assert.Contains("ppt_layout", resetWritten);
                    Assert.Contains("ppt_frame_slides", resetWritten);
                    Assert.Contains("ppt_print_hidden", resetWritten);
                    Assert.DoesNotContain("ppt_slides_per_page", resetWritten);
                    Assert.DoesNotContain("ppt_handout_order", resetWritten);
                    Assert.DoesNotContain("ppt_handout_orientation", resetWritten);
                    Assert.Contains("profiles:TEST-QueueA.default_color_mode", resetWritten);
                    Assert.Contains("profiles:TEST-QueueB.default_color_mode", resetWritten);
                    var afterResetConfig = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
                    Assert.Equal("grayscale", afterResetConfig["default_task_options"]!["color_mode"]!.GetValue<string>());
                    Assert.Equal(1, afterResetConfig["default_task_options"]!["pages_per_sheet"]!.GetValue<int>());
                    Assert.True(afterResetConfig["default_task_options"]!["collate"]!.GetValue<bool>());
                    Assert.Equal("slides", afterResetConfig["default_task_options"]!["ppt_layout"]!.GetValue<string>());
                    Assert.False(afterResetConfig["default_task_options"]!["ppt_frame_slides"]!.GetValue<bool>());
                    Assert.False(afterResetConfig["default_task_options"]!["ppt_print_hidden"]!.GetValue<bool>());
                    var afterResetProfiles = JsonNode.Parse(File.ReadAllText(profilesPath))!.AsObject();
                    Assert.Equal("", afterResetProfiles["profiles"]!["TEST-QueueA"]!["default_color_mode"]!.GetValue<string>());
                    Assert.True(afterResetProfiles["profiles"]!["TEST-QueueA"]!["supports_color"]!.GetValue<bool>());
                    Assert.Equal("", afterResetProfiles["profiles"]!["TEST-QueueB"]!["default_color_mode"]!.GetValue<string>());
                    Assert.False(afterResetProfiles["profiles"]!["TEST-QueueB"]!["supports_color"]!.GetValue<bool>());
                }
                finally
                {
                    window2.Close();
                }
            }
            finally { Cleanup(dir); }
        });
    }

    // ============================================================
    // (h) 默认任务参数窗：滚轮防误改新下拉、禁用标签灰阶、生产默认几何
    // ============================================================
    [Fact]
    public void Default_task_options_window_wheel_guard_gray_label_and_default_geometry()
    {
        var dir = NewTempDir("hn-m2-task-wheel");
        RunSta(() =>
        {
            try
            {
                var configPath = Path.Combine(dir, "print_config.json");
                File.WriteAllText(configPath, "{\"default_task_options\":{\"fit\":\"cols\",\"simplex_enabled\":false}}", new UTF8Encoding(false));
                var window = new DefaultTaskOptionsWindow(configPath, new[] { "TEST-QueueA" }, _ => true);
                try
                {
                    Assert.Equal(740, window.Height);
                    Assert.Equal(560, window.MinHeight);
                    Assert.False(window.SimplexPagesBox.IsEnabled);
                    Assert.False(window.SimplexPagesLabel.IsEnabled);
                    Assert.Equal(DisabledColor(window), ((SolidColorBrush)window.SimplexPagesLabel.Foreground).Color);
                    Assert.False(window.ScaleBox.IsEnabled);

                    window.WindowStartupLocation = WindowStartupLocation.Manual;
                    window.Left = -20000;
                    window.Top = -20000;
                    window.ShowInTaskbar = false;
                    window.Show();
                    PumpIdle();

                    foreach (var combo in new[] { window.ColorModeBox, window.PagesPerSheetBox, window.CollateBox, window.PrinterColorRows[0].Combo, window.PptLayoutBox })
                    {
                        var before = combo.SelectedIndex;
                        RaiseWheel(combo);
                        Assert.Equal(before, combo.SelectedIndex);
                    }
                }
                finally
                {
                    window.Close();
                }
            }
            finally { Cleanup(dir); }
        });
    }
}
