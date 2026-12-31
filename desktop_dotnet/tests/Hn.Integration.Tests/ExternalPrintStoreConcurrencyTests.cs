using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Hn.PrintWatch;

namespace Hn.Integration.Tests;

public class ExternalPrintStoreConcurrencyTests
{
    private static string TempLedger()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-ledger-m3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "external_prints.json");
    }

    private static void Cleanup(string path)
    {
        try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch (IOException) { }
    }

    private static ExternalPrintRecord Rec(
        int job,
        string document = "TEST-doc",
        string detected = "2026-12-30 10:00:00",
        long submitted = 0,
        int pages = 4,
        string duplex = "on") =>
        ExternalPrintRules.Normalize(new ExternalPrintRecord
        {
            Printer = "TEST-Printer",
            JobId = job,
            DetectedAt = detected,
            Submitted = submitted == 0 ? 1000 + job : submitted,
            Pages = pages,
            Duplex = duplex,
            Document = document,
            User = "TEST-User",
            Copies = 1,
            Status = "new",
        });

    [Fact]
    public void Shared_lock_name_uses_sha256_of_normalized_case_insensitive_full_path()
    {
        var path = TempLedger();
        try
        {
            var full = Path.GetFullPath(path).Replace('/', '\\').ToUpperInvariant();
            var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full))).ToLowerInvariant();
            var expectedName = @"Local\HN_ExternalPrintStore_Lock_" + expectedHash;

            Assert.Equal(expectedName, ExternalPrintStore.LockNameForPath(path));
            Assert.Equal(expectedName, ExternalPrintStore.LockNameForPath(path.ToLowerInvariant()));
            Assert.Equal(expectedName, ExternalPrintStore.LockNameForPath(path.ToUpperInvariant()));
            var normalizedViaDot = Path.Combine(Path.GetDirectoryName(path)!, ".", "sub", "..", Path.GetFileName(path));
            Assert.Equal(expectedName, ExternalPrintStore.LockNameForPath(normalizedViaDot));
            var relative = Path.GetRelativePath(Environment.CurrentDirectory, path);
            var relativeFull = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, relative));
            var relativeExpected = @"Local\HN_ExternalPrintStore_Lock_"
                + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(relativeFull.Replace('/', '\\').ToUpperInvariant())))
                    .ToLowerInvariant();
            Assert.Equal(expectedName, relativeExpected);
            Assert.Equal(expectedName, ExternalPrintStore.LockNameForPath(relative));

            var lower = new ExternalPrintStore(path);
            var upper = new ExternalPrintStore(path.ToUpperInvariant());
            Assert.Equal(lower.SharedLockName, upper.SharedLockName);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void Two_instances_share_updates_and_forced_reload_observes_other_writer()
    {
        var path = TempLedger();
        try
        {
            var first = new ExternalPrintStore(path);
            var second = new ExternalPrintStore(path.ToUpperInvariant());
            Assert.True(first.Add(Rec(1)));
            Assert.Single(second.Load());
            Assert.True(second.Add(Rec(2)));
            Assert.Equal(2, first.Load(force: true).Count);

            Assert.True(first.Update(Rec(1, document: "TEST-updated")));
            var seenBySecond = second.Load(force: true);
            Assert.Equal("TEST-updated", seenBySecond.Single(r => r.JobId == 1).Document);
            Assert.True(second.Update(Rec(2, document: "TEST-updated-2")));
            Assert.Equal("TEST-updated-2", first.Load(force: true).Single(r => r.JobId == 2).Document);
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task Concurrent_instances_do_not_lose_adds_updates_or_mutations_and_keep_valid_json()
    {
        var path = TempLedger();
        try
        {
            var first = new ExternalPrintStore(path);
            var second = new ExternalPrintStore(path);

            // 1) 两实例并发 Add：一个都不能丢。
            var addTasks = Enumerable.Range(1, 80)
                .Select(i => Task.Run(() => (i % 2 == 0 ? first : second).Add(Rec(i))))
                .ToArray();
            Assert.All(await Task.WhenAll(addTasks), Assert.True);
            Assert.Equal(80, new ExternalPrintStore(path).Load().Count);
            AssertValidJsonArray(path, 80);

            // 2) 并发 Update（按 key 改 Document）+ Add 新记录：强制锁内重读，不互相覆盖。
            var tasks = new List<Task<bool>>();
            for (var i = 1; i <= 40; i++)
            {
                var id = i;
                tasks.Add(Task.Run(() => (id % 2 == 0 ? first : second).Update(Rec(id, document: "TEST-UPD-" + id))));
            }

            for (var i = 81; i <= 120; i++)
            {
                var id = i;
                tasks.Add(Task.Run(() => (id % 2 == 0 ? second : first).Add(Rec(id))));
            }

            Assert.All(await Task.WhenAll(tasks), Assert.True);
            var afterUpdates = new ExternalPrintStore(path).Load();
            Assert.Equal(120, afterUpdates.Count);
            for (var i = 1; i <= 40; i++)
            {
                Assert.Equal("TEST-UPD-" + i, afterUpdates.Single(r => r.JobId == i).Document);
            }

            Assert.Contains(afterUpdates, r => r.JobId == 120);
            AssertValidJsonArray(path, 120);

            // 3) 并发 Mutate（按下标 SetPages）：靠锁内 force reload 合并，全部生效。
            var mutateTasks = Enumerable.Range(0, 20)
                .Select(index => Task.Run(() =>
                    (index % 2 == 0 ? first : second).SetPages(index, 7 + index)))
                .ToArray();
            var mutated = await Task.WhenAll(mutateTasks);
            Assert.All(mutated, Assert.NotNull);
            var afterMutate = new ExternalPrintStore(path).Load();
            Assert.Equal(120, afterMutate.Count);
            for (var i = 0; i < 20; i++)
            {
                Assert.Equal(7 + i, afterMutate[i].Pages);
                Assert.Equal("confirmed", afterMutate[i].PagesSource);
            }

            // 4) 并发 Clear 与 Add：文件始终为合法 JSON，且不被旧缓存复活；旧记录全部消失。
            for (var round = 0; round < 3; round++)
            {
                var roundTasks = new List<Task>();
                roundTasks.Add(Task.Run(() => first.Clear()));
                for (var j = 0; j < 5; j++)
                {
                    var id = 1000 + round * 10 + j;
                    roundTasks.Add(Task.Run(() => second.Add(Rec(id))));
                }

                await Task.WhenAll(roundTasks);
                var text = File.ReadAllText(path);
                var root = JsonNode.Parse(text) as JsonArray;
                Assert.NotNull(root);
                var ids = root!.Select(node => node!["job_id"]!.GetValue<int>()).ToList();
                Assert.All(ids, id => Assert.True(id >= 1000, "Clear 后旧记录不得从旧缓存复活：" + id));
                Assert.True(ids.Count <= 5);
                Assert.Equal(ids.Count, new ExternalPrintStore(path).Load().Count);
            }

            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
            Assert.Equal(first.Load(force: true).Count, new ExternalPrintStore(path).Load().Count);
        }
        finally
        {
            Cleanup(path);
        }
    }

    private static void AssertValidJsonArray(string path, int expectedCount)
    {
        var root = JsonNode.Parse(File.ReadAllText(path)) as JsonArray;
        Assert.NotNull(root);
        Assert.Equal(expectedCount, root!.Count);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }
}
