using System.Text;
using System.Text.Json.Nodes;
using Hn.Backend.Admin;
using Hn.Backend.Data;
using Hn.Backend.Files;
using Hn.Backend.Scheduler;

namespace Hn.Backend.Tests;

/// <summary>M4：本地缩略图目录/DB 治理、保留期解析、路径穿越防护、admin/storage 与定时任务清理。</summary>
public class M4FilesGovernanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-m4-governance-" + Guid.NewGuid().ToString("N"));
    public M4FilesGovernanceTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }

    private static BackendOptions MakeOptions(string root) => new()
    {
        DatabasePath = Path.Combine(root, "backend.db"), ConversionLockDirectory = Path.Combine(root, "locks"),
        PricingPath = Path.Combine(root, "pricing.json"), RetentionConfigPath = Path.Combine(root, "retention_config.json"),
        AvatarDirectory = Path.Combine(root, "avatars"), UploadDirectory = Path.Combine(root, "uploads"), FontDirectory = Path.Combine(root, "fonts"),
        SchedulerEnabled = false,
    };

    private async Task<(SqliteConnectionFactory Factory, BackendOptions Options)> InitDbAsync(string sub)
    {
        var root = Path.Combine(_root, sub);
        Directory.CreateDirectory(root);
        var options = MakeOptions(root);
        var factory = new SqliteConnectionFactory(options.DatabasePath);
        await SqliteDatabase.InitializeAsync(factory);
        return (factory, options);
    }

    private static string CreateThumbDir(string root, string name, DateTime lastWriteUtc, bool nonEmpty = true)
    {
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        if (nonEmpty) File.WriteAllText(Path.Combine(dir, "thumb.jpg"), "TEST-THUMB");
        Directory.SetLastWriteTimeUtc(dir, lastWriteUtc);
        return dir;
    }

    private static async Task InsertThumbAsync(SqliteConnectionFactory factory, string orderNumber, string updatedAt, int page = 1)
    {
        await using var conn = await factory.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO local_order_thumbs(order_number,name_key,file_name,page,fmt,bytes,data,updated_at) VALUES($o,'k','TEST-file.pdf',$p,'jpeg',1,X'FF',$u)";
        cmd.Parameters.AddWithValue("$o", orderNumber);
        cmd.Parameters.AddWithValue("$p", page);
        cmd.Parameters.AddWithValue("$u", updatedAt);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task SetFlagAsync(SqliteConnectionFactory factory, string key, string value)
    {
        await using var conn = await factory.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO app_flags(key,value,updated_at) VALUES($k,$v,'2026-12-30 12:00:00') ON CONFLICT(key) DO UPDATE SET value=excluded.value, updated_at=excluded.updated_at";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task ClearRetentionFlagsAsync(SqliteConnectionFactory factory)
    {
        await using var conn = await factory.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM app_flags WHERE key IN ('storage_retention_days','storage_retention_hours')";
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task AssertRemainingOrdersAsync(SqliteConnectionFactory factory, params string[] expected)
    {
        var actual = new List<string>();
        await using var conn = await factory.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT order_number FROM local_order_thumbs ORDER BY order_number";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) actual.Add(reader.GetString(0));
        Assert.Equal(expected.OrderBy(x => x, StringComparer.Ordinal).ToArray(), actual.ToArray());
    }

    private static void AssertRetention((int Days, int Hours) actual, int days, int hours)
    {
        Assert.Equal(days, actual.Days);
        Assert.Equal(hours, actual.Hours);
    }

    [Fact]
    public async Task Safe_child_rejects_traversal_and_prune_never_touches_outside_root()
    {
        var baseDir = Path.Combine(_root, "traversal");
        Directory.CreateDirectory(baseDir);
        var options = MakeOptions(baseDir) with { UploadDirectory = Path.Combine(baseDir, "uploads") };
        var root = LocalThumbsGovernance.Root(options);
        Assert.Equal(Path.GetFullPath(Path.Combine(options.UploadDirectory, "local_thumbs")), root);
        Directory.CreateDirectory(root);
        var outside = Path.Combine(baseDir, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "keep.txt"), "TEST-OUTSIDE");
        var evilSibling = Path.Combine(baseDir, "uploads", "local_thumbs_evil");
        Directory.CreateDirectory(evilSibling);
        await File.WriteAllTextAsync(Path.Combine(evilSibling, "keep.txt"), "TEST-SIBLING");

        foreach (var bad in new[] { "", " ", ".", "..", "../outside", "..\\outside", "/abs", "\\abs", "a/b", "a\\b",
                     "C:\\Windows", ".hidden", "trail.", "a..b", "bad\0name" })
        {
            Assert.Null(LocalThumbsGovernance.SafeChildDirectory(root, bad));
        }
        Assert.Equal(Path.GetFullPath(Path.Combine(root, "order-1")), LocalThumbsGovernance.SafeChildDirectory(root, "order-1"));
        Assert.NotNull(LocalThumbsGovernance.SafeChildDirectory(root, "HN2026.01.02-0001"));

        var empty = Path.Combine(root, "empty");
        var nonEmpty = Path.Combine(root, "non-empty");
        Directory.CreateDirectory(empty);
        Directory.CreateDirectory(nonEmpty);
        await File.WriteAllTextAsync(Path.Combine(nonEmpty, "keep.txt"), "TEST-INSIDE");
        Assert.Equal(1, LocalThumbsGovernance.RemoveEmptySubdirectories(root));
        Assert.False(Directory.Exists(empty));
        Assert.True(File.Exists(Path.Combine(nonEmpty, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(evilSibling, "keep.txt")));

        // 重解析点（目录符号链接）跳过：不删链接本身，也不碰它指向的 root 外目录。
        var link = Path.Combine(root, "link-outside");
        var linked = false;
        try { Directory.CreateSymbolicLink(link, outside); linked = true; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
        if (linked)
        {
            Assert.Equal(0, LocalThumbsGovernance.RemoveEmptySubdirectories(root));
            _ = LocalThumbsGovernance.PruneDirectories(root, 0, 0, DateTimeOffset.UtcNow, maxOrders: 0);
            Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
            Assert.True(Directory.Exists(link));
            Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
        }
        Assert.True(File.Exists(Path.Combine(evilSibling, "keep.txt")));
    }

    [Fact]
    public void Remove_empty_subdirectories_handles_nested_empty_and_missing_root()
    {
        var root = Path.Combine(_root, "empty-root", "local_thumbs");
        Assert.Equal(0, LocalThumbsGovernance.RemoveEmptySubdirectories(Path.Combine(_root, "does-not-exist")));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "a", "b", "c"));
        var nonEmpty = Path.Combine(root, "d");
        Directory.CreateDirectory(nonEmpty);
        File.WriteAllText(Path.Combine(nonEmpty, "keep.txt"), "TEST-KEEP");
        File.WriteAllText(Path.Combine(root, "root-file.txt"), "TEST-ROOT-FILE");

        Assert.Equal(3, LocalThumbsGovernance.RemoveEmptySubdirectories(root));
        Assert.False(Directory.Exists(Path.Combine(root, "a")));
        Assert.True(Directory.Exists(nonEmpty));
        Assert.True(File.Exists(Path.Combine(nonEmpty, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(root, "root-file.txt")));
        Assert.True(Directory.Exists(root));
        Assert.Equal(0, LocalThumbsGovernance.RemoveEmptySubdirectories(root));
    }

    [Fact]
    public void Prune_directories_applies_ttl_days_hours_and_ttl_zero_does_not_delete_by_time()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.FromHours(8));
        var root = Path.Combine(_root, "prune-ttl", "local_thumbs");
        var old = CreateThumbDir(root, "old-order", now.UtcDateTime.AddDays(-2));
        var recent = CreateThumbDir(root, "recent-order", now.UtcDateTime.AddHours(-2));
        var empty = Path.Combine(root, "empty-order");
        Directory.CreateDirectory(empty);
        Assert.Equal(2, LocalThumbsGovernance.PruneDirectories(root, 1, 0, now));
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(recent));
        Assert.False(Directory.Exists(empty));

        var expiredHours = CreateThumbDir(root, "expired-hours", now.UtcDateTime.AddHours(-4));
        var withinHours = CreateThumbDir(root, "within-hours", now.UtcDateTime.AddHours(-2));
        Assert.Equal(1, LocalThumbsGovernance.PruneDirectories(root, 0, 3, now));
        Assert.False(Directory.Exists(expiredHours));
        Assert.True(Directory.Exists(withinHours));

        var oldTtlZero = CreateThumbDir(root, "old-ttl-zero", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(0, LocalThumbsGovernance.PruneDirectories(root, 0, 0, now, maxOrders: 900));
        Assert.True(Directory.Exists(oldTtlZero));
        Assert.True(Directory.Exists(withinHours));
        Assert.Equal(0, LocalThumbsGovernance.PruneDirectories(Path.Combine(_root, "prune-missing"), 1, 0, now));
    }

    [Fact]
    public void Prune_directories_zero_ttl_caps_max_orders_by_oldest_mtime()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.FromHours(8));
        var root = Path.Combine(_root, "prune-cap", "local_thumbs");
        var dirs = new List<string>();
        for (var i = 1; i <= 5; i++)
            dirs.Add(CreateThumbDir(root, "order-" + i, now.UtcDateTime.AddDays(-(6 - i)))); // order-1 最旧 → order-5 最新
        File.WriteAllText(Path.Combine(root, "root-file.txt"), "TEST-ROOT-FILE");
        Assert.Equal(2, LocalThumbsGovernance.PruneDirectories(root, 0, 0, now, maxOrders: 3));
        Assert.False(Directory.Exists(dirs[0]));
        Assert.False(Directory.Exists(dirs[1]));
        Assert.True(Directory.Exists(dirs[2]));
        Assert.True(Directory.Exists(dirs[3]));
        Assert.True(Directory.Exists(dirs[4]));
        Assert.True(File.Exists(Path.Combine(root, "root-file.txt")));
    }

    [Fact]
    public async Task Prune_database_groups_by_order_applies_ttl_and_cap_and_is_parameterized()
    {
        var (factory, _) = await InitDbAsync("db-prune");
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.FromHours(8));
        await InsertThumbAsync(factory, "ORD-OLD-A", "2026-12-28 10:00:00", page: 1);
        await InsertThumbAsync(factory, "ORD-OLD-A", "2026-12-28 11:00:00", page: 2);
        await InsertThumbAsync(factory, "ORD-OLD-B", "2026-12-29 10:00:00");
        await InsertThumbAsync(factory, "ORD-KEEP-A", "2026-12-29 13:00:00");
        await InsertThumbAsync(factory, "ORD-KEEP-B", "2026-12-30 11:00:00");
        // 24h 保留期：OLD-A（两组两行，按组计 1）与 OLD-B 删除，KEEP-A/KEEP-B 保留；返回 order 组数=2。
        Assert.Equal(2, await LocalThumbsGovernance.PruneDatabaseAsync(factory, 1, 0, now, maxOrders: 900));
        await AssertRemainingOrdersAsync(factory, "ORD-KEEP-A", "ORD-KEEP-B");
        // ttl=0：不按时间删，maxOrders=1 只删最旧的 KEEP-A。
        Assert.Equal(1, await LocalThumbsGovernance.PruneDatabaseAsync(factory, 0, 0, now, maxOrders: 1));
        await AssertRemainingOrdersAsync(factory, "ORD-KEEP-B");
        Assert.Equal(0, await LocalThumbsGovernance.PruneDatabaseAsync(factory, 0, 0, now, maxOrders: 1));
        // 参数化：订单号含单引号也能正常按组精确删除。
        await InsertThumbAsync(factory, "ORD-'Q-OLD", "2026-12-27 00:00:00");
        await InsertThumbAsync(factory, "ORD-'Q-KEEP", "2026-12-30 11:30:00");
        Assert.Equal(1, await LocalThumbsGovernance.PruneDatabaseAsync(factory, 1, 0, now, maxOrders: 900));
        await AssertRemainingOrdersAsync(factory, "ORD-KEEP-B", "ORD-'Q-KEEP");
        // 空表返回 0。
        await using (var conn = await factory.OpenAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM local_order_thumbs";
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Equal(0, await LocalThumbsGovernance.PruneDatabaseAsync(factory, 1, 0, now, maxOrders: 900));
    }

    [Fact]
    public async Task Retention_resolution_prefers_flags_then_json_then_default()
    {
        var (factory, options) = await InitDbAsync("retention");
        AssertRetention(await LocalThumbsGovernance.ResolveRetentionAsync(factory, options), 7, 0);
        AssertRetention(LocalThumbsGovernance.ReadRetention(options, null), 7, 0);
        await File.WriteAllTextAsync(options.RetentionConfigPath, "{\"days\":3,\"hours\":4}", Encoding.UTF8);
        AssertRetention(await LocalThumbsGovernance.ResolveRetentionAsync(factory, options), 3, 4);
        await using (var conn = await factory.OpenAsync())
            AssertRetention(LocalThumbsGovernance.ReadRetention(options, conn), 3, 4);
        await SetFlagAsync(factory, "storage_retention_days", "2");
        AssertRetention(await LocalThumbsGovernance.ResolveRetentionAsync(factory, options), 2, 0);
        await SetFlagAsync(factory, "storage_retention_hours", "5");
        AssertRetention(await LocalThumbsGovernance.ResolveRetentionAsync(factory, options), 2, 5);
        await SetFlagAsync(factory, "storage_retention_days", "1");
        AssertRetention(await LocalThumbsGovernance.ResolveRetentionAsync(factory, options), 1, 5);

        var missingDir = Path.Combine(_root, "retention-missing");
        Directory.CreateDirectory(missingDir);
        var missingOptions = MakeOptions(missingDir) with { RetentionConfigPath = Path.Combine(missingDir, "retention_config.json") };
        await File.WriteAllTextAsync(missingOptions.RetentionConfigPath, "{\"days\":2,\"hours\":1}", Encoding.UTF8);
        var missingFactory = new SqliteConnectionFactory(missingOptions.DatabasePath);
        AssertRetention(await LocalThumbsGovernance.ResolveRetentionAsync(missingFactory, missingOptions), 2, 1);

        await ClearRetentionFlagsAsync(factory);
        await File.WriteAllTextAsync(options.RetentionConfigPath, "{\"days\":-3,\"hours\":99}", Encoding.UTF8);
        AssertRetention(await LocalThumbsGovernance.ResolveRetentionAsync(factory, options), 0, 23);
        await File.WriteAllTextAsync(options.RetentionConfigPath, "not-json", Encoding.UTF8);
        AssertRetention(await LocalThumbsGovernance.ResolveRetentionAsync(factory, options), 7, 0);
    }

    [Fact]
    public async Task Storage_service_cleanup_removes_empty_thumbs_with_options_and_fallback_constructor()
    {
        var (factory, options) = await InitDbAsync("storage-options");
        options = options with { UploadDirectory = Path.Combine(_root, "storage-custom-uploads") };
        var root = LocalThumbsGovernance.Root(options);
        var empty = Path.Combine(root, "empty-order");
        var keep = Path.Combine(root, "keep-order");
        Directory.CreateDirectory(empty);
        Directory.CreateDirectory(keep);
        await File.WriteAllTextAsync(Path.Combine(keep, "p1.jpg"), "TEST-THUMB");
        var service = new StorageSecurityService(factory, new FileAuditService(factory), clock: null, options: options);
        var result = await service.CleanupStorageAsync(new JsonObject { ["force"] = true });
        Assert.Equal(200, result.Status);
        Assert.True(result.Body["success"]!.GetValue<bool>());
        Assert.Equal(1, result.Body["local_thumb_dirs_removed"]!.GetValue<int>());
        Assert.False(Directory.Exists(empty));
        Assert.True(File.Exists(Path.Combine(keep, "p1.jpg")));

        var saved = await service.SaveStorageAsync(new JsonObject { ["retention_days"] = 0, ["retention_hours"] = 0 });
        Assert.Equal(200, saved.Status);
        var blocked = await service.CleanupStorageAsync(new JsonObject());
        Assert.Equal(400, blocked.Status);
        Assert.Contains("立即删除模式", blocked.Body["message"]!.GetValue<string>());

        var (factory2, _) = await InitDbAsync("storage-fallback");
        var fallbackRoot = Path.Combine(Path.GetDirectoryName(factory2.DatabasePath)!, "uploads", "local_thumbs");
        var fallbackEmpty = Path.Combine(fallbackRoot, "empty-fallback");
        Directory.CreateDirectory(fallbackEmpty);
        var legacyService = new StorageSecurityService(factory2, new FileAuditService(factory2));
        var fallbackResult = await legacyService.CleanupStorageAsync(new JsonObject { ["force"] = true });
        Assert.Equal(200, fallbackResult.Status);
        Assert.Equal(1, fallbackResult.Body["local_thumb_dirs_removed"]!.GetValue<int>());
        Assert.False(Directory.Exists(fallbackEmpty));
    }

    [Fact]
    public async Task Local_thumbs_cleanup_job_prunes_dirs_and_db_using_flags_and_fixed_clock()
    {
        var (factory, options) = await InitDbAsync("job");
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.FromHours(8));
        await SetFlagAsync(factory, "storage_retention_days", "1");
        await SetFlagAsync(factory, "storage_retention_hours", "0");
        await File.WriteAllTextAsync(options.RetentionConfigPath, "{\"days\":5,\"hours\":0}", Encoding.UTF8);
        var root = LocalThumbsGovernance.Root(options);
        var oldDir = CreateThumbDir(root, "old-order", now.UtcDateTime.AddDays(-2));
        var newDir = CreateThumbDir(root, "new-order", now.UtcDateTime.AddHours(-1));
        var emptyDir = Path.Combine(root, "empty-order");
        Directory.CreateDirectory(emptyDir);
        await InsertThumbAsync(factory, "ORD-OLD", "2026-12-28 10:00:00");
        await InsertThumbAsync(factory, "ORD-NEW", "2026-12-30 11:00:00");
        var job = new LocalThumbsCleanupJob(factory, options, new FixedTimeProvider(now));
        Assert.Equal("local-thumbs-cleanup", LocalThumbsCleanupJob.JobName);
        Assert.Equal(LocalThumbsCleanupJob.JobName, job.Name);
        await job.ExecuteAsync(CancellationToken.None);
        Assert.Equal(1L, job.RunCount);
        Assert.Equal(3, job.LastAffected); // empty + old 目录 + old DB 组
        Assert.False(Directory.Exists(oldDir));
        Assert.True(Directory.Exists(newDir));
        Assert.False(Directory.Exists(emptyDir));
        await AssertRemainingOrdersAsync(factory, "ORD-NEW");
    }

    [Fact]
    public async Task Local_thumbs_cleanup_job_zero_ttl_keeps_old_nonempty_and_cleans_empty_only()
    {
        var (factory, options) = await InitDbAsync("job-zero");
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.FromHours(8));
        await SetFlagAsync(factory, "storage_retention_days", "0");
        await SetFlagAsync(factory, "storage_retention_hours", "0");
        var root = LocalThumbsGovernance.Root(options);
        var oldDir = CreateThumbDir(root, "old-order", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var emptyDir = Path.Combine(root, "empty-order");
        Directory.CreateDirectory(emptyDir);
        await InsertThumbAsync(factory, "ORD-OLD", "2020-01-01 00:00:00");
        var job = new LocalThumbsCleanupJob(factory, options, new FixedTimeProvider(now));
        await job.ExecuteAsync(CancellationToken.None);
        Assert.Equal(1, job.LastAffected); // 仅空目录
        Assert.True(Directory.Exists(oldDir));
        Assert.False(Directory.Exists(emptyDir));
        await AssertRemainingOrdersAsync(factory, "ORD-OLD");
    }

    [Fact]
    public async Task Local_thumbs_cleanup_job_survives_broken_database_and_returns_partial_work()
    {
        var root = Path.Combine(_root, "job-broken");
        Directory.CreateDirectory(root);
        var options = MakeOptions(root);
        await File.WriteAllTextAsync(options.RetentionConfigPath, "{\"days\":1,\"hours\":0}", Encoding.UTF8);
        var factory = new SqliteConnectionFactory(options.DatabasePath);
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.FromHours(8));
        var thumbRoot = LocalThumbsGovernance.Root(options);
        var oldDir = CreateThumbDir(thumbRoot, "old-order", now.UtcDateTime.AddDays(-2));
        var job = new LocalThumbsCleanupJob(factory, options, new FixedTimeProvider(now));
        await job.ExecuteAsync(CancellationToken.None);
        Assert.Equal(1, job.LastAffected);
        Assert.False(Directory.Exists(oldDir));
    }

    [Fact]
    public async Task Expired_files_cleanup_job_also_prunes_local_thumbs()
    {
        var (factory, options) = await InitDbAsync("job-expired");
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.FromHours(8));
        await SetFlagAsync(factory, "storage_retention_days", "1");
        await SetFlagAsync(factory, "storage_retention_hours", "0");
        var root = LocalThumbsGovernance.Root(options);
        var oldDir = CreateThumbDir(root, "old-order", now.UtcDateTime.AddDays(-2));
        await InsertThumbAsync(factory, "ORD-OLD", "2026-12-28 10:00:00");
        var job = new ExpiredFilesCleanupJob(factory, options, new FixedTimeProvider(now));
        await job.ExecuteAsync(CancellationToken.None);
        Assert.False(Directory.Exists(oldDir));
        await AssertRemainingOrdersAsync(factory);
        Assert.True(job.LastAffected >= 1);
    }
}
