using System.IO;
using System.Text.Json;
using Hn.Cloud;
using Hn.Desktop.Batch;
using Hn.Desktop.ViewModels;
using Hn.Documents.Generation;
using Hn.Persistence;
using Hn.Printing;

namespace Hn.Desktop.Tests;

public class PrintBatch2ParityTests
{
    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-batch2-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { }
    }

    [Fact]
    public void Per_file_duplex_routing_handles_mixed_tab_on_manual_and_auto_printers()
    {
        var simplexRow = new FileRow("a.pdf") { PageCountText = "4", AgentDuplex = "off" };
        var duplexRow = new FileRow("b.pdf") { PageCountText = "4", AgentDuplex = "on" };
        var singlePageDuplexRow = new FileRow("c.pdf") { PageCountText = "1", AgentDuplex = "on" };

        // 自动双面机：单面行→Simplex，双面多页行→AutoDuplex，单页硬闸门→Simplex
        Assert.Equal(PrintSequenceMode.Simplex, MainWindow.ResolveRowPrintMode(simplexRow, null, null, manualDuplexPrinter: false));
        Assert.Equal(PrintSequenceMode.AutoDuplex, MainWindow.ResolveRowPrintMode(duplexRow, null, null, manualDuplexPrinter: false));
        Assert.Equal(PrintSequenceMode.Simplex, MainWindow.ResolveRowPrintMode(singlePageDuplexRow, null, null, manualDuplexPrinter: false));

        // 手动双面机：单面行→Simplex，双面多页行→ManualDuplex，单页硬闸门→Simplex
        Assert.Equal(PrintSequenceMode.Simplex, MainWindow.ResolveRowPrintMode(simplexRow, null, null, manualDuplexPrinter: true));
        Assert.Equal(PrintSequenceMode.ManualDuplex, MainWindow.ResolveRowPrintMode(duplexRow, null, null, manualDuplexPrinter: true));
        Assert.Equal(PrintSequenceMode.Simplex, MainWindow.ResolveRowPrintMode(singlePageDuplexRow, null, null, manualDuplexPrinter: true));

        // 云端任务在手动双面机上请求 duplex="on" → 必须路由为 ManualDuplex
        Assert.Equal(PrintSequenceMode.ManualDuplex, MainWindow.MapCloudDuplex("on", manualDuplexPrinter: true));
        Assert.Equal(PrintSequenceMode.AutoDuplex, MainWindow.MapCloudDuplex("on", manualDuplexPrinter: false));
        Assert.Equal(PrintSequenceMode.Simplex, MainWindow.MapCloudDuplex("off", manualDuplexPrinter: true));
    }

    [Fact]
    public void RowNeedsBackSide_uses_selected_page_count_instead_of_total_pages()
    {
        // 5 页 PDF 双面，但页码范围只选第 1 页 → 实际只打 1 页，不需要背面
        var singleSelected = new FileRow("subset.pdf") { PageCountText = "5", AgentDuplex = "on", PageRange = "1" };
        Assert.False(MainWindow.RowNeedsBackSide(singleSelected));

        // 5 页 PDF 双面，页码范围 1-2 且单面页 1,2 → 所有选中页都走单面，不需要背面
        var allSimplexSubset = new FileRow("cover.pdf") { PageCountText = "5", AgentDuplex = "on", PageRange = "1-2", SimplexPages = "1,2" };
        Assert.False(MainWindow.RowNeedsBackSide(allSimplexSubset));

        // 5 页 PDF 双面，页码范围 1-4 且单面页 1 → 还有 3 页双面，需要背面
        var mixedSubset = new FileRow("mixed.pdf") { PageCountText = "5", AgentDuplex = "on", PageRange = "1-4", SimplexPages = "1" };
        Assert.True(MainWindow.RowNeedsBackSide(mixedSubset));
    }

    [Fact]
    public void FileRow_recognizes_et_spreadsheet_wps_engine_and_remedy_pending()
    {
        var etRow = new FileRow("budget.et");
        Assert.True(etRow.IsSpreadsheet);
        Assert.Equal("表格", etRow.EngineText);

        var wpsRow = new FileRow("memo.wps");
        Assert.Equal("WPS", wpsRow.EngineText);

        Assert.False(wpsRow.HasRemedyPending);
        wpsRow.RemedyPending = "R-20261228-001";
        Assert.True(wpsRow.HasRemedyPending);
        Assert.Equal("[待补救]", wpsRow.RemedyBadge);
    }

    [Fact]
    public void Speed_sample_recording_caps_at_30_and_busy_queue_roundtrips_with_file_paths()
    {
        var dir = MakeTempDir();
        try
        {
            var configPath = Path.Combine(dir, "print_config.json");
            File.WriteAllText(configPath, "{}");

            // 速度样本记录 + 上限 30 条 + 离群过滤
            Assert.False(PrintSprintCoordinator.RecordSpeedSample(configPath, "TEST-P1", 0, 10));
            Assert.False(PrintSprintCoordinator.RecordSpeedSample(configPath, "TEST-P1", 5, 0.1));
            for (var i = 1; i <= 35; i++)
            {
                Assert.True(PrintSprintCoordinator.RecordSpeedSample(configPath, "TEST-P1", 4, 10 + i));
            }

            var read = PrinterProfileStore.ReadFile(PrinterProfileStore.ProfilesPathFor(configPath));
            Assert.True(read.Healthy);
            var samples = read.Profiles["TEST-P1"].SpeedSamples;
            Assert.Equal(30, samples.Count);
            Assert.Equal(16, samples[0][1]); // 前 5 条被裁剪
            Assert.Equal(45, samples[^1][1]);

            // 忙时批量入队 + 保留路径提取 + 按 batchId 取出
            var job1 = new PrintSprintJob { SourcePath = Path.Combine(dir, "a.pdf"), StagedPath = Path.Combine(dir, "a.pdf"), DisplayName = "a.pdf", Pages = new[] { 1, 2 } };
            var job2 = new PrintSprintJob { SourcePath = Path.Combine(dir, "b.pdf"), StagedPath = Path.Combine(dir, "b.pdf"), DisplayName = "b.pdf", Pages = new[] { 1 } };
            var batchId = PrintSprintCoordinator.EnqueueBatchToStore(configPath, new[] { job1, job2 }, "标签页 2");
            Assert.True(batchId > 0);
            var keep = PrintSprintCoordinator.CollectQueuedFilePaths(configPath).ToList();
            Assert.Equal(2, keep.Count);
            Assert.Contains(job1.StagedPath, keep);
            Assert.Contains(job2.StagedPath, keep);

            var taken = PrintSprintCoordinator.TakeQueuedBatch(configPath, batchId);
            Assert.Equal(2, taken.Count);
            Assert.Empty(PrintSprintCoordinator.CollectQueuedFilePaths(configPath));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void PrinterProfile_lookup_reads_from_SprintDataDirectory_and_HealthGate_propagates_to_plan()
    {
        var dir = MakeTempDir();
        try
        {
            var profilesPath = Path.Combine(dir, "printer_profiles.json");
            File.WriteAllText(profilesPath, "{\"version\":1,\"profiles\":{\"TEST-Manual-1020\":{\"auto_duplex\":false,\"capability_source\":\"manual\",\"next_order_gate\":true}}}");

            // 验证 PrintSequencePlanner 透传 HealthGate=false
            var plan = PrintSequencePlanner.Build(new PrintSequenceOptions
            {
                Pages = new[] { 1, 2 },
                Mode = PrintSequenceMode.Simplex,
                HealthGate = false,
            });
            Assert.NotNull(plan.SingleJob);
            Assert.False(plan.SingleJob!.HealthGate);

            // 验证 MainWindow.ReadActivePrinterProfile 从 SprintDataDirectory 内部正确定位 printer_profiles.json（非父目录）
            Exception? staError = null;
            var thread = new Thread(() =>
            {
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
                    var app = System.Windows.Application.Current ?? new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    if (app.Resources.MergedDictionaries.Count == 0)
                    {
                        app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
                        app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
                    }

                    var window = new MainWindow { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                    var profile = window.ReadActivePrinterProfile("TEST-Manual-1020");
                    Assert.NotNull(profile);
                    Assert.Equal(false, profile!.AutoDuplex);
                    Assert.True(profile.NextOrderGate);

                    // 验证 CoverPageEnabled + RemedyPending 过滤在 BuildPrintJobsAsync 中生效
                    var pdfPath = Path.Combine(dir, "sample.pdf");
                    var gen = PdfGenerator.CreateFromText("Batch 2 test content", pdfPath);
                    Assert.True(gen.Ok, gen.Error);
                    var blockedRow = new FileRow(pdfPath) { PageCountText = "1", RemedyPending = "R-PENDING-1" };
                    var okRow = new FileRow(pdfPath) { PageCountText = "1", AgentDuplex = "off" };
                    window.Files.Add(blockedRow);
                    window.Files.Add(okRow);
                    window.ActiveTab.CoverPageEnabled = true;
                    var printTask = window.RunPrintSprintAsync(new PrintSafetyGate(), modeOverride: null);
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    printTask.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                    Assert.True(printTask.IsCompletedSuccessfully, printTask.Exception?.ToString());
                    var snap = window.LastPrintSnapshot!;
                    Assert.Equal(PrintJobPhase.Completed, snap.Phase);
                    // 只有 1 个未阻塞文件 + 1 个生成的首页 = 2 个任务被打印
                    Assert.Equal(2, window.LastBlankSplitResult?.PrintedCount);
                    window.Close();
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "PrintBatch2Parity STA 测试超时");
            if (staError is not null) throw staError;
        }
        finally { Cleanup(dir); }
    }
}
