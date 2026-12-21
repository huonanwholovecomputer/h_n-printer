using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Persistence.Tests;

public class FileRetentionTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-retention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string WriteFile(string path, string content, DateTimeOffset now, double ageHours)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(path, now.UtcDateTime.AddHours(-ageHours));
        return path;
    }

    [Fact]
    public void ClampHours_treats_zero_negative_and_null_as_default_and_caps_at_168()
    {
        Assert.Equal(24, FileRetention.ClampHours(null));
        Assert.Equal(24, FileRetention.ClampHours(0));
        Assert.Equal(24, FileRetention.ClampHours(-5));
        Assert.Equal(1, FileRetention.ClampHours(1));
        Assert.Equal(168, FileRetention.ClampHours(168));
        Assert.Equal(168, FileRetention.ClampHours(169));
        Assert.Equal(168, FileRetention.ClampHours(100000));
        Assert.Equal(24, FileRetention.EffectiveHours(null));
        Assert.Equal(48, FileRetention.ClampHours(0, defaultHours: 48, maximum: 100));
        Assert.Equal(100, FileRetention.ClampHours(150, defaultHours: 48, maximum: 100));
    }

    [Fact]
    public void Sidecar_writes_clamped_hours_atomically_reads_tolerantly_and_zero_removes_it()
    {
        var dir = TempDir();
        try
        {
            var target = Path.Combine(dir, "cloud_7", "TEST-file.pdf");
            var sidecar = FileRetention.SidecarPath(target);
            Assert.Equal(Path.Combine(dir, "cloud_7", ".retention"), sidecar);
            Assert.False(FileRetention.WriteSidecar(target, 0));
            Assert.False(File.Exists(sidecar));
            Assert.True(FileRetention.WriteSidecar(target, 48));
            Assert.Equal(48, JsonNode.Parse(File.ReadAllText(sidecar))!["retention_hours"]!.GetValue<int>());
            Assert.Equal(48, FileRetention.ReadSidecar(Path.GetDirectoryName(target)!));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(target)!, "*.tmp", SearchOption.AllDirectories));

            Assert.True(FileRetention.WriteSidecar(target, 9999));
            Assert.Equal(168, FileRetention.ReadSidecar(Path.GetDirectoryName(target)!));
            Assert.True(FileRetention.WriteSidecar(target, 12));
            Assert.Equal(12, FileRetention.ReadSidecar(Path.GetDirectoryName(target)!));

            File.WriteAllText(sidecar, "{broken");
            Assert.Equal(0, FileRetention.ReadSidecar(Path.GetDirectoryName(target)!));
            File.WriteAllText(sidecar, "[1,2]");
            Assert.Equal(0, FileRetention.ReadSidecar(Path.GetDirectoryName(target)!));
            File.WriteAllText(sidecar, "{\"retention_hours\":0}");
            Assert.Equal(0, FileRetention.ReadSidecar(Path.GetDirectoryName(target)!));
            File.WriteAllText(sidecar, "{\"retention_hours\":\"48\"}");
            Assert.Equal(48, FileRetention.ReadSidecar(Path.GetDirectoryName(target)!));

            Assert.False(FileRetention.WriteSidecar(target, -1));
            Assert.False(File.Exists(sidecar));
            Assert.Equal(0, FileRetention.ReadSidecar(Path.GetDirectoryName(target)!));
            Assert.Equal(0, FileRetention.ReadSidecar(Path.Combine(dir, "missing")));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void SweepFileCache_removes_expired_unreferenced_files_and_stale_parts_but_skips_referenced()
    {
        var dir = TempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
            var oldFile = WriteFile(Path.Combine(dir, "old.bin"), "AAAA", now, 30);
            var freshFile = WriteFile(Path.Combine(dir, "fresh.bin"), "BBBBB", now, 1);
            var oldPart = WriteFile(Path.Combine(dir, "stale.part"), "CCC", now, 2);
            var recentPart = WriteFile(Path.Combine(dir, "recent.part"), "DDDD", now, 0.5);
            var keptOld = WriteFile(Path.Combine(dir, "keep-old.bin"), "EEEEEE", now, 30);

            var result = FileRetention.SweepFileCache(dir, new[] { keptOld }, hours: 24, now: now);

            Assert.Equal(24, result.Hours);
            Assert.Equal(2, result.Removed);
            Assert.Equal(1, result.SkippedReferenced);
            Assert.Equal(7, result.BytesFreed);
            Assert.Equal(new[] { "keep-old.bin" }, result.Names.ToArray());
            Assert.False(File.Exists(oldFile));
            Assert.True(File.Exists(freshFile));
            Assert.False(File.Exists(oldPart));
            Assert.True(File.Exists(recentPart));
            Assert.True(File.Exists(keptOld));

            var anotherOld = WriteFile(Path.Combine(dir, "old2.bin"), "FFFF", now, 30);
            var zeroTreatedAsDefault = FileRetention.SweepFileCache(dir, new[] { keptOld }, hours: 0, now: now);
            Assert.Equal(24, zeroTreatedAsDefault.Hours);
            Assert.Equal(1, zeroTreatedAsDefault.Removed);
            Assert.False(File.Exists(anotherOld));
            Assert.Equal(4, zeroTreatedAsDefault.BytesFreed);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Per_task_sidecar_overrides_global_ttl_and_old_empty_dir_with_only_sidecar_is_dropped()
    {
        var dir = TempDir();
        try
        {
            var now = DateTimeOffset.UtcNow; // 删除文件会把目录 mtime 刷新为真实当前时间；空目录宽限需相对真实 now 验证
            var cloud7 = Path.Combine(dir, "cloud_7");
            var cloud8 = Path.Combine(dir, "cloud_8");
            var cloud9 = Path.Combine(dir, "cloud_9");
            var cloud7File = WriteFile(Path.Combine(cloud7, "TEST-7.pdf"), "12345", now, 2);
            var cloud8File = WriteFile(Path.Combine(cloud8, "TEST-8.pdf"), "12345", now, 2);
            FileRetention.WriteSidecar(cloud7File, 1);
            Directory.SetLastWriteTimeUtc(cloud7, now.UtcDateTime); // 目录新 → 清文件后目录留到下次
            Directory.SetLastWriteTimeUtc(cloud8, now.UtcDateTime);
            var cloud9File = Path.Combine(cloud9, "TEST-9.pdf");
            Assert.True(FileRetention.WriteSidecar(cloud9File, 5));
            Directory.SetLastWriteTimeUtc(cloud9, now.UtcDateTime.AddHours(-1));

            var result = FileRetention.SweepFileCache(dir, Array.Empty<string>(), hours: 24, now: now);

            Assert.Equal(24, result.Hours); // 返回全局口径，目录内按侧车 1h
            Assert.Equal(1, result.Removed);
            Assert.Equal(5, result.BytesFreed);
            Assert.False(File.Exists(cloud7File));
            Assert.True(File.Exists(Path.Combine(cloud7, ".retention")));
            Assert.True(Directory.Exists(cloud7));
            Assert.True(File.Exists(cloud8File)); // 无侧车用全局 24h，2h 未过期
            Assert.False(Directory.Exists(cloud9)); // 仅侧车的空目录超 300s → 删侧车+目录
            Assert.False(File.Exists(cloud9File));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Locked_expired_file_is_skipped_until_released()
    {
        var dir = TempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
            var file = WriteFile(Path.Combine(dir, "locked.bin"), "123456", now, 30);
            using (var hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var first = FileRetention.SweepFileCache(dir, null, 24, now);
                Assert.Equal(0, first.Removed);
                Assert.True(File.Exists(file));
            }

            var second = FileRetention.SweepFileCache(dir, null, 24, now);
            Assert.Equal(1, second.Removed);
            Assert.Equal(6, second.BytesFreed);
            Assert.False(File.Exists(file));
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
