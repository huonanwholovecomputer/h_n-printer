using System.Text;

namespace Hn.Persistence.Tests;

public class FileStagingTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void SafeBaseName_strips_directories_illegal_chars_and_limits_length_and_paths_are_deterministic()
    {
        Assert.Equal("TEST-报告_.pdf", FileStaging.SafeBaseName("../../TEST-报告?.pdf"));
        Assert.Equal("c_d.txt", FileStaging.SafeBaseName("a/b\\c:d.txt"));
        var longStem = FileStaging.SafeBaseName(new string('x', 200) + ".pdf");
        Assert.Equal(124, longStem.Length);
        Assert.EndsWith(".pdf", longStem);
        var longExt = FileStaging.SafeBaseName("a." + new string('e', 30));
        Assert.Equal(1 + 1 + 15, longExt.Length);
        Assert.Equal("file", FileStaging.SafeBaseName(""));
        Assert.Equal("file", FileStaging.SafeBaseName(".../"));
        var dir = TempDir();
        try
        {
            var staging = new FileStaging(Path.Combine(dir, "file_cache"));
            var source = Path.Combine(dir, "TEST-source.txt");
            var mapped = staging.StagedPathFor(source);
            Assert.Equal(staging.StagingRoot, Path.GetDirectoryName(Path.GetDirectoryName(mapped)));
            Assert.Equal(12, Path.GetFileName(Path.GetDirectoryName(mapped))!.Length);
            Assert.Equal("TEST-source.txt", Path.GetFileName(mapped));
            Assert.Equal(Path.GetDirectoryName(mapped), Path.GetDirectoryName(staging.StagedPathFor(source.ToUpperInvariant()))); // 同一源目录 tag（不改 basename 大小写）
            Assert.Equal(mapped, staging.StagedPathFor(Path.Combine(dir, "sub", "..", "TEST-source.txt")));
            Assert.True(staging.IsStaged(mapped));
            Assert.False(staging.IsStaged(Path.Combine(dir, "outside.txt")));
            Assert.EndsWith(Path.Combine("cloud_7", "TEST-报告_.pdf"), staging.CloudDownloadPath(7, "../../TEST-报告?.pdf"));
            Assert.EndsWith(Path.Combine("cloud_unknown", "x.pdf"), staging.CloudDownloadPath(0, "x.pdf"));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void StageFile_copies_with_part_then_replace_preserves_timestamp_reuses_and_recopies_on_change()
    {
        var dir = TempDir();
        try
        {
            var sourceDir = Path.Combine(dir, "src");
            Directory.CreateDirectory(sourceDir);
            var source = Path.Combine(sourceDir, "TEST-报告.txt");
            File.WriteAllText(source, "TEST-STAGE-V1", new UTF8Encoding(false));
            var stamp = new DateTime(2026, 12, 21, 8, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(source, stamp);
            var staging = new FileStaging(Path.Combine(dir, "file_cache"));

            var staged = staging.StageFile(source);
            Assert.NotEqual(source, staged);
            Assert.True(staging.IsStaged(staged));
            Assert.Equal("TEST-STAGE-V1", File.ReadAllText(staged));
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(staged));
            Assert.Empty(Directory.GetFiles(staging.StagingRoot, "*.part", SearchOption.AllDirectories));
            Assert.Equal(staged, staging.StageFile(source)); // 复用
            Assert.Equal(staged, staging.StageFile(staged)); // 已在暂存区不二次复制

            File.WriteAllText(source, "TEST-STAGE-V2", new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(source, stamp.AddMinutes(1));
            var restaged = staging.StageFile(source);
            Assert.Equal(staged, restaged);
            Assert.Equal("TEST-STAGE-V2", File.ReadAllText(staged));
            Assert.Equal(stamp.AddMinutes(1), File.GetLastWriteTimeUtc(staged));
            Assert.Empty(Directory.GetFiles(staging.StagingRoot, "*.part", SearchOption.AllDirectories));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void StageFile_falls_back_to_original_source_and_cleans_part_when_copy_fails()
    {
        var dir = TempDir();
        try
        {
            var source = Path.Combine(dir, "TEST-LOCKED.txt");
            File.WriteAllText(source, "TEST-LOCKED");
            var staging = new FileStaging(Path.Combine(dir, "file_cache"));
            using (new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var result = staging.StageFile(source);
                Assert.Equal(Path.GetFullPath(source), result);
                Assert.False(Directory.Exists(staging.StagingRoot) && Directory.GetFiles(staging.StagingRoot, "*.part", SearchOption.AllDirectories).Length > 0);
            }

            var staged = staging.StageFile(source);
            Assert.True(staging.IsStaged(staged));
            Assert.Equal("TEST-LOCKED", File.ReadAllText(staged));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Reserve_prevents_sweep_deletion_until_released()
    {
        var dir = TempDir();
        try
        {
            var staging = new FileStaging(Path.Combine(dir, "file_cache"));
            var srcA = Path.Combine(dir, "TEST-A.txt");
            var srcB = Path.Combine(dir, "TEST-B.txt");
            File.WriteAllText(srcA, "TEST-A");
            File.WriteAllText(srcB, "TEST-B");
            var a = staging.StageFile(srcA);
            var b = staging.StageFile(srcB);
            staging.Reserve(a);

            Assert.Equal(0, staging.Sweep(new[] { b }));
            Assert.True(File.Exists(a));
            Assert.True(File.Exists(b));

            staging.Unreserve(a);
            Assert.Equal(1, staging.Sweep(new[] { b }));
            Assert.False(File.Exists(a));
            Assert.True(File.Exists(b));
            Assert.Equal(0, staging.Sweep(new[] { b }));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Sweep_respects_min_age_empty_directory_grace_and_removes_stale_part_files()
    {
        var dir = TempDir();
        try
        {
            var now = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
            var root = Path.Combine(dir, "file_cache");
            Directory.CreateDirectory(root);
            var staging = new FileStaging(root, () => now);
            string Make(string path, string content)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
                return path;
            }

            var oldOrphan = Make(Path.Combine(root, "old.bin"), "old");
            var recent = Make(Path.Combine(root, "recent.bin"), "recent");
            var oldPart = Make(Path.Combine(root, "orphan.part"), "part");
            var oldEmptyDir = Path.Combine(root, "old-empty");
            Directory.CreateDirectory(oldEmptyDir);
            var recentEmptyDir = Path.Combine(root, "recent-empty");
            Directory.CreateDirectory(recentEmptyDir);
            var oldPartDir = Path.Combine(root, "old-part-dir");
            var oldPartInDir = Make(Path.Combine(oldPartDir, "x.part"), "part");
            var keptFile = Make(Path.Combine(root, "kept-dir", "keep.bin"), "keep");
            foreach (var file in new[] { oldOrphan, oldPart, oldPartInDir, keptFile })
            {
                File.SetLastWriteTimeUtc(file, now.AddHours(-2));
            }

            File.SetLastWriteTimeUtc(recent, now);
            Directory.SetLastWriteTimeUtc(oldEmptyDir, now.AddHours(-1));
            Directory.SetLastWriteTimeUtc(recentEmptyDir, now);
            Directory.SetLastWriteTimeUtc(oldPartDir, now.AddHours(-1));

            var removed = staging.Sweep(new[] { keptFile }, TimeSpan.FromMinutes(30));

            Assert.Equal(3, removed); // old.bin + orphan.part + old-part-dir/x.part
            Assert.False(File.Exists(oldOrphan));
            Assert.False(File.Exists(oldPart));
            Assert.True(File.Exists(recent));
            Assert.True(File.Exists(keptFile));
            Assert.False(Directory.Exists(oldEmptyDir)); // 空且超 300s 宽限
            Assert.True(Directory.Exists(recentEmptyDir)); // 新建空目录宽限
            Assert.False(Directory.Exists(oldPartDir)); // 清理后为空且目录旧
            Assert.True(Directory.Exists(Path.Combine(root, "kept-dir")));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void CacheSize_counts_files_and_sweep_skips_file_in_use_then_removes_after_release()
    {
        var dir = TempDir();
        try
        {
            var staging = new FileStaging(Path.Combine(dir, "file_cache"));
            Assert.Equal((0, 0L), staging.CacheSize());
            var source = Path.Combine(dir, "TEST-size.txt");
            File.WriteAllText(source, "TEST-SIZE-1234");
            var staged = staging.StageFile(source);
            Assert.Equal((1, 14L), staging.CacheSize());
            File.SetLastWriteTimeUtc(staged, DateTime.UtcNow.AddHours(-2));

            using (var hold = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal(0, staging.Sweep(Array.Empty<string>()));
                Assert.True(File.Exists(staged));
            }

            Assert.Equal(1, staging.Sweep(Array.Empty<string>()));
            Assert.False(File.Exists(staged));
            Assert.Equal((0, 0L), staging.CacheSize());
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
