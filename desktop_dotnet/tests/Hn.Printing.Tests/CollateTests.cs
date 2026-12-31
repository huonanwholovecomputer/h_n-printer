using Hn.Core.Printing;

namespace Hn.Printing.Tests;

public class CollateTests
{
    private static int?[] Pages(PrintSequencePlan plan) =>
        plan.SingleSides!.Select(s => s.PageNumber).ToArray();

    [Fact]
    public void Simplex_collate_orders_copies_vs_uncollate_repeats_each_page()
    {
        var collated = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Pages = new[] { 1, 2, 3 },
            Copies = 3,
            Mode = PrintSequenceMode.Simplex,
            Collate = true,
        });
        Assert.Equal(new int?[] { 1, 2, 3, 1, 2, 3, 1, 2, 3 }, Pages(collated));
        Assert.Equal(9, collated.TotalSides);
        Assert.Equal(9, collated.Sheets);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8 }, collated.SingleSides!.Select(s => s.SheetIndex).ToArray());

        var uncollated = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Pages = new[] { 1, 2, 3 },
            Copies = 3,
            Mode = PrintSequenceMode.Simplex,
            Collate = false,
        });
        Assert.Equal(new int?[] { 1, 1, 1, 2, 2, 2, 3, 3, 3 }, Pages(uncollated));
        Assert.Equal(9, uncollated.TotalSides);
        Assert.Equal(9, uncollated.Sheets);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8 }, uncollated.SingleSides!.Select(s => s.SheetIndex).ToArray());
    }

    [Fact]
    public void Auto_duplex_collate_and_uncollate_match_python_sequences_and_blank_padding()
    {
        var evenCollated = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Pages = new[] { 1, 2, 3, 4 },
            Copies = 2,
            Mode = PrintSequenceMode.AutoDuplex,
            Collate = true,
        });
        Assert.Equal(new int?[] { 1, 2, 3, 4, 1, 2, 3, 4 }, Pages(evenCollated));
        Assert.Equal(0, evenCollated.BlankPlaceholders);

        var evenUncollated = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Pages = new[] { 1, 2, 3, 4 },
            Copies = 2,
            Mode = PrintSequenceMode.AutoDuplex,
            Collate = false,
        });
        Assert.Equal(new int?[] { 1, 2, 1, 2, 3, 4, 3, 4 }, Pages(evenUncollated));
        Assert.Equal(4, evenUncollated.Sheets);

        // 奇数页 collate：副本之间补空白分隔页。
        var oddCollated = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Pages = new[] { 1, 2, 3 },
            Copies = 2,
            Mode = PrintSequenceMode.AutoDuplex,
            Collate = true,
        });
        Assert.Equal(new int?[] { 1, 2, 3, null, 1, 2, 3 }, Pages(oddCollated));
        Assert.Equal(4, oddCollated.Sheets);
        Assert.Equal(1, oddCollated.BlankPlaceholders);

        // 奇数页 uncollate：末张奇数页在前 copies-1 份补空白背面，最后一份不补。
        var oddUncollated = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Pages = new[] { 1, 2, 3 },
            Copies = 2,
            Mode = PrintSequenceMode.AutoDuplex,
            Collate = false,
        });
        Assert.Equal(new int?[] { 1, 2, 1, 2, 3, null, 3 }, Pages(oddUncollated));
        Assert.Equal(4, oddUncollated.Sheets);
        Assert.Equal(1, oddUncollated.BlankPlaceholders);
        Assert.Equal(new[] { 0, 0, 1, 1, 2, 2, 3 }, oddUncollated.SingleSides!.Select(s => s.SheetIndex).ToArray());
    }

    private static List<(int? Front, int? Back)> SimulatePhysicalStack(PrintSequencePlan plan)
    {
        var pass1 = plan.Pass1Sides!.Select(s => s.PageNumber).ToList();
        var pass2 = plan.Pass2Sides!.Select(s => s.PageNumber).ToList();
        var sheets = pass1.Select(page => new List<int?> { page, null }).ToList();
        var order2 = Enumerable.Reverse(sheets).ToList();
        for (var i = 0; i < order2.Count; i++)
        {
            order2[i][1] = pass2[i];
        }

        return sheets.Select(s => (s[0], s[1])).ToList();
    }

    [Fact]
    public void Manual_duplex_collate_and_uncollate_preserve_physical_pairing()
    {
        PrintSequencePlan Build(bool collate, int[] pages, int copies, string colorMode) =>
            PrintSequencePlanner.Build(new PrintSequenceOptions
            {
                Label = "doc.pdf",
                Pages = pages,
                Copies = copies,
                Mode = PrintSequenceMode.ManualDuplex,
                Collate = collate,
                ColorMode = colorMode,
                First = "odd",
                ReverseSecond = true,
                SecondRotate180 = true,
            });

        var collated = Build(true, new[] { 1, 2, 3, 4 }, 2, ColorModes.Color);
        Assert.Equal(new int?[] { 1, 3, 1, 3 }, collated.Pass1Sides!.Select(s => s.PageNumber).ToArray());
        Assert.Equal(new int?[] { 4, 2, 4, 2 }, collated.Pass2Sides!.Select(s => s.PageNumber).ToArray());
        Assert.Equal(new[] { 0, 1, 2, 3 }, collated.Pass1Sides!.Select(s => s.SheetIndex).ToArray());
        Assert.Equal(new[] { 3, 2, 1, 0 }, collated.Pass2Sides!.Select(s => s.SheetIndex).ToArray());
        Assert.Equal(new (int?, int?)[] { (1, 2), (3, 4), (1, 2), (3, 4) }, SimulatePhysicalStack(collated));
        Assert.Equal(4, collated.Sheets);
        Assert.Equal(8, collated.TotalSides);
        Assert.All(collated.Pass1Sides!, s => Assert.Equal(ColorModes.Color, s.ColorMode));
        Assert.All(collated.Pass2Sides!, s => Assert.Equal(ColorModes.Color, s.ColorMode));
        Assert.All(collated.PassColorModes(1), c => Assert.Equal(ColorModes.Color, c));
        Assert.All(collated.PassColorModes(2), c => Assert.Equal(ColorModes.Color, c));
        Assert.Equal("color", collated.ColorMode);
        Assert.Equal(ColorModes.Color, collated.Pass1Job!.ColorMode);
        Assert.Equal("off", collated.Pass2Job!.Duplex);
        Assert.Equal(1, collated.Pass1Job.Copies);

        var uncollated = Build(false, new[] { 1, 2, 3, 4 }, 2, ColorModes.Bw);
        Assert.Equal(new int?[] { 1, 1, 3, 3 }, uncollated.Pass1Sides!.Select(s => s.PageNumber).ToArray());
        Assert.Equal(new int?[] { 4, 4, 2, 2 }, uncollated.Pass2Sides!.Select(s => s.PageNumber).ToArray());
        Assert.Equal(new (int?, int?)[] { (1, 2), (1, 2), (3, 4), (3, 4) }, SimulatePhysicalStack(uncollated));
        Assert.Equal(4, uncollated.Sheets);
        Assert.All(uncollated.Pass1Sides!, s => Assert.Equal(ColorModes.Bw, s.ColorMode));
        Assert.All(uncollated.PassColorModes(2), c => Assert.Equal(ColorModes.Bw, c));

        var oddUncollated = Build(false, new[] { 1, 2, 3 }, 2, ColorModes.Grayscale);
        Assert.Equal(new int?[] { 1, 1, 3, 3 }, oddUncollated.Pass1Sides!.Select(s => s.PageNumber).ToArray());
        Assert.Equal(new int?[] { null, null, 2, 2 }, oddUncollated.Pass2Sides!.Select(s => s.PageNumber).ToArray());
        Assert.Equal(new (int?, int?)[] { (1, 2), (1, 2), (3, null), (3, null) }, SimulatePhysicalStack(oddUncollated));
        Assert.Equal(4, oddUncollated.Sheets);
        Assert.Equal(2, oddUncollated.BlankPlaceholders);
        Assert.All(oddUncollated.PassColorModes(2), c => Assert.Equal(ColorModes.Grayscale, c));
    }

    [Fact]
    public void Manual_duplex_rotation_flags_and_legacy_color_bool_still_work_with_uncollated_flow()
    {
        var plan = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Pages = new[] { 1, 2, 3 },
            Copies = 2,
            Mode = PrintSequenceMode.ManualDuplex,
            Collate = false,
            Monochrome = false, // 旧调用：未填 ColorMode 但 Monochrome=false ⇒ color
            First = "odd",
            ReverseSecond = true,
            SecondRotate180 = true,
        });
        Assert.Equal(ColorModes.Color, plan.ColorMode);
        Assert.All(plan.Pass1Sides!, s =>
        {
            Assert.Equal(ColorModes.Color, s.ColorMode);
            Assert.False(s.Monochrome);
            Assert.Equal(PrintRotation.None, s.Rotation);
        });
        Assert.All(plan.Pass2Sides!, s =>
        {
            Assert.Equal(ColorModes.Color, s.ColorMode);
            Assert.False(s.Monochrome);
        });
        Assert.All(plan.Pass2Sides!.Where(s => s.PageNumber is not null), s => Assert.Equal(PrintRotation.Rotate180, s.Rotation));
        Assert.Equal(ColorModes.Color, plan.Pass2Job!.EffectiveColorMode);
    }
}
