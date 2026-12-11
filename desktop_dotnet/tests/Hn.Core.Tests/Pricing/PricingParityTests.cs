using System.Text.Json;
using Hn.Core.Pricing;

namespace Hn.Core.Tests.Pricing;

/// <summary>
/// 全量吃 <c>other/tests/fixtures/parity/pricing.json</c>（525 条，不抽样）：
/// <c>calc_cost</c> 的 cost（容差 1e-6）与 formula（逐字相等）。
/// </summary>
public sealed class PricingParityTests
{
    private const double CostTolerance = 1e-6;

    public static TheoryData<string, int, int, string, decimal, decimal, string, string, decimal, string> Cases()
    {
        var data = new TheoryData<string, int, int, string, decimal, decimal, string, string, decimal, string>();
        using var doc = ParityFixture.Load("pricing.json");
        foreach (var c in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            var input = c.GetProperty("input");
            var expected = c.GetProperty("expected");
            data.Add(
                c.GetProperty("id").GetString() ?? string.Empty,
                input.GetProperty("pageCount").GetInt32(),
                input.GetProperty("copies").GetInt32(),
                input.GetProperty("duplex").GetString() ?? string.Empty,
                input.GetProperty("simplexPrice").GetDecimal(),
                input.GetProperty("duplexPrice").GetDecimal(),
                input.TryGetProperty("pageRange", out var pr) ? pr.GetString() ?? string.Empty : string.Empty,
                input.TryGetProperty("simplexPages", out var sp) ? sp.GetString() ?? string.Empty : string.Empty,
                expected.GetProperty("cost").GetDecimal(),
                expected.GetProperty("formula").GetString() ?? string.Empty);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void CalcCost_matches_python(
        string id,
        int pageCount,
        int copies,
        string duplex,
        decimal simplexPrice,
        decimal duplexPrice,
        string pageRange,
        string simplexPages,
        decimal expectedCost,
        string expectedFormula)
    {
        var (actualCost, actualFormula) = PrintPriceCalculator.CalcCost(
            pageCount,
            copies,
            duplex,
            simplexPrice,
            duplexPrice,
            pageRange,
            simplexPages);

        var delta = Math.Abs((double)(actualCost - expectedCost));
        Assert.True(
            delta <= CostTolerance,
            $"[{id}] cost 不等：actual={actualCost} expected={expectedCost} delta={delta}");
        Assert.True(
            expectedFormula == actualFormula,
            $"[{id}] formula 不等：actual=\"{actualFormula}\" expected=\"{expectedFormula}\"");
    }
}
