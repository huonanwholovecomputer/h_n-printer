using System.Diagnostics;
using Hn.Core.Pages;

namespace Hn.Core.Tests.Pages;

/// <summary>H-7：PageRange 全入口边界夹紧与超大范围/超大 totalPages 的有界展开。</summary>
public sealed class PageRangeBoundsTests
{
    [Fact]
    public void Huge_ranges_with_known_total_clamp_like_python_examples()
    {
        Assert.Equal(Enumerable.Range(1, 10), PageRange.SelectedPages("1-999999999", 10));
        Assert.Equal(Enumerable.Range(5, 6), PageRange.SelectedPages("5-999999999", 10));
        // 整个区间都在文件页数之外 → 解析为空 → 旧语义回落到全部页。
        Assert.Equal(Enumerable.Range(1, 10), PageRange.SelectedPages("50-999999999", 10));
        Assert.Empty(PageRange.Parse("999999999", 10));
        Assert.Equal(10, PageRange.Count("999999999", 10));
        Assert.Equal(10, PageRange.Count("1-999999999", 10));
        Assert.Equal(3, PageRange.Count("1-1000000000", 3));
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, PageRange.SelectedPages("1-2147483647", 5));
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, PageRange.SelectedPages("0-2147483647", 5));
    }

    [Fact]
    public void Huge_total_pages_cannot_expand_unbounded_and_all_entry_points_are_bounded()
    {
        var watch = Stopwatch.StartNew();
        var ranged = PageRange.SelectedPages("1-999999999", 1_000_000);
        Assert.Equal(PageRange.MaxRangeSpan, ranged.Count);
        Assert.Equal(1, ranged[0]);
        Assert.Equal(PageRange.MaxRangeSpan, ranged[^1]);

        var all = PageRange.SelectedPages("", 1_000_000);
        Assert.Equal(PageRange.MaxPages, all.Count);
        Assert.Equal(1, all[0]);
        Assert.Equal(PageRange.MaxPages, all[^1]);
        Assert.Equal(PageRange.MaxPages, PageRange.Count("", int.MaxValue));
        Assert.Equal(PageRange.MaxRangeSpan, PageRange.Count("1-999999999", 1_000_000));
        Assert.Equal(PageRange.MaxRangeSpan, PageRange.EffectivePages("1-999999999", 1_000_000));
        Assert.Equal(PageRange.MaxRangeSpan, PageRange.Parse("1-999999999", 1_000_000).Count);
        Assert.Equal(PageRange.MaxRangeSpan, PageRange.SimplexPageSet("1-1000000", 1_000_000, "1-999999999").Count);
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"超大页数展开耗时过长：{watch.Elapsed}");

        // 非法/负页数也夹紧为非负，不再返回负的有效页数。
        Assert.Equal(0, PageRange.Count("", -5));
        Assert.Equal(0, PageRange.Count("1-5", -5));
        Assert.Empty(PageRange.SelectedPages("1-5", 0));
        Assert.Empty(PageRange.SelectedPages("1-5", -1));
        Assert.Empty(PageRange.Parse("1-5", 0));
    }

    [Fact]
    public void Many_ranges_are_capped_by_global_page_limit_without_hanging()
    {
        // 12 段 * 10000 页 = 120000 页 > MaxPages(100000)：结果必须封顶且保持升序。
        var range = string.Join(",", Enumerable.Range(0, 12).Select(i => $"{i * 10_000 + 1}-{(i + 1) * 10_000}"));
        var watch = Stopwatch.StartNew();
        var pages = PageRange.SelectedPages(range, 1_000_000);
        var simplex = PageRange.SimplexPageSet(range, 1_000_000, range);
        var count = PageRange.Count(range, 1_000_000);
        // 重复同一区间多次也不能突破全局页数预算。
        var repeated = string.Join(",", Enumerable.Repeat("1-10000", 200));
        var repeatedPages = PageRange.SelectedPages(repeated, 1_000_000);
        watch.Stop();

        Assert.Equal(PageRange.MaxPages, pages.Count);
        Assert.Equal(1, pages[0]);
        Assert.Equal(PageRange.MaxPages, pages[^1]);
        Assert.Equal(PageRange.MaxPages, count);
        Assert.Equal(PageRange.MaxPages, simplex.Count);
        Assert.Equal(PageRange.MaxRangeSpan, repeatedPages.Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"多段范围展开耗时过长：{watch.Elapsed}");
    }

    [Fact]
    public void Small_and_parity_style_ranges_keep_existing_semantics()
    {
        Assert.Equal(new[] { 1, 2, 3 }, PageRange.SelectedPages("1-3", 5));
        Assert.Equal(new[] { 2, 3, 4 }, PageRange.SelectedPages("23-4", 5));
        Assert.Equal(new[] { 1, 2, 3, 5 }, PageRange.SelectedPages("1-3,5", 5));
        Assert.Equal(new[] { 1, 2, 3 }, PageRange.SelectedPages("1-999", 3));
        Assert.Equal(5, PageRange.Count("5-3", 5));
        Assert.Equal(new[] { 1, 3, 4, 5, 8 }, PageRange.SelectedPages("1,3-5,8", 12));
        Assert.Equal(new[] { 2, 3, 4 }, PageRange.SimplexPageSet("2-4", 5, "2-9"));
    }
}
