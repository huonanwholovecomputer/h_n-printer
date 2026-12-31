using System.Globalization;
using Hn.Core.Duplex;
using Hn.Core.Pages;
using Hn.Core.Printing;

namespace Hn.Core.Pricing;

/// <summary>
/// 打印计价 —— 1:1 镜像 <c>local_print_tool/printer_config.py</c> 的 <c>calc_cost</c>：
/// 金额与「计算式」文本都必须逐字一致（计算式直接显示在账单/明细里）。
/// 单价均为每张纸价格；格式化固定 <see cref="CultureInfo.InvariantCulture"/>，
/// 否则中文区域会把 <c>0.20</c> 写成 <c>0,20</c>。
/// </summary>
public static class PrintPriceCalculator
{
    /// <summary>
    /// 计算打印费用（按纸张计费），返回 (金额, 计算式)。
    /// <paramref name="duplex"/> 只有精确等于 <c>"on"</c> 才走双面口径（与 Python 端一致）。
    /// 颜色模式/彩色单价/N-up 与 Python <c>printer_config.calc_cost</c> 逐项对齐：
    ///   · 彩色（color_mode=color）默认 0.40 / 0.60，灰度/bw 用黑白单价；
    ///   · N-up &gt; 1 时先按有效页范围折算物理面数 ceil(M/N)，再按单/双面 + 奇数余页计费
    ///     （物理面数 = 1 时单页硬闸门按 1 张单面计费）；
    ///   · N-up 计算式不追加额外后缀，与普通计算式同形。
    /// </summary>
    public static (decimal Cost, string Formula) CalcCost(
        int pageCount,
        int copies,
        string? duplex,
        decimal simplexPrice = 0.2m,
        decimal duplexPrice = 0.3m,
        string? pageRange = "",
        string? simplexPages = "",
        string? colorMode = null,
        decimal? colorSimplexPrice = null,
        decimal? colorDuplexPrice = null,
        int pagesPerSheet = 1)
    {
        if (pageCount <= 0)
        {
            return (0m, string.Empty);
        }

        var isColor = ColorModes.IsColor(colorMode);
        var effSp = isColor ? (colorSimplexPrice ?? 0.4m) : simplexPrice;
        var effDp = isColor ? (colorDuplexPrice ?? 0.6m) : duplexPrice;
        var nup = NupLayout.NormalizePagesPerSheet(pagesPerSheet);

        if (nup > 1)
        {
            var rawEffective = PageRange.Count(pageRange, pageCount);
            var physSides = NupLayout.PageCount(rawEffective, nup);
            if (physSides <= 0)
            {
                return (0m, string.Empty);
            }

            if (duplex != "on" || physSides == 1)
            {
                var costNup = physSides * effSp * copies;
                var formulaNup = FormattableString.Invariant($"{physSides}张×{effSp:F2}");
                if (copies > 1)
                {
                    formulaNup = FormattableString.Invariant($"({formulaNup})×{copies}份");
                }

                return (costNup, formulaNup);
            }

            var nupPairs = physSides / 2;
            var nupRemainder = physSides % 2;
            var nupTotal = (nupPairs * effDp + nupRemainder * effSp) * copies;
            var nupParts = new List<string>(2);
            if (nupPairs != 0)
            {
                nupParts.Add(FormattableString.Invariant($"{nupPairs}张×{effDp:F2}"));
            }

            if (nupRemainder != 0)
            {
                nupParts.Add(FormattableString.Invariant($"{nupRemainder}张×{effSp:F2}"));
            }

            var nupFormula = string.Join("+", nupParts);
            if (copies > 1)
            {
                nupFormula = FormattableString.Invariant($"({nupFormula})×{copies}份");
            }

            return (nupTotal, nupFormula);
        }

        if (duplex != "on")
        {
            // 单面：每页即一张纸（填了「单面页」也无意义 —— 本来就全是单面）。
            var effective = PageRange.Count(pageRange, pageCount);
            var cost = effective * effSp * copies;
            var formula = FormattableString.Invariant($"{effective}张×{effSp:F2}");
            if (copies > 1)
            {
                formula = FormattableString.Invariant($"({formula})×{copies}份");
            }

            return (cost, formula);
        }

        // 双面（可能混排「部分页单面」）：双面张 + 单面张。
        var selected = PageRange.SelectedPages(pageRange, pageCount);
        var simplex = PageRange.SimplexPageSet(pageRange, pageCount, simplexPages);
        // 计费单元只此一处：Hn.Core.Duplex.ManualDuplexPlanner.ChargeUnits（不再有 Pricing 私有副本）。
        var (pairs, remainder) = ManualDuplexPlanner.ChargeUnits(selected, simplex);
        var total = (pairs * effDp + remainder * effSp) * copies;

        var parts = new List<string>(2);
        if (pairs != 0)
        {
            parts.Add(FormattableString.Invariant($"{pairs}张×{effDp:F2}"));
        }

        if (remainder != 0)
        {
            parts.Add(FormattableString.Invariant($"{remainder}张×{effSp:F2}"));
        }

        if (parts.Count == 0)
        {
            return (0m, string.Empty);
        }

        var formula2 = string.Join("+", parts);
        if (copies > 1)
        {
            formula2 = FormattableString.Invariant($"({formula2})×{copies}份");
        }

        return (total, formula2);
    }
}
