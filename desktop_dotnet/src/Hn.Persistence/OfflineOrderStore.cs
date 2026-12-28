using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Hn.Persistence;

public sealed record OfflineOrderRecord(
    long Id,
    string LocalOrderNumber,
    string CloudOrderNumber,
    string OwnerName,
    string PayloadJson,
    string Status,
    int Attempts,
    string LastError,
    string CreatedAt,
    string UpdatedAt);

/// <summary>
/// 本地离线未同步订单 SQLite 持久化库（对齐 Python offline_sync.py）：
///   · 存放在 %APPDATA%/HN打印工具/offline_orders.db（测试传入显式 dataDirectory）；
///   · 永不静默丢弃：离线或上传失败的本地打印单进入 pending 状态，重连或用户点重试时按顺序上传 /api/local_orders；
///   · 成功后标 synced 并回填云端正式单号；用户或异常可标 abandoned。
/// </summary>
public sealed class OfflineOrderStore
{
    public const string FileName = "offline_orders.db";
    public const string StatusPending = "pending";
    public const string StatusSynced = "synced";
    public const string StatusAbandoned = "abandoned";

    private readonly string _dbPath;

    public OfflineOrderStore(string dbPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        _dbPath = Path.GetFullPath(dbPath);
        EnsureSchema();
    }

    public static OfflineOrderStore ForDataDirectory(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return new OfflineOrderStore(Path.Combine(Path.GetFullPath(dataDirectory), FileName));
    }

    public string DatabasePath => _dbPath;

    private SqliteConnection OpenConnection()
    {
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
        }.ToString());
        conn.Open();
        return conn;
    }

    private void EnsureSchema()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS offline_orders (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                local_order_number TEXT UNIQUE NOT NULL,
                cloud_order_number TEXT NOT NULL DEFAULT '',
                owner_name TEXT NOT NULL DEFAULT '',
                payload_json TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'pending',
                attempts INTEGER NOT NULL DEFAULT 0,
                last_error TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_offline_orders_status ON offline_orders(status);
            """;
        cmd.ExecuteNonQuery();
    }

    private static string NowText() => DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>入队一条本地未同步订单；同 local_order_number 已存在时更新载荷并保持 pending（不丢不重复）。</summary>
    public long Enqueue(string localOrderNumber, string ownerName, JsonObject payload, string lastError = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localOrderNumber);
        ArgumentNullException.ThrowIfNull(payload);
        var now = NowText();
        var json = payload.ToJsonString();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO offline_orders (local_order_number, owner_name, payload_json, status, attempts, last_error, created_at, updated_at)
            VALUES ($num, $owner, $json, 'pending', 0, $err, $now, $now)
            ON CONFLICT(local_order_number) DO UPDATE SET
                owner_name = excluded.owner_name,
                payload_json = excluded.payload_json,
                status = CASE WHEN offline_orders.status = 'synced' THEN 'synced' ELSE 'pending' END,
                last_error = excluded.last_error,
                updated_at = excluded.updated_at;
            SELECT id FROM offline_orders WHERE local_order_number = $num;
            """;
        cmd.Parameters.AddWithValue("$num", localOrderNumber.Trim());
        cmd.Parameters.AddWithValue("$owner", (ownerName ?? "").Trim());
        cmd.Parameters.AddWithValue("$json", json);
        cmd.Parameters.AddWithValue("$err", lastError ?? "");
        cmd.Parameters.AddWithValue("$now", now);
        var scalar = cmd.ExecuteScalar();
        return scalar is long id ? id : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
    }

    public List<OfflineOrderRecord> ListPending()
    {
        var list = new List<OfflineOrderRecord>();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, local_order_number, cloud_order_number, owner_name, payload_json, status, attempts, last_error, created_at, updated_at
            FROM offline_orders
            WHERE status = 'pending'
            ORDER BY id ASC;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new OfflineOrderRecord(
                Id: reader.GetInt64(0),
                LocalOrderNumber: reader.GetString(1),
                CloudOrderNumber: reader.GetString(2),
                OwnerName: reader.GetString(3),
                PayloadJson: reader.GetString(4),
                Status: reader.GetString(5),
                Attempts: reader.GetInt32(6),
                LastError: reader.GetString(7),
                CreatedAt: reader.GetString(8),
                UpdatedAt: reader.GetString(9)));
        }

        return list;
    }

    public int PendingCount()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM offline_orders WHERE status = 'pending';";
        var scalar = cmd.ExecuteScalar();
        return scalar is long count ? (int)count : Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    public void MarkSynced(long id, string cloudOrderNumber = "")
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE offline_orders
            SET status = 'synced',
                cloud_order_number = CASE WHEN $cloud <> '' THEN $cloud ELSE cloud_order_number END,
                last_error = '',
                updated_at = $now
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$cloud", (cloudOrderNumber ?? "").Trim());
        cmd.Parameters.AddWithValue("$now", NowText());
        cmd.ExecuteNonQuery();
    }

    public void MarkAttemptFailed(long id, string error)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE offline_orders
            SET attempts = attempts + 1,
                last_error = $err,
                updated_at = $now
            WHERE id = $id AND status = 'pending';
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$err", error ?? "");
        cmd.Parameters.AddWithValue("$now", NowText());
        cmd.ExecuteNonQuery();
    }

    public void MarkAbandoned(long id, string reason = "")
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE offline_orders
            SET status = 'abandoned',
                last_error = $err,
                updated_at = $now
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$err", reason ?? "");
        cmd.Parameters.AddWithValue("$now", NowText());
        cmd.ExecuteNonQuery();
    }
}
