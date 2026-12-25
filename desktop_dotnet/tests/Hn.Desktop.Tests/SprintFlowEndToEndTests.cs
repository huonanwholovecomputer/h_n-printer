using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Desktop.Cloud;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;
using Hn.PrintWatch;
using Xunit;

namespace Hn.Desktop.Tests;

public class SprintFlowEndToEndTests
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

    private sealed class E2ESpoolerReader : ISpoolerReader
    {
        public List<string> Printers { get; } = new() { "TEST-Watch-Queue" };
        public List<SpoolerJobInfo> Jobs { get; } = new()
        {
            new SpoolerJobInfo
            {
                Printer = "TEST-Watch-Queue",
                JobId = 501,
                Document = "TEST-watch-job.pdf",
                User = "TEST-User",
                TotalPages = 2,
                PagesPrinted = 0,
                SubmittedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5,
                SizeBytes = 2048,
                Status = 0,
                DevModeDuplex = 2,
                DevModeColor = 1,
                DevModeCopies = 1,
            },
        };
        public int ListCalls { get; private set; }
        public IReadOnlyList<string> ListPrinters()
        {
            ListCalls++;
            return Printers;
        }
        public IReadOnlyList<SpoolerJobInfo> ListJobs(string printer) => Jobs;
    }

    private sealed class FakeCloudRuntime : ICloudPrintRuntime
    {
        public List<(int TaskId, CloudTaskSuccessData Data)> Completed { get; } = new();
        public List<(int TaskId, string Error)> Failed { get; } = new();
        public List<(int TaskId, CloudTaskSuccessData Data)> UncheckedCompleted { get; } = new();
        public List<(int TaskId, string Error)> UncheckedFailed { get; } = new();
        public List<(string FileId, int Page, string Size, string Fmt, byte[] Data)> CloudThumbs { get; } = new();
        public List<(string OrderNumber, string FileName, int Page, string Fmt, byte[] Data)> LocalThumbs { get; } = new();

        public Task<CloudReportSubmission?> CompleteTaskAsync(int taskId, CloudTaskSuccessData data, CancellationToken cancellationToken = default)
        {
            Completed.Add((taskId, data));
            return Task.FromResult<CloudReportSubmission?>(new CloudReportSubmission(CloudReportResult.SentPendingAck, new JsonObject()));
        }

        public Task<CloudReportSubmission?> FailTaskAsync(int taskId, string error, CancellationToken cancellationToken = default)
        {
            Failed.Add((taskId, error));
            return Task.FromResult<CloudReportSubmission?>(new CloudReportSubmission(CloudReportResult.QueuedOffline, new JsonObject()));
        }

        public Task<CloudReportSubmission> ReportTaskSuccessUncheckedAsync(int taskId, CloudTaskSuccessData data, CancellationToken cancellationToken = default)
        {
            UncheckedCompleted.Add((taskId, data));
            return Task.FromResult(new CloudReportSubmission(CloudReportResult.QueuedOffline, new JsonObject()));
        }

        public Task<CloudReportSubmission> ReportTaskFailureUncheckedAsync(int taskId, string error, CancellationToken cancellationToken = default)
        {
            UncheckedFailed.Add((taskId, error));
            return Task.FromResult(new CloudReportSubmission(CloudReportResult.QueuedOffline, new JsonObject()));
        }

        public Task<CloudThumbnailResult> UploadCloudThumbAsync(string fileId, int page, string size, string fmt, byte[] data, CancellationToken cancellationToken = default)
        {
            CloudThumbs.Add((fileId, page, size, fmt, data));
            return Task.FromResult(new CloudThumbnailResult(true, null));
        }

        public Task<CloudThumbnailResult> UploadLocalOrderThumbAsync(string orderNumber, string fileName, int page, string fmt, byte[] data, CancellationToken cancellationToken = default)
        {
            LocalThumbs.Add((orderNumber, fileName, page, fmt, data));
            return Task.FromResult(new CloudThumbnailResult(true, null));
        }
    }

    private static CloudPrintTask CloudTask(int taskId, string orderNumber, string fileName, string fileId, int copies, string duplex, string pageRange) => new(
        taskId, null, orderNumber, fileName, fileId, copies, duplex, pageRange,
        "https://hn-space.cn/api/file/TEST-download", "2026-12-21 13:00:00", "wechat", "TESTMD5", "", "", false, 0, 1, false,
        "", "", 0, false, "", "TEST-Owner", false, false, "", "", false, "", false, 0, new JsonObject());

    private static void SetOld(string path)
    {
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
    }

    private static byte[] PngWhitePixel()
    {
        var pixels = new byte[] { 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255 };
        var source = System.Windows.Media.Imaging.BitmapSource.Create(
            2, 2, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 8);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    [Fact]
    public void MainWindow_end_to_end_local_manual_skip_and_cloud_task_print_receipt_thumbnail_retention()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                RunAsyncInDispatcher(PumpAsync);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new Exception("MainWindow E2E failed", failure);

        static async Task PumpAsync()
        {
            var dataDir = Path.Combine(Path.GetTempPath(), "hn-sprint-e2e-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dataDir);
            var previousEnv = Environment.GetEnvironmentVariable("HN_DESKTOP_DATA_DIR");
            Environment.SetEnvironmentVariable("HN_DESKTOP_DATA_DIR", dataDir);
            try
            {
                var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "mixed_sizes.pdf");
                Assert.True(File.Exists(fixture), "fixture missing: " + fixture);
                var sourceDir = Path.Combine(dataDir, "incoming");
                Directory.CreateDirectory(sourceDir);
                var sourceLocal = Path.Combine(sourceDir, "TEST-local.pdf");
                File.Copy(fixture, sourceLocal);

                // 1) 本地手动双面：加文件自动暂存 → 第 1 趟 RecordOnly → 操作员跳过 → 补救台账 + 保留期清理（当前列表暂存保留）
                var localWindow = new MainWindow(loadPreferences: false) { SprintDataDirectory = dataDir };
                var localSink = new RecordingSink();
                localWindow.PrintSinkFactory = () => localSink;
                localWindow.PrintThumbnailFactory = _ => new byte[] { 137, 80, 78, 71 };
                localWindow.PrintBackendFactory = _ => new RecordOnlyBackend();
                localWindow.ManualFlipHandler = async coordinator => await coordinator.SkipCurrentAsync();
                localWindow.AddPaths(new[] { sourceLocal });
                var localRow = Assert.Single(localWindow.Files);
                Assert.Equal(sourceLocal, localRow.Path);
                Assert.StartsWith(Path.Combine(dataDir, "file_cache"), localRow.StagedPath);
                Assert.NotEqual(sourceLocal, localRow.StagedPath);
                Assert.True(File.Exists(localRow.StagedPath));
                localRow.PageCountText = "4";

                var orphanDir = Path.Combine(dataDir, "file_cache", "orphan");
                Directory.CreateDirectory(orphanDir);
                var orphan = Path.Combine(orphanDir, "old.pdf");
                SetOld(orphan);

                var localSnapshot = await localWindow.RunPrintSprintAsync(new PrintSafetyGate(), PrintSequenceMode.ManualDuplex);
                Assert.Equal(PrintJobPhase.Skipped, localSnapshot.Phase);
                Assert.Equal(2, localSnapshot.PagesSent);
                Assert.NotNull(localSnapshot.RemedyId);
                var skippedEvent = Assert.Single(localSink.Events);
                Assert.Equal(PrintSprintEventKind.Skipped, skippedEvent.Kind);
                Assert.Equal("TEST-local.pdf", skippedEvent.Job.DisplayName);
                var ledger = DuplexRemedyLedger.ForConfigDirectory(dataDir);
                var remedy = Assert.Single(ledger.LoadAll());
                Assert.Equal(localSnapshot.RemedyId, remedy.Id);
                Assert.True(File.Exists(remedy.Pdf));
                Assert.NotEqual(localRow.StagedPath, remedy.Pdf);
                Assert.True(File.Exists(sourceLocal));
                Assert.False(File.Exists(orphan)); // FileRetention.SweepFileCache 被打印终态调用
                Assert.True(File.Exists(localRow.StagedPath)); // 当前列表暂存文件被保留

                // 2) 云端任务：已下载文件 → 主窗口列表绑定任务元数据 → RecordOnly 打印 → CompleteTaskAsync + 云端/本地缩略图
                var cloudWindow = new MainWindow(loadPreferences: false) { SprintDataDirectory = dataDir };
                var fakeRuntime = new FakeCloudRuntime();
                var desktopLogs = new ConcurrentQueue<string>();
                cloudWindow.PrintSinkFactory = () => new DesktopPrintSink(() => fakeRuntime, message => desktopLogs.Enqueue(message));
                cloudWindow.PrintThumbnailFactory = _ => PngWhitePixel();
                cloudWindow.PrintBackendFactory = _ => new RecordOnlyBackend();
                var heldTask = CloudTask(77, "HN20261221-0077", "cloud-test.pdf", "TEST-FILE-77", copies: 2, duplex: "off", pageRange: "1-2");
                var downloaded = Path.Combine(dataDir, "file_cache", "cloud_77", "cloud-test.pdf");
                Directory.CreateDirectory(Path.GetDirectoryName(downloaded)!);
                File.Copy(fixture, downloaded);
                var cloudRow = await cloudWindow.AddCloudTaskAsync(heldTask, downloaded);
                Assert.NotNull(cloudRow);
                cloudRow!.PageCountText = "2";

                var orphan2 = Path.Combine(orphanDir, "old-2.pdf");
                SetOld(orphan2);

                var cloudSnapshot = await cloudWindow.RunPrintSprintAsync(new PrintSafetyGate(), PrintSequenceMode.Simplex);
                Assert.Equal(PrintJobPhase.Completed, cloudSnapshot.Phase);
                Assert.Equal(4, cloudSnapshot.PagesSent); // 「1-2」范围 × 份数 2 由 PrintSequencePlanner 展开为 4 面
                var complete = Assert.Single(fakeRuntime.Completed);
                Assert.Equal(77, complete.TaskId);
                Assert.Equal(2, complete.Data.Copies);
                Assert.Equal("off", complete.Data.Duplex);
                Assert.Equal("1-2", complete.Data.PageRange);
                Assert.Equal("TEST-Owner", complete.Data.OwnerName);
                Assert.Equal(2, complete.Data.PageCount);
                var cloudThumb = Assert.Single(fakeRuntime.CloudThumbs);
                Assert.Equal("TEST-FILE-77", cloudThumb.FileId);
                Assert.Equal(1, cloudThumb.Page);
                Assert.Equal("z", cloudThumb.Size);
                Assert.Equal("jpeg", cloudThumb.Fmt);
                Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF }, cloudThumb.Data.Take(3).ToArray());
                var localThumb = Assert.Single(fakeRuntime.LocalThumbs);
                Assert.Equal("HN20261221-0077", localThumb.OrderNumber);
                Assert.Equal("cloud-test.pdf", localThumb.FileName); // order_files.file_name = 展示名，不是 original_name
                Assert.Empty(fakeRuntime.Failed);
                Assert.False(File.Exists(orphan2));
                Assert.Contains(desktopLogs, line => line.Contains("云端回执已提交", StringComparison.Ordinal));
                cloudWindow.RemoveFileAt(0); // 后续场景只打印新加入的云任务，避免重复打印前面已完成的任务

                // 3) 云端手动双面：经翻纸确认交互显式点击继续 → 第 2 趟完成 → CompleteTaskAsync（含实际 manual 配置）
                var manualTask = CloudTask(79, "HN20261221-0079", "cloud-manual.pdf", "TEST-FILE-79", copies: 1, duplex: "manual", pageRange: "1-4");
                var manualPath = Path.Combine(dataDir, "file_cache", "cloud_79", "cloud-manual.pdf");
                Directory.CreateDirectory(Path.GetDirectoryName(manualPath)!);
                File.Copy(fixture, manualPath);
                var manualRow = await cloudWindow.AddCloudTaskAsync(manualTask, manualPath);
                Assert.NotNull(manualRow);
                manualRow!.PageCountText = "4";
                cloudWindow.ManualFlipHandler = async coordinator =>
                {
                    Assert.Equal(PrintJobPhase.AwaitingOperator, coordinator.CurrentSnapshot.Phase);
                    var continued = await coordinator.ContinuePass2Async();
                    Assert.Equal(PrintJobPhase.Completed, continued.Phase);
                };
                var manualSnapshot = await cloudWindow.RunPrintSprintAsync(new PrintSafetyGate(), PrintSequenceMode.Simplex);
                Assert.Equal(PrintJobPhase.Completed, manualSnapshot.Phase);
                Assert.Equal(2, fakeRuntime.Completed.Count);
                Assert.Equal(79, fakeRuntime.Completed[^1].TaskId);
                Assert.Equal("on", fakeRuntime.Completed[^1].Data.Duplex); // 后端只认 effective on/off，manual→on
                Assert.Equal(2, fakeRuntime.CloudThumbs.Count);
                Assert.Equal(2, fakeRuntime.LocalThumbs.Count);
                cloudWindow.RemoveFileAt(0);

                // 4) 云端手动双面：翻纸窗跳过 → 只入补救台账（硬规矩 13：不调 FailTaskAsync/CompleteTaskAsync、不伪造缩略图）
                var skipTask = CloudTask(80, "HN20261221-0080", "cloud-skip.pdf", "TEST-FILE-80", copies: 1, duplex: "manual", pageRange: "1-4");
                var skipPath = Path.Combine(dataDir, "file_cache", "cloud_80", "cloud-skip.pdf");
                Directory.CreateDirectory(Path.GetDirectoryName(skipPath)!);
                File.Copy(fixture, skipPath);
                var skipRow = await cloudWindow.AddCloudTaskAsync(skipTask, skipPath);
                Assert.NotNull(skipRow);
                skipRow!.PageCountText = "4";
                cloudWindow.ManualFlipHandler = async coordinator => await coordinator.SkipCurrentAsync();
                var skipSnapshot = await cloudWindow.RunPrintSprintAsync(new PrintSafetyGate(), PrintSequenceMode.Simplex);
                Assert.Equal(PrintJobPhase.Skipped, skipSnapshot.Phase);
                Assert.Equal(2, fakeRuntime.Completed.Count);
                Assert.Empty(fakeRuntime.Failed);
                Assert.Empty(fakeRuntime.UncheckedFailed);
                Assert.Equal(2, fakeRuntime.CloudThumbs.Count);
                Assert.Equal(2, fakeRuntime.LocalThumbs.Count);
                var skipRemedy = Assert.Single(DuplexRemedyLedger.ForConfigDirectory(dataDir).Pending(), record => record.Id == skipSnapshot.RemedyId);
                Assert.Equal(80, Assert.Single(skipRemedy.Items).TaskId);

                // 5) 补救台账显式「作废」才报失败（print_fail，unchecked 支持重启后无 inbox）
                var abandoned = await cloudWindow.LastPrintCoordinator!.AbandonRemedyAsync(skipSnapshot.RemedyId!, "TEST 操作员作废");
                Assert.NotNull(abandoned);
                Assert.Equal(DuplexRemedyLedger.StateAbandoned, abandoned!.State);
                var uncheckedFailure = Assert.Single(fakeRuntime.UncheckedFailed);
                Assert.Equal(80, uncheckedFailure.TaskId);
                Assert.Contains("作废", uncheckedFailure.Error);
                Assert.Empty(fakeRuntime.Failed);
                Assert.Equal(2, fakeRuntime.Completed.Count);

                // 6) 主窗口打印前文档转换：TXT → Hn.Documents 纯 C# 转 PDF → RecordOnly 送打 → Printed 事件
                localWindow.RemoveFileAt(0);
                localSink.Events.Clear();
                var txt = Path.Combine(sourceDir, "TEST-note.txt");
                File.WriteAllText(txt, "TEST document conversion before print\n第二行：打印前转换。");
                localWindow.AddPaths(new[] { txt });
                var txtRow = Assert.Single(localWindow.Files);
                Assert.False(txtRow.IsPdf);
                var convertedSnapshot = await localWindow.RunPrintSprintAsync(new PrintSafetyGate(), PrintSequenceMode.Simplex);
                Assert.Equal(PrintJobPhase.Completed, convertedSnapshot.Phase);
                var convertedEvent = Assert.Single(localSink.Events);
                Assert.Equal(PrintSprintEventKind.Printed, convertedEvent.Kind);
                Assert.Equal("TEST-note.txt", convertedEvent.Job.DisplayName);
                Assert.EndsWith(".pdf", convertedEvent.Job.StagedPath, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(Path.Combine(dataDir, "converted"), convertedEvent.Job.StagedPath, StringComparison.OrdinalIgnoreCase);
                Assert.True(File.Exists(convertedEvent.Job.StagedPath));
                Assert.True(convertedSnapshot.PagesSent >= 1);

                // 7) 空白率拆单接入主窗口：单面块先打 → 确认取走扣出纸槽 → 双面块后打；拆单块在整单并批前
                localWindow.RemoveFileAt(0);
                localSink.Events.Clear();
                var blankDir = Path.Combine(sourceDir, "blank-split");
                Directory.CreateDirectory(blankDir);
                var duplexSource = Path.Combine(blankDir, "TEST-D.pdf");
                var simplexOne = Path.Combine(blankDir, "TEST-S1.pdf");
                var simplexTwo = Path.Combine(blankDir, "TEST-S2.pdf");
                File.Copy(fixture, duplexSource);
                File.Copy(fixture, simplexOne);
                File.Copy(fixture, simplexTwo);
                localWindow.AddPaths(new[] { duplexSource, simplexOne, simplexTwo });
                var blankRows = localWindow.Files.TakeLast(3).ToList();
                Assert.Equal(3, blankRows.Count);
                blankRows[0].PageCountText = "4";
                blankRows[1].PageCountText = "1";
                blankRows[2].PageCountText = "1";
                var trayPath = Path.Combine(dataDir, "tray-ledger.json");
                File.WriteAllText(trayPath, "{\"sheets\":10}");
                localWindow.TrayLedgerPath = trayPath;
                var prompts = new List<string>();
                localWindow.BlankSplitPromptHandler = prompt =>
                {
                    prompts.Add(prompt.Kind);
                    if (prompt.Kind == "pickup") Assert.Equal(10, System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(trayPath))!["sheets"]!.GetValue<int>());
                    return Task.FromResult(true);
                };
                localWindow.ManualFlipHandler = async coordinator =>
                {
                    Assert.Equal(PrintJobPhase.AwaitingOperator, coordinator.CurrentSnapshot.Phase);
                    await coordinator.ContinuePass2Async();
                };
                var batchSnapshot = await localWindow.RunPrintSprintAsync(new PrintSafetyGate(), PrintSequenceMode.ManualDuplex, interactive: true);
                Assert.Equal(PrintJobPhase.Completed, batchSnapshot.Phase);
                var batch = localWindow.LastBlankSplitResult!;
                Assert.True(batch.Success, batch.Error);
                Assert.True(batch.SplitApplied);
                Assert.Equal(2, batch.SimplexBlockCount);
                Assert.Equal(2, batch.SheetsTaken);
                Assert.Equal(10, batch.TrayBefore);
                Assert.Equal(8, batch.TrayAfter);
                Assert.Equal(new[] { "split", "pickup" }, prompts.ToArray());
                Assert.Equal(new[] { "TEST-S1.pdf", "TEST-S2.pdf", "TEST-D.pdf" }, localSink.Events.Select(evt => evt.Job.DisplayName).ToArray());
                Assert.All(localSink.Events, evt => Assert.Equal(PrintSprintEventKind.Printed, evt.Kind));
                var tray = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(trayPath))!.AsObject();
                Assert.Equal(8, tray["sheets"]!.GetValue<int>());
                Assert.Equal(2, tray["last_deducted"]!.GetValue<int>());

                // 8) 攒批四铁律接入主窗口 + StackWindow：出纸槽独占、第 1 趟不报完成、无自动第 2 趟、
                //    整叠逐张走第 2 趟、操作员确认取走对账后才报云端 print_success 并清空清单。
                while (cloudWindow.Files.Count > 0) cloudWindow.RemoveFileAt(0);
                const int completedBeforeStack = 2; // 本轮此前已有 77、79 两条云端成功回执
                Assert.Equal(completedBeforeStack, fakeRuntime.Completed.Count);
                var stackTaskA = CloudTask(81, "HN20261221-0081", "stack-a.pdf", "TEST-FILE-81", copies: 1, duplex: "manual", pageRange: "1-4");
                var stackTaskB = CloudTask(82, "HN20261221-0082", "stack-b.pdf", "TEST-FILE-82", copies: 1, duplex: "on", pageRange: "1");
                var stackPathA = Path.Combine(dataDir, "file_cache", "cloud_81", "stack-a.pdf");
                var stackPathB = Path.Combine(dataDir, "file_cache", "cloud_82", "stack-b.pdf");
                Directory.CreateDirectory(Path.GetDirectoryName(stackPathA)!);
                Directory.CreateDirectory(Path.GetDirectoryName(stackPathB)!);
                File.Copy(fixture, stackPathA);
                File.Copy(fixture, stackPathB);
                var stackRowA = await cloudWindow.AddCloudTaskAsync(stackTaskA, stackPathA);
                var stackRowB = await cloudWindow.AddCloudTaskAsync(stackTaskB, stackPathB);
                Assert.NotNull(stackRowA);
                Assert.NotNull(stackRowB);
                stackRowA!.PageCountText = "4";
                stackRowB!.PageCountText = "1";
                var stackStarted = await cloudWindow.RunStackBatchAsync(new PrintSafetyGate());
                Assert.Equal(StackRunPhase.AwaitingFlip, stackStarted.Phase);
                Assert.True(stackStarted.LockHeld);
                Assert.Equal(2, stackStarted.EntryCount);
                Assert.Equal(3, stackStarted.TotalSheets); // 4 页双面 2 张 + 1 页单面 1 张
                Assert.Equal(3, stackStarted.LastPass1Sides);
                Assert.False(stackStarted.SecondPassCompleted);
                Assert.Equal(completedBeforeStack, fakeRuntime.Completed.Count); // 第 1 趟不算完成，不提前 print_success
                var stackCoordinator = cloudWindow.LastStackCoordinator!;
                Assert.True(File.Exists(stackCoordinator.ManifestPath));
                var stackUi = new Hn.Desktop.Interaction.StackWindow(stackCoordinator, () => new PrintSafetyGate(), _ => { });
                stackUi.ApplyCoordinatorSnapshot(stackStarted);
                Assert.True(stackUi.IsOperableMode);
                Assert.True(stackUi.CanContinuePass2);
                Assert.False(stackUi.CanCollect);

                var busyStack = await cloudWindow.RunStackBatchAsync(new PrintSafetyGate());
                Assert.Equal(StackRunPhase.Busy, busyStack.Phase);
                Assert.Equal(completedBeforeStack, fakeRuntime.Completed.Count);
                await Task.Delay(60);
                Assert.Equal(StackRunPhase.AwaitingFlip, stackCoordinator.CurrentSnapshot.Phase); // 超时/等待不自动跳过也不自动发第 2 趟
                Assert.Equal(completedBeforeStack, fakeRuntime.Completed.Count);

                var stackPass2 = await cloudWindow.ContinueStackPass2Async(new PrintSafetyGate());
                Assert.Equal(StackRunPhase.AwaitingPickup, stackPass2.Phase);
                Assert.True(stackPass2.SecondPassCompleted);
                Assert.Equal(3, stackPass2.LastPass2Sides); // 整叠每张纸都走第 2 趟（含单面单空白占位）
                Assert.Equal(completedBeforeStack, fakeRuntime.Completed.Count); // 第 2 趟后尚未取走，仍不报完成
                stackUi.ApplyCoordinatorSnapshot(stackPass2);
                Assert.False(stackUi.CanContinuePass2);
                Assert.True(stackUi.CanCollect);

                var stackCollected = await cloudWindow.CollectStackAndReconcileAsync();
                Assert.Equal(StackRunPhase.Completed, stackCollected.Phase);
                Assert.Equal(completedBeforeStack + 2, fakeRuntime.Completed.Count); // 确认取走对账后才报 print_success
                Assert.Equal(new[] { 81, 82 }, fakeRuntime.Completed.Skip(completedBeforeStack).Select(item => item.TaskId).OrderBy(id => id).ToArray());
                Assert.Equal("on", fakeRuntime.Completed.First(item => item.TaskId == 81).Data.Duplex);
                Assert.Equal("off", fakeRuntime.Completed.First(item => item.TaskId == 82).Data.Duplex);
                Assert.Empty(fakeRuntime.Failed);
                var stackManifestAfterCollect = Hn.Persistence.DuplexStackStore.LoadManifestFile(stackCoordinator.ManifestPath);
                Assert.True(stackManifestAfterCollect is null || stackManifestAfterCollect.Count == 0);
                stackUi.ApplyCoordinatorSnapshot(stackCollected);
                Assert.Equal(StackRunPhase.Completed, stackUi.StackPhase);
                Assert.False(stackCoordinator.CurrentSnapshot.LockHeld);

                // 9) W4b 主窗口外部打印监视（注入只读假 spooler）：后台轮询 → ExternalPrintIngest → 账本；关闭优雅停止；
                //    收支结算页经受控启动器打开回环 URL（注入 launcher，不真开浏览器），托管真实 finance 静态资源。
                var watchReader = new E2ESpoolerReader();
                localWindow.PrintWatchReaderFactory = () => watchReader;
                localWindow.PrintWatchPollInterval = TimeSpan.FromMilliseconds(20);
                Assert.True(localWindow.ApplyExternalWatchSetting(true, saveConfig: true));
                Assert.True(localWindow.LastPrintWatch!.IsRunning);
                var externalLedger = Path.Combine(dataDir, "external_prints.json");
                var watchDeadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < watchDeadline && (!File.Exists(externalLedger) || new ExternalPrintStore(externalLedger).Count == 0)) await Task.Delay(20);
                var watched = Assert.Single(new ExternalPrintStore(externalLedger).Load());
                Assert.Equal(501, watched.JobId);
                Assert.Equal("TEST-Watch-Queue", watched.Printer);
                Assert.Equal("TEST-watch-job.pdf", watched.Document);
                Assert.Equal((2, "on", "confirmed"), (watched.Pages, watched.Duplex, watched.Status));
                // saveConfig:true 应写入开启状态
                var configAfterEnable = PrintConfigStore.Read(Path.Combine(dataDir, "print_config.json"));
                Assert.True(configAfterEnable.Root["external_watch_enabled"]!.GetValue<bool>());
                Assert.True(localWindow.ApplyExternalWatchSetting(false, saveConfig: true));
                Assert.Null(localWindow.LastPrintWatch);
                var callsAfterStop = watchReader.ListCalls;
                await Task.Delay(70);
                Assert.Equal(callsAfterStop, watchReader.ListCalls);
                var configAfterDisable = PrintConfigStore.Read(Path.Combine(dataDir, "print_config.json"));
                Assert.False(configAfterDisable.Root["external_watch_enabled"]!.GetValue<bool>());

                var openedSettlementUrl = "";
                localWindow.SettlementUrlLauncher = url =>
                {
                    openedSettlementUrl = url;
                    return true;
                };
                Assert.True(await localWindow.OpenSettlementPageAsync());
                var settlement = localWindow.LastSettlementServer!;
                Assert.Equal(settlement.LaunchUrl, openedSettlementUrl);
                Assert.StartsWith("http://127.0.0.1:", openedSettlementUrl, StringComparison.Ordinal);
                Assert.True(File.Exists(Path.Combine(settlement.StaticDirectory, "settlement.html")));
                using (var web = new HttpClient())
                {
                    var pageResponse = await web.GetAsync(openedSettlementUrl);
                    Assert.Equal(System.Net.HttpStatusCode.OK, pageResponse.StatusCode);
                    var html = await pageResponse.Content.ReadAsStringAsync();
                    Assert.Contains(settlement.LaunchToken, html);
                    Assert.DoesNotContain("__LAUNCH_TOKEN__", html);
                    using var apiRequest = new HttpRequestMessage(HttpMethod.Get, settlement.BaseUrl + "/api/local/external_prints");
                    apiRequest.Headers.TryAddWithoutValidation("X-Launch-Token", settlement.LaunchToken);
                    var apiResponse = await web.SendAsync(apiRequest);
                    Assert.Equal(System.Net.HttpStatusCode.OK, apiResponse.StatusCode);
                    var payload = JsonNode.Parse(await apiResponse.Content.ReadAsStringAsync())!.AsObject();
                    Assert.True(payload["success"]!.GetValue<bool>());
                    Assert.Equal(1, payload["count"]!.GetValue<int>());
                    var externalOrder = payload["orders"]![0]!.AsObject();
                    Assert.Equal(0.3, externalOrder["total_price"]!.GetValue<double>());
                    Assert.Equal("TEST-watch-job.pdf", externalOrder["files"]![0]!["file_name"]!.GetValue<string>());
                }

                localWindow.DisposeForSelfTest();
                cloudWindow.DisposeForSelfTest();
            }
            finally
            {
                Environment.SetEnvironmentVariable("HN_DESKTOP_DATA_DIR", previousEnv);
                try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { }
            }
        }

        static void RunAsyncInDispatcher(Func<Task> action)
        {
            var task = action();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
                Thread.Sleep(1);
            }

            if (task.IsFaulted)
            {
                ExceptionDispatchInfo.Capture(task.Exception!.InnerException ?? task.Exception).Throw();
            }

            if (task.IsCanceled) throw new OperationCanceledException();
        }
    }
}
