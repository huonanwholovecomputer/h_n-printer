using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;

namespace Hn.Desktop.ViewModels.Tests;

public class PrintSprintCoordinatorTests
{
    private sealed class Sink : IPrintSprintSink
    {
        public List<PrintSprintEvent> Events { get; } = new();
        public Task HandleAsync(PrintSprintEvent printEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(printEvent);
            return Task.CompletedTask;
        }
    }

    private static (string DataDir, string Pdf) TempSetup(string name = "TEST-print.pdf")
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "hn-sprint-vm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        var pdf = Path.Combine(dataDir, name);
        File.WriteAllBytes(pdf, System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\n% TEST only\n"));
        return (dataDir, pdf);
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private static PrintSprintJob Job(string pdf, int pages = 4, PrintSequenceMode mode = PrintSequenceMode.Simplex) => new()
    {
        Id = "TEST-JOB",
        SourcePath = pdf,
        StagedPath = pdf,
        DisplayName = Path.GetFileName(pdf),
        OrderNumber = "HN20261221-TEST01",
        Pages = Enumerable.Range(1, pages).ToList(),
        Copies = 1,
        Mode = mode,
        First = "odd",
        ReverseSecond = true,
        SecondRotate180 = true,
        Monochrome = true,
    };

    [Fact]
    public async Task Record_only_single_pass_completes_with_thumbnail_event_and_default_gate_never_uses_physical_backend()
    {
        var (dataDir, pdf) = TempSetup();
        try
        {
            var sink = new Sink();
            var backendCalls = 0;
            var coordinator = new PrintSprintCoordinator(dataDir, sink,
                thumbnailFactory: _ => new byte[] { 1, 2, 3 },
                backendFactory: _ => { backendCalls++; return new RecordOnlyBackend(); },
                keepPathsProvider: () => new[] { pdf });
            var snapshot = await coordinator.RunAsync(Job(pdf, 3), new PrintSafetyGate());
            Assert.Equal(PrintJobPhase.Completed, snapshot.Phase);
            Assert.Equal(3, snapshot.PagesSent);
            Assert.Equal(1, backendCalls);
            var printed = Assert.Single(sink.Events);
            Assert.Equal(PrintSprintEventKind.Printed, printed.Kind);
            Assert.Equal(new byte[] { 1, 2, 3 }, printed.ThumbnailPng);
            Assert.Equal("HN20261221-TEST01", printed.Job.OrderNumber);
            Assert.NotNull(printed.Plan);
            Assert.Equal("simplex", printed.Plan!.Mode);
            Assert.False(File.Exists(Path.Combine(dataDir, "print-active.lock.part")));

            var blocked = await coordinator.RunAsync(Job(pdf, 2), new PrintSafetyGate(PrintExecutionBackend.WinGdi, PhysicalPrintConfirmed: false, PrinterName: "TEST-Printer"));
            Assert.Equal(PrintJobPhase.Failed, blocked.Phase);
            Assert.Contains("安全闸门", blocked.Error);
            Assert.Equal(1, backendCalls); // 被闸门拦下，没有再创建后端
            Assert.Equal(2, sink.Events.Count);
            Assert.Equal(PrintSprintEventKind.Failed, sink.Events[^1].Kind);
            coordinator.Dispose();
        }
        finally { Cleanup(dataDir); }
    }

    [Fact]
    public async Task Manual_duplex_waits_after_pass1_and_only_explicit_continue_sends_pass2()
    {
        var (dataDir, pdf) = TempSetup();
        try
        {
            var sink = new Sink();
            using var coordinator = new PrintSprintCoordinator(dataDir, sink, _ => new byte[] { 9 }, _ => new RecordOnlyBackend(), () => new[] { pdf });
            var snapshot = await coordinator.RunAsync(Job(pdf, 4, PrintSequenceMode.ManualDuplex), new PrintSafetyGate());
            Assert.Equal(PrintJobPhase.AwaitingOperator, snapshot.Phase);
            Assert.True(snapshot.IsManualDuplex);
            Assert.Equal(2, snapshot.PagesSent); // 第 1 趟只送奇数面
            Assert.Empty(sink.Events); // 没有完成/失败事件
            Assert.Equal(PrintJobPhase.AwaitingOperator, coordinator.CurrentSnapshot.Phase);

            await Task.Delay(30);
            Assert.Equal(PrintJobPhase.AwaitingOperator, coordinator.CurrentSnapshot.Phase); // 没有任何自动第二趟

            var continued = await coordinator.ContinuePass2Async();
            Assert.Equal(PrintJobPhase.Completed, continued.Phase);
            Assert.Equal(2, continued.PagesSent); // 第 2 趟发送偶数面 2 面（第 1 趟 2 面此前已发送）
            var printed = Assert.Single(sink.Events);
            Assert.Equal(PrintSprintEventKind.Printed, printed.Kind);
            Assert.Equal("manual", printed.Plan!.Mode);
            Assert.Equal(2, printed.Result!.TotalSides);
        }
        finally { Cleanup(dataDir); }
    }

    [Fact]
    public async Task Manual_duplex_single_page_hard_gate_degrades_to_simplex_and_completes_without_flip_wait()
    {
        var (dataDir, pdf) = TempSetup();
        try
        {
            var sink = new Sink();
            using var coordinator = new PrintSprintCoordinator(dataDir, sink, _ => new byte[] { 7 }, _ => new RecordOnlyBackend(), () => new[] { pdf });
            var snapshot = await coordinator.RunAsync(Job(pdf, 1, PrintSequenceMode.ManualDuplex), new PrintSafetyGate());
            Assert.Equal(PrintJobPhase.Completed, snapshot.Phase);
            Assert.Equal("simplex", snapshot.Plan!.Mode);
            Assert.Equal(1, snapshot.PagesSent);
            Assert.Single(sink.Events);
            Assert.Equal(PrintSprintEventKind.Printed, sink.Events[0].Kind);
        }
        finally { Cleanup(dataDir); }
    }

    [Fact]
    public async Task Skip_after_pass1_writes_remedy_ledger_with_independent_pdf_snapshot_and_does_not_send_pass2_or_fail()
    {
        var (dataDir, pdf) = TempSetup();
        try
        {
            var sink = new Sink();
            using var coordinator = new PrintSprintCoordinator(dataDir, sink, _ => new byte[] { 9 }, _ => new RecordOnlyBackend(), () => new[] { pdf });
            var snapshot = await coordinator.RunAsync(Job(pdf, 4, PrintSequenceMode.ManualDuplex), new PrintSafetyGate());
            Assert.Equal(PrintJobPhase.AwaitingOperator, snapshot.Phase);
            var skipped = await coordinator.SkipCurrentAsync();
            Assert.Equal(PrintJobPhase.Skipped, skipped.Phase);
            Assert.NotNull(skipped.RemedyId);
            Assert.False(string.IsNullOrWhiteSpace(skipped.RemedyId));
            var skippedEvent = Assert.Single(sink.Events);
            Assert.Equal(PrintSprintEventKind.Skipped, skippedEvent.Kind);
            Assert.Equal(skipped.RemedyId, skippedEvent.RemedyId);
            Assert.Equal(2, skipped.PagesSent);
            Assert.True(File.Exists(pdf)); // 源文件保留
            var ledger = DuplexRemedyLedger.ForConfigDirectory(dataDir);
            var records = ledger.LoadAll();
            var record = Assert.Single(records);
            Assert.Equal(skipped.RemedyId, record.Id);
            Assert.Equal(DuplexRemedyLedger.StatePending, record.State);
            Assert.Equal(DuplexRemedyLedger.StagePass1Done, record.Stage);
            Assert.NotEqual(Path.GetFullPath(pdf), Path.GetFullPath(record.Pdf));
            Assert.StartsWith(Path.GetFullPath(ledger.PdfDirectory), Path.GetFullPath(record.Pdf));
            Assert.True(File.Exists(record.Pdf));
            Assert.Equal(File.ReadAllBytes(pdf).Length, File.ReadAllBytes(record.Pdf).Length);

            var afterSkip = await coordinator.ContinuePass2Async();
            Assert.Equal(PrintJobPhase.Skipped, afterSkip.Phase); // 终态保留为 Skipped，无第 2 趟可发
            Assert.Single(sink.Events);
        }
        finally { Cleanup(dataDir); }
    }

    [Fact]
    public async Task Busy_lock_queues_without_printing_and_explicit_resume_runs_from_persisted_job()
    {
        var (dataDir, pdf) = TempSetup();
        try
        {
            var sink = new Sink();
            var backendCalls = 0;
            using var coordinator = new PrintSprintCoordinator(dataDir, sink, _ => new byte[] { 5 }, _ => { backendCalls++; return new RecordOnlyBackend(); }, () => new[] { pdf });
            using (var held = new FileStream(Path.Combine(dataDir, "print-active.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var queued = await coordinator.RunAsync(Job(pdf, 2), new PrintSafetyGate());
                Assert.Equal(PrintJobPhase.Queued, queued.Phase);
                Assert.True(queued.QueueId > 0);
                Assert.Equal(0, backendCalls);
                Assert.Equal(PrintSprintEventKind.Queued, Assert.Single(sink.Events).Kind);
                Assert.True(File.Exists(Path.Combine(dataDir, "print_config.json")));
                var root = JsonNode.Parse(File.ReadAllText(Path.Combine(dataDir, "print_config.json")))!.AsObject();
                var batch = root["print_queue"]!.AsArray()[0]!.AsObject();
                Assert.True(batch["resume"]!.GetValue<bool>());
                var stored = batch["jobs"]!.AsArray()[0]!.AsObject();
                Assert.Equal(Path.GetFullPath(pdf), stored["file_path"]!.GetValue<string>());
                Assert.Equal("", stored["remedy_pending"]!.GetValue<string>());
                Assert.True(stored.ContainsKey("sprint_job"));
            }

            var resumed = await coordinator.ResumeQueueAsync(new PrintSafetyGate());
            Assert.NotNull(resumed);
            Assert.Equal(PrintJobPhase.Completed, resumed!.Phase);
            Assert.Equal(2, resumed.PagesSent);
            Assert.Equal(1, backendCalls);
            Assert.Equal(PrintSprintEventKind.Printed, sink.Events[^1].Kind);
            Assert.Empty(PrintQueueStore.Read(Path.Combine(dataDir, "print_config.json")).Items);
        }
        finally { Cleanup(dataDir); }
    }

    [Fact]
    public async Task Manual_duplex_gate_reads_queue_profile_speed_and_blocks_continue_until_unlock_without_auto_pass2()
    {
        var (dataDir, pdf) = TempSetup();
        try
        {
            File.WriteAllText(Path.Combine(dataDir, "printer_profiles.json"),
                "{\"version\":1,\"profiles\":{\"TEST-Queue\":{\"manual_duplex\":true,\"speed_manual_a\":2,\"speed_manual_b\":1,\"gate_ratio\":0.5,\"flip_ready_sec\":3}}}");
            var sink = new Sink();
            var now = 0.0;
            using var coordinator = new PrintSprintCoordinator(dataDir, sink, _ => new byte[] { 1 }, _ => new RecordOnlyBackend(), () => new[] { pdf }, monotonicClock: () => now);
            var snapshot = await coordinator.RunAsync(Job(pdf, 4, PrintSequenceMode.ManualDuplex) with { PrinterName = "TEST-Queue" }, new PrintSafetyGate());
            Assert.Equal(PrintJobPhase.AwaitingOperator, snapshot.Phase);
            Assert.Equal(2, snapshot.PagesSent);
            Assert.False(snapshot.ContinueEnabled);
            var timing = coordinator.LastManualTiming!;
            Assert.Equal("profile-manual-override", timing.Source);
            Assert.Equal(4.0, timing.EstimateSeconds, 3); // 2 + 1×2 张
            Assert.Equal(0.5, timing.GateRatio!.Value, 3);
            Assert.Equal(3.0, timing.GateExtra, 3);

            var early = await coordinator.ContinuePass2Async();
            Assert.Equal(PrintJobPhase.AwaitingOperator, early.Phase);
            Assert.Equal(2, early.PagesSent);
            Assert.Empty(sink.Events);

            now = 4.9;
            Assert.False(coordinator.CurrentSnapshot.ContinueEnabled);
            now = 5.0; // 4×0.5 + 3 = 5.0 秒闸门
            Assert.Equal(PrintJobPhase.AwaitingOperator, coordinator.CurrentSnapshot.Phase); // 到点只解锁，不自动发第 2 趟
            Assert.True(coordinator.CurrentSnapshot.ContinueEnabled);
            Assert.Empty(sink.Events);

            var continued = await coordinator.ContinuePass2Async();
            Assert.Equal(PrintJobPhase.Completed, continued.Phase);
            Assert.Equal(PrintSprintEventKind.Printed, Assert.Single(sink.Events).Kind);
        }
        finally { Cleanup(dataDir); }
    }
}
