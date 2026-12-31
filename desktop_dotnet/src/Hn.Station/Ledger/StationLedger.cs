using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using IOPath = System.IO.Path;

namespace Hn.Station;

/// <summary>账本一致性错误（不是网络错误，调用方应停机或人工介入）。</summary>
public class LedgerException : Exception
{
    public LedgerException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>
/// 兼容别名：账本一致性错误统一按 <see cref="LedgerException"/> 捕获。
/// </summary>
public sealed class StationLedgerException : LedgerException
{
    public StationLedgerException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

public sealed record BatchRecord(
    string BatchId,
    string StationId,
    string OrderId,
    IReadOnlyList<string> TaskIds,
    string Stage,
    int ExpectedSheets,
    int CountedSheets,
    int PageCount,
    string DryrunPath,
    double CreatedAt,
    double UpdatedAt,
    string Note = "")
{
    public bool Terminal => StationBatchStages.Terminal.Contains(Stage);

    public bool InFlight => StationBatchStages.InFlight.Contains(Stage);
}

public sealed record OutboxEntry(
    long Seq,
    string EventId,
    string BatchId,
    string EventType,
    string Payload,
    double CreatedAt,
    int Attempts,
    double NextAttemptAt,
    string LastError = "",
    double SentAt = 0);

/// <summary>
/// 本地账本（SQLite，WAL + synchronous=FULL + busy_timeout=30000 + foreign_keys=ON）。
/// 单连接 + 进程内锁保证线程安全；写操作用 BEGIN IMMEDIATE 事务。
/// 批次终态与 outbox 在同一事务提交（崩溃不留半套账）。
/// </summary>
public sealed class StationLedger : IDisposable
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS batches (
            batch_id        TEXT PRIMARY KEY,
            station_id      TEXT NOT NULL DEFAULT '',
            order_id        TEXT NOT NULL DEFAULT '',
            task_ids        TEXT NOT NULL DEFAULT '[]',
            stage           TEXT NOT NULL,
            expected_sheets INTEGER NOT NULL DEFAULT 0,
            counted_sheets  INTEGER NOT NULL DEFAULT 0,
            page_count      INTEGER NOT NULL DEFAULT 0,
            dryrun_path     TEXT NOT NULL DEFAULT '',
            created_at      REAL NOT NULL,
            updated_at      REAL NOT NULL,
            note            TEXT NOT NULL DEFAULT ''
        );
        CREATE INDEX IF NOT EXISTS idx_batches_stage ON batches(stage);

        CREATE TABLE IF NOT EXISTS outbox (
            seq            INTEGER PRIMARY KEY AUTOINCREMENT,
            event_id       TEXT NOT NULL UNIQUE,
            batch_id       TEXT NOT NULL DEFAULT '',
            event_type     TEXT NOT NULL,
            payload        TEXT NOT NULL,
            created_at     REAL NOT NULL,
            attempts       INTEGER NOT NULL DEFAULT 0,
            next_attempt_at REAL NOT NULL DEFAULT 0,
            sent_at        REAL NOT NULL DEFAULT 0,
            last_error     TEXT NOT NULL DEFAULT ''
        );
        CREATE INDEX IF NOT EXISTS idx_outbox_pending ON outbox(sent_at, next_attempt_at, seq);
        CREATE INDEX IF NOT EXISTS idx_outbox_batch ON outbox(batch_id, event_type);
        """;

    private const string BatchColumns =
        "batch_id, station_id, order_id, task_ids, stage, expected_sheets, counted_sheets, " +
        "page_count, dryrun_path, created_at, updated_at, note";

    private const string OutboxColumns =
        "seq, event_id, batch_id, event_type, payload, created_at, attempts, next_attempt_at, " +
        "last_error, sent_at";

    private readonly object _gate = new();
    private SqliteConnection? _conn;

    public StationLedger(string path, string stationId = "")
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("账本路径不能为空", nameof(path));
        }
        if (!string.IsNullOrEmpty(stationId))
        {
            StationIds.ValidateStationId(stationId);
        }
        Path = path;
        StationId = stationId ?? "";
        var full = IOPath.GetFullPath(path);
        var parent = IOPath.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        var connection = new SqliteConnection(builder.ConnectionString);
        connection.Open();
        try
        {
            using (var wal = connection.CreateCommand())
            {
                wal.CommandText = "PRAGMA journal_mode=WAL";
                wal.ExecuteScalar();
            }
            Exec(connection, "PRAGMA synchronous=FULL");
            Exec(connection, "PRAGMA busy_timeout=30000");
            Exec(connection, "PRAGMA foreign_keys=ON");
            Exec(connection, Schema);
            Exec(connection, "PRAGMA user_version=1");
        }
        catch
        {
            connection.Dispose();
            throw;
        }
        _conn = connection;
    }

    public string Path { get; }

    public string StationId { get; }

    private SqliteConnection Db => _conn ?? throw new LedgerException("账本已关闭");

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private T InWriteTransaction<T>(Func<SqliteConnection, T> body)
    {
        var db = Db;
        Exec(db, "BEGIN IMMEDIATE");
        try
        {
            var result = body(db);
            Exec(db, "COMMIT");
            return result;
        }
        catch
        {
            try
            {
                Exec(db, "ROLLBACK");
            }
            catch
            {
                // 保留原始异常
            }
            throw;
        }
    }

    private void InWriteTransaction(Action<SqliteConnection> body)
    {
        InWriteTransaction<object?>(db =>
        {
            body(db);
            return null;
        });
    }

    private static double Now() =>
        (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / (double)TimeSpan.TicksPerSecond;

    private static string Truncate(string? value, int max) =>
        value is null ? "" : value.Length <= max ? value : value[..max];

    private static string SerializeTaskIds(IReadOnlyList<string> taskIds)
    {
        var array = new JsonArray();
        foreach (var taskId in taskIds)
        {
            array.Add(taskId);
        }
        return StationProtocolCodec.Dumps(array);
    }

    private static IReadOnlyList<string> ParseTaskIds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Array.Empty<string>();
        try
        {
            if (JsonNode.Parse(value) is JsonArray array)
            {
                var list = new List<string>(array.Count);
                foreach (var item in array)
                {
                    if (item is null)
                    {
                        list.Add("None");
                    }
                    else if (item is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        list.Add(s);
                    }
                    else
                    {
                        list.Add(item.ToString());
                    }
                }
                return list;
            }
        }
        catch (JsonException)
        {
            // 与 Python _json_task_ids 一致：坏 JSON 返回空
        }
        return Array.Empty<string>();
    }

    private static BatchRecord ReadBatch(SqliteDataReader reader) => new(
        BatchId: reader.GetString(0),
        StationId: reader.GetString(1),
        OrderId: reader.GetString(2),
        TaskIds: ParseTaskIds(reader.GetString(3)),
        Stage: reader.GetString(4),
        ExpectedSheets: reader.GetInt32(5),
        CountedSheets: reader.GetInt32(6),
        PageCount: reader.GetInt32(7),
        DryrunPath: reader.GetString(8),
        CreatedAt: reader.GetDouble(9),
        UpdatedAt: reader.GetDouble(10),
        Note: reader.GetString(11));

    private static OutboxEntry ReadOutbox(SqliteDataReader reader) => new(
        Seq: reader.GetInt64(0),
        EventId: reader.GetString(1),
        BatchId: reader.GetString(2),
        EventType: reader.GetString(3),
        Payload: reader.GetString(4),
        CreatedAt: reader.GetDouble(5),
        Attempts: reader.GetInt32(6),
        NextAttemptAt: reader.GetDouble(7),
        LastError: reader.GetString(8),
        SentAt: reader.GetDouble(9));

    private static BatchRecord? FetchBatch(SqliteConnection db, string batchId)
    {
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT {BatchColumns} FROM batches WHERE batch_id = $id";
        command.Parameters.AddWithValue("$id", batchId ?? "");
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadBatch(reader) : null;
    }

    private static OutboxEntry? FetchOutbox(SqliteConnection db, string eventId)
    {
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT {OutboxColumns} FROM outbox WHERE event_id = $id";
        command.Parameters.AddWithValue("$id", eventId ?? "");
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadOutbox(reader) : null;
    }

    // ------------------------------------------------------------------ 生命周期

    public void Close()
    {
        lock (_gate)
        {
            var connection = _conn;
            if (connection is null) return;
            _conn = null;
            try
            {
                using var checkpoint = connection.CreateCommand();
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                checkpoint.ExecuteNonQuery();
            }
            catch (SqliteException)
            {
                // 与 Python 一致：checkpoint 失败不阻断 close
            }
            connection.Dispose();
        }
    }

    public void Dispose()
    {
        Close();
        GC.SuppressFinalize(this);
    }

    // ------------------------------------------------------------------ 批次

    public BatchRecord? GetBatch(string batchId)
    {
        lock (_gate)
        {
            return FetchBatch(Db, batchId);
        }
    }

    /// <summary>幂等登记批次；已存在时校验 order_id / task_ids 一致（aborted 直接返回）。</summary>
    public (BatchRecord Record, bool Created) BeginBatch(
        string batchId,
        string orderId = "",
        IEnumerable<string>? taskIds = null,
        int expectedSheets = 0,
        int pageCount = 0,
        string stationId = "",
        string note = "")
    {
        StationIds.ValidateBatchId(batchId);
        var tids = taskIds is null ? Array.Empty<string>() : taskIds.Select(x => x ?? "").ToArray();
        var order = orderId ?? "";
        var noteText = note ?? "";
        lock (_gate)
        {
            var db = Db;
            var now = Now();
            var created = InWriteTransaction(conn =>
            {
                using var command = conn.CreateCommand();
                command.CommandText = """
                    INSERT OR IGNORE INTO batches(
                        batch_id, station_id, order_id, task_ids, stage, expected_sheets,
                        counted_sheets, page_count, dryrun_path, created_at, updated_at, note
                    ) VALUES (
                        $batch_id, $station_id, $order_id, $task_ids, $stage, $expected_sheets,
                        0, $page_count, '', $created_at, $updated_at, $note
                    )
                    """;
                command.Parameters.AddWithValue("$batch_id", batchId);
                command.Parameters.AddWithValue("$station_id", string.IsNullOrEmpty(stationId) ? StationId : stationId);
                command.Parameters.AddWithValue("$order_id", order);
                command.Parameters.AddWithValue("$task_ids", SerializeTaskIds(tids));
                command.Parameters.AddWithValue("$stage", StationBatchStages.Planned);
                command.Parameters.AddWithValue("$expected_sheets", Math.Max(0, expectedSheets));
                command.Parameters.AddWithValue("$page_count", Math.Max(0, pageCount));
                command.Parameters.AddWithValue("$created_at", now);
                command.Parameters.AddWithValue("$updated_at", now);
                command.Parameters.AddWithValue("$note", noteText);
                return command.ExecuteNonQuery() == 1;
            });

            var record = FetchBatch(db, batchId)
                ?? throw new LedgerException($"批次登记后读不到：{batchId}");
            if (!created)
            {
                if (record.Stage == StationBatchStages.Aborted)
                {
                    return (record, false);
                }
                if (!string.IsNullOrEmpty(record.OrderId) && !string.IsNullOrEmpty(order) && record.OrderId != order)
                {
                    throw new LedgerException(
                        $"batch_id 被不同订单复用：{batchId}（账本 {record.OrderId} / 本次 {order}）");
                }
                if (record.TaskIds.Count > 0 && tids.Length > 0 &&
                    !record.TaskIds.SequenceEqual(tids, StringComparer.Ordinal))
                {
                    throw new LedgerException(
                        $"batch_id 被不同任务列表复用：{batchId}（账本 {string.Join(",", record.TaskIds)} / 本次 {string.Join(",", tids)}）");
                }
            }
            return (record, created);
        }
    }

    public BatchRecord SetStage(string batchId, string stage, string? note = null)
    {
        if (stage is null || !StationBatchStages.All.Contains(stage))
        {
            throw new LedgerException($"未知批次状态：'{stage ?? "null"}'");
        }
        lock (_gate)
        {
            var db = Db;
            return InWriteTransaction(conn =>
            {
                var record = FetchBatch(conn, batchId)
                    ?? throw new LedgerException($"批次不存在：{batchId}");
                if (record.Stage == stage)
                {
                    return record;
                }
                if (record.Terminal)
                {
                    throw new LedgerException($"终态批次不可再迁移：{batchId} {record.Stage} -> {stage}");
                }
                using var command = conn.CreateCommand();
                command.CommandText = "UPDATE batches SET stage = $stage, updated_at = $now, note = $note WHERE batch_id = $id";
                command.Parameters.AddWithValue("$stage", stage);
                command.Parameters.AddWithValue("$now", Now());
                command.Parameters.AddWithValue("$note", note ?? record.Note);
                command.Parameters.AddWithValue("$id", batchId);
                command.ExecuteNonQuery();
                return FetchBatch(conn, batchId)
                    ?? throw new LedgerException($"批次不存在：{batchId}");
            });
        }
    }

    public BatchRecord SetPlan(string batchId, int expectedSheets, int pageCount, string? note = null)
    {
        lock (_gate)
        {
            var db = Db;
            return InWriteTransaction(conn =>
            {
                var record = FetchBatch(conn, batchId)
                    ?? throw new LedgerException($"批次不存在：{batchId}");
                if (record.Terminal)
                {
                    throw new LedgerException($"终态批次不可再改计划：{batchId} {record.Stage}");
                }
                var sheets = Math.Max(0, expectedSheets);
                var pages = Math.Max(0, pageCount);
                if (sheets <= 0 || pages <= 0)
                {
                    throw new LedgerException($"计划张数/页数必须 > 0：{batchId}");
                }
                using var command = conn.CreateCommand();
                command.CommandText =
                    "UPDATE batches SET expected_sheets = $sheets, page_count = $pages, updated_at = $now, " +
                    "note = $note WHERE batch_id = $id";
                command.Parameters.AddWithValue("$sheets", sheets);
                command.Parameters.AddWithValue("$pages", pages);
                command.Parameters.AddWithValue("$now", Now());
                command.Parameters.AddWithValue("$note", note ?? record.Note);
                command.Parameters.AddWithValue("$id", batchId);
                command.ExecuteNonQuery();
                return FetchBatch(conn, batchId)
                    ?? throw new LedgerException($"批次不存在：{batchId}");
            });
        }
    }

    public bool IsPrinted(string batchId)
    {
        var record = GetBatch(batchId);
        return record is not null && record.Stage == StationBatchStages.Done;
    }

    public BatchRecord MarkAborted(string batchId, string reason)
    {
        lock (_gate)
        {
            var db = Db;
            return InWriteTransaction(conn =>
            {
                var record = FetchBatch(conn, batchId)
                    ?? throw new LedgerException($"批次不存在：{batchId}");
                if (record.Stage == StationBatchStages.Done)
                {
                    throw new LedgerException($"已完成的批次不能标记 aborted：{batchId}");
                }
                if (record.Stage == StationBatchStages.Aborted)
                {
                    return record;
                }
                using var command = conn.CreateCommand();
                command.CommandText =
                    "UPDATE batches SET stage = $stage, updated_at = $now, note = $note WHERE batch_id = $id";
                command.Parameters.AddWithValue("$stage", StationBatchStages.Aborted);
                command.Parameters.AddWithValue("$now", Now());
                command.Parameters.AddWithValue("$note", Truncate(reason, 500));
                command.Parameters.AddWithValue("$id", batchId);
                command.ExecuteNonQuery();
                return FetchBatch(conn, batchId)
                    ?? throw new LedgerException($"批次不存在：{batchId}");
            });
        }
    }

    private static void ValidateOutboxMessage(StationMessage? message, string? expectBatchId = null)
    {
        if (message is null)
        {
            throw new LedgerException("outbox 只接受 protocol.Message");
        }
        StationMessageValidation.ValidateMessage(message, requireStationId: true);
        if (expectBatchId is not null && message.BatchId != expectBatchId)
        {
            throw new LedgerException(
                $"事件 batch_id 与账本不一致：{message.BatchId} != {expectBatchId}");
        }
    }

    /// <summary>把批次置 DONE 并写入 print_success outbox —— 同一事务，崩溃不留半套账。</summary>
    public BatchRecord FinishSuccess(
        string batchId,
        string dryrunPath,
        int pageCount,
        int sheets,
        StationMessage message,
        string note = "")
    {
        ValidateOutboxMessage(message, batchId);
        if (message.Type != StationEvents.PrintSuccess)
        {
            throw new LedgerException("finish_success 只接受 print_success 事件");
        }
        lock (_gate)
        {
            var db = Db;
            return InWriteTransaction(conn =>
            {
                var record = FetchBatch(conn, batchId)
                    ?? throw new LedgerException($"批次不存在：{batchId}");
                if (record.Stage == StationBatchStages.Aborted)
                {
                    throw new LedgerException($"aborted 批次不能写成功：{batchId}");
                }
                var now = Now();
                using (var command = conn.CreateCommand())
                {
                    command.CommandText = """
                        UPDATE batches SET stage = $stage, counted_sheets = $counted_sheets,
                            page_count = $page_count, dryrun_path = $dryrun_path,
                            updated_at = $now, note = $note
                        WHERE batch_id = $id
                        """;
                    command.Parameters.AddWithValue("$stage", StationBatchStages.Done);
                    command.Parameters.AddWithValue("$counted_sheets", Math.Max(0, sheets));
                    command.Parameters.AddWithValue("$page_count", Math.Max(0, pageCount));
                    command.Parameters.AddWithValue("$dryrun_path", dryrunPath ?? "");
                    command.Parameters.AddWithValue("$now", now);
                    command.Parameters.AddWithValue("$note", Truncate(note, 500));
                    command.Parameters.AddWithValue("$id", batchId);
                    command.ExecuteNonQuery();
                }
                InsertOutbox(conn, message, now, 0.0);
                return FetchBatch(conn, batchId)
                    ?? throw new LedgerException($"批次不存在：{batchId}");
            });
        }
    }

    /// <summary>把批次置 ABORTED；可选地同事务写入 print_fail 事件。</summary>
    public BatchRecord FinishAborted(
        string batchId,
        string reason,
        StationMessage? message = null,
        string note = "")
    {
        if (message is not null)
        {
            ValidateOutboxMessage(message, batchId);
            if (message.Type != StationEvents.PrintFail)
            {
                throw new LedgerException("finish_aborted 只接受 print_fail 事件");
            }
        }
        lock (_gate)
        {
            var db = Db;
            return InWriteTransaction(conn =>
            {
                var record = FetchBatch(conn, batchId)
                    ?? throw new LedgerException($"批次不存在：{batchId}");
                if (record.Stage == StationBatchStages.Done)
                {
                    throw new LedgerException($"DONE 批次不能改 aborted：{batchId}");
                }
                var now = Now();
                var text = string.IsNullOrEmpty(note) ? reason ?? "" : note;
                using (var command = conn.CreateCommand())
                {
                    command.CommandText =
                        "UPDATE batches SET stage = $stage, updated_at = $now, note = $note WHERE batch_id = $id";
                    command.Parameters.AddWithValue("$stage", StationBatchStages.Aborted);
                    command.Parameters.AddWithValue("$now", now);
                    command.Parameters.AddWithValue("$note", Truncate(text, 500));
                    command.Parameters.AddWithValue("$id", batchId);
                    command.ExecuteNonQuery();
                }
                if (message is not null)
                {
                    InsertOutbox(conn, message, now, 0.0);
                }
                return FetchBatch(conn, batchId)
                    ?? throw new LedgerException($"批次不存在：{batchId}");
            });
        }
    }

    public IReadOnlyList<BatchRecord> UnfinishedBatches()
    {
        lock (_gate)
        {
            var db = Db;
            var list = new List<BatchRecord>();
            using var command = db.CreateCommand();
            command.CommandText =
                $"SELECT {BatchColumns} FROM batches WHERE stage NOT IN ($done, $aborted) ORDER BY created_at ASC";
            command.Parameters.AddWithValue("$done", StationBatchStages.Done);
            command.Parameters.AddWithValue("$aborted", StationBatchStages.Aborted);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadBatch(reader));
            }
            return list;
        }
    }

    // ------------------------------------------------------------------ outbox

    private static bool InsertOutbox(
        SqliteConnection conn,
        StationMessage message,
        double createdAt,
        double nextAttemptAt)
    {
        var payload = StationProtocolCodec.Encode(message);
        using (var command = conn.CreateCommand())
        {
            command.CommandText = """
                INSERT OR IGNORE INTO outbox(
                    event_id, batch_id, event_type, payload, created_at, attempts,
                    next_attempt_at, sent_at, last_error
                ) VALUES ($event_id, $batch_id, $event_type, $payload, $created_at, 0, $next_attempt_at, 0, '')
                """;
            command.Parameters.AddWithValue("$event_id", message.MessageId);
            command.Parameters.AddWithValue("$batch_id", message.BatchId);
            command.Parameters.AddWithValue("$event_type", message.Type);
            command.Parameters.AddWithValue("$payload", payload);
            command.Parameters.AddWithValue("$created_at", createdAt);
            command.Parameters.AddWithValue("$next_attempt_at", nextAttemptAt);
            if (command.ExecuteNonQuery() == 1)
            {
                return true;
            }
        }
        using (var query = conn.CreateCommand())
        {
            query.CommandText = "SELECT payload FROM outbox WHERE event_id = $id";
            query.Parameters.AddWithValue("$id", message.MessageId);
            using var reader = query.ExecuteReader();
            if (reader.Read() && !string.Equals(reader.GetString(0), payload, StringComparison.Ordinal))
            {
                throw new LedgerException($"event_id 冲突且 payload 不一致：{message.MessageId}");
            }
        }
        return false;
    }

    /// <summary>先落盘再发送。返回 true 表示新插入，false 表示 event_id 已存在（同 payload）。</summary>
    public bool EnqueueOutbox(StationMessage message, double nextAttemptAt = 0.0)
    {
        ValidateOutboxMessage(message);
        lock (_gate)
        {
            var db = Db;
            var now = Now();
            return InWriteTransaction(conn => InsertOutbox(conn, message, now, nextAttemptAt));
        }
    }

    public OutboxEntry? GetOutbox(string eventId)
    {
        lock (_gate)
        {
            return FetchOutbox(Db, eventId);
        }
    }

    /// <summary>所有未发送事件，按 seq 严格 FIFO（含尚未到重试时间的）。</summary>
    public IReadOnlyList<OutboxEntry> PendingOutbox(int limit = 100)
    {
        lock (_gate)
        {
            var db = Db;
            var list = new List<OutboxEntry>();
            using var command = db.CreateCommand();
            command.CommandText =
                $"SELECT {OutboxColumns} FROM outbox WHERE sent_at = 0 ORDER BY seq ASC LIMIT $limit";
            command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadOutbox(reader));
            }
            return list;
        }
    }

    public void MarkOutboxSent(string eventId)
    {
        lock (_gate)
        {
            var db = Db;
            InWriteTransaction(conn =>
            {
                using var command = conn.CreateCommand();
                command.CommandText =
                    "UPDATE outbox SET sent_at = $now, last_error = '' WHERE event_id = $id AND sent_at = 0";
                command.Parameters.AddWithValue("$now", Now());
                command.Parameters.AddWithValue("$id", eventId ?? "");
                command.ExecuteNonQuery();
            });
        }
    }

    public void MarkOutboxAttempt(string eventId, string error, double nextAttemptAt)
    {
        lock (_gate)
        {
            var db = Db;
            InWriteTransaction(conn =>
            {
                using var command = conn.CreateCommand();
                command.CommandText =
                    "UPDATE outbox SET attempts = attempts + 1, last_error = $error, " +
                    "next_attempt_at = $next WHERE event_id = $id AND sent_at = 0";
                command.Parameters.AddWithValue("$error", Truncate(error, 500));
                command.Parameters.AddWithValue("$next", nextAttemptAt);
                command.Parameters.AddWithValue("$id", eventId ?? "");
                command.ExecuteNonQuery();
            });
        }
    }

    public int OutboxPendingCount()
    {
        lock (_gate)
        {
            using var command = Db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM outbox WHERE sent_at = 0";
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }

    public int OutboxSentCount()
    {
        lock (_gate)
        {
            using var command = Db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM outbox WHERE sent_at > 0";
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }

    /// <summary>返回 missing / pending / sent（只看该批次的 print_success）。</summary>
    public string PrintSuccessState(string batchId)
    {
        lock (_gate)
        {
            using var command = Db.CreateCommand();
            command.CommandText =
                "SELECT sent_at FROM outbox WHERE batch_id = $batch_id AND event_type = $event_type " +
                "ORDER BY seq DESC LIMIT 1";
            command.Parameters.AddWithValue("$batch_id", batchId ?? "");
            command.Parameters.AddWithValue("$event_type", StationEvents.PrintSuccess);
            var result = command.ExecuteScalar();
            if (result is null || result is DBNull)
            {
                return "missing";
            }
            return Convert.ToDouble(result) > 0 ? "sent" : "pending";
        }
    }

    public bool HasPrintSuccess(string batchId) => PrintSuccessState(batchId) != "missing";
}
