using System.Collections.Concurrent;
using System.IO;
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

    [Fact]
    public void MainWindow_end_to_end_local_manual_skip_and_cloud_task_print_receipt_thumbnail_retention()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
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
                cloudWindow.PrintThumbnailFactory = _ => new byte[] { 9, 8, 7 };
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
                Assert.Equal("png", cloudThumb.Fmt);
                Assert.Equal(new byte[] { 9, 8, 7 }, cloudThumb.Data);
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
