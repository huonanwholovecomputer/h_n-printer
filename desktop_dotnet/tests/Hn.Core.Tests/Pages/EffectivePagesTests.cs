using System.Text.Json;
using Hn.Core.Pages;

namespace Hn.Core.Tests.Pages;

/// <summary>
/// 全量吃 <c>other/tests/fixtures/parity/effective_pages.json</c>（48 条，不抽样）：
/// <c>_count_pages_in_range</c> 的 count 与 <c>selected_pages</c> 的升序页序列。
/// </summary>
public sealed class EffectivePagesTests
{
    public static TheoryData<string, string, int, int, string> Cases()
    {
        var data = new TheoryData<string, string, int, int, string>();
        using var doc = ParityFixture.Load("effective_pages.json");
        foreach (var c in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            var input = c.GetProperty("input");
            var expected = c.GetProperty("expected");
            var pages = expected.GetProperty("pages")
                .EnumerateArray()
                .Select(p => p.GetInt32())
                .ToArray();
            data.Add(
                c.GetProperty("id").GetString() ?? string.Empty,
                input.TryGetProperty("pageRange", out var pr) ? pr.GetString() ?? string.Empty : string.Empty,
                input.GetProperty("totalPages").GetInt32(),
                expected.GetProperty("count").GetInt32(),
                string.Join(",", pages));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Count_and_selected_pages_match_python(
        string id,
        string pageRange,
        int totalPages,
        int expectedCount,
        string expectedPagesCsv)
    {
        var actualCount = PageRange.Count(pageRange, totalPages);
        var actualPages = PageRange.SelectedPages(pageRange, totalPages);

        Assert.True(
            expectedCount == actualCount,
            $"[{id}] count 不等：actual={actualCount} expected={expectedCount} range=\"{pageRange}\" total={totalPages}");
        Assert.True(
            expectedPagesCsv == string.Join(",", actualPages),
            $"[{id}] pages 不等：actual=[{string.Join(",", actualPages)}] expected=[{expectedPagesCsv}] range=\"{pageRange}\" total={totalPages}");
        Assert.True(
            PageRange.EffectivePages(pageRange, totalPages) == actualCount,
            $"[{id}] EffectivePages 与 Count 不同口径");
    }
}
