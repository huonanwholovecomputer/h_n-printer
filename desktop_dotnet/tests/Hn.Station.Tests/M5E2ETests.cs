using System.Text;
using System.Text.Json.Nodes;
using Hn.Station;
using Hn.Station.Cli;
using Xunit;

namespace Hn.Station.Tests;

/// <summary>
/// M5a 端到端：真实 Kestrel Hn.Backend + 真实 Hn.Station（StationControl / CloudLink /
/// StationLedger / StationRunner / Hn.Station.Cli），dry-run 零真实出纸。
/// 覆盖注册 → 下单 → 认领 → 人工起打 → 手动双面翻纸/跳过 → 状态快照与 CLI --once。
/// </summary>
public class M5E2ETests
{
    private static void AssertOk(E2EResponse response)
    {
        Assert.True(
            response.Status == System.Net.HttpStatusCode.OK && response.Body["success"]?.GetValue<bool>() == true,
            $"期望 200/success=true，实际 {response.Status}: {response.Raw.Text}");
    }

    private static void AssertControlOk(ControlResult result)
    {
        Assert.True(result.Ok, $"控制面动作失败：{result.Code} {result.Message}");
    }

    private static string CommandId(ControlResult result, StationConfig config)
    {
        var id = result.Data?["command"]?["cmd_id"]?.ToString() ?? "";
        Assert.False(string.IsNullOrWhiteSpace(id), $"指令响应缺少 command.cmd_id：{result.Data?.ToJsonString()}");
        return id;
    }

    [Fact]
    public async Task Real_backend_manual_start_manual_duplex_flip_skip_and_status_snapshot()
    {
        await using var host = await M5E2EHost.StartAsync("full");
        var control = host.Control;

        // 1) 注册站点档案与能力：manual 双面、人工起打（auto_start=false）。
        AssertControlOk(await control.RegisterStationAsync(
            name: "TEST E2E Station",
            location: "TEST-LOC",
            duplex: "manual",
            autoStart: false,
            maxQueue: 20,
            syncOwnerBinding: false));
        Assert.Equal("manual", await host.ScalarAsync<string>(
            "SELECT duplex FROM stations WHERE id=$s", ("$s", host.StationId)));
        Assert.Equal(0L, await host.ScalarAsync<long>(
            "SELECT auto_start FROM stations WHERE id=$s", ("$s", host.StationId)));

        // 2) 启用接单：/api/printer/claim（X-Client-Id 头，非 station_api）。
        AssertControlOk(await control.SetClaimingAsync(true));
        Assert.Equal(1L, await host.ScalarAsync<long>(
            "SELECT claiming FROM devices WHERE client_id=$c", ("$c", host.StationId)));

        using var ledger = new StationLedger(host.Config.LedgerPath, host.Config.StationId);
        using var cloud = new CloudLink(host.Config, ledger);
        using var runner = new StationRunner(host.Config, ledger, cloud);

        // 3) 下单 1（2 页、单面、彩色）→ auto_start=false 且无指令时不拉单。
        var (order1, task1, number1) = await host.SubmitOrderAsync("TEST-e2e-one.pdf", 2, "off", "color");
        Assert.False(string.IsNullOrWhiteSpace(number1));
        Assert.Equal("queued", await host.ScalarAsync<string>(
            "SELECT status FROM order_files WHERE id=$t", ("$t", task1)));
        var s0 = await runner.RunOnceAsync();
        Assert.Equal(0, s0.Polled);
        Assert.Equal(0, s0.Printed);
        Assert.Equal("queued", await host.ScalarAsync<string>(
            "SELECT status FROM order_files WHERE id=$t", ("$t", task1)));
        Assert.Equal(0L, await host.CountClaimsAsync(task1));
        Assert.Equal(0L, await host.CountEventsAsync());

        // 4) start_print 指令：先登记 approved token，随后拉单→ACK→出纸→print_success。
        var start1 = await control.SendStationCommandAsync("start_print", orderId: checked((int)order1), reason: "E2E 人工起打");
        AssertControlOk(start1);
        var startCmd1 = CommandId(start1, host.Config);
        var cloudBeforePull = await control.FetchCloudStateAsync();
        Assert.True(cloudBeforePull.Success, cloudBeforePull.Error);
        Assert.Contains(cloudBeforePull.PendingCommands, c => c["cmd_id"]?.ToString() == startCmd1);

        var s1 = await runner.RunOnceAsync();
        Assert.Equal(1, s1.Polled);
        Assert.Equal(1, s1.Printed);
        Assert.Equal(0, s1.Failed);
        Assert.True(s1.ReportsSent >= 1, $"期望 reports_sent>=1，实际 {s1.ReportsSent}");
        Assert.Equal(0, s1.ReportsPending);
        var outcome1 = Assert.Single(s1.Outcomes);
        Assert.Equal("printed", outcome1.Action);
        var batch1 = outcome1.BatchId;
        Assert.True(StationIds.IsValidBatchId(batch1));

        var record1 = ledger.GetBatch(batch1);
        Assert.NotNull(record1);
        Assert.Equal(StationBatchStages.Done, record1!.Stage);
        Assert.Equal(2, record1.PageCount);
        Assert.Equal(2, record1.ExpectedSheets);
        Assert.Equal(2, record1.CountedSheets);
        Assert.Equal("sent", ledger.PrintSuccessState(batch1));
        Assert.Equal(0, ledger.OutboxPendingCount());
        Assert.True(ledger.OutboxSentCount() >= 1);
        Assert.Equal(2, E2EValues.PdfPageCount(record1.DryrunPath));

        Assert.Equal("sent", await host.ScalarAsync<string>(
            "SELECT status FROM order_files WHERE id=$t", ("$t", task1)));
        Assert.Equal("printed", await host.ScalarAsync<string>(
            "SELECT stage FROM order_files WHERE id=$t", ("$t", task1)));
        Assert.Equal(host.StationId, await host.ScalarAsync<string>(
            "SELECT operator_client FROM order_files WHERE id=$t", ("$t", task1)));
        Assert.Equal(batch1, await host.ScalarAsync<string>(
            "SELECT batch_id FROM order_files WHERE id=$t", ("$t", task1)));
        Assert.Equal("sent", await host.ScalarAsync<string>(
            "SELECT status FROM orders WHERE id=$o", ("$o", order1)));
        Assert.Equal(1L, await host.ScalarAsync<long>(
            "SELECT COUNT(*) FROM station_events WHERE station_id=$s AND kind='print_success' AND applied=1",
            ("$s", host.StationId)));
        Assert.Equal("acked", await host.ScalarAsync<string>(
            "SELECT status FROM station_commands WHERE cmd_id=$c", ("$c", startCmd1)));
        Assert.Contains("已放行开始出纸", await host.ScalarAsync<string>(
            "SELECT ack_message FROM station_commands WHERE cmd_id=$c", ("$c", startCmd1)));
        Assert.Equal(0L, await host.CountClaimsAsync(task1));

        var state1 = await control.FetchCloudStateAsync();
        Assert.True(state1.Success, state1.Error);
        Assert.True(state1.Online);
        Assert.True(state1.Claiming == true);
        Assert.True(state1.TakeOrders);
        Assert.Equal(0, state1.QueueDepth);
        Assert.Null(state1.AwaitingFlip);
        Assert.Empty(state1.PendingCommands);
        Assert.Empty(state1.QueuePreview);

        var snap1 = StationStatus.BuildStatusSnapshot(host.ConfigPath);
        Assert.True(snap1.ConfigOk, snap1.Error);
        Assert.True(snap1.LedgerOk, snap1.LedgerError);
        Assert.NotEmpty(snap1.Recent);
        Assert.Equal(batch1, snap1.Recent[0].BatchId);
        Assert.Equal(StationBatchStages.Done, snap1.Recent[0].Stage);
        Assert.Empty(snap1.Active);
        Assert.True(snap1.TodayDone >= 1);
        Assert.Equal(0, snap1.OutboxPending);

        // 重复跑：无新任务、无重复出纸/回报。
        var sentBefore = ledger.OutboxSentCount();
        var eventsBefore = await host.CountEventsAsync();
        var s1b = await runner.RunOnceAsync();
        Assert.Equal(0, s1b.Polled);
        Assert.Equal(0, s1b.Printed);
        Assert.Equal(sentBefore, ledger.OutboxSentCount());
        Assert.Equal(eventsBefore, await host.CountEventsAsync());
        Assert.Equal(1L, await E2EValues.LedgerScalarAsync<long>(
            host.Config.LedgerPath, "SELECT COUNT(*) FROM batches"));

        // 5) 手动双面：3 页 duplex=on → 第 1 趟后 awaiting_flip；状态接口可见且不拉新单。
        var (order2, task2, number2) = await host.SubmitOrderAsync("TEST-e2e-two.pdf", 3, "on", "grayscale");
        AssertControlOk(await control.SendStationCommandAsync("start_print", orderId: checked((int)order2), reason: "E2E 双面起打"));
        var s2 = await runner.RunOnceAsync();
        Assert.Equal(1, s2.Polled);
        Assert.Equal(0, s2.Printed);
        var outcome2 = Assert.Single(s2.Outcomes);
        Assert.Equal("awaiting_flip", outcome2.Action);
        var batch2 = outcome2.BatchId;
        Assert.True(runner.AwaitingFlip);
        Assert.NotNull(runner.AwaitingFlipInfo);
        Assert.Equal(batch2, runner.AwaitingFlipInfo!.BatchId);
        Assert.Equal(2, runner.AwaitingFlipInfo.Sheets);
        var record2 = ledger.GetBatch(batch2);
        Assert.NotNull(record2);
        Assert.Equal(StationBatchStages.AwaitingFlip, record2!.Stage);
        Assert.Equal(3, record2.PageCount);
        Assert.Equal(2, record2.ExpectedSheets);
        Assert.Equal(0, record2.CountedSheets);
        Assert.Equal("missing", ledger.PrintSuccessState(batch2));

        Assert.Equal("printing", await host.ScalarAsync<string>(
            "SELECT status FROM order_files WHERE id=$t", ("$t", task2)));
        Assert.Equal("awaiting_flip", await host.ScalarAsync<string>(
            "SELECT stage FROM order_files WHERE id=$t", ("$t", task2)));
        Assert.Equal(batch2, await host.ScalarAsync<string>(
            "SELECT batch_id FROM order_files WHERE id=$t", ("$t", task2)));
        Assert.Equal(2L, await host.ScalarAsync<long>(
            "SELECT sheets_expected FROM order_files WHERE id=$t", ("$t", task2)));
        Assert.Equal(2L, await host.ScalarAsync<long>(
            "SELECT sheets_counted FROM order_files WHERE id=$t", ("$t", task2)));
        Assert.Equal(1L, await host.ScalarAsync<long>(
            "SELECT COUNT(*) FROM station_events WHERE station_id=$s AND kind='pass1_done' AND applied=1",
            ("$s", host.StationId)));

        var state2 = await control.FetchCloudStateAsync();
        Assert.True(state2.Success, state2.Error);
        Assert.NotNull(state2.AwaitingFlip);
        var flip = state2.AwaitingFlip!;
        Assert.Equal(task2, E2EValues.Long(flip["task_id"]));
        Assert.Equal(order2, E2EValues.Long(flip["order_id"]));
        Assert.Equal(batch2, flip["batch_id"]?.ToString());
        Assert.Equal(number2, flip["order_number"]?.ToString());
        Assert.Equal(2L, E2EValues.Long(flip["sheets_expected"]));
        Assert.Equal("TEST-e2e-two.pdf", flip["file_name"]?.ToString());

        var rawState2 = await host.GetStationStateRawAsync();
        AssertOk(rawState2);
        var rawFlip = rawState2.Body["awaiting_flip"] as JsonObject;
        Assert.NotNull(rawFlip);
        Assert.Equal(batch2, rawFlip!["batch_id"]?.ToString());
        Assert.Equal(task2, E2EValues.Long(rawFlip["task_id"]));
        foreach (var legacy in new[]
                 {
                     "success", "station", "paused", "status", "pause_mode", "pause_reason",
                     "queue_depth", "current_task", "eta_seconds", "queue_preview", "pending_commands",
                 })
        {
            Assert.True(rawState2.Body.ContainsKey(legacy), $"state 缺少既有字段 {legacy}");
        }

        // 待翻纸期间绝不拉新单；订单 3 留在队列里。
        var (order3, task3, number3) = await host.SubmitOrderAsync("TEST-e2e-three.pdf", 3, "on", "grayscale");
        var eventsBeforeWait = await host.CountEventsAsync();
        var s2b = await runner.RunOnceAsync();
        Assert.Equal(0, s2b.Polled);
        Assert.Empty(s2b.Outcomes);
        Assert.Equal("queued", await host.ScalarAsync<string>(
            "SELECT status FROM order_files WHERE id=$t", ("$t", task3)));
        Assert.Equal(0L, await host.CountClaimsAsync(task3));
        Assert.Equal("awaiting_flip", await host.ScalarAsync<string>(
            "SELECT stage FROM order_files WHERE id=$t", ("$t", task2)));
        Assert.Equal(eventsBeforeWait, await host.CountEventsAsync());
        Assert.True(runner.AwaitingFlip);

        // flip_confirm：先 ACK 再打第 2 趟 → DONE + print_success；auto_start=false 不拉订单 3。
        var flipCmd = await control.SendStationCommandAsync(
            "flip_confirm", taskId: checked((int)task2), orderId: checked((int)order2), batchId: batch2, reason: "E2E 确认翻纸");
        AssertControlOk(flipCmd);
        var flipCmdId = CommandId(flipCmd, host.Config);
        var s2c = await runner.RunOnceAsync();
        Assert.Equal(1, s2c.Printed);
        Assert.Equal(0, s2c.Polled);
        Assert.Equal(0, s2c.Skipped);
        var outcome2b = Assert.Single(s2c.Outcomes);
        Assert.Equal("printed", outcome2b.Action);
        Assert.Equal(batch2, outcome2b.BatchId);
        Assert.False(runner.AwaitingFlip);
        var record2Done = ledger.GetBatch(batch2)!;
        Assert.Equal(StationBatchStages.Done, record2Done.Stage);
        Assert.Equal(3, record2Done.PageCount);
        Assert.Equal(2, record2Done.ExpectedSheets);
        Assert.Equal(2, record2Done.CountedSheets);
        Assert.Equal("sent", ledger.PrintSuccessState(batch2));
        Assert.Equal(3, E2EValues.PdfPageCount(record2Done.DryrunPath));

        Assert.Equal("sent", await host.ScalarAsync<string>(
            "SELECT status FROM order_files WHERE id=$t", ("$t", task2)));
        Assert.Equal("printed", await host.ScalarAsync<string>(
            "SELECT stage FROM order_files WHERE id=$t", ("$t", task2)));
        Assert.Equal(1L, await host.CountBatchEventsAsync("pass1_done", batch2));
        Assert.Equal(1L, await host.CountBatchEventsAsync("pass2_start", batch2));
        Assert.Equal(1L, await host.CountBatchEventsAsync("print_success", batch2));
        Assert.Equal("acked", await host.ScalarAsync<string>(
            "SELECT status FROM station_commands WHERE cmd_id=$c", ("$c", flipCmdId)));
        Assert.Contains("已收到翻纸确认", await host.ScalarAsync<string>(
            "SELECT ack_message FROM station_commands WHERE cmd_id=$c", ("$c", flipCmdId)));

        var stateAfterFlip = await control.FetchCloudStateAsync();
        Assert.True(stateAfterFlip.Success, stateAfterFlip.Error);
        Assert.Null(stateAfterFlip.AwaitingFlip);
        Assert.Empty(stateAfterFlip.PendingCommands);
        Assert.Contains(stateAfterFlip.QueuePreview, item => E2EValues.Long(item["task_id"]) == task3);
        Assert.Equal("queued", await host.ScalarAsync<string>(
            "SELECT status FROM order_files WHERE id=$t", ("$t", task3)));

        // 6) 订单 3 也进入等待翻纸后 flip_skip：半成品补救，不发 print_fail、不判失败。
        AssertControlOk(await control.SendStationCommandAsync("start_print", orderId: checked((int)order3), reason: "E2E 第三单起打"));
        var s3 = await runner.RunOnceAsync();
        Assert.Equal(1, s3.Polled);
        Assert.Equal(0, s3.Printed);
        var outcome3 = Assert.Single(s3.Outcomes);
        Assert.Equal("awaiting_flip", outcome3.Action);
        var batch3 = outcome3.BatchId;
        Assert.True(runner.AwaitingFlip);

        var skipCmd = await control.SendStationCommandAsync(
            "flip_skip", taskId: checked((int)task3), orderId: checked((int)order3), batchId: batch3, reason: "E2E 跳过第二趟");
        AssertControlOk(skipCmd);
        var skipCmdId = CommandId(skipCmd, host.Config);
        var s3b = await runner.RunOnceAsync();
        Assert.Equal(1, s3b.Skipped);
        Assert.Equal(0, s3b.Printed);
        Assert.Equal(0, s3b.Failed);
        var skipOutcome = Assert.Single(s3b.Outcomes);
        Assert.Equal("skip", skipOutcome.Action);
        Assert.Equal(batch3, skipOutcome.BatchId);
        Assert.False(runner.AwaitingFlip);
        var record3 = ledger.GetBatch(batch3)!;
        Assert.Equal(StationBatchStages.Aborted, record3.Stage);
        Assert.Contains("[REMEDY_SKIP]", record3.Note);
        Assert.Equal(0L, await host.ScalarAsync<long>(
            "SELECT COUNT(*) FROM station_events WHERE station_id=$s AND kind='print_fail'",
            ("$s", host.StationId)));
        Assert.Equal("printing", await host.ScalarAsync<string>(
            "SELECT status FROM order_files WHERE id=$t", ("$t", task3)));
        Assert.Equal("remedy_pending", await host.ScalarAsync<string>(
            "SELECT stage FROM order_files WHERE id=$t", ("$t", task3)));
        Assert.Equal("acked", await host.ScalarAsync<string>(
            "SELECT status FROM station_commands WHERE cmd_id=$c", ("$c", skipCmdId)));
        Assert.Contains("已跳过第 2 趟", await host.ScalarAsync<string>(
            "SELECT ack_message FROM station_commands WHERE cmd_id=$c", ("$c", skipCmdId)));
        var stateAfterSkip = await control.FetchCloudStateAsync();
        Assert.True(stateAfterSkip.Success, stateAfterSkip.Error);
        Assert.Null(stateAfterSkip.AwaitingFlip);
        Assert.Equal("printing", await host.ScalarAsync<string>(
            "SELECT status FROM orders WHERE id=$o", ("$o", order3)));

        var remedyPath = Path.Combine(host.Config.DataDirPath, "remedy_pending.json");
        Assert.True(File.Exists(remedyPath), $"缺少补救台账：{remedyPath}");
        var remedyItems = JsonNode.Parse(File.ReadAllText(remedyPath, Encoding.UTF8))!.AsArray();
        var remedyItem = Assert.Single(remedyItems)!.AsObject();
        Assert.Equal(batch3, remedyItem["batch_id"]?.ToString());
        Assert.Equal(task3.ToString(), remedyItem["task_id"]?.ToString());
        Assert.Equal(order3.ToString(), remedyItem["order_id"]?.ToString());
        Assert.Equal("TEST-e2e-three.pdf", remedyItem["file_name"]?.ToString());
        Assert.Equal(2, E2EValues.Long(remedyItem["sheets"]));
        Assert.Contains("跳过", remedyItem["reason"]?.ToString());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", remedyItem["created_at"]?.ToString());

        // 7) 暂停 / 恢复控制面。
        AssertControlOk(await control.PauseStationAsync("E2E 换纸", "soft"));
        var pausedState = await control.FetchCloudStateAsync();
        Assert.True(pausedState.Success, pausedState.Error);
        Assert.True(pausedState.Paused);
        Assert.Equal("E2E 换纸", pausedState.PauseReason);
        Assert.False(pausedState.TakeOrders);
        Assert.Equal(1L, await host.ScalarAsync<long>(
            "SELECT paused FROM stations WHERE id=$s", ("$s", host.StationId)));

        AssertControlOk(await control.ResumeStationAsync());
        var resumedState = await control.FetchCloudStateAsync();
        Assert.True(resumedState.Success, resumedState.Error);
        Assert.False(resumedState.Paused);
        Assert.Equal("", resumedState.PauseReason);
        Assert.True(resumedState.TakeOrders);
        Assert.True(resumedState.Claiming == true);
        Assert.Equal(0L, await host.ScalarAsync<long>(
            "SELECT paused FROM stations WHERE id=$s", ("$s", host.StationId)));

        var bad = await control.SendStationCommandAsync("bogus");
        Assert.False(bad.Ok);
        Assert.Equal("INVALID_COMMAND", bad.Code);
        _ = number3;
    }

    [Fact]
    public async Task Cli_once_against_real_backend_prints_reports_and_releases_lock()
    {
        await using var host = await M5E2EHost.StartAsync("cli");
        AssertControlOk(await host.Control.RegisterStationAsync(
            name: "TEST E2E CLI Station",
            location: "TEST-CLI-LOC",
            duplex: "manual",
            autoStart: false,
            maxQueue: 20,
            syncOwnerBinding: false));
        AssertControlOk(await host.Control.SetClaimingAsync(true));

        var (order4, task4, _) = await host.SubmitOrderAsync("TEST-e2e-four.pdf", 1, "off", "grayscale");
        AssertControlOk(await host.Control.SendStationCommandAsync("start_print", orderId: checked((int)order4), reason: "E2E CLI 起打"));

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await StationCli.RunAsync(
            new[] { "--config", host.ConfigPath, "--dry-run", "--once" },
            stdout, stderr, CancellationToken.None);
        Assert.True(code == 0, $"CLI 退出码 {code}; stderr={stderr}; stdout={stdout}");
        var output = stdout.ToString().Trim();
        Assert.StartsWith("{", output);
        var summary = JsonNode.Parse(output)!.AsObject();
        Assert.Equal(1L, E2EValues.Long(summary["polled"]));
        Assert.Equal(1L, E2EValues.Long(summary["printed"]));
        Assert.Equal(0L, E2EValues.Long(summary["skipped"]));
        Assert.Equal(0L, E2EValues.Long(summary["failed"]));
        Assert.True(E2EValues.Long(summary["reports_sent"]) >= 1, summary.ToJsonString());
        Assert.Equal(0L, E2EValues.Long(summary["reports_pending"]));
        Assert.Equal("", summary["pull_error"]?.ToString());
        var outcomes = summary["outcomes"]!.AsArray();
        var firstOutcome = Assert.Single(outcomes)!.AsObject();
        Assert.Equal("printed", firstOutcome["action"]?.ToString());
        Assert.Equal(await host.ScalarAsync<string>(
            "SELECT batch_id FROM order_files WHERE id=$t", ("$t", task4)), firstOutcome["batch_id"]?.ToString());
        Assert.Equal("sent", await host.ScalarAsync<string>(
            "SELECT status FROM order_files WHERE id=$t", ("$t", task4)));
        Assert.Equal("printed", await host.ScalarAsync<string>(
            "SELECT stage FROM order_files WHERE id=$t", ("$t", task4)));

        Assert.Equal(1L, await E2EValues.LedgerScalarAsync<long>(
            host.Config.LedgerPath, "SELECT COUNT(*) FROM batches WHERE stage='done'"));
        Assert.True(File.Exists(host.Config.LedgerPath));
        var lockPath = Path.Combine(host.Config.DataDirPath, "station.lock");
        Assert.True(File.Exists(lockPath));
        using (var probe = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(probe.CanWrite);
        }
        var logPath = Path.Combine(host.Config.LogsDir, "station.log");
        Assert.True(File.Exists(logPath), $"缺少日志：{logPath}");
        var logText = File.ReadAllText(logPath, Encoding.UTF8);
        Assert.Contains("INFO", logText);
        Assert.Matches(@"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}", logText);

        // 再跑一轮：无新订单，不重复出纸/回报，仍退出 0。
        var stdout2 = new StringWriter();
        var stderr2 = new StringWriter();
        var code2 = await StationCli.RunAsync(
            new[] { "--config", host.ConfigPath, "--dry-run", "--once" },
            stdout2, stderr2, CancellationToken.None);
        Assert.True(code2 == 0, $"第二次 CLI 退出码 {code2}; stderr={stderr2}");
        var summary2 = JsonNode.Parse(stdout2.ToString().Trim())!.AsObject();
        Assert.Equal(0L, E2EValues.Long(summary2["polled"]));
        Assert.Equal(0L, E2EValues.Long(summary2["printed"]));
        Assert.Equal(1L, await E2EValues.LedgerScalarAsync<long>(
            host.Config.LedgerPath, "SELECT COUNT(*) FROM batches"));
        Assert.Equal(1L, await E2EValues.LedgerScalarAsync<long>(
            host.Config.LedgerPath, "SELECT COUNT(*) FROM outbox WHERE sent_at > 0"));

        var state = await host.Control.FetchCloudStateAsync();
        Assert.True(state.Success, state.Error);
        Assert.Null(state.AwaitingFlip);
        Assert.Empty(state.PendingCommands);
        Assert.Equal("sent", await host.ScalarAsync<string>(
            "SELECT status FROM order_files WHERE id=$t", ("$t", task4)));
    }
}
