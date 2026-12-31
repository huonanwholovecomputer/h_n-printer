using System.Globalization;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Hn.Backend.Files;
using Hn.Backend.Orders;

namespace Hn.Backend.Scheduler;

/// <summary>定时写任务基类：仅在 SchedulerBackgroundService 取得单实例租约后调用（关闭/standby 不执行）。</summary>
public abstract class ScheduledJobBase : IScheduledWriteJob
{
    protected static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    protected readonly SqliteConnectionFactory Factory;
    protected readonly BackendOptions Options;
    protected readonly TimeProvider Clock;
    public abstract string Name { get; }
    public int LastAffected { get; protected set; }
    public long RunCount { get; private set; }
    protected DateTimeOffset Now => Clock.GetUtcNow().ToOffset(Beijing);
    protected string NowText() => Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    protected ScheduledJobBase(SqliteConnectionFactory factory, BackendOptions options, TimeProvider? clock = null)
    { Factory = factory; Options = options; Clock = clock ?? TimeProvider.System; }
    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        RunCount++;
        LastAffected = await RunCoreAsync(cancellationToken).ConfigureAwait(false);
    }
    protected abstract Task<int> RunCoreAsync(CancellationToken ct);
    protected static async Task<string?> FlagAsync(Microsoft.Data.Sqlite.SqliteConnection conn, Microsoft.Data.Sqlite.SqliteTransaction? tx, string key, CancellationToken ct)
    {
        await using var q = conn.CreateCommand(); q.Transaction = tx; q.CommandText = "SELECT value FROM app_flags WHERE key=$k"; q.Parameters.AddWithValue("$k", key);
        return await q.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }
}

/// <summary>过期文件/保留期清理：仅删已过保留期且不被活跃订单引用的文件，写 file_audit（storage-cleanup）。</summary>
public sealed class ExpiredFilesCleanupJob : ScheduledJobBase
{
    public const string JobName = "expired-files-cleanup";
    public override string Name => JobName;
    public ExpiredFilesCleanupJob(SqliteConnectionFactory factory, BackendOptions options, TimeProvider? clock = null) : base(factory, options, clock) { }

    protected override async Task<int> RunCoreAsync(CancellationToken ct)
    {
        await using var conn = await Factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        int globalHours = 168;
        var daysRaw = await FlagAsync(conn, null, "storage_retention_days", ct).ConfigureAwait(false);
        var hoursRaw = await FlagAsync(conn, null, "storage_retention_hours", ct).ConfigureAwait(false);
        if (daysRaw is not null || hoursRaw is not null)
        {
            globalHours = (int.TryParse(daysRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? Math.Clamp(d, 0, 30) : 0) * 24
                + (int.TryParse(hoursRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ? Math.Clamp(h, 0, 23) : 0);
        }
        var liveStatuses = new[] { "queued", "printing", "accepted", "reserved", "scheduled", "waiting", "downloading" };
        var activeFileIds = new HashSet<string>(StringComparer.Ordinal);
        await using (var q = conn.CreateCommand())
        {
            var marks = string.Join(",", liveStatuses.Select((_, i) => "$s" + i));
            q.CommandText = $"SELECT DISTINCT file_id FROM order_files WHERE file_id IS NOT NULL AND file_id<>'' AND status IN ({marks}) UNION SELECT DISTINCT file_id FROM orders WHERE file_id IS NOT NULL AND file_id<>'' AND status IN ({marks})";
            for (var i = 0; i < liveStatuses.Length; i++) q.Parameters.AddWithValue("$s" + i, liveStatuses[i]);
            await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) activeFileIds.Add(r.GetString(0));
        }
        var rows = new List<(string Id, string Path, long Size, string CreatedAt, int RetentionHours)>();
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT id, path, size, created_at, COALESCE(retention_hours,0) FROM files WHERE deleted_at='' AND path<>''";
            await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) rows.Add((r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.IsDBNull(4) ? 0 : r.GetInt32(4)));
        }
        var now = Now;
        var affected = 0;
        foreach (var row in rows)
        {
            if (activeFileIds.Contains(row.Id)) continue;
            if (!DateTime.TryParseExact(row.CreatedAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var created)) continue;
            var createdLocal = new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Unspecified), Beijing);
            double retention = row.RetentionHours switch { -1 => 0, > 0 => Math.Min(row.RetentionHours, 168), _ => globalHours };
            if (now < createdLocal.AddHours(retention)) continue;
            await using (var upd = conn.CreateCommand())
            {
                upd.CommandText = "UPDATE files SET deleted_at=$t, path='' WHERE id=$id AND deleted_at=''";
                upd.Parameters.AddWithValue("$t", NowText()); upd.Parameters.AddWithValue("$id", row.Id);
                if (await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0) continue;
            }
            try { if (File.Exists(row.Path)) File.Delete(row.Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            await using (var log = conn.CreateCommand())
            {
                log.CommandText = "INSERT INTO file_audit(ts, action, result, file_id, openid, actor, ip, ext) VALUES($t,'delete','ok',$id,'','storage-cleanup','',$ext)";
                log.Parameters.AddWithValue("$t", Now.ToOffset(Beijing).ToString("yyyy-MM-ddTHH:mm:ss+08:00", CultureInfo.InvariantCulture));
                log.Parameters.AddWithValue("$id", row.Id); log.Parameters.AddWithValue("$ext", Path.GetExtension(row.Path));
                await log.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            affected++;
        }
        // 即使用旧 job 也统一清理本地单缩略图（目录 + local_order_thumbs），与保留期同一口径。
        var thumbsAffected = 0;
        try
        {
            var (days, hours) = await LocalThumbsGovernance.ResolveRetentionAsync(Factory, Options, ct).ConfigureAwait(false);
            var pruneNow = Now;
            thumbsAffected += LocalThumbsGovernance.PruneDirectories(LocalThumbsGovernance.Root(Options), days, hours, pruneNow, LocalThumbsGovernance.DefaultMaxOrders);
            thumbsAffected += await LocalThumbsGovernance.PruneDatabaseAsync(Factory, days, hours, pruneNow, LocalThumbsGovernance.DefaultMaxOrders, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException
                                              or InvalidOperationException or ArgumentException or NotSupportedException)
        {
        }
        return affected + thumbsAffected;
    }
}

/// <summary>
/// 本地单云端缩略图清理：&lt;UploadDirectory&gt;/local_thumbs 目录 + SQLite local_order_thumbs，
/// 保留期优先 app_flags、其次 retention_config.json、默认 7 天 0 小时；ttl=0 不按时间删，只做 900 单封顶。
/// </summary>
public sealed class LocalThumbsCleanupJob : ScheduledJobBase
{
    public const string JobName = "local-thumbs-cleanup";
    public override string Name => JobName;
    public LocalThumbsCleanupJob(SqliteConnectionFactory factory, BackendOptions options, TimeProvider? clock = null) : base(factory, options, clock) { }

    protected override async Task<int> RunCoreAsync(CancellationToken ct)
    {
        var now = Now;
        var (days, hours) = await LocalThumbsGovernance.ResolveRetentionAsync(Factory, Options, ct).ConfigureAwait(false);
        var directoriesRemoved = 0;
        try
        {
            directoriesRemoved = LocalThumbsGovernance.PruneDirectories(LocalThumbsGovernance.Root(Options), days, hours, now, LocalThumbsGovernance.DefaultMaxOrders);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or InvalidOperationException or ArgumentException or NotSupportedException)
        {
        }
        var groupsRemoved = 0;
        try
        {
            groupsRemoved = await LocalThumbsGovernance.PruneDatabaseAsync(Factory, days, hours, now, LocalThumbsGovernance.DefaultMaxOrders, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException
                                              or InvalidOperationException or ArgumentException or NotSupportedException)
        {
        }
        return directoriesRemoved + groupsRemoved;
    }
}

/// <summary>超时任务回收：超时未领取/未推进的预约任务标 timeout，并释放领取记录、重算父单聚合。</summary>
public sealed class TimeoutTasksReclaimJob : ScheduledJobBase
{
    public const string JobName = "timeout-tasks-reclaim";
    public override string Name => JobName;
    public TimeoutTasksReclaimJob(SqliteConnectionFactory factory, BackendOptions options, TimeProvider? clock = null) : base(factory, options, clock) { }

    protected override async Task<int> RunCoreAsync(CancellationToken ct)
    {
        await using var conn = await Factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        int hours = 24;
        var raw = await FlagAsync(conn, null, "security_config", ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try { if (JsonNode.Parse(raw) is JsonObject o && o["queued_timeout_hours"] is not null && int.TryParse(o["queued_timeout_hours"]!.ToJsonString().Trim('"'), out var v) && v > 0) hours = v; }
            catch (System.Text.Json.JsonException) { }
        }
        var cutoff = Now.AddHours(-hours).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var targets = new List<(long Id, long OrderId)>();
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = """
                SELECT id, order_id FROM order_files
                WHERE (status='queued' AND created_at < $cut AND COALESCE(locked_at,'')='')
                   OR (status='scheduled' AND (CASE WHEN COALESCE((SELECT o.scheduled_at FROM orders o WHERE o.id=order_files.order_id),'')<>''
                                                       THEN (SELECT o.scheduled_at FROM orders o WHERE o.id=order_files.order_id)
                                                       ELSE order_files.created_at END) < $cut AND COALESCE(locked_at,'')='')
                   OR (status IN ('printing','accepted') AND COALESCE(locked_at,'')<>'' AND locked_at < $cut)
                """;
            q.Parameters.AddWithValue("$cut", cutoff);
            await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) targets.Add((r.GetInt64(0), r.GetInt64(1)));
        }
        if (targets.Count == 0) return 0;
        await using var tx = conn.BeginTransaction(deferred: false);
        var parents = new HashSet<long>();
        foreach (var (id, orderId) in targets)
        {
            await using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE order_files SET status='timeout', reject_reason='timeout', locked_at='' WHERE id=$id AND status IN ('queued','scheduled','printing','accepted')";
                upd.Parameters.AddWithValue("$id", id);
                if (await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0) { parents.Add(orderId); }
            }
            await using (var del = conn.CreateCommand())
            {
                del.Transaction = tx; del.CommandText = "DELETE FROM order_claims WHERE order_file_id=$id"; del.Parameters.AddWithValue("$id", id);
                await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        foreach (var orderId in parents)
        {
            var statuses = new List<string>();
            await using (var q = conn.CreateCommand())
            {
                q.Transaction = tx; q.CommandText = "SELECT status FROM order_files WHERE order_id=$o"; q.Parameters.AddWithValue("$o", orderId);
                await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false)) statuses.Add(r.GetString(0));
            }
            var aggregated = OrderStatusRules.Aggregate(statuses);
            if (aggregated is null) continue;
            await using var uo = conn.CreateCommand();
            uo.Transaction = tx; uo.CommandText = "UPDATE orders SET status=$s WHERE id=$o"; uo.Parameters.AddWithValue("$s", aggregated); uo.Parameters.AddWithValue("$o", orderId);
            await uo.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return targets.Count;
    }
}

/// <summary>过期下载令牌清理：删除过期超过 1 天的 download_grants（下载码记录保留不删）。</summary>
public sealed class ExpiredDownloadTokensCleanupJob : ScheduledJobBase
{
    public const string JobName = "expired-download-tokens-cleanup";
    public override string Name => JobName;
    public ExpiredDownloadTokensCleanupJob(SqliteConnectionFactory factory, BackendOptions options, TimeProvider? clock = null) : base(factory, options, clock) { }

    protected override async Task<int> RunCoreAsync(CancellationToken ct)
    {
        await using var conn = await Factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var cutoff = Now.AddDays(-1).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM download_grants WHERE expires_at<>'' AND expires_at < $cut";
        cmd.Parameters.AddWithValue("$cut", cutoff);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
