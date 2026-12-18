using System.Diagnostics;

namespace Hn.Raster.Tests;

public class PdfInspectServiceTests
{
    private static string Fixture(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static string TempCopy(string source, string? fileName = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-inspect-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, fileName ?? Path.GetFileName(source));
        File.Copy(source, target);
        return target;
    }

    [Fact]
    public async Task Mixed_sizes_reports_pages_landscape_and_no_error()
    {
        var service = new PdfInspectService();
        var result = await service.InspectAsync(new[] { Fixture("mixed_sizes.pdf") });
        var item = Assert.Single(result.Items);
        Assert.Equal(Fixture("mixed_sizes.pdf"), item.Path);
        Assert.Equal(3, item.Pages);
        Assert.Equal(new[] { 2 }, item.LandscapePages);
        Assert.False(item.Encrypted);
        Assert.Null(item.Error);
    }

    [Fact]
    public async Task Encrypted_and_corrupt_are_distinct_stable_codes()
    {
        var service = new PdfInspectService();
        var result = await service.InspectAsync(new[]
        {
            Fixture("encrypted.pdf"),
            Fixture("corrupt.pdf"),
            Fixture("not_pdf.txt"),
        });
        Assert.Equal(3, result.Items.Count);
        Assert.Equal("ENCRYPTED", result.Items[0].Error?.Code);
        Assert.True(result.Items[0].Encrypted);
        Assert.Null(result.Items[0].Pages);
        Assert.Equal("CORRUPT", result.Items[1].Error?.Code);
        Assert.False(result.Items[1].Encrypted);
        Assert.Equal("NOT_PDF", result.Items[2].Error?.Code);
    }

    [Fact]
    public async Task Path_guards_cover_bad_relative_missing_directory_and_zero_byte()
    {
        var service = new PdfInspectService();
        var emptyPdf = Path.Combine(Path.GetTempPath(), "hn-empty-" + Guid.NewGuid().ToString("N") + ".pdf");
        await File.WriteAllBytesAsync(emptyPdf, Array.Empty<byte>());
        try
        {
            var dir = Path.GetDirectoryName(Fixture("mixed_sizes.pdf"))!;
            var result = await service.InspectAsync(new[]
            {
                "",
                "relative\\file.pdf",
                dir,
                Path.Combine(dir, "does-not-exist.pdf"),
                emptyPdf,
            });
            Assert.Equal("BAD_PATH", result.Items[0].Error?.Code);
            Assert.Equal("BAD_PATH", result.Items[1].Error?.Code);
            Assert.Equal("DIRECTORY", result.Items[2].Error?.Code);
            Assert.Equal("NOT_FOUND", result.Items[3].Error?.Code);
            Assert.Equal("CORRUPT", result.Items[4].Error?.Code);
        }
        finally
        {
            File.Delete(emptyPdf);
        }
    }

    [Fact]
    public async Task Limits_and_page_count_exceed_are_reported_per_item()
    {
        var service = new PdfInspectService();
        var tooLarge = await service.InspectAsync(
            new[] { Fixture("mixed_sizes.pdf") },
            new PdfInspectOptions { MaxBytes = 10 });
        Assert.Equal("TOO_LARGE", Assert.Single(tooLarge.Items).Error?.Code);

        var many = await service.InspectAsync(new[] { Fixture("too_many_pages_2001.pdf") });
        var item = Assert.Single(many.Items);
        Assert.Equal(2001, item.Pages);
        Assert.Equal("TOO_MANY_PAGES", item.Error?.Code);
        Assert.Empty(item.LandscapePages);
    }

    [Fact]
    public async Task Timeout_budget_and_cancellation_return_timeout_items_without_hanging()
    {
        var service = new PdfInspectService();
        var sw = Stopwatch.StartNew();
        var timedOut = await service.InspectAsync(
            new[] { Fixture("mixed_sizes.pdf") },
            new PdfInspectOptions { TimeoutSeconds = 0.000001 });
        sw.Stop();
        Assert.Equal("TIMEOUT", Assert.Single(timedOut.Items).Error?.Code);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "微小预算却挂住了：" + sw.Elapsed);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = await service.InspectAsync(new[] { Fixture("mixed_sizes.pdf") }, cancellationToken: cts.Token);
        Assert.Equal("TIMEOUT", Assert.Single(cancelled.Items).Error?.Code);
    }

    [Fact]
    public async Task Chinese_space_and_uppercase_extension_paths_are_read_only()
    {
        var service = new PdfInspectService();
        var target = TempCopy(Fixture("mixed_sizes.pdf"), "中文 目录 测试.PDF");
        try
        {
            var before = new FileInfo(target);
            var infoBefore = (before.Length, before.LastWriteTimeUtc, before.Attributes);
            var result = await service.InspectAsync(new[] { target });
            var item = Assert.Single(result.Items);
            Assert.Equal(3, item.Pages);
            Assert.Equal(new[] { 2 }, item.LandscapePages);
            Assert.Null(item.Error);
            var after = new FileInfo(target);
            Assert.Equal(infoBefore, (after.Length, after.LastWriteTimeUtc, after.Attributes));
            Assert.True(File.Exists(target));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(target)!));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(target)!, recursive: true);
        }
    }

    [Fact]
    public async Task Cache_hits_by_snapshot_and_invalidates_when_file_changes()
    {
        var service = new PdfInspectService();
        var target = TempCopy(Fixture("mixed_sizes.pdf"));
        try
        {
            var first = await service.InspectAsync(new[] { target });
            Assert.Null(first.Items[0].Error);
            Assert.Equal(0, service.CacheHits);
            Assert.Equal(1, service.CacheMisses);
            Assert.Equal(1, service.CacheCount);

            var second = await service.InspectAsync(new[] { target });
            Assert.Equal(1, service.CacheHits);
            Assert.Equal(1, service.CacheMisses);
            Assert.Equal(3, second.Items[0].Pages);
            // 返回副本：改调用方拿到的列表不影响缓存。
            var mutableView = (List<int>)second.Items[0].LandscapePages;
            mutableView.Clear();
            var third = await service.InspectAsync(new[] { target });
            Assert.Equal(new[] { 2 }, third.Items[0].LandscapePages);
            Assert.Equal(2, service.CacheHits);

            var mtimeBefore = File.GetLastWriteTimeUtc(target);
            File.SetLastWriteTimeUtc(target, mtimeBefore.AddSeconds(5));
            Assert.Equal(mtimeBefore.AddSeconds(5), File.GetLastWriteTimeUtc(target));
            var fourth = await service.InspectAsync(new[] { target });
            Assert.Equal(2, service.CacheHits);
            Assert.Equal(2, service.CacheMisses);
            Assert.Equal(3, fourth.Items[0].Pages);
            Assert.Equal(1, service.CacheCount);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(target)!, recursive: true);
        }
    }

    [Fact]
    public async Task Failed_inspect_is_never_cached()
    {
        var service = new PdfInspectService();
        var corrupt = Fixture("corrupt.pdf");
        await service.InspectAsync(new[] { corrupt });
        await service.InspectAsync(new[] { corrupt });
        Assert.Equal(0, service.CacheHits);
        Assert.Equal(2, service.CacheMisses);
        Assert.Equal(0, service.CacheCount);
    }

    [Fact]
    public async Task Concurrent_batches_keep_order_and_do_not_cross_talk()
    {
        var service = new PdfInspectService();
        var copies = Enumerable.Range(0, 8)
            .Select(i => TempCopy(Fixture("mixed_sizes.pdf"), $"batch-{i}.pdf"))
            .ToArray();
        try
        {
            var tasks = copies.Select(p => service.InspectAsync(new[] { p, Fixture("corrupt.pdf") })).ToArray();
            var results = await Task.WhenAll(tasks);
            for (var i = 0; i < results.Length; i++)
            {
                Assert.Equal(2, results[i].Items.Count);
                Assert.Equal(copies[i], results[i].Items[0].Path);
                Assert.Equal(3, results[i].Items[0].Pages);
                Assert.Equal(Fixture("corrupt.pdf"), results[i].Items[1].Path);
                Assert.Equal("CORRUPT", results[i].Items[1].Error?.Code);
            }
        }
        finally
        {
            foreach (var dir in copies.Select(Path.GetDirectoryName).Distinct())
            {
                Directory.Delete(dir!, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Fifty_sequential_inspects_stay_bounded_and_valid()
    {
        var service = new PdfInspectService();
        var target = TempCopy(Fixture("mixed_sizes.pdf"));
        try
        {
            for (var warm = 0; warm < 3; warm++)
            {
                await service.InspectAsync(new[] { target });
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var before = GC.GetTotalMemory(true);
            for (var i = 0; i < 50; i++)
            {
                var result = await service.InspectAsync(new[] { target });
                Assert.Equal(3, result.Items[0].Pages);
                Assert.Null(result.Items[0].Error);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var after = GC.GetTotalMemory(true);
            Assert.True(after - before < 2 * 1024 * 1024, $"托管堆增长过大：{after - before} bytes");
            Assert.Equal(52, service.CacheHits);
            Assert.Equal(1, service.CacheMisses);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(target)!, recursive: true);
        }
    }

    [Fact]
    public async Task Batch_limit_and_option_validation_match_contract()
    {
        var service = new PdfInspectService();
        var tooMany = Enumerable.Repeat("C:\\x.pdf", 201).ToList();
        await Assert.ThrowsAsync<ArgumentException>(() => service.InspectAsync(tooMany));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.InspectAsync(new[] { "C:\\x.pdf" }, new PdfInspectOptions { TimeoutSeconds = 61 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.InspectAsync(new[] { "C:\\x.pdf" }, new PdfInspectOptions { MaxBytes = 0 }));
        var empty = await service.InspectAsync(Array.Empty<string>());
        Assert.Empty(empty.Items);
    }
}
