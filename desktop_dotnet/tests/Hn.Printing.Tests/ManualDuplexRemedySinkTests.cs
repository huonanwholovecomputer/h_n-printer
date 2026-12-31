using Hn.Core.Interaction;
using Hn.Persistence;
using Hn.Printing.ManualDuplex;

namespace Hn.Printing.Tests;

public class ManualDuplexRemedySinkTests
{
    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hn-remedy-sink-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose()
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, true); } catch (IOException) { }
        }
    }

    private sealed class ScriptedBackend : IPrintBackend
    {
        private int _pagesInCurrentJob;
        private int _pass1Jobs;
        private int _pass2Jobs;
        public string Name => "scripted";
        public bool RecordOnly => true;
        public string? FailJob { get; set; }
        public int FailOnPageNumber { get; set; }
        public Exception? Failure { get; set; }
        public int Pass1Jobs => _pass1Jobs;
        public int Pass2Jobs => _pass2Jobs;

        public void BeginJob(PrintJobSpec job)
        {
            _pagesInCurrentJob = 0;
            if (job.JobName == "manual-p1") _pass1Jobs++;
            if (job.JobName == "manual-p2") _pass2Jobs++;
        }

        public void BeginChunk(PrintChunkPlan chunk, PrintJobSpec job) { }

        public void PrintPage(PrintPageCommand page, PrintJobSpec job)
        {
            if (job.JobName == FailJob && _pagesInCurrentJob == FailOnPageNumber && Failure is not null)
            {
                throw Failure;
            }

            _pagesInCurrentJob++;
        }

        public void EndChunk(PrintChunkPlan chunk, PrintJobSpec job) { }
        public DrainResult WaitChunkDrained(PrintChunkPlan chunk, PrintJobSpec job, CancellationToken cancellationToken) => DrainResult.DrainedNow();
        public void EndJob(PrintJobSpec job) { }
        public void AbortJob(PrintJobSpec job, string reason) { }
        public void Dispose() { }
    }

    private static ManualDuplexJobPlan MakePlan()
    {
        var job1 = new PrintJobSpec { JobName = "manual-p1", SplitAllowed = false, ChunkPauseMs = 0 };
        var job2 = new PrintJobSpec { JobName = "manual-p2", SplitAllowed = false, ChunkPauseMs = 0 };
        var sides1 = new[]
        {
            new PrintSide { PageNumber = 1, SheetIndex = 0, Pass = 1, Label = "a.pdf" },
            new PrintSide { PageNumber = 3, SheetIndex = 1, Pass = 1, Label = "a.pdf" },
        };
        var sides2 = new[]
        {
            new PrintSide { PageNumber = null, SheetIndex = 1, Pass = 2, Rotation = PrintRotation.Rotate180, Label = "a.pdf" },
            new PrintSide { PageNumber = 2, SheetIndex = 0, Pass = 2, Rotation = PrintRotation.Rotate180, Label = "a.pdf" },
        };
        return new ManualDuplexJobPlan(new ManualDuplexPassJob(job1, sides1), new ManualDuplexPassJob(job2, sides2),
            EstimateSeconds: 0, GateRatio: null, GateExtra: 0, Sheets: 2, FlipTimeoutSeconds: 600);
    }

    private static DuplexRemedyRecord MakeRecord(ManualDuplexOutcomeEvent outcome, string reason)
    {
        var plans = new[]
        {
            new DuplexRemedyFilePlan { Label = "a.pdf", Pages = new List<int> { 1, 2, 3 }, Duplex = true },
        };
        return DuplexRemedyLedger.MakeRecord(
            stage: DuplexRemedyLedger.StagePass1Done,
            reason: reason,
            printer: "TEST-QUEUE",
            dpi: 600,
            sheetCount: outcome.Plan.Sheets,
            totalSides: outcome.Plan.Pass1.Sides.Count,
            filePlans: plans,
            now: new DateTime(2026, 12, 18, 12, 30, 0));
    }

    [Fact]
    public void Skip_records_pending_pass1_done_once_and_emits_job_stalled_without_sending_pass2()
    {
        using var temp = new TempDir();
        var ledger = DuplexRemedyLedger.ForConfig(Path.Combine(temp.Path, "print_config.json"));
        var backend = new ScriptedBackend();
        var session = new ManualDuplexSession(() => 0);
        var stalled = new List<(string Id, string Reason)>();
        var sink = new DuplexRemedyOutcomeSink(ledger, ev => MakeRecord(ev, "翻纸未确认/被跳过"), (id, reason) => stalled.Add((id, reason)));
        using var controller = new ManualDuplexPrintController(backend, session, MakePlan(), sink);
        controller.RunPass1();
        controller.Skip();
        controller.Skip();

        Assert.True(controller.Skipped);
        Assert.False(controller.Continued);
        Assert.Equal(ManualDuplexOutcomeKind.Skipped, sink.LastOutcome);
        Assert.Equal(1, sink.StalledCount);
        Assert.NotNull(sink.LastRecordId);
        var records = ledger.Load();
        var record = Assert.Single(records);
        Assert.Equal(sink.LastRecordId, record.Id);
        Assert.Equal("pending", record.State);
        Assert.Equal("pass1_done", record.Stage);
        Assert.Equal("翻纸未确认/被跳过", record.Reason);
        Assert.Equal(2, record.SheetCount);
        Assert.Equal("a.pdf", Assert.Single(record.FilePlans).Label);
        Assert.Equal(sink.LastRecordId, Assert.Single(stalled).Id);
        Assert.Equal("翻纸未确认/被跳过", stalled[0].Reason);
        Assert.Equal(0, backend.Pass2Jobs);
    }

    [Fact]
    public void Pass2_partial_failure_records_pass2_partial_last_error_and_never_retries()
    {
        using var temp = new TempDir();
        var ledger = DuplexRemedyLedger.ForConfig(Path.Combine(temp.Path, "print_config.json"));
        var backend = new ScriptedBackend
        {
            FailJob = "manual-p2",
            FailOnPageNumber = 0,
            Failure = new PrintBackendException(PrintErrorCodes.PartialMarker, "第 2 趟中途部分出纸", pagesEmitted: 1, chunksStarted: 1),
        };
        var session = new ManualDuplexSession(() => 0);
        var stalled = new List<string>();
        var sink = new DuplexRemedyOutcomeSink(ledger, ev => MakeRecord(ev, "第 2 趟失败（部分出纸）"), (id, _) => stalled.Add(id));
        using var controller = new ManualDuplexPrintController(backend, session, MakePlan(), sink);
        controller.RunPass1();
        Assert.True(controller.Continue());
        var ex = Assert.Throws<PrintBackendException>(() => controller.RunPass2());
        Assert.Equal(PrintErrorCodes.PartialMarker, ex.Code);

        Assert.Equal(ManualDuplexOutcomeKind.Pass2Failed, sink.LastOutcome);
        var record = Assert.Single(ledger.Load());
        Assert.Equal("pass2_partial", record.Stage);
        Assert.Equal("pending", record.State);
        Assert.Contains("第 2 趟中途部分出纸", record.LastError);
        Assert.Equal(record.Id, Assert.Single(stalled));
        Assert.Equal(1, backend.Pass2Jobs);
        Assert.Throws<InvalidOperationException>(() => controller.RunPass2());
        Assert.Equal(1, backend.Pass2Jobs);
    }

    [Fact]
    public void Pass1_failure_records_pass2_partial_ledger_entry_and_does_not_start_pass2()
    {
        using var temp = new TempDir();
        var ledger = DuplexRemedyLedger.ForConfig(Path.Combine(temp.Path, "print_config.json"));
        var backend = new ScriptedBackend
        {
            FailJob = "manual-p1",
            FailOnPageNumber = 1,
            Failure = new PrintBackendException(PrintErrorCodes.PrinterUnhealthyMarker, "打印机缺纸", pagesEmitted: 1, chunksStarted: 1),
        };
        var session = new ManualDuplexSession(() => 0);
        var stalled = new List<string>();
        var sink = new DuplexRemedyOutcomeSink(ledger, ev => MakeRecord(ev, "第 1 趟失败"), (id, _) => stalled.Add(id));
        using var controller = new ManualDuplexPrintController(backend, session, MakePlan(), sink);
        Assert.Throws<PrintBackendException>(() => controller.RunPass1());

        Assert.Equal(ManualDuplexOutcomeKind.Pass1Failed, sink.LastOutcome);
        var record = Assert.Single(ledger.Load());
        // 硬规矩 13 安全修正：第 1 趟中途失败纸叠不完整，必须标 pass2_partial（禁止仅补打第 2 趟）。
        Assert.Equal("pass2_partial", record.Stage);
        Assert.Contains("打印机缺纸", record.LastError);
        Assert.Equal(record.Id, Assert.Single(stalled));
        Assert.Equal(1, backend.Pass1Jobs);
        Assert.Equal(0, backend.Pass2Jobs);
        Assert.NotNull(sink.LastRecordId);
        Assert.True(DuplexRemedyLedger.IsRemedyPending(record.Id));
    }

    [Fact]
    public void Pass1_zero_pages_failure_is_not_a_half_product_and_stays_out_of_remedy_ledger()
    {
        using var temp = new TempDir();
        var ledger = DuplexRemedyLedger.ForConfig(Path.Combine(temp.Path, "print_config.json"));
        var backend = new ScriptedBackend
        {
            FailJob = "manual-p1",
            FailOnPageNumber = 0,
            Failure = new PrintBackendException(PrintErrorCodes.PrinterUnhealthyMarker, "第 1 页前驱动硬错误", pagesEmitted: 0, chunksStarted: 1),
        };
        var session = new ManualDuplexSession(() => 0);
        var stalled = new List<string>();
        var factoryCalls = 0;
        var sink = new DuplexRemedyOutcomeSink(
            ledger,
            ev => { factoryCalls++; return MakeRecord(ev, "不应写入"); },
            (id, _) => stalled.Add(id));
        using var controller = new ManualDuplexPrintController(backend, session, MakePlan(), sink);
        var ex = Assert.Throws<PrintBackendException>(() => controller.RunPass1());
        Assert.Equal(PrintErrorCodes.PrinterUnhealthyMarker, ex.Code);
        Assert.Equal(0, ex.PagesEmitted);

        Assert.Equal(ManualDuplexOutcomeKind.Pass1Failed, sink.LastOutcome);
        Assert.Equal(0, factoryCalls);
        Assert.Equal(0, sink.StalledCount);
        Assert.Null(sink.LastRecordId);
        Assert.Empty(ledger.Load());
        Assert.Empty(stalled);
        Assert.Equal(1, backend.Pass1Jobs);
        Assert.Equal(0, backend.Pass2Jobs);
        Assert.True(controller.Skipped == false && controller.Continued == false);
    }

    [Fact]
    public void Completed_two_pass_run_writes_no_remedy_and_no_job_stalled()
    {
        using var temp = new TempDir();
        var ledger = DuplexRemedyLedger.ForConfig(Path.Combine(temp.Path, "print_config.json"));
        var backend = new ScriptedBackend();
        var session = new ManualDuplexSession(() => 0);
        var stalled = new List<string>();
        var sink = new DuplexRemedyOutcomeSink(ledger, ev => MakeRecord(ev, "不应写入"), (id, _) => stalled.Add(id));
        using var controller = new ManualDuplexPrintController(backend, session, MakePlan(), sink);
        controller.RunPass1();
        Assert.True(controller.Continue());
        var result = controller.RunPass2();

        Assert.Equal(2, result.PagesSent);
        Assert.Equal(ManualDuplexOutcomeKind.Completed, sink.LastOutcome);
        Assert.Equal(1, sink.CompletedCount);
        Assert.Equal(0, sink.StalledCount);
        Assert.Null(sink.LastRecordId);
        Assert.Empty(ledger.Load());
        Assert.Empty(stalled);
        Assert.Equal(1, backend.Pass2Jobs);
    }

    [Fact]
    public void Ledger_add_failure_blocks_false_success_and_surfaces_chinese_error_without_pending_id()
    {
        using var temp = new TempDir();
        var ledger = DuplexRemedyLedger.ForConfig(Path.Combine(temp.Path, "print_config.json"));
        Directory.CreateDirectory(ledger.ManifestPath); // 让清单落盘必然失败（目标路径是目录）
        var backend = new ScriptedBackend();
        var session = new ManualDuplexSession(() => 0);
        var stalled = new List<(string Id, string Reason)>();
        var logs = new List<string>();
        var sink = new DuplexRemedyOutcomeSink(
            ledger,
            ev => MakeRecord(ev, "翻纸未确认/被跳过"),
            (id, reason) => stalled.Add((id, reason)),
            logs.Add);
        using var controller = new ManualDuplexPrintController(backend, session, MakePlan(), sink);
        controller.RunPass1();
        controller.Skip();

        Assert.True(sink.LastSaveFailed);
        Assert.Equal(1, sink.SaveFailureCount);
        Assert.Null(sink.LastRecord);
        Assert.Null(sink.LastRecordId);
        Assert.Contains("写入失败", sink.LastError);
        Assert.NotEmpty(sink.LastError);
        var stall = Assert.Single(stalled);
        Assert.Equal(string.Empty, stall.Id);
        Assert.Contains("写入失败", stall.Reason);
        Assert.Contains(logs, line => line.Contains("写入失败", StringComparison.Ordinal));
        Assert.Equal(1, sink.StalledCount);
        Assert.Empty(ledger.Load());
        Assert.Equal(0, backend.Pass2Jobs);
    }
}
