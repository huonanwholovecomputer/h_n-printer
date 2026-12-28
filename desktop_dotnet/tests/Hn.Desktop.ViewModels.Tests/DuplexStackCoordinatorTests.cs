using System.IO;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;

namespace Hn.Desktop.ViewModels.Tests;

public class DuplexStackCoordinatorTests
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

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-stack-vm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private static PrintSprintJob Job(string label, int pages, bool duplex = true, int? cloudTaskId = null, int copies = 1) => new()
    {
        Id = label,
        SourcePath = label + ".pdf",
        StagedPath = label + ".pdf",
        DisplayName = label + ".pdf",
        Pages = Enumerable.Range(1, pages).ToList(),
        Copies = copies,
        Mode = duplex ? PrintSequenceMode.ManualDuplex : PrintSequenceMode.Simplex,
        CloudTaskId = cloudTaskId,
        CloudFileId = cloudTaskId is null ? null : "TEST-FILE-" + cloudTaskId,
        OrderNumber = "HN20261221-TEST",
        PrinterName = "TEST-Stack-Queue",
    };

    [Fact]
    public async Task Start_batch_admits_stack_runs_only_pass1_and_holds_tray_exclusive_lock_without_any_printed_completion()
    {
        var dir = TempDir();
        try
        {
            var sink = new Sink();
            using var coordinator = new DuplexStackCoordinator(dir, sink, backendFactory: _ => new RecordOnlyBackend());
            var snapshot = await coordinator.StartBatchAsync(new[] { Job("D", 4, true, 55), Job("S", 1, false, 56) }, new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingFlip, snapshot.Phase);
            Assert.Equal(2, snapshot.EntryCount);
            Assert.Equal(3, snapshot.TotalSheets); // 4 页双面=2 张 + 1 页单面=1 张
            Assert.Equal(3, snapshot.LastPass1Sides);
            Assert.False(snapshot.SecondPassCompleted);
            Assert.False(snapshot.Pass2Inflight);
            Assert.True(snapshot.LockHeld);
            Assert.Empty(sink.Events); // 第 1 趟绝不报完成/成功回执
            Assert.True(File.Exists(coordinator.ManifestPath));

            using var second = new DuplexStackCoordinator(dir, sink, backendFactory: _ => new RecordOnlyBackend());
            var busy = await second.StartBatchAsync(new[] { Job("Other", 1) }, new PrintSafetyGate());
            Assert.Equal(StackRunPhase.Busy, busy.Phase);
            Assert.Contains("纸叠", busy.Error);
            Assert.Equal(2, DuplexStackStore.LoadManifestFile(coordinator.ManifestPath)!.Entries.Count);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task Pass2_waits_for_explicit_call_sends_every_sheet_once_then_collect_clears_manifest_and_only_then_reports_printed()
    {
        var dir = TempDir();
        try
        {
            var sink = new Sink();
            var coordinator = new DuplexStackCoordinator(dir, sink, backendFactory: _ => new RecordOnlyBackend());
            var started = await coordinator.StartBatchAsync(new[] { Job("D", 4, true, 55), Job("S", 1, false, 56) }, new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingFlip, started.Phase);
            Assert.Empty(sink.Events);
            await Task.Delay(40);
            Assert.Equal(StackRunPhase.AwaitingFlip, coordinator.Phase); // 无定时器自动第 2 趟/无超时跳过
            Assert.Empty(sink.Events);

            var pass2 = await coordinator.ContinuePass2Async(new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingPickup, pass2.Phase);
            Assert.Equal(3, pass2.LastPass2Sides); // 整叠 3 张，单面单背面也以空白占位走第 2 趟
            Assert.True(pass2.SecondPassCompleted);
            Assert.False(pass2.Pass2Inflight);
            Assert.Empty(sink.Events); // 第 2 趟完成但未取走，仍不提前报完成
            Assert.Equal(2, coordinator.Stack!.Entries.Count);

            var collected = await coordinator.CollectAndReconcileAsync();
            Assert.Equal(StackRunPhase.Completed, collected.Phase);
            Assert.Equal(2, sink.Events.Count);
            Assert.All(sink.Events, evt => Assert.Equal(PrintSprintEventKind.Printed, evt.Kind));
            Assert.Contains(sink.Events, evt => evt.Job.CloudTaskId == 55);
            Assert.Contains(sink.Events, evt => evt.Job.CloudTaskId == 56);
            var collectedManifest = DuplexStackStore.LoadManifestFile(coordinator.ManifestPath);
            Assert.True(collectedManifest is null || collectedManifest.Count == 0);
            var lockPath = Path.Combine(coordinator.StateDirectory, "stack-active.lock");
            Assert.False(File.Exists(lockPath) && IsLocked(lockPath));

            // 取走清空、释放出纸槽锁后，新纸叠可正常开启（不需要重启）
            var next = await coordinator.StartBatchAsync(new[] { Job("Next", 1, false, 57) }, new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingFlip, next.Phase);
            coordinator.Dispose();
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task Stack_capacity_admission_reads_profile_and_rejects_new_job_beyond_remaining_slots()
    {
        var dir = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "printer_profiles.json"),
                "{\"version\":1,\"profiles\":{\"TEST-Stack-Queue\":{\"stack_capacity\":10,\"stack_warn_after_sec\":60}}}");
            var sink = new Sink();
            using var coordinator = new DuplexStackCoordinator(dir, sink, backendFactory: _ => new RecordOnlyBackend());
            var failed = await coordinator.StartBatchAsync(new[] { Job("First", 16, true), Job("TooBig", 3, false) }, new PrintSafetyGate());
            Assert.Equal(StackRunPhase.Failed, failed.Phase);
            Assert.Contains("容量", failed.Error);
            Assert.False(failed.LockHeld);
            Assert.False(File.Exists(coordinator.ManifestPath));
            Assert.Empty(sink.Events);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task Resume_restores_awaiting_flip_then_after_pass2_done_awaiting_pickup_without_auto_print_or_losing_lock_exclusivity()
    {
        var dir = TempDir();
        try
        {
            var sink = new Sink();
            var first = new DuplexStackCoordinator(dir, sink, backendFactory: _ => new RecordOnlyBackend());
            var started = await first.StartBatchAsync(new[] { Job("D", 4, true, 55) }, new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingFlip, started.Phase);
            first.Dispose(); // 模拟崩溃/重启：锁释放，清单保留在 pass1_done

            using var second = new DuplexStackCoordinator(dir, sink, backendFactory: _ => new RecordOnlyBackend());
            var resumed = second.Resume();
            Assert.Equal(StackRunPhase.AwaitingFlip, resumed.Phase);
            Assert.True(resumed.LockHeld);
            Assert.Empty(sink.Events);
            var pass2 = await second.ContinuePass2Async(new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingPickup, pass2.Phase);
            Assert.Empty(sink.Events);
            second.Dispose(); // 已打完第 2 趟但未取走 → 重启不能当第 1 趟重打

            using var third = new DuplexStackCoordinator(dir, sink, backendFactory: _ => new RecordOnlyBackend());
            var resumedPickup = third.Resume();
            Assert.Equal(StackRunPhase.AwaitingPickup, resumedPickup.Phase);
            Assert.True(resumedPickup.SecondPassCompleted);
            var blocked = await third.ContinuePass2Async(new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingPickup, blocked.Phase); // 已第 2 趟完成，不允许再发
            Assert.Empty(sink.Events);
            var collected = await third.CollectAndReconcileAsync();
            Assert.Equal(StackRunPhase.Completed, collected.Phase);
            Assert.Equal(PrintSprintEventKind.Printed, Assert.Single(sink.Events).Kind);
            Assert.Equal(55, sink.Events[0].Job.CloudTaskId);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task Resume_with_pass2_inflight_crash_trace_is_tainted_and_never_auto_reprints()
    {
        var dir = TempDir();
        try
        {
            var sink = new Sink();
            var first = new DuplexStackCoordinator(dir, sink, backendFactory: _ => new RecordOnlyBackend());
            await first.StartBatchAsync(new[] { Job("D", 4, true, 55) }, new PrintSafetyGate());
            first.Stack!.MarkPass2Inflight();
            DuplexStackStore.SaveManifestFile(first.ManifestPath, first.Stack);
            first.Dispose();

            using var recovered = new DuplexStackCoordinator(dir, sink, backendFactory: _ => new RecordOnlyBackend());
            var snapshot = recovered.Resume();
            Assert.Equal(StackRunPhase.Tainted, snapshot.Phase);
            Assert.True(snapshot.Pass2Inflight);
            Assert.Contains("只打了一半", snapshot.Error);
            Assert.False(snapshot.LockHeld);
            var again = await recovered.ContinuePass2Async(new PrintSafetyGate());
            Assert.Equal(StackRunPhase.Tainted, again.Phase);
            var collected = await recovered.CollectAndReconcileAsync();
            Assert.Equal(StackRunPhase.Failed, collected.Phase);
            Assert.Empty(sink.Events);
        }
        finally { Cleanup(dir); }
    }

    private static bool IsLocked(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException) { return true; }
    }

    [Fact]
    public async Task Copies_expand_plans_append_adds_second_order_without_reprinting_first_and_abandon_clears_stack()
    {
        var dir = TempDir();
        try
        {
            var sink = new Sink();
            using var coordinator = new DuplexStackCoordinator(dir, sink, backendFactory: _ => new RecordOnlyBackend());
            // 两份同名文件（测试重名不崩）且 copies=2 展开为 2 个 file plan（4页双面=2张/份 → 共 4 张）
            var first = await coordinator.StartBatchAsync(
                new[] { Job("Same", 4, duplex: true, cloudTaskId: 101, copies: 2) },
                new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingFlip, first.Phase);
            Assert.Equal(1, first.EntryCount);
            Assert.Equal(4, first.TotalSheets);
            Assert.Equal(2, coordinator.Stack!.Entries[0].FilePlans.Count);
            Assert.Equal(4, first.LastPass1Sides);

            // 追加第二单（重名 "Same.pdf"，2页双面=1张）：只打新增 1 面第 1 趟，整叠升为 2 单 / 5 张
            var appended = await coordinator.AppendBatchAsync(
                new[] { Job("Same", 2, duplex: true, cloudTaskId: 102, copies: 1) },
                new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingFlip, appended.Phase);
            Assert.Equal(2, appended.EntryCount);
            Assert.Equal(5, appended.TotalSheets);
            Assert.Equal(1, appended.LastPass1Sides);
            Assert.Empty(sink.Events);

            // 放弃整叠：清空清单、释放锁，并对 2 个未完成云端任务上报 Failed
            var abandoned = await coordinator.AbandonStackAsync("操作员测试放弃");
            Assert.Equal(StackRunPhase.Empty, abandoned.Phase);
            Assert.False(abandoned.LockHeld);
            Assert.Equal(2, sink.Events.Count);
            Assert.All(sink.Events, evt => Assert.Equal(PrintSprintEventKind.Failed, evt.Kind));
            Assert.Contains(sink.Events, evt => evt.Job.CloudTaskId == 101);
            Assert.Contains(sink.Events, evt => evt.Job.CloudTaskId == 102);
        }
        finally { Cleanup(dir); }
    }
}
