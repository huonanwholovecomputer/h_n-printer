using System.Text.Json.Nodes;
using Hn.Backend.Orders;
using Hn.Core.Pricing;

namespace Hn.Backend.Tests;

public class M4DataOrderMathTests
{
    [Fact]
    public void Normalizers_cover_color_nup_collate_ppt_options()
    {
        Assert.Equal("grayscale", OrderMath.NormalizeColorMode("  "));
        Assert.Equal("color", OrderMath.NormalizeColorMode(" COLOR "));
        Assert.Equal("bw", OrderMath.NormalizeColorMode("bw"));
        Assert.Equal("grayscale", OrderMath.NormalizeColorMode("invalid"));

        Assert.Equal(4, OrderMath.NormalizePagesPerSheet(4));
        Assert.Equal(8, OrderMath.NormalizePagesPerSheet("8"));
        Assert.Equal(1, OrderMath.NormalizePagesPerSheet(3));
        Assert.Equal(1, OrderMath.NormalizePagesPerSheet("abc"));
        Assert.Equal(1, OrderMath.NormalizePagesPerSheet((JsonNode?)null));

        Assert.True(OrderMath.NormalizeCollate((JsonNode?)null));
        Assert.True(OrderMath.NormalizeCollate(true));
        Assert.False(OrderMath.NormalizeCollate(false));
        Assert.False(OrderMath.NormalizeCollate(0));
        Assert.True(OrderMath.NormalizeCollate(2));
        Assert.False(OrderMath.NormalizeCollate("off"));
        Assert.False(OrderMath.NormalizeCollate("OFF"));
        Assert.False(OrderMath.NormalizeCollate("no"));
        Assert.True(OrderMath.NormalizeCollate("anything"));

        Assert.Equal("{}", OrderMath.NormalizePptOptions(null));
        Assert.Equal("{}", OrderMath.NormalizePptOptions("not-json"));
        Assert.Equal("{}", OrderMath.NormalizePptOptions(new JsonArray(1, 2)));
        Assert.Equal("{\"slides\":true,\"handout\":2}", OrderMath.NormalizePptOptions(new JsonObject { ["slides"] = true, ["handout"] = 2 }));
        Assert.Equal("{\"slides\":true,\"handout\":2}", OrderMath.NormalizePptOptions(" { \"slides\" : true, \"handout\" : 2 } "));
        var parsed = OrderMath.ParsePptOptions("{broken");
        Assert.Empty(parsed);
        Assert.True(OrderMath.ParsePptOptions("{\"a\":1}")["a"]!.GetValue<int>() == 1);
    }

    [Fact]
    public void Price_pending_matches_python_extension_policy()
    {
        Assert.False(OrderMath.IsPricePending("TEST.pdf", 4, 0));
        Assert.False(OrderMath.IsPricePending("TEST.jpg", 1, 0));
        Assert.True(OrderMath.IsPricePending("TEST.docx", 4, 0));
        Assert.False(OrderMath.IsPricePending("TEST.docx", 4, 1));
        Assert.True(OrderMath.IsPricePending("no-extension", 4, 0));
        Assert.True(OrderMath.IsPricePending("TEST.pptx", 4, 0));
        Assert.True(OrderMath.IsPricePending("TEST.pptx", 4, 0, false));
        Assert.False(OrderMath.IsPricePending("TEST.pptx", 4, 0, true));
        Assert.True(OrderMath.IsPricePending("TEST.pdf", 0, 1));
        foreach (var ext in new[] { "doc", "docx", "md", "txt", "csv", "xls", "xlsx", "wps", "et", "rtf", "ppt", "pptx", "dps", "odp" })
            Assert.True(OrderMath.IsPricePending("TEST." + ext, 3, 0), ext);
    }

    [Fact]
    public void Legacy_seven_argument_compute_keeps_old_snapshots()
    {
        var snap = OrderMath.Compute(10, 2, "on", "1-5", "1", 0.2m, 0.3m);
        Assert.Equal(5, snap.EffectivePagesPerCopy);
        Assert.Equal(3, snap.SheetsPerCopy);
        Assert.Equal(10, snap.TotalPackedPages);
        Assert.Equal(6, snap.TotalSheets);
        Assert.Equal(1.6, snap.TotalPrice, 6);
        Assert.Equal(2, snap.CalcDupSheets);
        Assert.Equal(1, snap.CalcSingleSheets);
        Assert.Equal("grayscale", snap.ColorMode);
        Assert.Equal(0, snap.ColorPages);
        Assert.Equal(10, snap.BwPages);
        Assert.Equal(6, snap.BwSheets);
    }

    [Fact]
    public void Color_and_nup_snapshot_align_with_PrintPriceCalculator()
    {
        var cases = new (int Pages, int Copies, string Duplex, string Range, string Simplex, string ColorMode, int Nup, decimal Cost)[]
        {
            (4, 1, "on", "", "", "color", 1, 1.20m),
            (4, 1, "on", "", "", "grayscale", 1, 0.60m),
            (4, 1, "on", "", "", "bw", 1, 0.60m),
            (5, 2, "on", "", "", "color", 1, 3.20m),
            (8, 1, "on", "", "", "color", 4, 0.60m),
            (8, 1, "on", "", "", "grayscale", 4, 0.30m),
            (5, 2, "on", "", "", "color", 2, 2.00m),
            (8, 1, "off", "", "", "bw", 4, 0.40m),
            (1, 1, "on", "", "", "color", 1, 0.40m),
        };
        foreach (var c in cases)
        {
            var snap = OrderMath.Compute(c.Pages, c.Copies, c.Duplex, c.Range, c.Simplex, 0.2m, 0.3m,
                c.ColorMode, 0.4m, 0.6m, c.Nup);
            var calc = PrintPriceCalculator.CalcCost(c.Pages, c.Copies, c.Duplex, 0.2m, 0.3m, c.Range, c.Simplex,
                c.ColorMode, 0.4m, 0.6m, c.Nup).Cost;
            Assert.Equal((double)Math.Round(calc, 2, MidpointRounding.AwayFromZero), snap.TotalPrice, 6);
            Assert.Equal((double)c.Cost, snap.TotalPrice, 6);
            if (snap.ColorMode == "color")
            {
                Assert.Equal(snap.TotalPackedPages, snap.ColorPages);
                Assert.Equal(snap.TotalSheets, snap.ColorSheets);
                Assert.Equal(0, snap.BwPages);
                Assert.Equal(0, snap.BwSheets);
            }
            else
            {
                Assert.Equal(0, snap.ColorPages);
                Assert.Equal(0, snap.ColorSheets);
                Assert.Equal(snap.TotalPackedPages, snap.BwPages);
                Assert.Equal(snap.TotalSheets, snap.BwSheets);
            }
        }

        var nup8 = OrderMath.Compute(8, 1, "on", "", "", 0.2m, 0.3m, "color", 0.4m, 0.6m, 4);
        Assert.Equal(2, nup8.EffectivePagesPerCopy);
        Assert.Equal(1, nup8.SheetsPerCopy);
        Assert.Equal(2, nup8.TotalPackedPages);
        Assert.Equal(1, nup8.TotalSheets);
        Assert.Equal(1, nup8.CalcDupSheets);
        Assert.Equal(0, nup8.CalcSingleSheets);

        var oddNup = OrderMath.Compute(5, 2, "on", "", "", 0.2m, 0.3m, "bw", 0.4m, 0.6m, 2);
        Assert.Equal(3, oddNup.EffectivePagesPerCopy);
        Assert.Equal(2, oddNup.SheetsPerCopy);
        Assert.Equal(6, oddNup.TotalPackedPages);
        Assert.Equal(4, oddNup.TotalSheets);
        Assert.Equal(1, oddNup.CalcDupSheets);
        Assert.Equal(1, oddNup.CalcSingleSheets);
    }
}
