using System.Diagnostics;
using System.Text.Json.Serialization;
using Hn.Backend.Data;
using Hn.Backend.Scheduler;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Runtime;

public sealed record DbHealthSnapshot(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("journal_mode")] string JournalMode,
    [property: JsonPropertyName("wal_active")] bool WalActive,
    [property: JsonPropertyName("busy_timeout_ms")] int BusyTimeoutMs,
    [property: JsonPropertyName("foreign_keys")] bool ForeignKeys,
    [property: JsonPropertyName("schema_version")] int SchemaVersion);

public sealed record SchedulerHealthSnapshot(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("single_owner")] bool SingleOwner,
    [property: JsonPropertyName("lease_held")] bool LeaseHeld,
    [property: JsonPropertyName("interval_seconds")] double IntervalSeconds,
    [property: JsonPropertyName("ticks")] int Ticks,
    [property: JsonPropertyName("job_runs")] int JobRuns);

public sealed record MemoryHealthSnapshot(
    [property: JsonPropertyName("budget_bytes")] long BudgetBytes,
    [property: JsonPropertyName("reserved_bytes")] long ReservedBytes,
    [property: JsonPropertyName("working_set_bytes")] long WorkingSetBytes,
    [property: JsonPropertyName("max_concurrent_conversions")] int MaxConcurrentConversions,
    [property: JsonPropertyName("active_conversions")] int ActiveConversions);

public sealed record BackendHealthSnapshot(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("service")] string Service,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("runtime")] string Runtime,
    [property: JsonPropertyName("pid")] int Pid,
    [property: JsonPropertyName("utc_time")] string UtcTime,
    [property: JsonPropertyName("db")] DbHealthSnapshot Db,
    [property: JsonPropertyName("scheduler")] SchedulerHealthSnapshot Scheduler,
    [property: JsonPropertyName("memory")] MemoryHealthSnapshot Memory);

/// <summary>健康快照：只暴露运行态/版本/模式，不返回数据库路径、连接串、环境变量、令牌或密钥。</summary>
public sealed class BackendHealthService
{
    private readonly SqliteConnectionFactory _factory;
    private readonly BackendOptions _options;
    private readonly SchedulerBackgroundService _scheduler;
    private readonly MemoryBudgetGate _memory;

    public BackendHealthService(SqliteConnectionFactory factory, BackendOptions options, SchedulerBackgroundService scheduler, MemoryBudgetGate memory)
    {
        _factory = factory;
        _options = options;
        _scheduler = scheduler;
        _memory = memory;
    }

    public async Task<BackendHealthSnapshot> GetAsync(CancellationToken cancellationToken = default)
    {
        DbHealthSnapshot db;
        try
        {
            await using var connection = await _factory.OpenAsync(readOnly: true, cancellationToken).ConfigureAwait(false);
            var info = await SqliteDatabase.InspectConnectionAsync(connection, _factory.BusyTimeoutMs, cancellationToken).ConfigureAwait(false);
            db = new DbHealthSnapshot(true, info.JournalMode, info.JournalMode == "wal", info.BusyTimeoutMs, info.ForeignKeys, info.SchemaVersion);
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
        {
            db = new DbHealthSnapshot(false, "unavailable", false, _factory.BusyTimeoutMs, false, 0);
        }
        var status = db.Ok && db.WalActive ? "ok" : "degraded";
        var process = Process.GetCurrentProcess();
        return new BackendHealthSnapshot(
            status, "hn-backend", _options.ServiceVersion, $"net{Environment.Version.Major}", Environment.ProcessId,
            DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"), db,
            new SchedulerHealthSnapshot(_options.SchedulerEnabled, _options.SchedulerEnabled, _scheduler.LeaseHeld, _options.SchedulerInterval.TotalSeconds, _scheduler.Ticks, _scheduler.JobRuns),
            new MemoryHealthSnapshot(_memory.MaxBytes, _memory.ReservedBytes, process.WorkingSet64, _memory.MaxConcurrent, _memory.Active));
    }
}
