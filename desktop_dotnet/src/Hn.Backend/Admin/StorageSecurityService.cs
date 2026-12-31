using System.Globalization;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Hn.Backend.Files;
using Hn.Backend.Users;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Admin;

/// <summary>P4-F 管理端：存储统计/保留期设置/清理（admin/storage）与防滥用阈值（admin/security）。</summary>
public sealed class StorageSecurityService
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private readonly SqliteConnectionFactory _factory;
    private readonly FileAuditService _audit;
    private readonly TimeProvider _clock;
    private readonly BackendOptions? _options;
    private static readonly string[] ActiveStatuses = { "queued", "printing", "accepted", "reserved", "scheduled", "waiting", "downloading" };

    public StorageSecurityService(SqliteConnectionFactory factory, FileAuditService audit, TimeProvider? clock = null, BackendOptions? options = null)
    { _factory = factory; _audit = audit; _clock = clock ?? TimeProvider.System; _options = options; }

    private DateTimeOffset Now => _clock.GetUtcNow().ToOffset(Beijing);
    private string NowText() => Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private static ServiceResult Fail(int status, string message) => new(status, new JsonObject { ["success"] = false, ["message"] = message });

    private string LocalThumbRoot()
    {
        if (_options is not null && !string.IsNullOrWhiteSpace(_options.UploadDirectory))
            return LocalThumbsGovernance.Root(_options);
        var dbDirectory = Path.GetDirectoryName(_factory.DatabasePath) ?? AppContext.BaseDirectory;
        return Path.GetFullPath(Path.Combine(dbDirectory, "uploads", "local_thumbs"));
    }

    private static string DisplaySize(long bytes) => bytes >= 1024L * 1024 * 1024 ? $"{bytes / 1073741824.0:0.00} GB" : $"{bytes / 1048576.0:0.0} MB";

    private static async Task<string?> FlagAsync(SqliteConnection conn, string key, CancellationToken ct)
    {
        await using var q = conn.CreateCommand(); q.CommandText = "SELECT value FROM app_flags WHERE key=$k"; q.Parameters.AddWithValue("$k", key);
        return await q.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    private static async Task SetFlagAsync(SqliteConnection conn, string key, string value, string now, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO app_flags(key, value, updated_at) VALUES($k,$v,$t) ON CONFLICT(key) DO UPDATE SET value=excluded.value, updated_at=excluded.updated_at";
        cmd.Parameters.AddWithValue("$k", key); cmd.Parameters.AddWithValue("$v", value); cmd.Parameters.AddWithValue("$t", now);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<(int Days, int Hours)> RetentionAsync(SqliteConnection conn, CancellationToken ct)
    {
        var d = await FlagAsync(conn, "storage_retention_days", ct).ConfigureAwait(false);
        var h = await FlagAsync(conn, "storage_retention_hours", ct).ConfigureAwait(false);
        var days = int.TryParse(d, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dv) ? Math.Clamp(dv, 0, 30) : 7;
        var hours = int.TryParse(h, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hv) ? Math.Clamp(hv, 0, 23) : 0;
        return (days, hours);
    }

    private async Task<JsonObject> StatsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var (days, hours) = await RetentionAsync(conn, ct).ConfigureAwait(false);
        long totalFiles = 0, totalSize = 0;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(size),0) FROM files WHERE deleted_at='' AND path<>''";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false)) { totalFiles = r.GetInt64(0); totalSize = r.GetInt64(1); }
        }
        var samples = new JsonArray();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, original_name, size, created_at FROM files WHERE deleted_at='' AND path<>'' ORDER BY created_at DESC, id DESC LIMIT 5";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                samples.Add(new JsonObject { ["id"] = r.GetString(0), ["original_name"] = r.GetString(1), ["size"] = r.GetInt64(2), ["created_at"] = r.GetString(3) });
        }
        long liveTasks = 0; var liveByStatus = new JsonObject();
        await using (var cmd = conn.CreateCommand())
        {
            var marks = string.Join(",", ActiveStatuses.Select((_, i) => "$s" + i));
            cmd.CommandText = $"SELECT status, COUNT(*) FROM orders WHERE status IN ({marks}) GROUP BY status";
            for (var i = 0; i < ActiveStatuses.Length; i++) cmd.Parameters.AddWithValue("$s" + i, ActiveStatuses[i]);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) { var c = r.GetInt64(1); liveTasks += c; liveByStatus[r.GetString(0)] = c; }
        }
        return new JsonObject
        {
            ["success"] = true, ["message"] = "ok", ["code"] = "OK", ["total_files"] = totalFiles, ["total_size"] = totalSize,
            ["total_size_display"] = DisplaySize(totalSize), ["retention_days"] = days, ["retention_hours"] = hours,
            ["samples"] = samples, ["live_tasks"] = liveTasks, ["live_by_status"] = liveByStatus,
        };
    }

    public async Task<ServiceResult> GetStorageAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        return new ServiceResult(200, await StatsAsync(conn, ct).ConfigureAwait(false));
    }

    public async Task<ServiceResult> SaveStorageAsync(JsonObject data, CancellationToken ct = default)
    {
        var days = data["retention_days"] is null || data["retention_days"]!.ToString().Length == 0 ? (int?)null : (int.TryParse(data["retention_days"]!.ToString().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : -1);
        var hours = data["retention_hours"] is null || data["retention_hours"]!.ToString().Length == 0 ? (int?)null : (int.TryParse(data["retention_hours"]!.ToString().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ? h : -1);
        if (days is null && hours is null) return Fail(400, "请提供 retention_days 或 retention_hours");
        if (days is < 0 or > 30) return Fail(400, "retention_days 范围 0-30");
        if (hours is < 0 or > 23) return Fail(400, "retention_hours 范围 0-23");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        if (days is not null) await SetFlagAsync(conn, "storage_retention_days", days.Value.ToString(CultureInfo.InvariantCulture), NowText(), ct).ConfigureAwait(false);
        if (hours is not null) await SetFlagAsync(conn, "storage_retention_hours", hours.Value.ToString(CultureInfo.InvariantCulture), NowText(), ct).ConfigureAwait(false);
        return new ServiceResult(200, await StatsAsync(conn, ct).ConfigureAwait(false));
    }

    public async Task<ServiceResult> CleanupStorageAsync(JsonObject? data, CancellationToken ct = default)
    {
        data ??= new JsonObject();
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var (days, hours) = await RetentionAsync(conn, ct).ConfigureAwait(false);
        var force = data["force"] is not null && (data["force"]!.ToJsonString().Trim('"').ToLowerInvariant() is "1" or "true");
        if (data["retention_days"] is not null && int.TryParse(data["retention_days"]!.ToJsonString().Trim('"'), out var rd) && rd is >= 0 and <= 30) days = rd;
        if (data["retention_hours"] is not null && int.TryParse(data["retention_hours"]!.ToJsonString().Trim('"'), out var rh) && rh is >= 0 and <= 23) hours = rh;
        var totalHours = days * 24 + hours;
        if (totalHours <= 0 && !force) return Fail(400, "当前保留期为立即删除模式；请明确 force=true 才清理历史文件");
        var cutoff = Now.AddHours(-totalHours).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var candidates = new List<(string Id, string Path, long Size)>();
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT id, path, size FROM files WHERE deleted_at='' AND path<>'' AND created_at < $cut ORDER BY created_at";
            q.Parameters.AddWithValue("$cut", cutoff);
            await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) candidates.Add((r.GetString(0), r.GetString(1), r.GetInt64(2)));
        }
        long deleted = 0, deletedBytes = 0; var live = ActiveStatuses;
        // 正在活跃订单中引用的文件绝不删除（live_tasks_deleted 恒 0）
        var activeFileIds = new HashSet<string>(StringComparer.Ordinal);
        await using (var q = conn.CreateCommand())
        {
            var marks = string.Join(",", live.Select((_, i) => "$s" + i));
            q.CommandText = $"SELECT DISTINCT file_id FROM order_files WHERE file_id IS NOT NULL AND file_id<>'' AND status IN ({marks}) UNION SELECT DISTINCT file_id FROM orders WHERE file_id IS NOT NULL AND file_id<>'' AND status IN ({marks})";
            for (var i = 0; i < live.Length; i++) q.Parameters.AddWithValue("$s" + i, live[i]);
            await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) activeFileIds.Add(r.GetString(0));
        }
        foreach (var file in candidates)
        {
            if (activeFileIds.Contains(file.Id)) continue;
            await using (var upd = conn.CreateCommand())
            {
                upd.CommandText = "UPDATE files SET deleted_at=$t, path='' WHERE id=$id AND deleted_at=''";
                upd.Parameters.AddWithValue("$t", NowText()); upd.Parameters.AddWithValue("$id", file.Id);
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            try { if (File.Exists(file.Path)) File.Delete(file.Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            deleted++; deletedBytes += file.Size;
            await _audit.RecordAsync("delete", "ok", file.Id, "", "storage-cleanup", ct: ct).ConfigureAwait(false);
        }
        // 清空/清理后同步清理 local_thumbs 下删空的订单子目录（不碰非空目录）。
        var localThumbDirsRemoved = LocalThumbsGovernance.RemoveEmptySubdirectories(LocalThumbRoot(), ct);
        var stats = await StatsAsync(conn, ct).ConfigureAwait(false);
        stats["success"] = true; stats["message"] = $"已清理 {deleted} 个过期文件"; stats["deleted_count"] = deleted;
        stats["deleted_size_display"] = DisplaySize(deletedBytes); stats["live_tasks_deleted"] = 0;
        stats["local_thumb_dirs_removed"] = localThumbDirsRemoved;
        return new ServiceResult(200, stats);
    }

    // ==================== admin/security ====================

    private static readonly (string Key, long Min, long Max, long Default)[] SecurityFields =
    {
        ("user_quota_mb", 0, 1024 * 1024, 2048), ("publisher_quota_mb", 0, 1024 * 1024, 2048),
        ("disk_min_free_mb", 0, 1024 * 1024, 5120), ("queued_timeout_hours", 1, 8760, 24),
        ("upload_rate_limit", 1, 100000, 20), ("submit_order_rate_limit", 1, 100000, 20),
        ("device_login_rate_limit", 1, 100000, 20), ("redeem_rate_limit", 1, 100000, 10), ("log_report_rate_limit", 1, 100000, 30),
    };

    private static async Task<JsonObject> SecurityAsync(SqliteConnection conn, CancellationToken ct)
    {
        var current = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var f in SecurityFields) current[f.Key] = f.Default;
        var raw = await FlagAsync(conn, "security_config", ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                if (JsonNode.Parse(raw) is JsonObject saved)
                    foreach (var f in SecurityFields)
                        if (saved[f.Key] is not null && long.TryParse(saved[f.Key]!.ToJsonString().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) current[f.Key] = v;
            }
            catch (System.Text.Json.JsonException) { }
        }
        var obj = new JsonObject();
        foreach (var f in SecurityFields) obj[f.Key] = current[f.Key];
        return obj;
    }

    public async Task<ServiceResult> GetSecurityAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var security = await SecurityAsync(conn, ct).ConfigureAwait(false);
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "ok", ["security"] = security });
    }

    public async Task<ServiceResult> SaveSecurityAsync(JsonObject data, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var security = await SecurityAsync(conn, ct).ConfigureAwait(false);
        var changed = 0;
        foreach (var f in SecurityFields)
        {
            if (!data.TryGetPropertyValue(f.Key, out var node) || node is null) continue;
            var raw = node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node.ToJsonString();
            if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < f.Min || value > f.Max)
                return Fail(400, $"{f.Key} 必须是 {f.Min}-{f.Max} 的整数");
            security[f.Key] = value; changed++;
        }
        if (changed == 0) return Fail(400, "没有可更新的安全配置字段");
        await SetFlagAsync(conn, "security_config", security.ToJsonString(), NowText(), ct).ConfigureAwait(false);
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "安全配置已保存", ["security"] = security.DeepClone() });
    }
}
