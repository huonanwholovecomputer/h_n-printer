using System.Diagnostics;
using System.Text.Json;
using Hn.Backend.Data;
using Hn.Backend.Runtime;
using Hn.Backend.Scheduler;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Hn.Backend.Tests;

public class BackendInfrastructureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-backend-p4a-" + Guid.NewGuid().ToString("N"));

    public BackendInfrastructureTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private BackendOptions Options(string name = "db.sqlite", bool scheduler = false) => new()
    {
        DatabasePath = Path.Combine(_root, name),
        ConversionLockDirectory = Path.Combine(_root, "locks"),
        BusyTimeoutMs = 5000,
        SchedulerEnabled = scheduler,
        SchedulerInterval = TimeSpan.FromMilliseconds(10),
    };

    private static async Task<(SqliteConnectionFactory factory, SqliteRuntimeInfo info)> InitAsync(BackendOptions options)
    {
        var factory = new SqliteConnectionFactory(options.DatabasePath, options.BusyTimeoutMs);
        var info = await SqliteDatabase.InitializeAsync(factory);
        return (factory, info);
    }

    [Fact]
    public async Task Initialize_enforces_wal_timeout_foreign_keys_and_idempotent_migrations()
    {
        var options = Options();
        var (factory, info) = await InitAsync(options);
        Assert.Equal("wal", info.JournalMode);
        Assert.Equal(5000, info.BusyTimeoutMs);
        Assert.True(info.ForeignKeys);
        Assert.Equal(2, info.SchemaVersion);
        Assert.Contains("_hn_scheduler_lease", info.Tables);
        Assert.Contains("orders", info.Tables);
        Assert.Contains("order_files", info.Tables);
        Assert.Contains("_hn_schema_migrations", info.Tables);

        Assert.Equal(0, await SqliteMigrator.ApplyAsync(factory, BackendMigrations.All));
        var again = await SqliteDatabase.InitializeAsync(factory);
        Assert.Equal(2, again.SchemaVersion);
        Assert.Contains("license_keys", again.Tables);
        Assert.Contains("device_tokens", again.Tables);
        Assert.Contains("user_removal_records", again.Tables);
        var names = await SqliteDatabase.ReadTableNamesReadOnlyAsync(options.DatabasePath);
        Assert.Contains("users", names);
        Assert.Equal("wal", again.JournalMode);

        await using var connection = await factory.OpenAsync();
        await using var fk = connection.CreateCommand();
        fk.CommandText = "INSERT INTO order_files(order_id,file_name,status,created_at) VALUES(999,'TEST.pdf','queued','2026-12-21 08:00:00')";
        await Assert.ThrowsAsync<SqliteException>(() => fk.ExecuteNonQueryAsync());
        await Assert.ThrowsAsync<FileNotFoundException>(() => SqliteDatabase.ReadTableNamesReadOnlyAsync(Path.Combine(_root, "missing.db")));
        Assert.False(File.Exists(Path.Combine(_root, "missing.db")));
    }

    [Fact]
    public async Task Concurrent_writers_and_readers_hit_zero_sqlite_busy()
    {
        var options = Options("concurrent.sqlite");
        var (factory, _) = await InitAsync(options);
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        var writers = Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            try
            {
                for (var i = 0; i < 25; i++)
                {
                    await using var connection = await factory.OpenAsync();
                    await using var tx = connection.BeginTransaction(deferred: false);
                    await using var cmd = connection.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO orders(file,copies,status,created_at) VALUES($f,1,'sent',$t)";
                    cmd.Parameters.AddWithValue("$f", $"TEST-{worker}-{i}.pdf");
                    cmd.Parameters.AddWithValue("$t", "2026-12-21 08:00:00");
                    await cmd.ExecuteNonQueryAsync();
                    await tx.CommitAsync();
                }
            }
            catch (Exception exception) { errors.Add(exception); }
        })).ToArray();
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            try
            {
                for (var i = 0; i < 60; i++)
                {
                    await using var connection = await factory.OpenAsync();
                    await using var cmd = connection.CreateCommand();
                    cmd.CommandText = "SELECT COUNT(*) FROM orders";
                    await cmd.ExecuteScalarAsync();
                    await Task.Yield();
                }
            }
            catch (Exception exception) { errors.Add(exception); }
        })).ToArray();
        await Task.WhenAll(writers.Concat(readers));
        Assert.Empty(errors);
        await using var verify = await factory.OpenAsync();
        await using var count = verify.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM orders";
        Assert.Equal(200L, Convert.ToInt64(await count.ExecuteScalarAsync()));
        var after = await SqliteDatabase.InspectAsync(factory);
        Assert.Equal("wal", after.JournalMode);
    }

    private sealed class CountingJob : IScheduledWriteJob
    {
        private readonly SqliteConnectionFactory _factory;
        public int Calls { get; private set; }
        public string Name => "TEST-cleanup";
        public CountingJob(SqliteConnectionFactory factory) => _factory = factory;
        public async Task ExecuteAsync(CancellationToken cancellationToken)
        {
            Calls++;
            await using var conn = await _factory.OpenAsync(cancellationToken: cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO app_flags(key,value,updated_at) VALUES('TEST-job-run','1','2026-12-21 08:00:00') ON CONFLICT(key) DO UPDATE SET value=CAST(CAST(value AS INTEGER)+1 AS TEXT)";
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task Scheduler_switch_off_never_executes_timed_writes_even_in_background()
    {
        var options = Options("scheduler-off.sqlite", scheduler: false);
        var (factory, _) = await InitAsync(options);
        var job = new CountingJob(factory);
        var scheduler = new SchedulerBackgroundService(factory, options, new IScheduledWriteJob[] { job });
        Assert.False(scheduler.Enabled);
        Assert.False(await scheduler.ExecuteTickAsync());
        Assert.Equal(0, job.Calls);
        Assert.Equal(0, scheduler.JobRuns);
        await scheduler.StartAsync(CancellationToken.None);
        await Task.Delay(120);
        await scheduler.StopAsync(CancellationToken.None);
        scheduler.Dispose();
        Assert.Equal(0, job.Calls);
        Assert.Equal(0, scheduler.JobRuns);
        await using var conn = await factory.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM app_flags";
        Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task Scheduler_enabled_has_single_owner_lease_and_standby_does_nothing()
    {
        var optionsA = Options("scheduler-on.sqlite", scheduler: true) with { SchedulerInstanceId = "TEST-A", SchedulerLeaseTtl = TimeSpan.FromSeconds(30) };
        var (factory, _) = await InitAsync(optionsA);
        var optionsB = optionsA with { SchedulerInstanceId = "TEST-B" };
        var jobA = new CountingJob(factory);
        var jobB = new CountingJob(factory);
        var a = new SchedulerBackgroundService(factory, optionsA, new IScheduledWriteJob[] { jobA });
        var b = new SchedulerBackgroundService(factory, optionsB, new IScheduledWriteJob[] { jobB });
        Assert.True(await a.ExecuteTickAsync());
        Assert.True(a.LeaseHeld);
        Assert.Equal(1, jobA.Calls);
        Assert.False(await b.ExecuteTickAsync());
        Assert.False(b.LeaseHeld);
        Assert.Equal(0, jobB.Calls);
        Assert.Equal("TEST-A", await new SchedulerLeaseStore(factory).ReadOwnerAsync());
        await new SchedulerLeaseStore(factory).ReleaseAsync("TEST-A");
        Assert.True(await b.ExecuteTickAsync());
        Assert.Equal(1, jobB.Calls);
        Assert.Equal("TEST-B", await new SchedulerLeaseStore(factory).ReadOwnerAsync());
        await new SchedulerLeaseStore(factory).ReleaseAsync("TEST-B");
    }

    [Fact]
    public void Memory_budget_defaults_2gb_and_rejects_over_concurrency_or_budget()
    {
        Assert.Equal(2L * 1024 * 1024 * 1024, new MemoryBudgetGate().MaxBytes);
        var gate = new MemoryBudgetGate(maxBytes: 1000, maxConcurrent: 1);
        var first = gate.TryAcquire(600);
        Assert.NotNull(first);
        Assert.Null(gate.TryAcquire(100));
        first!.Dispose();
        first.Dispose();
        var tooBig = gate.TryAcquire(1001);
        Assert.Null(tooBig);
        Assert.Equal(0, gate.Active);
        var second = gate.TryAcquire(900);
        Assert.NotNull(second);
        Assert.Equal(900, gate.ReservedBytes);
        second!.Dispose();
        Assert.Equal(0, gate.ReservedBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => gate.TryAcquire(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryBudgetGate(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryBudgetGate(100, 0));
    }

    [Fact]
    public async Task Cross_process_conversion_lock_excludes_same_and_child_process_until_released()
    {
        var lockDir = Path.Combine(_root, "locks");
        var gate = new CrossProcessConversionLock(lockDir);
        var key = CrossProcessConversionLock.SofficeKey(" TEST-Preview-Docx ");
        await Assert.ThrowsAsync<ArgumentException>(() => gate.TryAcquireAsync("  ", TimeSpan.Zero));
        var first = await gate.TryAcquireAsync(key, TimeSpan.Zero);
        Assert.NotNull(first);
        Assert.True(first!.IsHeld);
        Assert.Null(await gate.TryAcquireAsync(key.ToUpperInvariant(), TimeSpan.FromMilliseconds(40)));
        await first.DisposeAsync();
        await first.DisposeAsync();
        Assert.False(first.IsHeld);
        var parent = await gate.TryAcquireAsync(key, TimeSpan.Zero);
        Assert.NotNull(parent);

        var backendDll = FindBackendDll();
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        info.ArgumentList.Add(backendDll);
        info.ArgumentList.Add("--conversion-lock-holder");
        info.ArgumentList.Add(lockDir);
        info.ArgumentList.Add(key);
        info.ArgumentList.Add("8000");
        info.ArgumentList.Add("80");
        using var process = Process.Start(info)!;
        var readyLine = process.StandardOutput.ReadLineAsync();
        try
        {
            await Task.Delay(700);
            Assert.False(readyLine.IsCompleted, "父进程持锁时子进程不应取得同一转换锁");
            await parent!.DisposeAsync();
            parent = null;
            var line = await readyLine.WaitAsync(TimeSpan.FromSeconds(12));
            Assert.Equal("READY", line);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (parent is not null) await parent.DisposeAsync();
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        var free = await gate.TryAcquireAsync(key, TimeSpan.FromSeconds(1));
        Assert.NotNull(free);
        await free!.DisposeAsync();
    }

    private static string FindBackendDll()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Hn.Backend", "bin", "Debug", "net10.0", "Hn.Backend.dll");
            if (File.Exists(candidate)) return candidate;
            var release = Path.Combine(dir.FullName, "src", "Hn.Backend", "bin", "Release", "net10.0", "Hn.Backend.dll");
            if (File.Exists(release)) return release;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("找不到 Hn.Backend.dll");
    }

    [Fact]
    public async Task Health_endpoints_report_runtime_wal_scheduler_version_without_secrets()
    {
        var options = Options("health.sqlite", scheduler: false);
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options);
        await app.StartAsync();
        try
        {
            var server = app.Services.GetRequiredService<IServer>();
            var address = server.Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            var healthz = await http.GetStringAsync("/healthz");
            using (var z = JsonDocument.Parse(healthz))
            {
                Assert.Equal("ok", z.RootElement.GetProperty("status").GetString());
                Assert.Equal("hn-backend", z.RootElement.GetProperty("role").GetString());
                Assert.Equal(BackendOptions.ResolveVersion(), z.RootElement.GetProperty("version").GetString());
            }
            var response = await http.GetAsync("/api/health");
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(200, (int)response.StatusCode);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            Assert.Equal("ok", root.GetProperty("status").GetString());
            Assert.Equal("hn-backend", root.GetProperty("service").GetString());
            Assert.Equal(BackendOptions.ResolveVersion(), root.GetProperty("version").GetString());
            Assert.StartsWith("net", root.GetProperty("runtime").GetString());
            var db = root.GetProperty("db");
            Assert.True(db.GetProperty("ok").GetBoolean());
            Assert.Equal("wal", db.GetProperty("journal_mode").GetString());
            Assert.True(db.GetProperty("wal_active").GetBoolean());
            Assert.Equal(5000, db.GetProperty("busy_timeout_ms").GetInt32());
            Assert.True(db.GetProperty("foreign_keys").GetBoolean());
            Assert.Equal(2, db.GetProperty("schema_version").GetInt32());
            var sched = root.GetProperty("scheduler");
            Assert.False(sched.GetProperty("enabled").GetBoolean());
            Assert.False(sched.GetProperty("lease_held").GetBoolean());
            var memory = root.GetProperty("memory");
            Assert.Equal(2L * 1024 * 1024 * 1024, memory.GetProperty("budget_bytes").GetInt64());
            Assert.Equal(1, memory.GetProperty("max_concurrent_conversions").GetInt32());
            foreach (var forbidden in new[] { "token", "password", "secret", "api_key", "connection", options.DatabasePath, options.ConversionLockDirectory })
                Assert.DoesNotContain(forbidden, body, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
