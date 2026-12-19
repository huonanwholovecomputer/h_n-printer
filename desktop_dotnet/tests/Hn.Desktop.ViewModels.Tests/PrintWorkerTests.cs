using System.Text;
using System.Runtime.InteropServices;
using Hn.Core.Interaction;
using Hn.Desktop.ViewModels;
using Hn.Printing;
using Hn.Printing.ManualDuplex;

namespace Hn.Desktop.ViewModels.Tests;

public class PrintWorkerTests
{
    private sealed class FakeBackend : IPrintBackend
    {
        public string Name => "fake";
        public bool RecordOnly => true;
        public int Pass1Jobs { get; private set; }
        public int Pass2Jobs { get; private set; }
        public int Pages { get; private set; }
        public string? FailJob { get; set; }
        public bool FailAtFirstPage { get; set; }
        public bool Disposed { get; private set; }

        public void BeginJob(PrintJobSpec job)
        {
            if (job.JobName == "p1") Pass1Jobs++;
            if (job.JobName == "p2") Pass2Jobs++;
        }

        public void BeginChunk(PrintChunkPlan chunk, PrintJobSpec job) { }

        public void PrintPage(PrintPageCommand page, PrintJobSpec job)
        {
            if (FailAtFirstPage && job.JobName == FailJob)
            {
                throw new PrintBackendException(PrintErrorCodes.PrinterUnhealthyMarker, "模拟卡纸", pagesEmitted: 0, chunksStarted: 1);
            }

            Pages++;
        }

        public void EndChunk(PrintChunkPlan chunk, PrintJobSpec job) { }
        public DrainResult WaitChunkDrained(PrintChunkPlan chunk, PrintJobSpec job, CancellationToken cancellationToken) => DrainResult.DrainedNow();
        public void EndJob(PrintJobSpec job) { }
        public void AbortJob(PrintJobSpec job, string reason) { }
        public void Dispose() => Disposed = true;
    }

    private static ManualDuplexJobPlan Plan()
    {
        var p1 = new PrintJobSpec { JobName = "p1", PrinterName = "fake", SplitAllowed = false, ChunkPauseMs = 0 };
        var p2 = new PrintJobSpec { JobName = "p2", PrinterName = "fake", SplitAllowed = false, ChunkPauseMs = 0 };
        return new ManualDuplexJobPlan(
            new ManualDuplexPassJob(p1, new[]
            {
                new PrintSide { PageNumber = 1, SheetIndex = 0 },
                new PrintSide { PageNumber = 3, SheetIndex = 1 },
            }),
            new ManualDuplexPassJob(p2, new[]
            {
                new PrintSide { PageNumber = null, SheetIndex = 1 },
                new PrintSide { PageNumber = 2, SheetIndex = 0 },
            }),
            EstimateSeconds: 0,
            Sheets: 2,
            FlipTimeoutSeconds: 600);
    }

    [Fact]
    public void Manual_worker_waits_for_click_and_requires_continue_before_pass2()
    {
        var backend = new FakeBackend();
        var session = new ManualDuplexSession(() => 0);
        using var worker = PrintWorker.ForManualDuplex(backend, session, Plan());
        Assert.Equal(PrintWorkerPhase.Idle, worker.Snapshot.Phase);

        var pass1 = worker.Run();
        Assert.Equal(2, pass1.PagesSent);
        Assert.Equal(PrintWorkerPhase.AwaitingOperator, worker.Snapshot.Phase);
        Assert.Equal(DuplexSessionMode.Flip, worker.Snapshot.SessionMode);
        Assert.True(worker.Snapshot.ContinueEnabled);
        Assert.True(worker.Snapshot.IsManualDuplex);
        Assert.Equal(0, backend.Pass2Jobs); // 到点也只放开按钮，绝不自己发第 2 趟
        Assert.Throws<InvalidOperationException>(() => worker.RunPass2());
        Assert.Equal(0, backend.Pass2Jobs);

        Assert.True(worker.Continue());
        Assert.Equal(PrintWorkerPhase.ReadyForPass2, worker.Snapshot.Phase);
        Assert.True(worker.Snapshot.Continued);
        Assert.False(worker.Continue());
        var pass2 = worker.RunPass2();
        Assert.Equal(2, pass2.PagesSent);
        Assert.Equal(PrintWorkerPhase.Completed, worker.Snapshot.Phase);
        Assert.Equal(1, backend.Pass2Jobs);
        Assert.NotNull(worker.Snapshot.LastResult);
        Assert.Null(worker.Snapshot.LastError);
    }

    [Fact]
    public void Manual_worker_with_real_record_only_backend_completes_both_passes_after_click()
    {
        // 使用生产 RecordOnlyBackend + 真实 ManualDuplexPrintController：覆盖 EndJob 后不得非法 WaitChunkDrained 的接线回归。
        using var backend = new RecordOnlyBackend();
        using var worker = PrintWorker.ForManualDuplex(backend, new ManualDuplexSession(() => 0), Plan());
        var pass1 = worker.Run();
        Assert.Equal(2, pass1.PagesSent);
        Assert.Equal(2, backend.PagesRecorded);
        Assert.Equal(PrintWorkerPhase.AwaitingOperator, worker.Snapshot.Phase);
        Assert.True(worker.Continue());
        var pass2 = worker.RunPass2();
        Assert.Equal(2, pass2.PagesSent);
        Assert.Equal(4, backend.PagesRecorded);
        Assert.Equal(PrintWorkerPhase.Completed, worker.Snapshot.Phase);
        Assert.Equal(DuplexSessionMode.Done, worker.Snapshot.SessionMode);
        Assert.Contains(backend.Events, e => e.Kind == PrintRecordKind.BeginJob && e.Detail!.Contains("job=p1;"));
        Assert.Contains(backend.Events, e => e.Kind == PrintRecordKind.BeginJob && e.Detail!.Contains("job=p2;"));
    }

    [Fact]
    public void Manual_worker_failure_sets_failed_and_skip_sets_skipped_without_retry()
    {
        var failing = new FakeBackend { FailJob = "p1", FailAtFirstPage = true };
        using (var worker = PrintWorker.ForManualDuplex(failing, new ManualDuplexSession(() => 0), Plan()))
        {
            var ex = Assert.Throws<PrintBackendException>(() => worker.Run());
            Assert.Equal(PrintErrorCodes.PrinterUnhealthyMarker, ex.Code);
            Assert.Equal(PrintWorkerPhase.Failed, worker.Snapshot.Phase);
            Assert.Contains("卡纸", worker.Snapshot.LastError);
            Assert.Equal(0, failing.Pass2Jobs);
            Assert.False(worker.Continue());
        }

        var skippedBackend = new FakeBackend();
        using (var worker = PrintWorker.ForManualDuplex(skippedBackend, new ManualDuplexSession(() => 0), Plan()))
        {
            worker.Run();
            worker.Skip();
            Assert.Equal(PrintWorkerPhase.Skipped, worker.Snapshot.Phase);
            Assert.True(worker.Snapshot.Skipped);
            Assert.False(worker.Continue());
            Assert.Equal(0, skippedBackend.Pass2Jobs);
        }
    }

    [Fact]
    public void Single_pass_worker_completes_once_and_disposes_backend_and_queue_resume_is_read_only()
    {
        var backend = new FakeBackend();
        var job = new PrintJobSpec { JobName = "single", PrinterName = "fake", SplitAllowed = false };
        var sides = new[] { new PrintSide { PageNumber = 1, SheetIndex = 0 }, new PrintSide { PageNumber = 2, SheetIndex = 1 } };
        using (var worker = PrintWorker.ForSinglePass(backend, job, sides))
        {
            var result = worker.Run();
            Assert.Equal(2, result.PagesSent);
            Assert.Equal(PrintWorkerPhase.Completed, worker.Snapshot.Phase);
            Assert.Throws<InvalidOperationException>(() => worker.Run());
            Assert.False(worker.Continue());
            Assert.Equal(2, backend.Pages);
        }
        Assert.True(backend.Disposed);

        var dir = Path.Combine(Path.GetTempPath(), "hn-vm-resume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var config = Path.Combine(dir, "print_config.json");
            File.WriteAllText(config, """
            {"print_queue":[{"id":1,"resume":true,"jobs":[{"display_name":"a.pdf","file_path":"C:\\a.pdf"}]},
                            {"id":2,"resume":true,"jobs":[{"display_name":"b.pdf","file_path":"C:\\b.pdf","remedy_pending":"d-1"}]}]}
            """, new UTF8Encoding(false));
            var before = File.ReadAllBytes(config);
            var view = PrintWorker.LoadQueueResume(config);
            Assert.Equal(2, view.Count);
            Assert.True(view[0].CanResume);
            Assert.False(view[1].CanResume);
            Assert.Contains("补救未结", view[1].BlockedReason);
            Assert.Equal(before, File.ReadAllBytes(config)); // 只读
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Manual_worker_passes_frame_provider_to_both_passes_for_phase2_backend()
    {
        using var backend = new RecordOnlyBackend();
        var calls = 0;
        using var worker = PrintWorker.ForManualDuplex(
            backend,
            new ManualDuplexSession(() => 0),
            Plan(),
            frameProvider: side =>
            {
                calls++;
                var pointer = Marshal.AllocHGlobal(4);
                return new RenderedPrintFrame(pointer, 1, 1, 1, 8, PrintBitmapFormat.Gray8, 1, 1,
                    dispose: () => Marshal.FreeHGlobal(pointer));
            });
        worker.Run();
        Assert.Equal(2, calls);
        Assert.True(worker.Continue());
        worker.RunPass2();
        Assert.Equal(3, calls); // 第 2 趟含 1 个空白占位面，不调用帧提供器
        Assert.Equal(PrintWorkerPhase.Completed, worker.Snapshot.Phase);
    }
}
