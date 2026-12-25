using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudAckTrackerTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-ack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Register_acknowledge_event_and_sweep_boundary()
    {
        var now = new DateTimeOffset(2026, 12, 20, 23, 15, 0, TimeSpan.Zero);
        var tracker = new CloudAckTracker(timeout: TimeSpan.FromSeconds(15), clock: () => now);
        Assert.Equal(TimeSpan.FromSeconds(15), tracker.Timeout);
        Assert.Equal(0, tracker.PendingCount);

        tracker.Register(7, "sent", new JsonObject { ["task_id"] = 7, ["copies"] = 2 });
        Assert.Equal(1, tracker.PendingCount);
        Assert.True(tracker.TryGetPending(7, out var status, out var deadline));
        Assert.Equal("sent", status);
        Assert.Equal(now.AddSeconds(15), deadline);
        Assert.False(tracker.TryGetPending(99, out _, out _));

        Assert.False(tracker.TryAcknowledgeFromEvent(new RealtimeEvent("pong", null), out _));
        Assert.True(tracker.TryAcknowledgeFromEvent(new RealtimeEvent("print_success_ack", new JsonObject { ["task_id"] = 7 }), out var ackId));
        Assert.Equal(7, ackId);
        Assert.Equal(0, tracker.PendingCount);
        Assert.True(tracker.TryAcknowledgeFromEvent(new RealtimeEvent("print_success_ack", new JsonObject { ["task_id"] = 99 }), out var unknownId)); // 是 ack 类型，但无登记可清
        Assert.Equal(99, unknownId);
        Assert.Equal(0, tracker.PendingCount);

        tracker.Register(8, "failed", new JsonObject { ["task_id"] = 8, ["error"] = "x" });
        Assert.Empty(tracker.Sweep(now.AddSeconds(15).AddMilliseconds(-1)));
        Assert.Equal(1, tracker.PendingCount);
        var expired = Assert.Single(tracker.Sweep(now.AddSeconds(15)));
        Assert.Equal(8, expired.TaskId);
        Assert.Equal("failed", expired.Status);
        Assert.Equal("x", expired.Payload["error"]!.GetValue<string>());
        Assert.Equal(now, expired.RegisteredAt);
        Assert.Equal(0, tracker.PendingCount);
        Assert.Empty(tracker.Sweep(now.AddHours(1)));

        Assert.Throws<ArgumentOutOfRangeException>(() => tracker.Register(0, "sent", null));
        Assert.Throws<ArgumentException>(() => tracker.Register(1, "accepted", null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CloudAckTracker(TimeSpan.Zero));
    }

    [Fact]
    public async Task Online_success_registers_pending_ack_then_timeout_moves_original_payload_to_outbox()
    {
        var dir = TempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 20, 23, 16, 0, TimeSpan.Zero);
            var outbox = new CloudStatusOutbox(Path.Combine(dir, "status_queue.json"), clock: () => now.LocalDateTime);
            var tracker = new CloudAckTracker(TimeSpan.FromSeconds(15), () => now);
            var sent = new List<(string Event, int TaskId, JsonObject Payload)>();
            var reporter = new CloudStatusReporter(outbox, tracker, (evt, id, payload, _) =>
            {
                sent.Add((evt, id, payload));
                return Task.FromResult(true);
            });
            var coverage = new JsonObject { ["run_id"] = "run-1", ["pages"] = new JsonArray(12.5, 8.0) };
            var response = await reporter.ReportSuccessAsync(7,
                new CloudTaskSuccessData(2, "off", "1-2", 2, "值班员", true, coverage), connected: true);

            Assert.Equal(CloudReportResult.SentPendingAck, response.Result);
            Assert.Null(response.Error);
            var evt = Assert.Single(sent);
            Assert.Equal("print_success", evt.Event);
            Assert.Equal(7, evt.TaskId);
            Assert.Equal(2, evt.Payload["copies"]!.GetValue<int>());
            Assert.Equal("off", evt.Payload["duplex"]!.GetValue<string>());
            Assert.Equal("值班员", evt.Payload["owner_name"]!.GetValue<string>());
            Assert.False(evt.Payload.ContainsKey("source"));
            Assert.Equal(1, tracker.PendingCount);
            Assert.Equal(0, outbox.Count);

            Assert.Equal(0, reporter.Sweep(now.AddSeconds(14)));
            Assert.Equal(0, outbox.Count);
            Assert.Equal(1, reporter.Sweep(now.AddSeconds(15)));
            var item = Assert.Single(outbox.ReadAll());
            Assert.Equal(0, item.OrderId);
            Assert.Equal("sent", item.Status);
            Assert.Equal(7, item.TaskId);
            Assert.Equal(2, item.Payload!["copies"]!.GetValue<int>());
            Assert.Equal("off", item.Payload["duplex"]!.GetValue<string>());
            Assert.Equal("1-2", item.Payload["page_range"]!.GetValue<string>());
            Assert.Equal(2, item.Payload["page_count"]!.GetValue<int>());
            Assert.Equal("值班员", item.Payload["owner_name"]!.GetValue<string>());
            Assert.True(item.Payload["is_admin_print"]!.GetValue<bool>());
            Assert.Equal("run-1", item.Payload["coverage"]!["run_id"]!.GetValue<string>());
            Assert.False(item.Payload.ContainsKey("source"));
            Assert.Equal(0, tracker.PendingCount);
            Assert.Equal(0, reporter.Sweep(now.AddHours(1)));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Ack_before_timeout_clears_pending_and_prevents_offline_queue()
    {
        var dir = TempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 20, 23, 17, 0, TimeSpan.Zero);
            var outbox = new CloudStatusOutbox(Path.Combine(dir, "status_queue.json"));
            var tracker = new CloudAckTracker(TimeSpan.FromSeconds(15), () => now);
            var reporter = new CloudStatusReporter(outbox, tracker, (_, _, _, _) => Task.FromResult(true));

            var response = await reporter.ReportFailureAsync(8, "下载失败", connected: true);
            Assert.Equal(CloudReportResult.SentPendingAck, response.Result);
            Assert.Equal(8, response.Payload["task_id"]!.GetValue<int>());
            Assert.Equal("下载失败", response.Payload["error"]!.GetValue<string>());
            Assert.Equal(1, tracker.PendingCount);
            Assert.Equal(0, outbox.Count);

            Assert.True(reporter.HandleEvent(new RealtimeEvent("print_fail_ack", new JsonObject { ["task_id"] = 8 })));
            Assert.Equal(0, tracker.PendingCount);
            Assert.Equal(0, reporter.Sweep(now.AddHours(1)));
            Assert.Equal(0, outbox.Count);

            Assert.False(reporter.HandleEvent(new RealtimeEvent("print_task", new JsonObject { ["task_id"] = 8 })));
            Assert.False(reporter.HandleEvent(null));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Offline_send_false_and_send_exception_queue_payload_immediately_without_pending_ack()
    {
        var dir = TempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 20, 23, 18, 0, TimeSpan.Zero);
            var outbox = new CloudStatusOutbox(Path.Combine(dir, "status_queue.json"));
            var tracker = new CloudAckTracker(TimeSpan.FromSeconds(15), () => now);
            var calls = 0;
            var reporter = new CloudStatusReporter(outbox, tracker, (_, _, _, _) =>
            {
                calls++;
                return Task.FromResult(true);
            });
            var data = new CloudTaskSuccessData(1, "on", "", 1);

            var offline = await reporter.ReportSuccessAsync(9, data, connected: false);
            Assert.Equal(CloudReportResult.QueuedOffline, offline.Result);
            Assert.Equal(0, calls);
            Assert.Equal(0, tracker.PendingCount);
            Assert.Equal(1, outbox.Count);
            var item9 = Assert.Single(outbox.ReadAll());
            Assert.Equal("sent", item9.Status);
            Assert.Equal(9, item9.TaskId);
            Assert.Equal(1, item9.Payload!["copies"]!.GetValue<int>());
            Assert.Equal("on", item9.Payload["duplex"]!.GetValue<string>());
            Assert.Equal("", item9.Payload["page_range"]!.GetValue<string>());
            Assert.Equal(1, item9.Payload["page_count"]!.GetValue<int>());
            Assert.False(item9.Payload.ContainsKey("source"));

            var falseReporter = new CloudStatusReporter(outbox, tracker, (_, _, _, _) => Task.FromResult(false));
            var failedSend = await falseReporter.ReportFailureAsync(10, "打印失败", connected: true);
            Assert.Equal(CloudReportResult.QueuedOffline, failedSend.Result);
            Assert.Null(failedSend.Error);
            Assert.Equal(0, tracker.PendingCount);
            Assert.Equal(2, outbox.Count);

            var throwingReporter = new CloudStatusReporter(outbox, tracker, (_, _, _, _) => throw new IOException("socket closed"));
            var thrown = await throwingReporter.ReportSuccessAsync(11, new CloudTaskSuccessData(3, "off", "2-4", 3, IsAdminPrint: true), connected: true);
            Assert.Equal(CloudReportResult.QueuedOffline, thrown.Result);
            Assert.Contains("socket closed", thrown.Error);
            Assert.Equal(0, tracker.PendingCount);
            Assert.Equal(3, outbox.Count);
            var item11 = outbox.ReadAll().Single(i => i.TaskId == 11);
            Assert.Equal("sent", item11.Status);
            Assert.Equal(3, item11.Payload!["copies"]!.GetValue<int>());
            Assert.Equal("off", item11.Payload["duplex"]!.GetValue<string>());
            Assert.Equal("2-4", item11.Payload["page_range"]!.GetValue<string>());
            Assert.True(item11.Payload["is_admin_print"]!.GetValue<bool>());
            Assert.False(item11.Payload.ContainsKey("source"));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Re_register_same_task_resets_deadline_and_timeout_uses_latest_payload()
    {
        var dir = TempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 20, 23, 19, 0, TimeSpan.Zero);
            var outbox = new CloudStatusOutbox(Path.Combine(dir, "status_queue.json"));
            var tracker = new CloudAckTracker(TimeSpan.FromSeconds(15), () => now);
            var reporter = new CloudStatusReporter(outbox, tracker, (_, _, _, _) => Task.FromResult(true));

            await reporter.ReportSuccessAsync(7, new CloudTaskSuccessData(1, "on", "", 1), connected: true);
            Assert.True(tracker.TryGetPending(7, out var s1, out var d1));
            Assert.Equal("sent", s1);
            Assert.Equal(now.AddSeconds(15), d1);
            now = now.AddSeconds(10);
            await reporter.ReportSuccessAsync(7, new CloudTaskSuccessData(2, "off", "1-2", 2), connected: true);
            Assert.Equal(1, tracker.PendingCount);
            Assert.True(tracker.TryGetPending(7, out _, out var d2));
            Assert.Equal(now.AddSeconds(15), d2);
            now = now.AddSeconds(6); // 原登记的 t0+15s 已过，但新登记截止 t0+25s
            Assert.Equal(0, reporter.Sweep());
            Assert.Equal(1, tracker.PendingCount);
            Assert.Equal(0, outbox.Count);

            now = now.AddSeconds(9); // t0+25s 新截止
            Assert.Equal(1, reporter.Sweep());
            var item = Assert.Single(outbox.ReadAll());
            Assert.Equal(7, item.TaskId);
            Assert.Equal(2, item.Payload!["copies"]!.GetValue<int>());
            Assert.Equal("off", item.Payload["duplex"]!.GetValue<string>());
            Assert.Equal("1-2", item.Payload["page_range"]!.GetValue<string>());
            Assert.Equal(0, tracker.PendingCount);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Multiple_pending_timeouts_are_moved_in_deadline_order()
    {
        var dir = TempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 20, 23, 20, 0, TimeSpan.Zero);
            var outbox = new CloudStatusOutbox(Path.Combine(dir, "status_queue.json"));
            var tracker = new CloudAckTracker(TimeSpan.FromSeconds(15), () => now);
            var reporter = new CloudStatusReporter(outbox, tracker, (_, _, _, _) => Task.FromResult(true));

            await reporter.ReportSuccessAsync(1, new CloudTaskSuccessData(1, "on", "", 1), connected: true);
            now = now.AddSeconds(5);
            await reporter.ReportFailureAsync(2, "第二单失败", connected: true);
            tracker.Register(3, "sent", new JsonObject { ["task_id"] = 3, ["copies"] = 9 });
            now = now.AddSeconds(10); // t0+15 → 任务1 到期
            Assert.Equal(1, reporter.Sweep());
            Assert.Equal(new[] { 1 }, outbox.ReadAll().Select(i => i.TaskId!.Value).ToArray());
            Assert.Equal(2, tracker.PendingCount);

            now = now.AddSeconds(5); // t0+20 → 任务2/3 到期
            Assert.Equal(2, reporter.Sweep());
            Assert.Equal(new[] { 1, 2, 3 }, outbox.ReadAll().Select(i => i.TaskId!.Value).ToArray());
            Assert.Equal("failed", outbox.ReadAll().Single(i => i.TaskId == 2).Status);
            Assert.Equal("第二单失败", outbox.ReadAll().Single(i => i.TaskId == 2).Payload!["error"]!.GetValue<string>());
            Assert.Equal("sent", outbox.ReadAll().Single(i => i.TaskId == 3).Status);
            Assert.Equal(0, tracker.PendingCount);
            Assert.Equal(0, reporter.Sweep(now.AddHours(1)));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Recognizes_csharp_native_ack_frames_and_does_not_clear_on_ok_false()
    {
        var tracker = new CloudAckTracker();
        tracker.Register(41, "sent", new JsonObject { ["task_id"] = 41 });
        Assert.True(tracker.TryAcknowledgeFromEvent(new RealtimeEvent("ack", new JsonObject
        {
            ["type"] = "ack", ["event"] = "print_success", ["task_id"] = 41, ["ok"] = false, ["message"] = "error",
        }), out var failedId));
        Assert.Equal(41, failedId);
        Assert.Equal(1, tracker.PendingCount); // ok=false 不能当作已确认

        Assert.True(tracker.TryAcknowledgeFromEvent(new RealtimeEvent("ack", new JsonObject
        {
            ["type"] = "ack", ["event"] = "print_success", ["task_id"] = 41, ["ok"] = true, ["status"] = "sent",
        }), out var okId));
        Assert.Equal(41, okId);
        Assert.Equal(0, tracker.PendingCount);

        tracker.Register(42, "failed", new JsonObject { ["task_id"] = 42 });
        Assert.True(tracker.TryAcknowledgeFromEvent(new RealtimeEvent("ack", new JsonObject
        {
            ["event"] = "print_fail", ["task_id"] = 42, ["ok"] = true,
        }), out _));
        Assert.Equal(0, tracker.PendingCount);

        Assert.False(tracker.TryAcknowledgeFromEvent(new RealtimeEvent("ack", new JsonObject
        {
            ["event"] = "print_task", ["task_id"] = 99, ["ok"] = true,
        }), out _));
        Assert.False(tracker.TryAcknowledgeFromEvent(new RealtimeEvent("ack", new JsonObject
        {
            ["task_id"] = 99, ["ok"] = true,
        }), out _));
    }
}
