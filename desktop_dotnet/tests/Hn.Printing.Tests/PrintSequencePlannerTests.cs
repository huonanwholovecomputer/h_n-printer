using Hn.Core.Duplex;

namespace Hn.Printing.Tests;

public class PrintSequencePlannerTests
{
    [Fact]
    public void Simplex_expands_copies_into_sides_and_keeps_driver_copies_at_one()
    {
        var plan = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Label = "a.pdf",
            Pages = new[] { 2, 4 },
            Copies = 2,
            Mode = PrintSequenceMode.Simplex,
            PrinterName = "HP LaserJet 1020",
        });

        Assert.Equal("simplex", plan.Mode);
        Assert.NotNull(plan.SingleJob);
        Assert.Equal("off", plan.SingleJob!.Duplex);
        Assert.Equal(1, plan.SingleJob.Copies);
        Assert.True(plan.SingleJob.SplitAllowed);
        Assert.Equal("HP LaserJet 1020", plan.SingleJob.PrinterName);
        Assert.Equal(new[] { 2, 4, 2, 4 }, plan.SingleSides!.Select(s => s.PageNumber!.Value).ToArray());
        Assert.Equal(new[] { 0, 1, 2, 3 }, plan.SingleSides!.Select(s => s.SheetIndex).ToArray());
        Assert.Equal(4, plan.TotalSides);
        Assert.Equal(4, plan.Sheets);
        Assert.Null(plan.Pass1Job);
    }

    [Fact]
    public void Auto_duplex_inserts_blank_separator_between_odd_copies_and_uses_driver_duplex()
    {
        var plan = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Label = "odd.pdf",
            Pages = new[] { 1, 2, 3 },
            Copies = 3,
            Mode = PrintSequenceMode.AutoDuplex,
            PrinterName = "HP LaserJet M232",
        });

        Assert.Equal("auto", plan.Mode);
        Assert.NotNull(plan.SingleJob);
        Assert.Equal("on", plan.SingleJob!.Duplex);
        Assert.Equal(1, plan.SingleJob.Copies);
        Assert.True(plan.SingleJob.SplitAllowed);
        var pages = plan.SingleSides!.Select(s => s.PageNumber).ToArray();
        Assert.Equal(11, pages.Length);
        Assert.Equal(new int?[] { 1, 2, 3, null, 1, 2, 3, null, 1, 2, 3 }, pages);
        Assert.Equal(2, plan.BlankPlaceholders);
        Assert.Equal(6, plan.Sheets);
        Assert.Equal(new[] { 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5 }, plan.SingleSides!.Select(s => s.SheetIndex).ToArray());
    }

    [Fact]
    public void Auto_duplex_even_pages_copies_have_no_blank_separator()
    {
        var plan = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Pages = new[] { 1, 2 },
            Copies = 2,
            Mode = PrintSequenceMode.AutoDuplex,
        });

        Assert.Equal(new int?[] { 1, 2, 1, 2 }, plan.SingleSides!.Select(s => s.PageNumber).ToArray());
        Assert.Equal(0, plan.BlankPlaceholders);
        Assert.Equal(2, plan.Sheets);
    }

    [Fact]
    public void Manual_duplex_uses_single_source_of_truth_for_page_order_rotation_and_simplex_drivers()
    {
        var plan = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Label = "five.pdf",
            Pages = new[] { 1, 2, 3, 4, 5 },
            Copies = 1,
            Mode = PrintSequenceMode.ManualDuplex,
            PrinterName = "HP LaserJet 1020",
            First = ManualDuplexPlanner.FirstOdd,
            ReverseSecond = true,
            SecondRotate180 = true,
        });

        Assert.Equal("manual", plan.Mode);
        Assert.NotNull(plan.Pass1Job);
        Assert.NotNull(plan.Pass2Job);
        Assert.Null(plan.SingleJob);
        Assert.Equal("off", plan.Pass1Job!.Duplex);
        Assert.Equal("off", plan.Pass2Job!.Duplex);
        Assert.False(plan.Pass1Job.SplitAllowed);
        Assert.False(plan.Pass2Job.SplitAllowed);
        Assert.Equal(1, plan.Pass1Job.Copies);
        Assert.Equal(1, plan.Pass2Job.Copies);
        Assert.Equal(new int?[] { 1, 3, 5 }, plan.Pass1Sides!.Select(s => s.PageNumber).ToArray());
        Assert.Equal(new int?[] { null, 4, 2 }, plan.Pass2Sides!.Select(s => s.PageNumber).ToArray());
        Assert.All(plan.Pass1Sides!, s => Assert.Equal(PrintRotation.None, s.Rotation));
        Assert.All(plan.Pass2Sides!, s => Assert.Equal(PrintRotation.Rotate180, s.Rotation));
        Assert.Equal(new[] { 0, 1, 2 }, plan.Pass1Sides!.Select(s => s.SheetIndex).ToArray());
        Assert.Equal(new[] { 2, 1, 0 }, plan.Pass2Sides!.Select(s => s.SheetIndex).ToArray());
        Assert.Equal(3, plan.Sheets);
        Assert.Equal(6, plan.TotalSides);
        Assert.Equal(1, plan.BlankPlaceholders);
    }

    [Fact]
    public void Manual_duplex_even_first_and_no_reverse_second_override_order_and_rotation()
    {
        var plan = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Pages = new[] { 1, 2, 3, 4 },
            Copies = 1,
            Mode = PrintSequenceMode.ManualDuplex,
            First = ManualDuplexPlanner.FirstEven,
            ReverseSecond = false,
            SecondRotate180 = false,
        });

        Assert.Equal(new int?[] { 2, 4 }, plan.Pass1Sides!.Select(s => s.PageNumber).ToArray());
        Assert.Equal(new int?[] { 1, 3 }, plan.Pass2Sides!.Select(s => s.PageNumber).ToArray());
        Assert.All(plan.Pass2Sides!, s => Assert.Equal(PrintRotation.None, s.Rotation));
        Assert.Equal(2, plan.Sheets);
    }

    [Fact]
    public void Invalid_inputs_are_rejected_before_any_backend_is_created()
    {
        Assert.Throws<ArgumentException>(() => PrintSequencePlanner.Build(new PrintSequenceOptions { Pages = Array.Empty<int>() }));
        Assert.Throws<ArgumentOutOfRangeException>(() => PrintSequencePlanner.Build(new PrintSequenceOptions { Pages = new[] { 0 } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => PrintSequencePlanner.Build(new PrintSequenceOptions { Pages = new[] { 1 }, Copies = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => PrintSequencePlanner.Build(new PrintSequenceOptions { Pages = new[] { 1 }, ChunkSides = -1 }));
    }

    [Theory]
    [InlineData(PrintSequenceMode.AutoDuplex)]
    [InlineData(PrintSequenceMode.ManualDuplex)]
    public void Single_page_request_degrades_to_effective_simplex_off(PrintSequenceMode requested)
    {
        var plan = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Label = "one.pdf",
            Pages = new[] { 1 },
            Copies = 3,
            Mode = requested,
            PrinterName = "HP LaserJet 1020",
        });

        Assert.Equal("simplex", plan.Mode);
        Assert.NotNull(plan.SingleJob);
        Assert.Equal("off", plan.SingleJob!.Duplex);
        Assert.Null(plan.Pass1Job);
        Assert.Null(plan.Pass2Job);
        Assert.Equal(new int?[] { 1, 1, 1 }, plan.SingleSides!.Select(s => s.PageNumber).ToArray());
        Assert.Equal(3, plan.Sheets);
        Assert.Contains(plan.Notes, note => note.Contains("单页硬闸门", StringComparison.Ordinal));
    }
}
