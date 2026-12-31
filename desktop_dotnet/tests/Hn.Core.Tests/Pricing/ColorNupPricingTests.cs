using Hn.Core.Pricing;

namespace Hn.Core.Tests.Pricing;

/// <summary>
/// 颜色模式 / 彩色单价 / N-up 计费回归 —— 对齐 printer_config.py calc_cost（含 verify_nup_layout.py
/// 4 个跨端 case 与 verify_color_mode_pricing.py 的定点断言）。
/// </summary>
public class ColorNupPricingTests
{
    [Theory]
    [InlineData(4, 1, "on", "", "grayscale", 4, 0.30, "1张×0.30")]
    [InlineData(8, 1, "on", "", "grayscale", 4, 0.40, "1张×0.40")]
    [InlineData(10, 2, "on", "", "color", 4, 2.00, "(1张×0.60+1张×0.40)×2份")]
    [InlineData(12, 1, "off", "1-6", "color", 2, 1.20, "3张×0.40")]
    public void Verify_nup_layout_four_cross_end_cases(
        int pageCount,
        int copies,
        string duplex,
        string pageRange,
        string colorMode,
        int nup,
        double expectedCost,
        string expectedFormula)
    {
        // verify_nup_layout.py 以 (simplex=0.3, duplex=0.4, color=0.4/0.6) 调 calc_cost。
        var (cost, formula) = PrintPriceCalculator.CalcCost(
            pageCount,
            copies,
            duplex,
            0.3m,
            0.4m,
            pageRange,
            "",
            colorMode,
            0.4m,
            0.6m,
            nup);

        Assert.Equal((decimal)expectedCost, cost);
        Assert.Equal(expectedFormula, formula);
    }

    [Fact]
    public void Color_uses_default_color_prices_and_grayscale_bw_use_black_prices()
    {
        var (cGray, fGray) = PrintPriceCalculator.CalcCost(4, 1, "on", 0.3m, 0.4m, colorMode: "grayscale");
        var (cBw, fBw) = PrintPriceCalculator.CalcCost(4, 1, "on", 0.3m, 0.4m, colorMode: "bw");
        var (cColor, fColor) = PrintPriceCalculator.CalcCost(4, 1, "on", 0.3m, 0.4m, colorMode: "color");

        Assert.Equal(0.8m, cGray);
        Assert.Equal("2张×0.40", fGray);
        Assert.Equal(0.8m, cBw);
        Assert.Equal("2张×0.40", fBw);
        Assert.Equal(1.2m, cColor);
        Assert.Equal("2张×0.60", fColor);
    }

    [Fact]
    public void Color_odd_pages_with_copies_custom_prices_and_invariant_format()
    {
        var (cost, formula) = PrintPriceCalculator.CalcCost(
            5, 2, "on", 0.3m, 0.4m, colorMode: "  COLOR ", colorSimplexPrice: 0.5m, colorDuplexPrice: 0.8m);

        Assert.Equal(4.2m, cost);
        Assert.Equal("(2张×0.80+1张×0.50)×2份", formula);
    }

    [Fact]
    public void Color_single_page_hard_gate_and_default_color_prices()
    {
        var (cost, formula) = PrintPriceCalculator.CalcCost(1, 1, "on", 0.3m, 0.4m, colorMode: "color");
        Assert.Equal(0.4m, cost);
        Assert.Equal("1张×0.40", formula);

        var (customCost, customFormula) = PrintPriceCalculator.CalcCost(
            1, 1, "on", 0.3m, 0.4m, colorMode: "color", colorSimplexPrice: 0.55m, colorDuplexPrice: 0.75m);
        Assert.Equal(0.55m, customCost);
        Assert.Equal("1张×0.55", customFormula);
    }

    [Fact]
    public void Bw_and_invalid_color_mode_use_black_simplex_price()
    {
        var (bw, bwFormula) = PrintPriceCalculator.CalcCost(
            4, 1, "off", 0.2m, 0.3m, colorMode: "bw", colorSimplexPrice: 1.0m, colorDuplexPrice: 2.0m);
        var (invalid, invalidFormula) = PrintPriceCalculator.CalcCost(
            4, 1, "off", 0.2m, 0.3m, colorMode: "mono", colorSimplexPrice: 1.0m, colorDuplexPrice: 2.0m);
        Assert.Equal(0.8m, bw);
        Assert.Equal("4张×0.20", bwFormula);
        Assert.Equal(0.8m, invalid);
        Assert.Equal("4张×0.20", invalidFormula);
    }

    [Fact]
    public void Page_range_applies_before_simplex_and_copies_wrap_formula()
    {
        var (cost, formula) = PrintPriceCalculator.CalcCost(
            5, 3, "off", 0.2m, 0.3m, "2-4", "", "color", 0.4m, 0.6m);

        Assert.Equal(3.6m, cost);
        Assert.Equal("(3张×0.40)×3份", formula);
    }

    [Fact]
    public void Color_duplex_with_black_simplex_page_set_uses_color_prices_per_side()
    {
        // 4 页全双面，1-2 单面、3-4 双面：双面 1 张×0.60 + 单面 2 张×0.40。
        var (cost, formula) = PrintPriceCalculator.CalcCost(
            4, 1, "on", 0.2m, 0.3m, "", "1-2", "color", 0.4m, 0.6m);

        Assert.Equal(1.4m, cost);
        Assert.Equal("1张×0.60+2张×0.40", formula);
    }

    [Fact]
    public void Nup_uses_effective_page_count_collapses_and_ignores_simplex_pages()
    {
        var (cost, formula) = PrintPriceCalculator.CalcCost(
            10, 1, "on", 0.3m, 0.4m, "1-2", "1", "color", 0.4m, 0.6m, 4);
        Assert.Equal(0.4m, cost); // 有效 2 页 @4-up = 1 物理页 -> 单页硬闸门按单面
        Assert.Equal("1张×0.40", formula);

        var (ignoredSimplexCost, ignoredSimplexFormula) = PrintPriceCalculator.CalcCost(
            8, 1, "on", 0.2m, 0.3m, "", "1-4", pagesPerSheet: 4);
        Assert.Equal(0.3m, ignoredSimplexCost); // 8 页 @4-up = 2 物理页 -> 1 张双面，单面页不参与
        Assert.Equal("1张×0.30", ignoredSimplexFormula);
    }

    [Fact]
    public void Nup_odd_physical_sides_and_copies()
    {
        var (c7, f7) = PrintPriceCalculator.CalcCost(
            7, 1, "on", 0.3m, 0.4m, colorMode: "color", colorSimplexPrice: 0.4m, colorDuplexPrice: 0.6m, pagesPerSheet: 2);
        Assert.Equal(1.2m, c7); // 7 页 @2-up = 4 面 -> 2 张双面
        Assert.Equal("2张×0.60", f7);

        var (c3, f3) = PrintPriceCalculator.CalcCost(
            3, 1, "on", 0.3m, 0.4m, pagesPerSheet: 4);
        Assert.Equal(0.3m, c3); // 1 物理页 -> 单页硬闸门
        Assert.Equal("1张×0.30", f3);

        var (c2, f2) = PrintPriceCalculator.CalcCost(7, 2, "on", 0.3m, 0.4m, pagesPerSheet: 16);
        Assert.Equal(0.6m, c2);
        Assert.Equal("(1张×0.30)×2份", f2);

        var (c5, f5) = PrintPriceCalculator.CalcCost(
            10, 1, "on", 0.3m, 0.4m, pagesPerSheet: 6);
        Assert.Equal(0.4m, c5); // 10 页 @6-up = 2 物理页 -> 1 张双面
        Assert.Equal("1张×0.40", f5);
    }

    [Fact]
    public void Nup_odd_physical_sides_duplex_formula_has_duplex_plus_remainder()
    {
        // 5 页 @2-up = 3 物理页 -> 1 双面 + 1 单面；color。
        var (cost, formula) = PrintPriceCalculator.CalcCost(
            5, 1, "on", 0.2m, 0.3m, colorMode: "color", pagesPerSheet: 2);
        Assert.Equal(1.0m, cost);
        Assert.Equal("1张×0.60+1张×0.40", formula);
    }

    [Fact]
    public void Invalid_pages_per_sheet_normalizes_to_one_and_keeps_old_semantics()
    {
        var (cost, formula) = PrintPriceCalculator.CalcCost(
            4, 1, "on", 0.2m, 0.3m, "", "1", pagesPerSheet: 3);
        Assert.Equal(0.7m, cost);
        Assert.Equal("1张×0.30+2张×0.20", formula);
    }

    [Fact]
    public void Zero_or_negative_page_count_returns_zero_and_empty_formula()
    {
        Assert.Equal((0m, ""), PrintPriceCalculator.CalcCost(0, 1, "on", 0.3m, 0.4m, colorMode: "color", pagesPerSheet: 4));
        Assert.Equal((0m, ""), PrintPriceCalculator.CalcCost(-1, 1, "off", colorMode: "color", pagesPerSheet: 4));
        Assert.Equal((0m, ""), PrintPriceCalculator.CalcCost(0, 1, "off", colorMode: "color"));
    }
}
