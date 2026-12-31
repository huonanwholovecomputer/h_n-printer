using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Core.Printing;
using Microsoft.Data.Sqlite;

namespace Hn.Persistence;

public static class PublisherStates
{
    public const string Draft = "draft";
    public const string Uploading = "uploading";
    public const string Ready = "ready";
    public const string Submitting = "submitting";
    public const string Submitted = "submitted";
    public const string Tracking = "tracking";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Canceled = "canceled";
    public static readonly string[] Unfinished = { Draft, Uploading, Ready, Submitting };
    public static readonly string[] TrackingStates = { Submitted, Tracking, Done, Failed, Canceled, Submitting };
}

public sealed record PublisherFileIntent(
    string Path,
    string? FileName = null,
    int Copies = 1,
    string Duplex = "on",
    string PageRange = "",
    string SimplexPages = "",
    bool BlankTailExclude = false,
    string ImageOrientation = "auto",
    int SortIndex = 0,
    string BundleId = "",
    string BundleLabel = "",
    int PageCount = 0,
    string ColorMode = "grayscale",
    bool Collate = true,
    int PagesPerSheet = 1,
    string PptOptionsJson = "{}");

public sealed record PublisherSubmissionOptions(
    string TargetClientId = "",
    string Mode = "now",
    string ScheduledAt = "",
    int CountdownSeconds = 0,
    bool AutoPrint = false,
    int RetentionHours = 0,
    string Remark = "",
    string RetentionMode = "server",
    bool? IsAdminPrint = null,
    bool DeliveryEnabled = false,
    string DeliveryLocation = "",
    double DeliveryPercentage = 0.0,
    string Urgency = "",
    double UrgencyPrice = 0.0,
    bool CoverPage = false,
    double CoverPagePrice = 0.10,
    string PickupAddress = "");

public sealed record PublisherSubmission(
    string Id,
    string ClientRequestId,
    string TargetClientId,
    string Mode,
    string ScheduledAt,
    int CountdownSeconds,
    bool AutoPrint,
    string PayloadJson,
    string State,
    long? OrderId,
    string OrderNumber,
    long ScheduledTs,
    long ServerTs,
    int Attempts,
    string LastError,
    string CreatedAt,
    string UpdatedAt);

public sealed record PublisherSubmissionFile(
    string SubmissionId,
    string Path,
    string Md5,
    long Size,
    string FileId,
    int PageCount,
    string State,
    string Error);

public sealed record PublisherCacheEntry(string FileId, long Size);

/// <summary>
/// 「提交到云端设备」本地 outbox（对齐 Python publisher_store.PublisherStore）：
///   · SQLite（WAL）三表 upload_cache / submissions / submission_files，路径显式传入，不自行访问 %APPDATA%；
///   · CreateSubmission 立即落盘提交意图 + 永久 client_request_id（重试复用同一幂等键，服务端按它返回原单）；
///   · 文件上传缓存按 (client_id, md5) 复用 file_id；文件/提交状态可恢复；
///   · UpdateStatus 映射云端订单状态到本地追踪状态（sent→done，failed/timeout/rejected/abandoned→failed，canceled→canceled，其余→tracking）。
/// </summary>
public sealed class PublisherStore
{
    private readonly string _path;

    public PublisherStore(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("publisher 数据库路径不能为空", nameof(path));
        _path = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = Schema;
        command.ExecuteNonQuery();
    }

    public string DatabasePath => _path;

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS upload_cache (
          client_id   TEXT NOT NULL,
          md5         TEXT NOT NULL,
          file_id     TEXT NOT NULL,
          size        INTEGER NOT NULL,
          uploaded_at TEXT NOT NULL,
          PRIMARY KEY (client_id, md5)
        );
        CREATE TABLE IF NOT EXISTS submissions (
          id                TEXT PRIMARY KEY,
          client_request_id TEXT NOT NULL UNIQUE,
          target_client_id  TEXT NOT NULL DEFAULT '',
          mode              TEXT NOT NULL,
          scheduled_at      TEXT NOT NULL DEFAULT '',
          countdown_seconds INTEGER NOT NULL DEFAULT 0,
          auto_print        INTEGER NOT NULL DEFAULT 1,
          payload_json      TEXT NOT NULL,
          state             TEXT NOT NULL,
          order_id          INTEGER,
          order_number      TEXT NOT NULL DEFAULT '',
          scheduled_ts      INTEGER NOT NULL DEFAULT 0,
          server_ts         INTEGER NOT NULL DEFAULT 0,
          attempts          INTEGER NOT NULL DEFAULT 0,
          last_error        TEXT NOT NULL DEFAULT '',
          created_at        TEXT NOT NULL,
          updated_at        TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS submission_files (
          submission_id TEXT NOT NULL,
          path          TEXT NOT NULL,
          md5           TEXT NOT NULL,
          size          INTEGER NOT NULL,
          file_id       TEXT NOT NULL DEFAULT '',
          page_count    INTEGER NOT NULL DEFAULT 0,
          state         TEXT NOT NULL,
          error         TEXT NOT NULL DEFAULT '',
          PRIMARY KEY (submission_id, path)
        );
        CREATE TABLE IF NOT EXISTS publisher_prefs (
          key        TEXT PRIMARY KEY,
          value      TEXT NOT NULL DEFAULT '',
          updated_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_submissions_state ON submissions(state, updated_at);
        CREATE INDEX IF NOT EXISTS idx_submissions_order ON submissions(order_id);
        """;

    private SqliteConnection Open()
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = _path, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared };
        var connection = new SqliteConnection(builder.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
        command.ExecuteNonQuery();
        return connection;
    }

    private static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public (string SubmissionId, string ClientRequestId) CreateSubmission(IReadOnlyList<PublisherFileIntent> files, PublisherSubmissionOptions options, string? clientRequestId = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(options);
        if (files.Count == 0) throw new ArgumentException("没有可提交的文件", nameof(files));
        var sid = Guid.NewGuid().ToString("N");
        var key = string.IsNullOrWhiteSpace(clientRequestId) ? Guid.NewGuid().ToString("N") : clientRequestId.Trim();
        var now = Now();
        var fileNodes = new JsonArray();
        foreach (var file in files)
        {
            var path = Path.GetFullPath(file.Path);
            fileNodes.Add(new JsonObject
            {
                ["path"] = path,
                ["file"] = string.IsNullOrWhiteSpace(file.FileName) ? Path.GetFileName(path) : file.FileName,
                ["copies"] = Math.Max(1, file.Copies),
                ["duplex"] = string.IsNullOrWhiteSpace(file.Duplex) ? "on" : file.Duplex,
                ["page_range"] = file.PageRange ?? "",
                ["simplex_pages"] = file.SimplexPages ?? "",
                ["blank_tail_exclude"] = file.BlankTailExclude,
                ["image_orientation"] = string.IsNullOrWhiteSpace(file.ImageOrientation) ? "auto" : file.ImageOrientation,
                ["sort_index"] = file.SortIndex,
                ["bundle_id"] = file.BundleId ?? "",
                ["bundle_label"] = file.BundleLabel ?? "",
                ["color_mode"] = ColorModes.Normalize(file.ColorMode),
                ["collate"] = file.Collate,
                ["pages_per_sheet"] = NupLayout.NormalizePagesPerSheet(file.PagesPerSheet),
                ["ppt_options"] = PptTaskOptions.NormalizeOverrideJson(file.PptOptionsJson),
            });
        }

        var opts = new JsonObject
        {
            ["target_client_id"] = options.TargetClientId ?? "",
            ["mode"] = string.IsNullOrWhiteSpace(options.Mode) ? "now" : options.Mode,
            ["scheduled_at"] = options.ScheduledAt ?? "",
            ["countdown_seconds"] = Math.Max(0, options.CountdownSeconds),
            ["auto_print"] = options.AutoPrint,
            ["retention_hours"] = Math.Max(0, options.RetentionHours),
            ["remark"] = options.Remark ?? "",
            ["retention_mode"] = string.IsNullOrWhiteSpace(options.RetentionMode) ? "server" : options.RetentionMode,
            ["files"] = fileNodes,
        };
        if (options.IsAdminPrint.HasValue)
        {
            opts["is_admin_print"] = options.IsAdminPrint.Value ? 1 : 0;
        }
        if (options.DeliveryEnabled)
        {
            opts["delivery_enabled"] = 1;
            opts["delivery_location"] = options.DeliveryLocation ?? "";
            opts["delivery_percentage"] = options.DeliveryPercentage;
        }
        if (!string.IsNullOrWhiteSpace(options.Urgency))
        {
            opts["urgency"] = options.Urgency.Trim();
            opts["urgency_price"] = options.UrgencyPrice;
        }
        if (options.CoverPage)
        {
            opts["cover_page"] = 1;
            opts["cover_page_price"] = options.CoverPagePrice;
        }
        if (!string.IsNullOrWhiteSpace(options.PickupAddress))
        {
            opts["pickup_address"] = options.PickupAddress.Trim();
        }

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO submissions (id, client_request_id, target_client_id, mode, scheduled_at, countdown_seconds,
                    auto_print, payload_json, state, created_at, updated_at)
                VALUES ($id, $key, $target, $mode, $scheduled, $countdown, $auto, $payload, $state, $now, $now)
                """;
            insert.Parameters.AddWithValue("$id", sid);
            insert.Parameters.AddWithValue("$key", key);
            insert.Parameters.AddWithValue("$target", options.TargetClientId ?? "");
            insert.Parameters.AddWithValue("$mode", string.IsNullOrWhiteSpace(options.Mode) ? "now" : options.Mode);
            insert.Parameters.AddWithValue("$scheduled", options.ScheduledAt ?? "");
            insert.Parameters.AddWithValue("$countdown", Math.Max(0, options.CountdownSeconds));
            insert.Parameters.AddWithValue("$auto", options.AutoPrint ? 1 : 0);
            insert.Parameters.AddWithValue("$payload", opts.ToJsonString());
            insert.Parameters.AddWithValue("$state", PublisherStates.Draft);
            insert.Parameters.AddWithValue("$now", now);
            insert.ExecuteNonQuery();
        }

        foreach (var file in files)
        {
            var path = Path.GetFullPath(file.Path);
            long size = 0;
            try { size = new FileInfo(path).Length; } catch (IOException) { }
            using var insertFile = connection.CreateCommand();
            insertFile.Transaction = transaction;
            insertFile.CommandText = """
                INSERT OR REPLACE INTO submission_files (submission_id, path, md5, size, file_id, page_count, state, error)
                VALUES ($sid, $path, '', $size, '', $pages, 'pending', '')
                """;
            insertFile.Parameters.AddWithValue("$sid", sid);
            insertFile.Parameters.AddWithValue("$path", path);
            insertFile.Parameters.AddWithValue("$size", size);
            insertFile.Parameters.AddWithValue("$pages", Math.Max(0, file.PageCount));
            insertFile.ExecuteNonQuery();
        }

        transaction.Commit();
        return (sid, key);
    }

    private static PublisherSubmission ReadSubmission(SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
        reader.GetInt32(5), reader.GetInt32(6) != 0, reader.GetString(7), reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetInt64(9), reader.GetString(10), reader.GetInt64(11), reader.GetInt64(12),
        reader.GetInt32(13), reader.GetString(14), reader.GetString(15), reader.GetString(16));

    private const string SubmissionColumns = "id, client_request_id, target_client_id, mode, scheduled_at, countdown_seconds, auto_print, payload_json, state, order_id, order_number, scheduled_ts, server_ts, attempts, last_error, created_at, updated_at";

    private PublisherSubmission? QueryOne(string sql, Action<SqliteParameterCollection> bind)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind(command.Parameters);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadSubmission(reader) : null;
    }

    public PublisherSubmission? GetSubmission(string sid) =>
        QueryOne($"SELECT {SubmissionColumns} FROM submissions WHERE id = $sid", p => p.AddWithValue("$sid", sid));

    public PublisherSubmission? GetByOrderId(long orderId) =>
        QueryOne($"SELECT {SubmissionColumns} FROM submissions WHERE order_id = $order ORDER BY id DESC LIMIT 1", p => p.AddWithValue("$order", orderId));

    public PublisherSubmission? GetByKey(string key) =>
        QueryOne($"SELECT {SubmissionColumns} FROM submissions WHERE client_request_id = $key", p => p.AddWithValue("$key", key));

    public IReadOnlyList<PublisherSubmission> ListUnfinished() => QueryMany(
        $"SELECT {SubmissionColumns} FROM submissions WHERE state IN ('draft','uploading','ready','submitting') ORDER BY updated_at ASC", _ => { });

    public IReadOnlyList<PublisherSubmission> ListTracking(int limit = 50) => QueryMany(
        $"SELECT {SubmissionColumns} FROM submissions WHERE state IN ('submitted','tracking','done','failed','canceled','submitting') ORDER BY updated_at DESC LIMIT $limit",
        p => p.AddWithValue("$limit", Math.Max(1, limit)));

    private IReadOnlyList<PublisherSubmission> QueryMany(string sql, Action<SqliteParameterCollection> bind)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind(command.Parameters);
        using var reader = command.ExecuteReader();
        var result = new List<PublisherSubmission>();
        while (reader.Read()) result.Add(ReadSubmission(reader));
        return result;
    }

    public IReadOnlyList<PublisherSubmissionFile> ListFiles(string sid)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT submission_id, path, md5, size, file_id, page_count, state, error FROM submission_files WHERE submission_id = $sid ORDER BY rowid ASC";
        command.Parameters.AddWithValue("$sid", sid);
        using var reader = command.ExecuteReader();
        var result = new List<PublisherSubmissionFile>();
        while (reader.Read())
        {
            result.Add(new PublisherSubmissionFile(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
                reader.GetString(4), reader.GetInt32(5), reader.GetString(6), reader.GetString(7)));
        }

        return result;
    }

    public void SetFileState(string sid, string path, string state, string? error = null, string? fileId = null, string? md5 = null, long? size = null, int? pageCount = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE submission_files SET state = $state, error = $error,
              file_id = CASE WHEN $fileId != '' THEN $fileId ELSE file_id END,
              md5 = CASE WHEN $md5 != '' THEN $md5 ELSE md5 END,
              size = COALESCE($size, size), page_count = COALESCE($pageCount, page_count)
            WHERE submission_id = $sid AND path = $path
            """;
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$error", error ?? "");
        command.Parameters.AddWithValue("$fileId", fileId ?? "");
        command.Parameters.AddWithValue("$md5", md5 ?? "");
        command.Parameters.AddWithValue("$size", (object?)size ?? DBNull.Value);
        command.Parameters.AddWithValue("$pageCount", (object?)pageCount ?? DBNull.Value);
        command.Parameters.AddWithValue("$sid", sid);
        command.Parameters.AddWithValue("$path", Path.GetFullPath(path));
        command.ExecuteNonQuery();
        using var touch = connection.CreateCommand();
        touch.CommandText = "UPDATE submissions SET updated_at = $now WHERE id = $sid";
        touch.Parameters.AddWithValue("$now", Now());
        touch.Parameters.AddWithValue("$sid", sid);
        touch.ExecuteNonQuery();
    }

    public PublisherCacheEntry? CacheGet(string clientId, string md5)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT file_id, size FROM upload_cache WHERE client_id = $client AND md5 = $md5";
        command.Parameters.AddWithValue("$client", clientId ?? "");
        command.Parameters.AddWithValue("$md5", md5 ?? "");
        using var reader = command.ExecuteReader();
        return reader.Read() ? new PublisherCacheEntry(reader.GetString(0), reader.GetInt64(1)) : null;
    }

    public void CachePut(string clientId, string md5, string fileId, long size)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO upload_cache (client_id, md5, file_id, size, uploaded_at) VALUES ($client, $md5, $fileId, $size, $at)";
        command.Parameters.AddWithValue("$client", clientId ?? "");
        command.Parameters.AddWithValue("$md5", md5 ?? "");
        command.Parameters.AddWithValue("$fileId", fileId ?? "");
        command.Parameters.AddWithValue("$size", size);
        command.Parameters.AddWithValue("$at", Now());
        command.ExecuteNonQuery();
    }

    public void SetState(string sid, string state, string? lastError = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE submissions SET state = $state, last_error = $error, updated_at = $now WHERE id = $sid";
        command.Parameters.AddWithValue("$state", state);
        var error = lastError ?? "";
        command.Parameters.AddWithValue("$error", error.Length > 500 ? error[..500] : error);
        command.Parameters.AddWithValue("$now", Now());
        command.Parameters.AddWithValue("$sid", sid);
        command.ExecuteNonQuery();
    }

    public void BumpAttempts(string sid)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE submissions SET attempts = attempts + 1, updated_at = $now WHERE id = $sid";
        command.Parameters.AddWithValue("$now", Now());
        command.Parameters.AddWithValue("$sid", sid);
        command.ExecuteNonQuery();
    }

    public void MarkSubmitted(string sid, long orderId, string? orderNumber = null, long scheduledTs = 0, long serverTs = 0)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE submissions SET state = $state, order_id = $orderId, order_number = $orderNumber,
              scheduled_ts = $scheduledTs, server_ts = $serverTs, last_error = '', updated_at = $now WHERE id = $sid
            """;
        command.Parameters.AddWithValue("$state", PublisherStates.Submitted);
        command.Parameters.AddWithValue("$orderId", orderId);
        command.Parameters.AddWithValue("$orderNumber", orderNumber ?? "");
        command.Parameters.AddWithValue("$scheduledTs", scheduledTs);
        command.Parameters.AddWithValue("$serverTs", serverTs);
        command.Parameters.AddWithValue("$now", Now());
        command.Parameters.AddWithValue("$sid", sid);
        command.ExecuteNonQuery();
    }

    public void UpdateStatus(long orderId, string? status, long? scheduledTs = null)
    {
        var text = status ?? "";
        var state = text == "sent" ? PublisherStates.Done
            : text is "failed" or "timeout" or "canceled" or "rejected" or "abandoned"
                ? (text == "canceled" ? PublisherStates.Canceled : PublisherStates.Failed)
                : PublisherStates.Tracking;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = scheduledTs.HasValue
            ? "UPDATE submissions SET state = $state, scheduled_ts = $scheduledTs, updated_at = $now WHERE order_id = $orderId"
            : "UPDATE submissions SET state = $state, updated_at = $now WHERE order_id = $orderId";
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$now", Now());
        command.Parameters.AddWithValue("$orderId", orderId);
        if (scheduledTs.HasValue) command.Parameters.AddWithValue("$scheduledTs", scheduledTs.Value);
        command.ExecuteNonQuery();
    }

    public string GetPreference(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "";
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM publisher_prefs WHERE key = $key";
        command.Parameters.AddWithValue("$key", key.Trim());
        return command.ExecuteScalar() as string ?? "";
    }

    public void SetPreference(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO publisher_prefs (key, value, updated_at) VALUES ($key, $val, $now)";
        command.Parameters.AddWithValue("$key", key.Trim());
        command.Parameters.AddWithValue("$val", value ?? "");
        command.Parameters.AddWithValue("$now", Now());
        command.ExecuteNonQuery();
    }

    public int Cleanup(int days = 7)
    {
        var cutoff = DateTime.Now.AddDays(-Math.Max(0, days)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using (var deleteFiles = connection.CreateCommand())
        {
            deleteFiles.Transaction = transaction;
            deleteFiles.CommandText = "DELETE FROM submission_files WHERE submission_id IN (SELECT id FROM submissions WHERE state IN ('done','failed','canceled') AND updated_at < $cutoff)";
            deleteFiles.Parameters.AddWithValue("$cutoff", cutoff);
            deleteFiles.ExecuteNonQuery();
        }

        using var delete = connection.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM submissions WHERE state IN ('done','failed','canceled') AND updated_at < $cutoff";
        delete.Parameters.AddWithValue("$cutoff", cutoff);
        var removed = delete.ExecuteNonQuery();
        transaction.Commit();
        return removed;
    }
}
