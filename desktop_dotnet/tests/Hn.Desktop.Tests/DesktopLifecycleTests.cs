using System.IO;
using System.Text;
using Hn.Desktop.Preferences;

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
}
