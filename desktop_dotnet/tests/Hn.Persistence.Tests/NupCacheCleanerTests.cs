using System.Text;
using System.Text.Json;
using Hn.Persistence;

namespace Hn.Persistence.Tests;

public class NupCacheCleanerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.FromHours(8));

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-nup-clean-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string CacheFile(string dataDir, string name, int bytes, DateTime lastWriteUtc)
    {
        var cacheDir = Path.Combine(dataDir, "nup_cache");
        Directory.CreateDirectory(cacheDir);
        var path = Path.Combine(cacheDir, name);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)0x41, bytes).ToArray());
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }

    [Fact]
    public void Prune_deletes_older_than_retention_keeps_boundary_non_pdf_and_is_noop_without_directory()
    {
        var dir = TempDir();
        try
        {
            var old = CacheFile(dir, "old.pdf", 100, Now.UtcDateTime.AddDays(-7).AddSeconds(-1));
            var boundary = CacheFile(dir, "boundary.pdf", 200, Now.UtcDateTime.AddDays(-7));
            var recent = CacheFile(dir, "recent.pdf", 300, Now.UtcDateTime.AddDays(-1));
            var note = Path.Combine(dir, "nup_cache", "note.txt");
            File.WriteAllText(note, "keep me", Encoding.UTF8);
            File.SetLastWriteTimeUtc(note, Now.UtcDateTime.AddDays(-30));

            var result = NupCacheCleaner.Prune(dir, Now, retentionDays: 7, maxBytes: 1024 * 1024);

            Assert.Equal(1, result.DeletedCount);
            Assert.Equal(2, result.KeptCount);
            Assert.Equal(100, result.DeletedBytes);
            Assert.Equal(500, result.RemainingBytes);
            Assert.Empty(result.ActivePaths);
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(boundary));
            Assert.True(File.Exists(recent));
            Assert.True(File.Exists(note));

            var missing = Path.Combine(Path.GetTempPath(), "hn-nup-missing-" + Guid.NewGuid().ToString("N"));
            var noOp = NupCacheCleaner.Prune(missing, Now);
            Assert.Equal(0, noOp.DeletedCount);
            Assert.Equal(0, noOp.KeptCount);
            Assert.Equal(0, noOp.DeletedBytes);
            Assert.Equal(0, noOp.RemainingBytes);
            Assert.Empty(noOp.ActivePaths);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Active_references_from_workspace_queue_stack_and_remedy_json_are_protected()
    {
        var dir = TempDir();
        try
        {
            var oldWrite = Now.UtcDateTime.AddDays(-30);
            var ws = CacheFile(dir, "ws.pdf", 10, oldWrite);
            var queue = CacheFile(dir, "queue.pdf", 10, oldWrite);
            var queueNested = CacheFile(dir, "queue_nested.pdf", 10, oldWrite);
            var stack = CacheFile(dir, "stack.pdf", 10, oldWrite);
            var stackMeta = CacheFile(dir, "stack_meta.pdf", 10, oldWrite);
            var remedy = CacheFile(dir, "remedy.pdf", 10, oldWrite);
            var relative = CacheFile(dir, "relative.pdf", 10, oldWrite);
            var orphan = CacheFile(dir, "orphan.pdf", 10, oldWrite);

            File.WriteAllText(Path.Combine(dir, "workspace_state.json"), JsonSerializer.Serialize(new
            {
                tabs = new[]
                {
                    new
                    {
                        files = new object[]
                        {
                            new { path = ws },
                            new { path = "nup_cache/relative.pdf" },
                        },
                    },
                },
            }), Encoding.UTF8);

            var nestedJob = JsonSerializer.Serialize(new { StagedPath = queueNested, SourcePath = "TEST-source.pdf" });
            File.WriteAllText(Path.Combine(dir, "print_config.json"), JsonSerializer.Serialize(new
            {
                print_queue = new[]
                {
                    new
                    {
                        jobs = new object[]
                        {
                            new { file_path = queue, remedy_pending = "" },
                            new { sprint_job = nestedJob },
                        },
                    },
                },
            }), Encoding.UTF8);

            var batchDir = Path.Combine(dir, "stack_state", "batch_1");
            Directory.CreateDirectory(batchDir);
            File.WriteAllText(Path.Combine(batchDir, "stack.json"), JsonSerializer.Serialize(new
            {
                batch_id = "batch_1",
                entries = new[] { new { seq = 1, pdf = stack, file_plans = new object[0] } },
            }), Encoding.UTF8);
            File.WriteAllText(Path.Combine(dir, "stack_state", "stack_jobs.json"), JsonSerializer.Serialize(new
            {
                One = new { StagedPath = stackMeta },
            }), Encoding.UTF8);
            File.WriteAllText(Path.Combine(dir, "duplex_pending.json"), JsonSerializer.Serialize(new
            {
                records = new[] { new { id = "R1", pdf = remedy, items = new object[0] } },
            }), Encoding.UTF8);

            var result = NupCacheCleaner.Prune(dir, Now, 7, 1024 * 1024);

            Assert.Equal(1, result.DeletedCount);
            Assert.False(File.Exists(orphan));
            Assert.Equal(7, result.KeptCount);
            Assert.Equal(7, result.ActivePaths.Count);
            Assert.Equal(
                new[] { queue, queueNested, relative, remedy, stack, stackMeta, ws }.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray(),
                result.ActivePaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray());
            foreach (var p in new[] { ws, queue, queueNested, stack, stackMeta, remedy, relative })
            {
                Assert.True(File.Exists(p), p);
            }
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Corrupt_json_is_conservative_and_never_deletes_cache()
    {
        var dir = TempDir();
        try
        {
            var old = CacheFile(dir, "orphan.pdf", 50, Now.UtcDateTime.AddDays(-30));
            File.WriteAllText(Path.Combine(dir, "workspace_state.json"), "{broken-json", Encoding.UTF8);

            var result = NupCacheCleaner.Prune(dir, Now, 7, maxBytes: 0);

            Assert.Equal(0, result.DeletedCount);
            Assert.Equal(1, result.KeptCount);
            Assert.Equal(50, result.RemainingBytes);
            Assert.True(File.Exists(old));
            Assert.Contains(old, result.ActivePaths);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Max_bytes_deletes_oldest_non_active_first_and_never_deletes_active()
    {
        var dir = TempDir();
        try
        {
            var active = CacheFile(dir, "active.pdf", 100, Now.UtcDateTime.AddDays(-20));
            var oldest = CacheFile(dir, "a.pdf", 100, Now.UtcDateTime.AddDays(-10));
            var middle = CacheFile(dir, "b.pdf", 100, Now.UtcDateTime.AddDays(-2));
            var newest = CacheFile(dir, "c.pdf", 100, Now.UtcDateTime.AddDays(-1));
            File.WriteAllText(Path.Combine(dir, "workspace_state.json"), JsonSerializer.Serialize(new { path = active }), Encoding.UTF8);

            var result = NupCacheCleaner.Prune(dir, Now, retentionDays: 7, maxBytes: 250);

            // total 400 > 250：删最老非 active a(100)→300，再删 b(100)→200，保留 active + newest。
            Assert.Equal(2, result.DeletedCount);
            Assert.Equal(200, result.DeletedBytes);
            Assert.Equal(2, result.KeptCount);
            Assert.Equal(200, result.RemainingBytes);
            Assert.False(File.Exists(oldest));
            Assert.False(File.Exists(middle));
            Assert.True(File.Exists(active));
            Assert.True(File.Exists(newest));
            Assert.Equal(new[] { active }, result.ActivePaths.ToArray());

            // 即使 maxBytes 小于 active 本身，也绝不删 active，只删光非 active -> 剩 active 仍超限。
            var result2 = NupCacheCleaner.Prune(dir, Now, retentionDays: 7, maxBytes: 50);
            Assert.Equal(1, result2.DeletedCount);
            Assert.Equal(1, result2.KeptCount);
            Assert.Equal(100, result2.RemainingBytes);
            Assert.True(File.Exists(active));
            Assert.False(File.Exists(newest));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Delete_failure_is_skipped_and_next_run_can_delete_after_release()
    {
        var dir = TempDir();
        try
        {
            var locked = CacheFile(dir, "locked.pdf", 30, Now.UtcDateTime.AddDays(-30));
            using (var stream = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var result = NupCacheCleaner.Prune(dir, Now, 7, 1024 * 1024);
                Assert.Equal(0, result.DeletedCount);
                Assert.Equal(1, result.KeptCount);
                Assert.Equal(30, result.RemainingBytes);
                Assert.True(File.Exists(locked));
            }

            var second = NupCacheCleaner.Prune(dir, Now, 7, 1024 * 1024);
            Assert.Equal(1, second.DeletedCount);
            Assert.Equal(0, second.KeptCount);
            Assert.False(File.Exists(locked));
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
