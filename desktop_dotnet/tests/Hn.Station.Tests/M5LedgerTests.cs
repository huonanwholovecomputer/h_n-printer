using System.Globalization;
using System.Text.Json.Nodes;
using Hn.Station;
using Microsoft.Data.Sqlite;

namespace Hn.Station.Tests;

public class M5LedgerTests
{
    private const string StationId = "STATION-T3-TEST";

    private static string LedgerPath(TempDir temp) =>
        Path.Combine(temp.Path, "data", "station_ledger.sqlite3");

    private static StationMessage SuccessMessage(
        string batchId,
        string? eventId = null,
        int taskId = 501,
        string stationId = StationId,
        int sheets = 3)
    {
        var data = new JsonObject
        {
            ["task_id"] = taskId,
            ["batch_id"] = batchId,
            ["sheets"] = sheets,
            ["dry_run"] = true,
        };
        return ProtocolMessages.BuildPush(
            StationEvents.PrintSuccess, data, batchId, stationId, messageId: eventId ?? "");
    }

    private static StationMessage FailMessage(
        string batchId,
        string? eventId = null,
        string stationId = StationId)
    {
        var data = new JsonObject
        {
            ["task_id"] = 501,
            ["batch_id"] = batchId,
            ["error"] = "test failure",
        };
        return ProtocolMessages.BuildPush(
            StationEvents.PrintFail, data, batchId, stationId, messageId: eventId ?? "");
    }

    private static StationMessage StateMessage(string? eventId = null, string stationId = StationId) =>
        ProtocolMessages.BuildPush(
            StationEvents.StationState,
            new JsonObject { ["paused"] = false },
            stationId: stationId,
            messageId: eventId ?? "");

    private static List<string> ColumnNames(SqliteConnection connection, string table)
    {
        var names = new List<string>();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table})";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            names.Add(reader.GetString(1));
        }
        return names;
    }

    private static string Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "";
    }

    [Fact]
    public void Schema_Pragmas_TablesAndIndexes()
    {
        using var temp = new TempDir();
        var path = LedgerPath(temp);
        using var ledger = new StationLedger(path, StationId);
        Assert.Equal(path, ledger.Path);
        Assert.Equal(StationId, ledger.StationId);
        Assert.True(File.Exists(path));

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        };
        using var check = new SqliteConnection(builder.ConnectionString);
        check.Open();
        Assert.Equal("wal", Scalar(check, "PRAGMA journal_mode").ToLowerInvariant());
        Assert.Equal("1", Scalar(check, "PRAGMA user_version"));

        var tables = new List<string>();
        using (var cmd = check.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) tables.Add(reader.GetString(0));
        }
        Assert.Equal(new[] { "batches", "outbox" }, tables);

        var indexes = new List<string>();
        using (var cmd = check.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) indexes.Add(reader.GetString(0));
        }
        Assert.Equal(new[] { "idx_batches_stage", "idx_outbox_batch", "idx_outbox_pending" }, indexes);

        Assert.Equal(
            new[]
            {
                "batch_id", "station_id", "order_id", "task_ids", "stage", "expected_sheets",
                "counted_sheets", "page_count", "dryrun_path", "created_at", "updated_at", "note",
            },
            ColumnNames(check, "batches"));
        Assert.Equal(
            new[]
            {
                "seq", "event_id", "batch_id", "event_type", "payload", "created_at", "attempts",
                "next_attempt_at", "sent_at", "last_error",
            },
            ColumnNames(check, "outbox"));
        Assert.Equal("batch_id", Scalar(check, "SELECT name FROM pragma_table_info('batches') WHERE pk = 1"));
        Assert.Equal("seq", Scalar(check, "SELECT name FROM pragma_table_info('outbox') WHERE pk = 1"));
        Assert.Equal("1", Scalar(check, "SELECT COUNT(*) FROM pragma_index_list('outbox') WHERE \"unique\" = 1"));

        // 非法 station id 构造即拒绝
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => new StationLedger(Path.Combine(temp.Path, "x.sqlite3"), "bad id")).Code);
        Assert.Throws<ArgumentException>(() => new StationLedger("   "));
    }

    [Fact]
    public void BeginBatch_Idempotent_Conflicts_Aborted()
    {
        using var temp = new TempDir();
        using var ledger = new StationLedger(LedgerPath(temp), StationId);
        var batch = StationIds.NewBatchId();

        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => ledger.BeginBatch("nope")).Code);

        var (record, created) = ledger.BeginBatch(
            batch, orderId: "ORD-1", taskIds: new[] { "501" }, expectedSheets: 3, pageCount: 3);
        Assert.True(created);
        Assert.Equal(batch, record.BatchId);
        Assert.Equal(StationId, record.StationId);
        Assert.Equal("ORD-1", record.OrderId);
        Assert.Equal(new[] { "501" }, record.TaskIds);
        Assert.Equal(StationBatchStages.Planned, record.Stage);
        Assert.Equal(3, record.ExpectedSheets);
        Assert.Equal(0, record.CountedSheets);
        Assert.Equal(3, record.PageCount);
        Assert.Equal("", record.DryrunPath);
        Assert.Equal("", record.Note);
        Assert.True(record.CreatedAt > 1_700_000_000);
        Assert.Equal(record.CreatedAt, record.UpdatedAt);
        Assert.False(record.Terminal);
        Assert.False(record.InFlight);
        Assert.True(record.CreatedAt <= record.UpdatedAt);

        // 重复登记幂等：不重置状态/期望值
        ledger.SetStage(batch, StationBatchStages.PrintingPass1, note: "pass1");
        var (again, createdAgain) = ledger.BeginBatch(
            batch, orderId: "ORD-1", taskIds: new[] { "501" }, expectedSheets: 99, pageCount: 99, note: "ignored");
        Assert.False(createdAgain);
        Assert.Equal(StationBatchStages.PrintingPass1, again.Stage);
        Assert.Equal(3, again.ExpectedSheets);
        Assert.Equal(3, again.PageCount); // INSERT OR IGNORE 不覆盖
        Assert.Equal("pass1", again.Note);

        // 同一 batch 不同订单/不同任务列表 → 冲突
        Assert.Throws<LedgerException>(() => ledger.BeginBatch(batch, orderId: "ORD-2", taskIds: new[] { "501" }));
        Assert.Throws<LedgerException>(() => ledger.BeginBatch(batch, orderId: "ORD-1", taskIds: new[] { "999" }));
        // 空参数不触发冲突校验
        var (stillSame, stillCreated) = ledger.BeginBatch(batch);
        Assert.False(stillCreated);
        Assert.Equal("ORD-1", stillSame.OrderId);

        var other = StationIds.NewBatchId();
        var (clamped, otherCreated) = ledger.BeginBatch(other, orderId: "ORD-X", expectedSheets: -5, pageCount: -2);
        Assert.True(otherCreated);
        Assert.Equal(0, clamped.ExpectedSheets);
        Assert.Equal(0, clamped.PageCount);

        // aborted 批次重复登记直接返回原记录（即使订单不一致）
        var aborted = StationIds.NewBatchId();
        ledger.BeginBatch(aborted, orderId: "ORD-A", taskIds: new[] { "a" });
        ledger.MarkAborted(aborted, "stop");
        var (abortedAgain, abortedCreated) = ledger.BeginBatch(
            aborted, orderId: "ORD-B", taskIds: new[] { "b" }, expectedSheets: 7);
        Assert.False(abortedCreated);
        Assert.Equal(StationBatchStages.Aborted, abortedAgain.Stage);
        Assert.Equal("ORD-A", abortedAgain.OrderId);
        Assert.Equal(new[] { "a" }, abortedAgain.TaskIds);
    }

    [Fact]
    public void SetStage_SetPlan_MarkAborted_Guards()
    {
        using var temp = new TempDir();
        using var ledger = new StationLedger(LedgerPath(temp), StationId);
        var batch = StationIds.NewBatchId();
        ledger.BeginBatch(batch, expectedSheets: 2, pageCount: 2, note: "init");

        Assert.Throws<LedgerException>(() => ledger.SetStage(batch, "bogus"));
        Assert.Throws<LedgerException>(() => ledger.SetStage(StationIds.NewBatchId(), StationBatchStages.PrintingPass1));
        var missingPlan = StationIds.NewBatchId();
        ledger.BeginBatch(missingPlan);
        Assert.Throws<LedgerException>(() => ledger.SetPlan(missingPlan, 0, 1));
        Assert.Throws<LedgerException>(() => ledger.SetPlan(missingPlan, 1, 0));
        Assert.Throws<LedgerException>(() => ledger.SetPlan(missingPlan, -1, -1));
        Assert.Throws<LedgerException>(() => ledger.SetPlan(StationIds.NewBatchId(), 1, 1));

        var pass1 = ledger.SetStage(batch, StationBatchStages.PrintingPass1);
        Assert.Equal(StationBatchStages.PrintingPass1, pass1.Stage);
        Assert.True(pass1.InFlight);
        Assert.False(pass1.Terminal);
        Assert.Equal("init", pass1.Note);

        // 同 stage 幂等（不改 note/updated_at）
        var same = ledger.SetStage(batch, StationBatchStages.PrintingPass1, note: "should-not-change");
        Assert.Equal("init", same.Note);
        Assert.Equal(pass1.UpdatedAt, same.UpdatedAt);

        var awaiting = ledger.SetStage(batch, StationBatchStages.AwaitingFlip, note: "flip pending");
        Assert.Equal("flip pending", awaiting.Note);
        Assert.True(awaiting.InFlight);
        var pass2 = ledger.SetStage(batch, StationBatchStages.PrintingPass2);
        Assert.Equal("flip pending", pass2.Note); // note null 保持
        Assert.Equal(StationBatchStages.PrintingPass2, pass2.Stage);

        var planned = ledger.SetPlan(batch, expectedSheets: 5, pageCount: 9, note: "planned");
        Assert.Equal(5, planned.ExpectedSheets);
        Assert.Equal(9, planned.PageCount);
        Assert.Equal("planned", planned.Note);
        var plannedKeep = ledger.SetPlan(batch, 6, 10);
        Assert.Equal("planned", plannedKeep.Note);
        Assert.Equal(6, plannedKeep.ExpectedSheets);
        Assert.Equal(10, plannedKeep.PageCount);

        var longReason = new string('x', 600);
        var aborted = ledger.MarkAborted(batch, longReason);
        Assert.Equal(StationBatchStages.Aborted, aborted.Stage);
        Assert.Equal(500, aborted.Note.Length);
        Assert.True(aborted.Terminal);
        Assert.False(aborted.InFlight);
        Assert.False(ledger.IsPrinted(batch));
        Assert.False(ledger.IsPrinted(StationIds.NewBatchId()));

        Assert.Throws<LedgerException>(() => ledger.SetStage(batch, StationBatchStages.PrintingPass1));
        Assert.Throws<LedgerException>(() => ledger.SetStage(batch, StationBatchStages.Done));
        Assert.Throws<LedgerException>(() => ledger.SetPlan(batch, 1, 1));

        var abortedAgain = ledger.MarkAborted(batch, "second");
        Assert.Equal(aborted.Note, abortedAgain.Note);
        Assert.Equal(StationBatchStages.Aborted, abortedAgain.Stage);
        Assert.Throws<LedgerException>(() => ledger.MarkAborted(StationIds.NewBatchId(), "missing"));
    }

    [Fact]
    public void FinishSuccess_Validates_AndCommitsAtomically()
    {
        using var temp = new TempDir();
        using var ledger = new StationLedger(LedgerPath(temp), StationId);
        var batch = StationIds.NewBatchId();
        ledger.BeginBatch(batch, orderId: "ORD-1", taskIds: new[] { "501" }, expectedSheets: 3, pageCount: 3);

        var wrongType = FailMessage(batch);
        Assert.Throws<LedgerException>(() => ledger.FinishSuccess(batch, "p.pdf", 3, 3, wrongType));
        var wrongBatch = SuccessMessage(StationIds.NewBatchId());
        Assert.Throws<LedgerException>(() => ledger.FinishSuccess(batch, "p.pdf", 3, 3, wrongBatch));
        var noStation = SuccessMessage(batch, stationId: "");
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => ledger.FinishSuccess(batch, "p.pdf", 3, 3, noStation)).Code);
        var missingBatch = StationIds.NewBatchId();
        var missingMsg = SuccessMessage(missingBatch);
        Assert.Throws<LedgerException>(() => ledger.FinishSuccess(missingBatch, "p.pdf", 3, 3, missingMsg));
        Assert.Equal(StationBatchStages.Planned, ledger.GetBatch(batch)!.Stage);

        var success = SuccessMessage(batch, eventId: "evt-success-fixed");
        var dryrun = Path.Combine(temp.Path, "dryrun", batch + ".pdf");
        var done = ledger.FinishSuccess(batch, dryrun, pageCount: 3, sheets: 4, message: success, note: "printed");
        Assert.Equal(StationBatchStages.Done, done.Stage);
        Assert.True(done.Terminal);
        Assert.False(done.InFlight);
        Assert.Equal(4, done.CountedSheets);
        Assert.Equal(3, done.PageCount);
        Assert.Equal(dryrun, done.DryrunPath);
        Assert.Equal("printed", done.Note);
        Assert.True(ledger.IsPrinted(batch));
        Assert.Equal("pending", ledger.PrintSuccessState(batch));
        Assert.True(ledger.HasPrintSuccess(batch));
        Assert.Equal(1, ledger.OutboxPendingCount());
        Assert.Equal(0, ledger.OutboxSentCount());

        var entry = ledger.GetOutbox("evt-success-fixed");
        Assert.NotNull(entry);
        Assert.Equal(success.MessageId, entry!.EventId);
        Assert.Equal(batch, entry.BatchId);
        Assert.Equal(StationEvents.PrintSuccess, entry.EventType);
        Assert.Equal(0, entry.Attempts);
        Assert.Equal(0, entry.NextAttemptAt);
        Assert.Equal(0, entry.SentAt);
        Assert.Equal("", entry.LastError);
        var decoded = StationProtocolCodec.DecodeMessage(entry.Payload);
        Assert.Equal(StationEvents.PrintSuccess, decoded.Type);
        Assert.Equal(batch, decoded.BatchId);
        Assert.Equal(3, decoded.Data["sheets"]!.GetValue<int>());
        Assert.True(decoded.Data["dry_run"]!.GetValue<bool>());

        // 重复 finish_success（同事件同 payload）不增 outbox、不报错
        var again = ledger.FinishSuccess(batch, dryrun, 3, 4, success, note: "printed2");
        Assert.Equal("printed2", again.Note);
        Assert.Equal(1, ledger.OutboxPendingCount());
        Assert.Equal("pending", ledger.PrintSuccessState(batch));

        // done 之后不能再 aborted / mark_aborted
        Assert.Throws<LedgerException>(() => ledger.FinishAborted(batch, "oops"));
        Assert.Throws<LedgerException>(() => ledger.MarkAborted(batch, "oops"));

        // aborted 批次不能写成功
        var abortedBatch = StationIds.NewBatchId();
        ledger.BeginBatch(abortedBatch, orderId: "ORD-2", taskIds: new[] { "2" });
        ledger.MarkAborted(abortedBatch, "stop");
        var abortedMsg = SuccessMessage(abortedBatch);
        Assert.Throws<LedgerException>(() =>
            ledger.FinishSuccess(abortedBatch, "x.pdf", 1, 1, abortedMsg));

        // 同事务回滚：outbox event_id 冲突（payload 不同）时，批次更新必须回滚
        var rollbackBatch = StationIds.NewBatchId();
        ledger.BeginBatch(rollbackBatch, orderId: "ORD-3", taskIds: new[] { "3" }, expectedSheets: 2, pageCount: 2);
        var preexisting = ProtocolMessages.BuildPush(
            StationEvents.PrintSuccess,
            new JsonObject { ["task_id"] = 3, ["batch_id"] = rollbackBatch, ["sheets"] = 999 },
            rollbackBatch, StationId, messageId: "evt-conflict");
        Assert.True(ledger.EnqueueOutbox(preexisting));
        var conflicting = ProtocolMessages.BuildPush(
            StationEvents.PrintSuccess,
            new JsonObject { ["task_id"] = 3, ["batch_id"] = rollbackBatch, ["sheets"] = 1 },
            rollbackBatch, StationId, messageId: "evt-conflict");
        var rollbackEx = Assert.Throws<LedgerException>(() =>
            ledger.FinishSuccess(rollbackBatch, "never.pdf", 2, 2, conflicting));
        Assert.Contains("event_id", rollbackEx.Message);
        var afterRollback = ledger.GetBatch(rollbackBatch)!;
        Assert.Equal(StationBatchStages.Planned, afterRollback.Stage);
        Assert.Equal(0, afterRollback.CountedSheets);
        Assert.Equal("", afterRollback.DryrunPath);
        Assert.Equal(2, afterRollback.PageCount);
        Assert.Equal(2, ledger.OutboxPendingCount()); // 原 preexisting 仍在（加上 batch 的成功事件）
        var original = ledger.GetOutbox("evt-conflict")!;
        Assert.Equal(999, StationProtocolCodec.DecodeMessage(original.Payload).Data["sheets"]!.GetValue<int>());

        // 不存在的 batch 写 aborted 消息也报错且不落 outbox
        var missingFail = FailMessage(StationIds.NewBatchId());
        Assert.Throws<LedgerException>(() =>
            ledger.FinishAborted(StationIds.NewBatchId(), "none", missingFail));
    }

    [Fact]
    public void FinishAborted_WithAndWithoutMessage_AndUnfinishedList()
    {
        using var temp = new TempDir();
        using var ledger = new StationLedger(LedgerPath(temp), StationId);

        var withMessage = StationIds.NewBatchId();
        ledger.BeginBatch(withMessage, orderId: "ORD-1", taskIds: new[] { "1" });
        var wrongType = SuccessMessage(withMessage);
        Assert.Throws<LedgerException>(() => ledger.FinishAborted(withMessage, "r", wrongType));
        var wrongBatchMsg = FailMessage(StationIds.NewBatchId());
        Assert.Throws<LedgerException>(() => ledger.FinishAborted(withMessage, "r", wrongBatchMsg));
        var failMsg = FailMessage(withMessage, eventId: "evt-fail");
        var aborted = ledger.FinishAborted(withMessage, "打印机故障", failMsg);
        Assert.Equal(StationBatchStages.Aborted, aborted.Stage);
        Assert.Equal("打印机故障", aborted.Note);
        Assert.Equal("missing", ledger.PrintSuccessState(withMessage));
        Assert.False(ledger.HasPrintSuccess(withMessage));
        var failEntry = ledger.GetOutbox("evt-fail");
        Assert.NotNull(failEntry);
        Assert.Equal(StationEvents.PrintFail, failEntry!.EventType);
        Assert.Equal(withMessage, failEntry.BatchId);
        Assert.Equal(1, ledger.OutboxPendingCount());

        // 再次 aborted（无消息）幂等
        var again = ledger.FinishAborted(withMessage, "ignored");
        Assert.Equal(StationBatchStages.Aborted, again.Stage);

        var noMessage = StationIds.NewBatchId();
        ledger.BeginBatch(noMessage, orderId: "ORD-2");
        var plainAborted = ledger.FinishAborted(noMessage, "plain reason");
        Assert.Equal(StationBatchStages.Aborted, plainAborted.Stage);
        Assert.Equal("plain reason", plainAborted.Note);

        var customNote = StationIds.NewBatchId();
        ledger.BeginBatch(customNote, orderId: "ORD-3");
        var noted = ledger.FinishAborted(customNote, "reason", note: new string('n', 600));
        Assert.Equal(500, noted.Note.Length);

        // 不存在的 batch
        Assert.Throws<LedgerException>(() =>
            ledger.FinishAborted(StationIds.NewBatchId(), "missing"));

        // UnfinishedBatches：排除 done/aborted，按 created_at 升序
        var unfinishedA = StationIds.NewBatchId();
        var doneBatch = StationIds.NewBatchId();
        var unfinishedB = StationIds.NewBatchId();
        ledger.BeginBatch(unfinishedA, orderId: "U-A");
        Thread.Sleep(5);
        ledger.BeginBatch(doneBatch, orderId: "DONE", taskIds: new[] { "d" });
        Thread.Sleep(5);
        ledger.BeginBatch(unfinishedB, orderId: "U-B");
        var doneMsg = SuccessMessage(doneBatch);
        ledger.FinishSuccess(doneBatch, "done.pdf", 1, 1, doneMsg);
        var unfinished = ledger.UnfinishedBatches();
        Assert.Equal(new[] { unfinishedA, unfinishedB }, unfinished.Select(r => r.BatchId).ToArray());
        Assert.All(unfinished, r => Assert.False(r.Terminal));
        Assert.True(unfinished[0].CreatedAt < unfinished[1].CreatedAt);
    }

    [Fact]
    public void Outbox_Fifo_Attempts_Sent_CountersAndStates()
    {
        using var temp = new TempDir();
        using var ledger = new StationLedger(LedgerPath(temp), StationId);
        var batch1 = StationIds.NewBatchId();
        var batch2 = StationIds.NewBatchId();
        var batch3 = StationIds.NewBatchId();

        var m1 = SuccessMessage(batch1, eventId: "evt-1", taskId: 1);
        var m2 = SuccessMessage(batch2, eventId: "evt-2", taskId: 2);
        var m3 = StateMessage(eventId: "evt-3");

        Assert.True(ledger.EnqueueOutbox(m1));
        Assert.True(ledger.EnqueueOutbox(m2));
        Assert.True(ledger.EnqueueOutbox(m3, nextAttemptAt: 12345.0));
        Assert.Equal(3, ledger.OutboxPendingCount());
        Assert.Equal(0, ledger.OutboxSentCount());

        // 同 event_id 同 payload 幂等；不同 payload 冲突
        Assert.False(ledger.EnqueueOutbox(SuccessMessage(batch1, eventId: "evt-1", taskId: 1)));
        Assert.Equal(3, ledger.OutboxPendingCount());
        var conflicting = StateMessage(eventId: "evt-1");
        var conflict = Assert.Throws<LedgerException>(() => ledger.EnqueueOutbox(conflicting));
        Assert.Contains("event_id", conflict.Message);
        Assert.Single(ledger.PendingOutbox().Where(e => e.EventId == "evt-1"));
        Assert.Equal(StationEvents.PrintSuccess, ledger.GetOutbox("evt-1")!.EventType);

        // outbox 消息校验
        var noStation = SuccessMessage(batch1, stationId: "");
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => ledger.EnqueueOutbox(noStation)).Code);
        var noBatch = ProtocolMessages.BuildPush(
            StationEvents.PrintSuccess, new JsonObject { ["task_id"] = 1 }, stationId: StationId);
        Assert.Equal(StationProtocolCodes.BadMessage,
            Assert.Throws<ProtocolException>(() => ledger.EnqueueOutbox(noBatch)).Code);
        var missingBatchMsg = SuccessMessage(StationIds.NewBatchId());
        Assert.True(ledger.EnqueueOutbox(missingBatchMsg));

        var pending = ledger.PendingOutbox();
        Assert.Equal(new[] { "evt-1", "evt-2", "evt-3", missingBatchMsg.MessageId },
            pending.Select(e => e.EventId).ToArray());
        Assert.Single(ledger.PendingOutbox(limit: 1));
        Assert.Single(ledger.PendingOutbox(limit: 0));
        Assert.Equal(12345.0, ledger.GetOutbox("evt-3")!.NextAttemptAt);
        Assert.Equal(2, ledger.PendingOutbox(limit: 2).Count);

        // 重试标记（含长错误截断）
        ledger.MarkOutboxAttempt("evt-1", new string('e', 600), 100.0);
        var attempted = ledger.GetOutbox("evt-1")!;
        Assert.Equal(1, attempted.Attempts);
        Assert.Equal(500, attempted.LastError.Length);
        Assert.Equal(100.0, attempted.NextAttemptAt);
        Assert.Equal(0, attempted.SentAt);
        Assert.Equal(pending.Count, ledger.PendingOutbox().Count); // 未到时间也仍列出
        ledger.MarkOutboxAttempt("evt-1", "err2", 200.0);
        Assert.Equal(2, ledger.GetOutbox("evt-1")!.Attempts);
        Assert.Equal("err2", ledger.GetOutbox("evt-1")!.LastError);

        // print_success_state: pending / sent / missing
        Assert.Equal("pending", ledger.PrintSuccessState(batch1));
        Assert.Equal("pending", ledger.PrintSuccessState(batch2));
        Assert.Equal("missing", ledger.PrintSuccessState(batch3));
        Assert.True(ledger.HasPrintSuccess(batch1));
        Assert.False(ledger.HasPrintSuccess(batch3));

        ledger.MarkOutboxSent("evt-1");
        var sent = ledger.GetOutbox("evt-1")!;
        Assert.True(sent.SentAt > 1_700_000_000);
        Assert.Equal("", sent.LastError);
        Assert.Equal(1, ledger.OutboxSentCount());
        Assert.Equal(3, ledger.OutboxPendingCount());
        Assert.DoesNotContain(ledger.PendingOutbox(), e => e.EventId == "evt-1");
        Assert.Equal("sent", ledger.PrintSuccessState(batch1));
        Assert.Equal("pending", ledger.PrintSuccessState(batch2));

        // 已发送后再标记无效
        var sentAt = sent.SentAt;
        ledger.MarkOutboxSent("evt-1");
        ledger.MarkOutboxAttempt("evt-1", "late", 999.0);
        var sentAgain = ledger.GetOutbox("evt-1")!;
        Assert.Equal(sentAt, sentAgain.SentAt);
        Assert.Equal(2, sentAgain.Attempts);
        Assert.Equal("", sentAgain.LastError); // WHERE sent_at = 0 阻止已发送条目被改写
    }

    [Fact]
    public void Reopen_Persists_AndCloseGuards()
    {
        using var temp = new TempDir();
        var path = LedgerPath(temp);
        var batch1 = StationIds.NewBatchId();
        var batch2 = StationIds.NewBatchId();
        var batch3 = StationIds.NewBatchId();
        var successId = "evt-persist-success";
        var failId = "evt-persist-fail";
        var stateId = "evt-persist-state";

        var ledger = new StationLedger(path, StationId);
        try
        {
            ledger.BeginBatch(batch1, orderId: "ORD-1", taskIds: new[] { "1" }, expectedSheets: 3, pageCount: 3);
            var success = SuccessMessage(batch1, eventId: successId);
            ledger.FinishSuccess(batch1, Path.Combine(temp.Path, "dryrun", batch1 + ".pdf"), 3, 3, success, note: "ok");
            ledger.MarkOutboxSent(successId);

            ledger.BeginBatch(batch2, orderId: "ORD-2", taskIds: new[] { "2" });
            var fail = FailMessage(batch2, eventId: failId);
            ledger.FinishAborted(batch2, "printer jam", fail);

            ledger.BeginBatch(batch3, orderId: "ORD-3", taskIds: new[] { "3" }, expectedSheets: 5, pageCount: 5);
            ledger.SetStage(batch3, StationBatchStages.PrintingPass1);
            var state = StateMessage(eventId: stateId);
            Assert.True(ledger.EnqueueOutbox(state, nextAttemptAt: 77.0));
            ledger.MarkOutboxAttempt(stateId, "first failure", 88.0);
        }
        finally
        {
            ledger.Close();
        }

        var reopened = new StationLedger(path, StationId);
        try
        {
            Assert.True(reopened.IsPrinted(batch1));
            var record1 = reopened.GetBatch(batch1)!;
            Assert.Equal(StationBatchStages.Done, record1.Stage);
            Assert.Equal(3, record1.CountedSheets);
            Assert.Equal(3, record1.PageCount);
            Assert.Equal("ok", record1.Note);
            Assert.Equal(Path.Combine(temp.Path, "dryrun", batch1 + ".pdf"), record1.DryrunPath);
            Assert.Equal("sent", reopened.PrintSuccessState(batch1));
            Assert.True(reopened.HasPrintSuccess(batch1));
            Assert.Equal(1, reopened.OutboxSentCount());

            var record2 = reopened.GetBatch(batch2)!;
            Assert.Equal(StationBatchStages.Aborted, record2.Stage);
            Assert.Equal("printer jam", record2.Note);
            Assert.Equal("missing", reopened.PrintSuccessState(batch2));
            var failEntry = reopened.GetOutbox(failId)!;
            Assert.Equal(StationEvents.PrintFail, failEntry.EventType);
            Assert.Equal(0, failEntry.SentAt);

            var record3 = reopened.GetBatch(batch3)!;
            Assert.Equal(StationBatchStages.PrintingPass1, record3.Stage);
            Assert.Equal(new[] { "3" }, record3.TaskIds);
            Assert.Equal(5, record3.ExpectedSheets);
            Assert.Equal(2, reopened.OutboxPendingCount());
            var stateEntry = reopened.GetOutbox(stateId)!;
            Assert.Equal(1, stateEntry.Attempts);
            Assert.Equal("first failure", stateEntry.LastError);
            Assert.Equal(88.0, stateEntry.NextAttemptAt);

            var unfinished = reopened.UnfinishedBatches();
            Assert.Equal(new[] { batch3 }, unfinished.Select(r => r.BatchId).ToArray());
        }
        finally
        {
            reopened.Close();
        }

        // Close / Dispose 幂等，关闭后操作抛 LedgerException
        reopened.Close();
        reopened.Dispose();
        Assert.Throws<LedgerException>(() => reopened.GetBatch(batch1));
        Assert.Throws<LedgerException>(() => reopened.BeginBatch(StationIds.NewBatchId()));
        Assert.Throws<LedgerException>(() => reopened.PendingOutbox());
        Assert.Throws<LedgerException>(() => reopened.MarkOutboxSent("x"));
        Assert.Throws<LedgerException>(() => reopened.OutboxPendingCount());
    }
}
