using System.Globalization;
using Hn.Backend.Data;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Scheduler;

/// <summary>可调度定时写任务（订单清理/超时/保留期等未来接入点）；只有调度主权实例可执行。</summary>
public interface IScheduledWriteJob
{
    string Name { get; }
    Task ExecuteAsync(CancellationToken cancellationToken);
}

public enum LeaseAcquireResult { Acquired, DeniedEnabledFalse, HeldByOther }

/// <summary>SQLite 单调度租约：同一数据库只允许一个实例拥有主权（原子 upsert 条件更新）。</summary>
public sealed class SchedulerLeaseStore
{
    private readonly SqliteConnectionFactory _factory;
    public const string DefaultLeaseName = "single-scheduler";
    public SchedulerLeaseStore(SqliteConnectionFactory factory) => _factory = factory;

    public async Task<LeaseAcquireResult> TryAcquireAsync(string ownerId, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId)) throw new ArgumentException("ownerId 不能为空", nameof(ownerId));
        if (ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var expires = now + (long)ttl.TotalMilliseconds;
        await using var connection = await _factory.OpenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var tx = connection.BeginTransaction(deferred: false);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO _hn_scheduler_lease(name, owner_id, expires_at) VALUES($name, $owner, $expires)
            ON CONFLICT(name) DO UPDATE SET owner_id=excluded.owner_id, expires_at=excluded.expires_at
            WHERE _hn_scheduler_lease.owner_id=excluded.owner_id OR _hn_scheduler_lease.expires_at <= $now;
            """;
        cmd.Parameters.AddWithValue("$name", DefaultLeaseName);
        cmd.Parameters.AddWithValue("$owner", ownerId);
        cmd.Parameters.AddWithValue("$expires", expires);
        cmd.Parameters.AddWithValue("$now", now);
        var changed = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed > 0 ? LeaseAcquireResult.Acquired : LeaseAcquireResult.HeldByOther;
    }

    public async Task ReleaseAsync(string ownerId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _factory.OpenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM _hn_scheduler_lease WHERE name=$name AND owner_id=$owner";
        cmd.Parameters.AddWithValue("$name", DefaultLeaseName);
        cmd.Parameters.AddWithValue("$owner", ownerId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> ReadOwnerAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _factory.OpenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT owner_id FROM _hn_scheduler_lease WHERE name=$name AND expires_at > $now";
        cmd.Parameters.AddWithValue("$name", DefaultLeaseName);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }
}

/// <summary>
/// 单调度主权开关（BackgroundService）：Enabled 默认 false（只读/不跑任何定时写）。
/// 即使配置开启，也必须在 SQLite 取得唯一主权租约后才执行 IScheduledWriteJob；双实例只有一个生效。
/// </summary>
public sealed class SchedulerBackgroundService : BackgroundService
{
    private readonly BackendOptions _options;
    private readonly SchedulerLeaseStore _leases;
    private readonly IReadOnlyList<IScheduledWriteJob> _jobs;
    private readonly Action<string>? _log;
    private int _leaseHeld;
    private long _lastTickAtUnixMs;
    private int _ticks;
    private int _jobRuns;

    public bool Enabled => _options.SchedulerEnabled;
    public string InstanceId => _options.SchedulerInstanceId;
    public bool LeaseHeld => Volatile.Read(ref _leaseHeld) == 1;
    public int Ticks => Volatile.Read(ref _ticks);
    public int JobRuns => Volatile.Read(ref _jobRuns);

    public SchedulerBackgroundService(
        SqliteConnectionFactory factory,
        BackendOptions options,
        IEnumerable<IScheduledWriteJob>? jobs = null,
        Action<string>? log = null)
    {
        _options = options;
        _leases = new SchedulerLeaseStore(factory);
        _jobs = (jobs ?? Array.Empty<IScheduledWriteJob>()).ToList();
        _log = log;
    }

    /// <summary>执行一个调度周期；返回是否真正执行了任务。关闭时绝不访问租约/任务。</summary>
    public async Task<bool> ExecuteTickAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _lastTickAtUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (!_options.SchedulerEnabled)
        {
            Volatile.Write(ref _leaseHeld, 0);
            return false;
        }
        var lease = await _leases.TryAcquireAsync(_options.SchedulerInstanceId, _options.SchedulerLeaseTtl, cancellationToken).ConfigureAwait(false);
        if (lease != LeaseAcquireResult.Acquired)
        {
            Volatile.Write(ref _leaseHeld, 0);
            _log?.Invoke("scheduler standby: single-instance lease held elsewhere");
            return false;
        }
        Volatile.Write(ref _leaseHeld, 1);
        Interlocked.Increment(ref _ticks);
        foreach (var job in _jobs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await job.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _jobRuns);
        }
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.SchedulerEnabled)
        {
            _log?.Invoke("scheduler disabled by configuration; no timed writes registered");
            return;
        }
        var interval = _options.SchedulerInterval <= TimeSpan.Zero ? TimeSpan.FromSeconds(60) : _options.SchedulerInterval;
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try { await ExecuteTickAsync(stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception exception) when (exception is SqliteException or IOException)
                {
                    _log?.Invoke("scheduler tick transient failure: " + exception.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            if (Volatile.Read(ref _leaseHeld) == 1)
            {
                try { await _leases.ReleaseAsync(_options.SchedulerInstanceId, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception exception) when (exception is SqliteException or IOException or ObjectDisposedException) { }
                Volatile.Write(ref _leaseHeld, 0);
            }
        }
    }
}
