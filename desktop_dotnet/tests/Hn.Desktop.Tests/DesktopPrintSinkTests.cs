using System.IO;
using System.Text.Json.Nodes;
using Hn.Cloud;
using Hn.Desktop.Cloud;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Hn.Desktop.Tests;

public class DesktopPrintSinkTests
{
    private sealed class FakeRuntime : ICloudPrintRuntime
    {
        public List<(int TaskId, CloudTaskSuccessData Data)> Completed { get; } = new();
        public List<(int TaskId, string Error)> Failed { get; } = new();
        public List<(int TaskId, CloudTaskSuccessData Data)> UncheckedCompleted { get; } = new();
        public List<(int TaskId, string Error)> UncheckedFailed { get; } = new();
        public List<string> Thumbs { get; } = new();
        public List<(string Path, string Fmt, byte[] Data)> ThumbUploads { get; } = new();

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
            Thumbs.Add("cloud");
            ThumbUploads.Add(("cloud", fmt, data));
            return Task.FromResult(new CloudThumbnailResult(true, null));
        }

        public Task<CloudThumbnailResult> UploadLocalOrderThumbAsync(string orderNumber, string fileName, int page, string fmt, byte[] data, CancellationToken cancellationToken = default)
        {
            Thumbs.Add("local");
            ThumbUploads.Add(("local", fmt, data));
            return Task.FromResult(new CloudThumbnailResult(true, null));
        }
    }

    private static PrintSprintJob CloudJob(int taskId = 77) => new()
    {
        SourcePath = "TEST-dummy.pdf",
        StagedPath = "TEST-dummy.pdf",
        DisplayName = "TEST-dummy.pdf",
        CloudTaskId = taskId,
        CloudFileId = "TEST-FILE-" + taskId,
        OrderNumber = "HN20261221-TEST77",
        OwnerName = "TEST-Owner",
        IsAdminPrint = false,
        PageRange = "1-4",
        Pages = new[] { 1, 2, 3, 4 },
        Copies = 2,
        Mode = PrintSequenceMode.ManualDuplex,
        PrinterName = "TEST-Queue",
    };

    private static PrintSprintSnapshot Snapshot(PrintSprintJob job, PrintJobPhase phase, string? remedy = null) =>
        new(phase, job.Id, job.DisplayName, true, false, phase == PrintJobPhase.Skipped, null, remedy, 2, 0, null, null);

    private static DuplexRemedyRecord RemedyRecord(string id, int taskId) => new()
    {
        Id = id,
        State = DuplexRemedyLedger.StatePending,
        Stage = DuplexRemedyLedger.StagePass1Done,
        Printer = "TEST-Queue",
        Paper = "A4",
        First = "odd",
        ReverseSecond = true,
        SecondRotate180 = true,
        SheetCount = 2,
        TotalSides = 4,
        FilePlans = new List<DuplexRemedyFilePlan> { new() { Label = "TEST-dummy.pdf", Pages = new List<int> { 1, 2, 3, 4 }, Duplex = true } },
        Items = new List<DuplexRemedyItem>
        {
            new() { Idx = 0, TaskId = taskId, OrderNumber = "HN20261221-TEST77", DisplayName = "TEST-dummy.pdf", FilePath = "TEST-dummy.pdf", Copies = 2, Duplex = "on", PageRange = "1-4", PageCount = 4, OwnerName = "TEST-Owner", IsAdminPrint = false },
        },
    };

    [Fact]
    public async Task Skipped_and_remedy_recorded_failure_do_not_send_cloud_failure_only_explicit_abandon_does()
    {
        var runtime = new FakeRuntime();
        var logs = new List<string>();
        var sink = new DesktopPrintSink(() => runtime, logs.Add);
        var job = CloudJob(77);
        var record = RemedyRecord("TEST-REMEDY-SKIP", 77);
        await sink.HandleAsync(new PrintSprintEvent(PrintSprintEventKind.Skipped, job, Snapshot(job, PrintJobPhase.Skipped, record.Id), Error: "翻纸未确认/被跳过", RemedyId: record.Id, Remedy: record));
        Assert.Empty(runtime.Failed);
        Assert.Empty(runtime.UncheckedFailed);
        Assert.Empty(runtime.Completed);
        Assert.Empty(runtime.UncheckedCompleted);
        Assert.Contains(logs, line => line.Contains("不提交云端失败回执", StringComparison.Ordinal));

        await sink.HandleAsync(new PrintSprintEvent(PrintSprintEventKind.Failed, job, Snapshot(job, PrintJobPhase.Failed, record.Id), Error: "第 2 趟失败", RemedyId: record.Id, Remedy: record));
        Assert.Empty(runtime.Failed);
        Assert.Empty(runtime.UncheckedFailed);

        await sink.HandleAsync(new PrintSprintEvent(PrintSprintEventKind.Failed, job, Snapshot(job, PrintJobPhase.Failed), Error: "打印前失败（无半成品）"));
        var directFailure = Assert.Single(runtime.Failed);
        Assert.Equal(77, directFailure.TaskId);
        Assert.Contains("无半成品", directFailure.Error);
    }

    [Fact]
    public async Task Explicit_remedy_abandon_reports_print_fail_once_and_resolved_reprint_reports_success_with_effective_on()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-remedy-cloud-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var runtime = new FakeRuntime();
            var logs = new List<string>();
            var ledger = DuplexRemedyLedger.ForConfigDirectory(dir);
            ledger.Add(RemedyRecord("TEST-ABANDON-88", 88));
            var abandoned = await RemedyCloudOutcome.AbandonAndReportAsync(dir, "TEST-ABANDON-88", "TEST 操作员作废", runtime, logs.Add);
            Assert.NotNull(abandoned);
            Assert.Equal(DuplexRemedyLedger.StateAbandoned, abandoned!.State);
            var fail = Assert.Single(runtime.UncheckedFailed);
            Assert.Equal(88, fail.TaskId);
            Assert.Contains("作废", fail.Error);
            Assert.Empty(runtime.Failed);
            Assert.Empty(runtime.UncheckedCompleted);
            await RemedyCloudOutcome.AbandonAndReportAsync(dir, "TEST-ABANDON-88", "TEST 重复作废", runtime, logs.Add);
            Assert.Single(runtime.UncheckedFailed); // 已终态不再重复报

            ledger.Add(RemedyRecord("TEST-RESOLVE-89", 89));
            var resolved = ledger.Resolve("TEST-RESOLVE-89", "TEST 补打第 2 趟成功");
            Assert.NotNull(resolved);
            await RemedyCloudOutcome.ReportResolvedAsync(dir, resolved!, runtime, logs.Add);
            var success = Assert.Single(runtime.UncheckedCompleted);
            Assert.Equal(89, success.TaskId);
            Assert.Equal("on", success.Data.Duplex);
            Assert.Equal(2, success.Data.Copies);
            Assert.Equal("1-4", success.Data.PageRange);
            Assert.Equal(4, success.Data.PageCount);
            Assert.Equal("TEST-Owner", success.Data.OwnerName);
            Assert.Empty(runtime.Failed);

            // 未 Resolve 的 pending 记录不允许报完成
            ledger.Add(RemedyRecord("TEST-PENDING-90", 90));
            await RemedyCloudOutcome.ReportResolvedAsync(dir, ledger.Get("TEST-PENDING-90")!, runtime, logs.Add);
            Assert.Single(runtime.UncheckedCompleted);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Printed_reports_effective_duplex_on_for_manual_and_auto_but_off_for_simplex_never_manual()
    {
        var runtime = new FakeRuntime();
        var sink = new DesktopPrintSink(() => runtime, _ => { });
        var job = CloudJob(77) with { Copies = 1 };
        var manualJob = new PrintJobSpec { PrinterName = "TEST-Queue", Duplex = "off", Copies = 1 };
        var manualPlan = new PrintSequencePlan { Mode = "manual", Pass1Job = manualJob, Pass1Sides = new[] { new PrintSide { PageNumber = 1 } }, Pass2Job = manualJob, Pass2Sides = new[] { new PrintSide { PageNumber = 2 } }, Sheets = 2, TotalSides = 4 };
        var result = new PrintJobRunResult(2, 2, Array.Empty<PrintChunkPlan>(), Array.Empty<DrainResult>());
        await sink.HandleAsync(new PrintSprintEvent(PrintSprintEventKind.Printed, job, Snapshot(job, PrintJobPhase.Completed), manualPlan, result));
        Assert.Equal("on", runtime.Completed[^1].Data.Duplex);

        var autoPlan = new PrintSequencePlan { Mode = "auto", SingleJob = new PrintJobSpec { PrinterName = "TEST-Queue", Duplex = "on", Copies = 1 }, SingleSides = new[] { new PrintSide { PageNumber = 1 } }, Sheets = 1, TotalSides = 2 };
        await sink.HandleAsync(new PrintSprintEvent(PrintSprintEventKind.Printed, job with { CloudTaskId = 78 }, Snapshot(job with { CloudTaskId = 78 }, PrintJobPhase.Completed), autoPlan, result));
        Assert.Equal("on", runtime.Completed[^1].Data.Duplex);

        var simplexPlan = new PrintSequencePlan { Mode = "simplex", SingleJob = new PrintJobSpec { PrinterName = "TEST-Queue", Duplex = "off", Copies = 1 }, SingleSides = new[] { new PrintSide { PageNumber = 1 } }, Sheets = 1, TotalSides = 1 };
        await sink.HandleAsync(new PrintSprintEvent(PrintSprintEventKind.Printed, job with { CloudTaskId = 79 }, Snapshot(job with { CloudTaskId = 79 }, PrintJobPhase.Completed), simplexPlan, result));
        Assert.Equal("off", runtime.Completed[^1].Data.Duplex);
        Assert.DoesNotContain(runtime.Completed, item => item.Data.Duplex == "manual");
    }

    [Fact]
    public async Task Printed_thumbnail_is_transcoded_from_png_to_jpeg_before_cloud_and_local_uploads()
    {
        var runtime = new FakeRuntime();
        var logs = new List<string>();
        var sink = new DesktopPrintSink(() => runtime, logs.Add);
        var job = CloudJob(91) with { Copies = 1 };
        var plan = new PrintSequencePlan
        {
            Mode = "simplex",
            SingleJob = new PrintJobSpec { PrinterName = "TEST-Queue", Duplex = "off", Copies = 1 },
            SingleSides = new[] { new PrintSide { PageNumber = 1 } },
            Sheets = 1,
            TotalSides = 1,
        };
        var result = new PrintJobRunResult(1, 1, Array.Empty<PrintChunkPlan>(), Array.Empty<DrainResult>());
        var pixels = new byte[4 * 4 * 4];
        for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 240; pixels[i + 1] = 240; pixels[i + 2] = 240; pixels[i + 3] = 255; }
        var source = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, pixels, 4 * 4);
        var pngEncoder = new PngBitmapEncoder();
        pngEncoder.Frames.Add(BitmapFrame.Create(source));
        byte[] png;
        using (var ms = new MemoryStream()) { pngEncoder.Save(ms); png = ms.ToArray(); }
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png.Take(4).ToArray()); // 输入确实是 PNG

        await sink.HandleAsync(new PrintSprintEvent(
            PrintSprintEventKind.Printed, job, Snapshot(job, PrintJobPhase.Completed), plan, result, ThumbnailPng: png));

        Assert.Empty(logs.Where(line => line.Contains("HTTP", StringComparison.Ordinal)));
        Assert.Equal(2, runtime.ThumbUploads.Count);
        Assert.All(runtime.ThumbUploads, upload =>
        {
            Assert.Equal("jpeg", upload.Fmt);
            Assert.True(upload.Data.Length > 4);
            Assert.Equal(0xFF, upload.Data[0]);
            Assert.Equal(0xD8, upload.Data[1]);
            Assert.Equal(0xFF, upload.Data[2]);
        });
        var decoded = new JpegBitmapDecoder(new MemoryStream(runtime.ThumbUploads[0].Data), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        Assert.Equal(4, decoded.Frames[0].PixelWidth);
        Assert.Equal(4, decoded.Frames[0].PixelHeight);
    }
}
