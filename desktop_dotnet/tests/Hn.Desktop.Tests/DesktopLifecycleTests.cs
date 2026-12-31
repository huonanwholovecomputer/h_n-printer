using System.IO;
using System.Text;
using Hn.Desktop.Preferences;
using Hn.LocalServer;

namespace Hn.Desktop.Tests;

public class DesktopLifecycleTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-lifecycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task SingleInstanceGuard_allows_only_one_owner_until_disposed()
    {
        var name = @"Local\HN-Test-Guard-" + Guid.NewGuid().ToString("N");
        var first = SingleInstanceGuard.TryAcquire(name);
        Assert.NotNull(first);
        try
        {
            var second = await Task.Run(() => SingleInstanceGuard.TryAcquire(name));
            Assert.Null(second);
        }
        finally
        {
            first!.Dispose();
            first.Dispose(); // 幂等
        }

        SingleInstanceGuard? third = null;
        try
        {
            third = await Task.Run(() => SingleInstanceGuard.TryAcquire(name));
            Assert.NotNull(third);
        }
        finally
        {
            third?.Dispose();
        }
    }

    [Fact]
    public async Task SingleInstanceSignal_delivers_activation_events_and_rejects_duplicate_listening()
    {
        var eventName = @"Local\HN-Test-Activate-" + Guid.NewGuid().ToString("N");
        using var signal = new SingleInstanceSignal(eventName);
        var activated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fired = 0;
        signal.StartListening(() =>
        {
            Interlocked.Increment(ref fired);
            activated.TrySetResult(true);
        });
        Assert.Throws<InvalidOperationException>(() => signal.StartListening(() => { }));

        SingleInstanceSignal.Signal(eventName);
        Assert.True(await activated.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, Volatile.Read(ref fired));
    }

    [Fact]
    public void DesktopLog_writes_daily_files_scrubs_secrets_rotates_day_and_cleans_old_logs()
    {
        var dir = TempDir();
        try
        {
            var day1 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.FromHours(8));
            var day2 = new DateTimeOffset(2026, 12, 22, 9, 30, 0, TimeSpan.FromHours(8));
            Assert.True(DesktopLog.Append(dir, "普通日志 你好", day1));
            var userInfoUrl = "https://user:SECRET-PASS" + "@" + "cloud.example.test/";
            Assert.True(DesktopLog.Append(dir,
                "GET https://cloud.example.test/socket.io/?token=SECRET-TOKEN&x=1 X-Printer-Token: SECRET-HEADER " +
                "{\"cloud_device_token\":\"SECRET-DEVICE\",\"cloud_token\":\"SECRET-LEGACY\"} " + userInfoUrl, day1));
            var path1 = DesktopLog.FileForDay(dir, day1);
            Assert.True(File.Exists(path1));
            var content = File.ReadAllText(path1, Encoding.UTF8);
            Assert.Contains("[10:00:00] 普通日志 你好", content);
            Assert.Contains("token=***", content);
            Assert.Contains("X-Printer-Token: ***", content);
            Assert.Contains("\"cloud_device_token\":\"***\"", content);
            Assert.Contains("\"cloud_token\":\"***\"", content);
            Assert.Contains("https://user:***@" + "cloud.example.test/", content);
            Assert.DoesNotContain("SECRET-TOKEN", content);
            Assert.DoesNotContain("SECRET-HEADER", content);
            Assert.DoesNotContain("SECRET-DEVICE", content);
            Assert.DoesNotContain("SECRET-LEGACY", content);
            Assert.DoesNotContain("SECRET-PASS", content);

            Assert.True(DesktopLog.Append(dir, "第二天", day2));
            var path2 = DesktopLog.FileForDay(dir, day2);
            Assert.True(File.Exists(path2));
            Assert.NotEqual(path1, path2);
            Assert.Equal(2, DesktopLog.ListLogs(dir).Count);
            Assert.True(DesktopLog.TotalBytes(dir) > 0);
            Assert.Contains("第二天", File.ReadAllText(path2, Encoding.UTF8));

            File.SetLastWriteTimeUtc(path1, day2.UtcDateTime.AddDays(-40));
            Assert.Equal(1, DesktopLog.Cleanup(dir, day2, retentionDays: 30));
            Assert.False(File.Exists(path1));
            Assert.True(File.Exists(path2));
            Assert.Equal(0, DesktopLog.Cleanup(dir, day2, retentionDays: 30));

            Assert.False(DesktopLog.Append("", "no dir", day1));
            Assert.Equal("", DesktopLog.ScrubSecrets(null));
            Assert.Equal("no secrets", DesktopLog.ScrubSecrets("no secrets"));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task DesktopLog_append_is_serialized_under_concurrency()
    {
        var dir = TempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 21, 11, 0, 0, TimeSpan.FromHours(8));
            var tasks = Enumerable.Range(0, 40).Select(i => Task.Run(() => DesktopLog.Append(dir, "并发-" + i, now)));
            var results = await Task.WhenAll(tasks);
            Assert.All(results, Assert.True);
            var lines = File.ReadAllLines(DesktopLog.FileForDay(dir, now), Encoding.UTF8);
            Assert.Equal(40, lines.Length);
            for (var i = 0; i < 40; i++)
            {
                Assert.Matches(@"^\[\d{2}:\d{2}:\d{2}\] 并发-\d+$", lines[i]);
            }

            Assert.Equal(Enumerable.Range(0, 40).Select(i => "并发-" + i).OrderBy(x => x).ToArray(),
                lines.Select(l => l[11..]).OrderBy(x => x).ToArray());
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void DesktopLog_cleanup_prunes_expired_local_thumbs_using_persisted_retention_hours()
    {
        var dir = TempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.FromHours(8));
            LocalThumbStore.Save(dir, "HN20261230-OLD1", "TEST-old.pdf", new byte[] { 1, 2, 3 }, "jpeg", 1);
            LocalThumbStore.Save(dir, "HN20261230-NEW2", "TEST-new.pdf", new byte[] { 4, 5, 6 }, "jpeg", 1);
            var store = new LocalThumbStore(dir);
            var oldDir = store.OrderDirectory("HN20261230-OLD1", create: false);
            Directory.SetLastWriteTimeUtc(oldDir, now.UtcDateTime.AddHours(-25));

            // 无 retention.json → 默认 24h；启动清理入口在清日志的同时清掉过期缩略图目录、保留新目录。
            Assert.Equal(24, DesktopLog.ReadThumbRetentionHours(dir));
            Assert.Equal(0, DesktopLog.Cleanup(dir, now));
            Assert.False(Directory.Exists(oldDir));
            Assert.NotEqual("", store.Find("HN20261230-NEW2", "TEST-new.pdf", 1));

            // 云端下发 retention_days=7 → 168h（封顶），24h*3=72h 也允许；持久化后下次启动沿用。
            DesktopLog.StoreThumbRetentionHours(dir, 7 * 24);
            Assert.Equal(168, DesktopLog.ReadThumbRetentionHours(dir));
            var newDir = store.OrderDirectory("HN20261230-NEW2", create: false);
            Directory.SetLastWriteTimeUtc(newDir, now.UtcDateTime.AddHours(-72));
            Assert.Equal(0, DesktopLog.Cleanup(dir, now));
            Assert.NotEqual("", store.Find("HN20261230-NEW2", "TEST-new.pdf", 1));

            // 超过 168h 才清；非法值（0/999）按 24h/168h 夹紧。
            Directory.SetLastWriteTimeUtc(newDir, now.UtcDateTime.AddHours(-169));
            Assert.Equal(0, DesktopLog.Cleanup(dir, now));
            Assert.Equal("", store.Find("HN20261230-NEW2", "TEST-new.pdf", 1));
            DesktopLog.StoreThumbRetentionHours(dir, 0);
            Assert.Equal(24, DesktopLog.ReadThumbRetentionHours(dir));
            DesktopLog.StoreThumbRetentionHours(dir, 999);
            Assert.Equal(168, DesktopLog.ReadThumbRetentionHours(dir));
            File.WriteAllText(DesktopLog.RetentionPath(dir), "{broken", Encoding.UTF8);
            Assert.Equal(24, DesktopLog.ReadThumbRetentionHours(dir)); // 损坏回落 24h 安全值
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void DesktopLog_cleanup_also_prunes_nup_cache_but_keeps_active_reference()
    {
        var dir = TempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.FromHours(8));
            var cacheDir = Path.Combine(dir, "nup_cache");
            Directory.CreateDirectory(cacheDir);
            var active = Path.Combine(cacheDir, "active.pdf");
            var orphan = Path.Combine(cacheDir, "orphan.pdf");
            File.WriteAllBytes(active, new byte[] { 1, 2, 3 });
            File.WriteAllBytes(orphan, new byte[] { 4, 5, 6 });
            var old = now.UtcDateTime.AddDays(-10);
            File.SetLastWriteTimeUtc(active, old);
            File.SetLastWriteTimeUtc(orphan, old);
            File.WriteAllText(
                Path.Combine(dir, "workspace_state.json"),
                "{\"tabs\":[{\"files\":[{\"staged_path\":\"" + active.Replace("\\", "\\\\") + "\"}]}]}",
                Encoding.UTF8);

            Assert.Equal(0, DesktopLog.Cleanup(dir, now));

            Assert.True(File.Exists(active));
            Assert.False(File.Exists(orphan));
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
