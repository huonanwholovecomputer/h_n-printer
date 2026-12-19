using System.Text;
using System.Text.Json;
using Hn.Core.Interaction;
using Hn.Persistence;
using Hn.Printing.ManualDuplex;

namespace Hn.Printing.Tests;

/// <summary>
/// P1-02e/P1-04 进程重启恢复演练（库层、真实临时文件、丢弃进程 A 的全部内存对象后由“进程 B”重新构造）：
///   进程 A：控制器第 1 趟后被跳过 → 补救台账落盘（pending）+ job_stalled；忙时新任务/关联任务落盘 print_queue（resume=true）。
///   进程 B：新 Ledger/PrintQueueStore 实例从磁盘读回 → 补救仍 pending 且阻断重打；队列续打视图把带 remedy_pending 的任务整批阻断，
///   普通新任务本身可续打但需操作员点击，不自动发送；恢复台账 resolve 后 pending 清零，但任务标记仍在时队列仍拒绝（防误重打）。
/// 不启动真实进程/打印机；通过丢弃并重建全部对象模拟重启，文件为唯一跨重启真相。
/// </summary>
public class ProcessRestartRecoveryTests
{
    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hn-restart-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public string Combine(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose()
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, true); } catch (IOException) { }
        }
    }

    private sealed class SimpleBackend : IPrintBackend
    {
        public string Name => "record-only-simulated";
        public bool RecordOnly => true;
        public int PagesRecorded { get; private set; }
        public void BeginJob(PrintJobSpec job) { }
        public void BeginChunk(PrintChunkPlan chunk, PrintJobSpec job) { }
        public void PrintPage(PrintPageCommand page, PrintJobSpec job) => PagesRecorded++;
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
            new PrintSide { PageNumber = 1, SheetIndex = 0, Pass = 1, Label = "stalled.pdf" },
            new PrintSide { PageNumber = 3, SheetIndex = 1, Pass = 1, Label = "stalled.pdf" },
        };
        var sides2 = new[]
        {
            new PrintSide { PageNumber = 2, SheetIndex = 0, Pass = 2, Rotation = PrintRotation.Rotate180, Label = "stalled.pdf" },
        };
        return new ManualDuplexJobPlan(new ManualDuplexPassJob(job1, sides1), new ManualDuplexPassJob(job2, sides2),
            EstimateSeconds: 0, GateRatio: null, GateExtra: 0, Sheets: 2, FlipTimeoutSeconds: 600);
    }

    private static JsonElement Job(string name, string? remedyPending = null)
    {
        var marker = remedyPending is null ? string.Empty : ",\"remedy_pending\":\"" + remedyPending + "\"";
        var json = "{\"display_name\":\"" + name + "\",\"file_path\":\"C:\\\\tmp\\\\" + name + "\"" + marker + "}";
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    [Fact]
    public void Simulated_process_restart_reads_pending_remedy_and_blocks_queue_resume_until_operator_resolution()
    {
        using var temp = new TempDir();
        var configPath = temp.Combine("print_config.json");
        string stalledId;

        // ===== 进程 A：跳过进入补救台账 + 忙时队列落盘 =====
        {
            var ledgerA = DuplexRemedyLedger.ForConfig(configPath);
            var stalled = new List<string>();
            var sink = new DuplexRemedyOutcomeSink(
                ledgerA,
                ev =>
                {
                    var record = DuplexRemedyLedger.MakeRecord(
                        DuplexRemedyLedger.StagePass1Done,
                        "翻纸未确认/被跳过",
                        printer: "RESTART-QUEUE",
                        dpi: 600,
                        sheetCount: ev.Plan.Sheets,
                        totalSides: ev.Plan.Pass1.Sides.Count,
                        filePlans: new[] { new DuplexRemedyFilePlan { Label = "stalled.pdf", Pages = new List<int> { 1, 2, 3 } } },
                        now: new DateTime(2026, 12, 19, 10, 0, 0));
                    return record;
                },
                (id, _) => stalled.Add(id));
            using var backend = new SimpleBackend();
            var session = new ManualDuplexSession(() => 0);
            using var controller = new ManualDuplexPrintController(backend, session, MakePlan(), sink);
            controller.RunPass1();
            Assert.Equal(2, backend.PagesRecorded);
            controller.Skip();
            stalledId = Assert.Single(stalled);
            Assert.Equal(stalledId, sink.LastRecordId);

            var queued = PrintQueueStore.Enqueue(configPath, new QueuedPrintBatch
            {
                Tab = "忙时队列",
                Created = 1_700_000_000,
                Jobs = new List<JsonElement> { Job("stalled.pdf", stalledId), Job("new-after-crash.pdf") },
            });
            Assert.Equal(1, queued.Id);
            Assert.True(queued.Resume);
            Assert.Single(ledgerA.Load());
        }

        // ===== 进程 B：所有对象重建，只从磁盘恢复 =====
        var ledgerB = DuplexRemedyLedger.ForConfig(configPath);
        var pendingB = ledgerB.Load();
        var pendingRecord = Assert.Single(pendingB);
        Assert.Equal(stalledId, pendingRecord.Id);
        Assert.Equal("pending", pendingRecord.State);
        Assert.Equal("pass1_done", pendingRecord.Stage);
        Assert.True(DuplexRemedyLedger.IsRemedyPending(stalledId));
        Assert.Equal(1, ledgerB.PendingCount());

        var snapshot = PrintQueueStore.Read(configPath);
        Assert.True(snapshot.Readable);
        Assert.True(snapshot.HasQueue);
        var batchView = Assert.Single(PrintQueueStore.BuildResumeView(snapshot));
        Assert.True(batchView.Batch.Resume); // 重启后等待操作员点击继续，不自动开打
        Assert.False(batchView.CanResume);
        Assert.Contains("补救未结", batchView.BlockedReason);
        Assert.True(batchView.Jobs[0].RemedyPending == stalledId);
        Assert.False(batchView.Jobs[0].Resumable);
        Assert.True(batchView.Jobs[1].Resumable); // 普通新任务本身无限制，但同批受限任务使整批不自动续打
        Assert.Equal("new-after-crash.pdf", batchView.Jobs[1].DisplayName);

        // 操作员在补救台账点“已补打/解决”：pending 清零，原任务标记仍在 ⇒ 队列仍拒绝（防补打成功后误再重打）。
        Assert.NotNull(ledgerB.Resolve(stalledId, "已人工补打第 2 趟"));
        Assert.Empty(ledgerB.Load());
        // IsRemedyPending 是纯字符串标记闸门：台账记录已 resolve，但任务上的旧标记未清时仍一律阻断重打。
        Assert.True(DuplexRemedyLedger.IsRemedyPending(stalledId));
        var afterResolveView = Assert.Single(PrintQueueStore.BuildResumeView(PrintQueueStore.Read(configPath)));
        Assert.False(afterResolveView.CanResume);
        Assert.True(afterResolveView.Jobs[0].RemedyPending == stalledId);
        Assert.Contains("remedy_pending=" + stalledId, afterResolveView.Jobs[0].BlockedReason);
    }
}
