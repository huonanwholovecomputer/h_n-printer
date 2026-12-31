using Hn.Core.Duplex;

namespace Hn.Core.Tests.Duplex;

/// <summary>collate / 颜色模式透传 / ExpandPlansForCopies 对齐 manual_duplex.py。</summary>
public class CollateColorTests
{
    [Fact]
    public void ExpandPlansForCopies_collate_labels_and_preserves_fields()
    {
        var plans = new[]
        {
            new FilePlan("a.pdf", new[] { 1, 2, 3 }, true, null, "color"),
            new FilePlan("", new[] { 4, 5 }, false, false, "bw"),
        };

        var expanded = ManualDuplexPlanner.ExpandPlansForCopies(plans, 2, collate: true);

        Assert.Equal(4, expanded.Count);
        Assert.Equal(new[] { "a.pdf（第1份）", "第1份", "a.pdf（第2份）", "第2份" }, expanded.Select(p => p.Label));
        Assert.Equal(new[] { 1, 2, 3 }, expanded[0].Pages);
        Assert.Equal(new[] { 1, 2, 3 }, expanded[2].Pages);
        Assert.Equal(new[] { 4, 5 }, expanded[1].Pages);
        Assert.Equal(new[] { 4, 5 }, expanded[3].Pages);
        Assert.True(expanded[0].Duplex);
        Assert.Null(expanded[0].SecondRotate);
        Assert.Equal("color", expanded[0].ColorMode);
        Assert.False(expanded[1].Duplex);
        Assert.False(expanded[1].SecondRotate);
        Assert.Equal("bw", expanded[1].ColorMode);
        Assert.Equal("color", expanded[2].ColorMode);
        Assert.Equal("bw", expanded[3].ColorMode);
    }

    [Fact]
    public void ExpandPlansForCopies_non_collate_groups_duplex_pairs_and_simplex_pages()
    {
        var plans = new[]
        {
            new FilePlan("a.pdf", new[] { 1, 2, 3 }, true, null, "color"),
            new FilePlan("", new[] { 4, 5 }, false, false, "bw"),
        };

        var expanded = ManualDuplexPlanner.ExpandPlansForCopies(plans, 2, collate: false);

        Assert.Equal(8, expanded.Count);
        Assert.Equal(
            new[] { 1, 2, 1, 2, 3, 3, 4, 4, 5, 5 },
            expanded.SelectMany(p => p.Pages).ToArray());
        Assert.Equal(new[] { true, true, false, false, false, false, false, false }, expanded.Select(p => p.Duplex));
        Assert.Equal(new[] { "color", "color", "color", "color", "bw", "bw", "bw", "bw" }, expanded.Select(p => p.ColorMode));
        Assert.All(expanded.Take(4), p => Assert.Equal("a.pdf", p.Label));
        Assert.All(expanded.Skip(4), p => Assert.Equal("", p.Label));
        // Python 原样透传 fp.second_rotate（None 也保留，不因 duplex 子段降级而改值）
        Assert.All(expanded.Take(4), p => Assert.Null(p.SecondRotate));
        Assert.All(expanded.Skip(4), p => Assert.False(p.SecondRotate));
    }

    [Fact]
    public void ExpandPlansForCopies_edge_cases_match_python()
    {
        var plans = new[] { new FilePlan("a.pdf", new[] { 1, 2 }, true, null, "color") };

        Assert.Empty(ManualDuplexPlanner.ExpandPlansForCopies(Array.Empty<FilePlan>(), 3));
        Assert.Equal(plans, ManualDuplexPlanner.ExpandPlansForCopies(plans, 1));
        Assert.Equal(plans, ManualDuplexPlanner.ExpandPlansForCopies(plans, 0));
        Assert.Equal(plans, ManualDuplexPlanner.ExpandPlansForCopies(plans, -2));
        Assert.Equal(new[] { "a.pdf（第1份）" }, ManualDuplexPlanner.ExpandPlansForCopies(plans, 2)
            .Select(p => p.Label).Take(1).ToArray());

        // 空页计划在对照模式下仍复制并加份数；非对照模式跳过。
        var withEmpty = new[] { new FilePlan("empty.pdf", Array.Empty<int>(), true, null, "color") };
        var collated = ManualDuplexPlanner.ExpandPlansForCopies(withEmpty, 2, collate: true);
        Assert.Equal(2, collated.Count);
        Assert.All(collated, p => Assert.Empty(p.Pages));
        Assert.Empty(ManualDuplexPlanner.ExpandPlansForCopies(withEmpty, 2, collate: false));
    }

    [Fact]
    public void BuildSheets_collate_true_repeats_whole_batch_and_inherits_color()
    {
        var files = new[]
        {
            new FilePlan("a.pdf", new[] { 1, 2, 3 }, true, null, "color"),
            new FilePlan("b.pdf", new[] { 1, 2 }, false, null, "bw"),
        };

        var sheets = ManualDuplexPlanner.BuildSheets(files, copies: 2, defaultRotate: false, collate: true);

        Assert.Equal(
            new[]
            {
                new Sheet("a.pdf", 1, 2, false, "color"),
                new Sheet("a.pdf", 3, null, false, "color"),
                new Sheet("b.pdf", 1, null, false, "bw"),
                new Sheet("b.pdf", 2, null, false, "bw"),
                new Sheet("a.pdf", 1, 2, false, "color"),
                new Sheet("a.pdf", 3, null, false, "color"),
                new Sheet("b.pdf", 1, null, false, "bw"),
                new Sheet("b.pdf", 2, null, false, "bw"),
            },
            sheets);
    }

    [Fact]
    public void BuildSheets_collate_false_repeats_each_physical_sheet_then_next()
    {
        var files = new[]
        {
            new FilePlan("a.pdf", new[] { 1, 2, 3 }, true, null, "color"),
            new FilePlan("b.pdf", new[] { 1, 2 }, false, null, "bw"),
        };

        var sheets = ManualDuplexPlanner.BuildSheets(files, copies: 2, defaultRotate: false, collate: false);

        Assert.Equal(
            new[]
            {
                new Sheet("a.pdf", 1, 2, false, "color"),
                new Sheet("a.pdf", 1, 2, false, "color"),
                new Sheet("a.pdf", 3, null, false, "color"),
                new Sheet("a.pdf", 3, null, false, "color"),
                new Sheet("b.pdf", 1, null, false, "bw"),
                new Sheet("b.pdf", 1, null, false, "bw"),
                new Sheet("b.pdf", 2, null, false, "bw"),
                new Sheet("b.pdf", 2, null, false, "bw"),
            },
            sheets);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public void BuildSheets_copies_below_one_treated_as_one_for_both_collate_modes(int copies)
    {
        var files = new[] { new FilePlan("a.pdf", new[] { 1, 2, 3 }, true, null, "color") };
        var collated = ManualDuplexPlanner.BuildSheets(files, copies, false, true);
        var uncollated = ManualDuplexPlanner.BuildSheets(files, copies, false, false);
        Assert.Equal(2, collated.Count);
        Assert.Equal(collated, uncollated);
        Assert.Equal(new[] { "color", "color" }, collated.Select(s => s.ColorMode));
    }

    [Fact]
    public void BuildSheets_returns_empty_when_no_sheets_and_legacy_color_defaults_empty()
    {
        Assert.Empty(ManualDuplexPlanner.BuildSheets(Array.Empty<FilePlan>(), 3));
        var sheets = ManualDuplexPlanner.BuildSheets(new[] { new FilePlan("a.pdf", new[] { 1 }) });
        Assert.Equal("", Assert.Single(sheets).ColorMode);
    }

    [Fact]
    public void PlanPasses_collate_false_slot_pages_and_colors_match_python()
    {
        var files = new[] { new FilePlan("a.pdf", new[] { 1, 2, 3 }, true, null, "color") };
        var plan = ManualDuplexPlanner.PlanPasses(files, copies: 2, collate: false);

        Assert.Equal(4, plan.SheetCount);
        Assert.Equal(new int?[] { 1, 1, 3, 3 }, plan.PassPages(1));
        Assert.Equal(new int?[] { null, null, 2, 2 }, plan.PassPages(2));
        Assert.Equal(new[] { "color", "color", "color", "color" }, plan.PassColorModes(1));
        Assert.Equal(new[] { "color", "color", "color", "color" }, plan.PassColorModes(2));
        Assert.All(plan.Sheets, s => Assert.Equal("color", s.ColorMode));
        Assert.All(plan.FirstPass, s => Assert.Equal("color", s.ColorMode));
        Assert.All(plan.SecondPass, s => Assert.Equal("color", s.ColorMode));
    }

    [Fact]
    public void PlanPasses_mixed_color_modes_travel_with_slots_and_blank_slots_inherit_sheet_color()
    {
        var files = new[]
        {
            new FilePlan("a.pdf", new[] { 1, 2, 3 }, true, null, "color"),
            new FilePlan("b.pdf", new[] { 1, 2 }, false, null, "bw"),
        };
        var plan = ManualDuplexPlanner.PlanPasses(files, copies: 1, collate: true);

        Assert.Equal(new int?[] { 1, 3, 1, 2 }, plan.PassPages(1));
        Assert.Equal(new int?[] { null, null, null, 2 }, plan.PassPages(2));
        Assert.Equal(new[] { "color", "color", "bw", "bw" }, plan.PassColorModes(1));
        Assert.Equal(new[] { "bw", "bw", "color", "color" }, plan.PassColorModes(2));
        Assert.Equal("bw", plan.SecondPass[0].ColorMode); // 空白槽位仍继承 bw 纸张颜色
    }

    [Fact]
    public void PlanPasses_without_color_keeps_empty_color_strings()
    {
        var plan = ManualDuplexPlanner.PlanPasses(new[] { new FilePlan("a.pdf", new[] { 1, 2 }) });
        Assert.Equal(new[] { "" }, plan.PassColorModes(1));
        Assert.Equal(new[] { "" }, plan.PassColorModes(2));
    }

    [Fact]
    public void FilePlansForPages_passes_color_to_every_split_plan()
    {
        var plans = ManualDuplexPlanner.FilePlansForPages(
            "a.pdf", new[] { 1, 2, 3, 4, 5 }, simplexPages: new[] { 1, 5 }, colorMode: "color");
        Assert.Equal(3, plans.Count);
        Assert.Equal(new[] { false, true, false }, plans.Select(p => p.Duplex));
        Assert.All(plans, p => Assert.Equal("color", p.ColorMode));

        var single = Assert.Single(ManualDuplexPlanner.FilePlansForPages("a.pdf", new[] { 1, 2 }, duplex: false, colorMode: "bw"));
        Assert.Equal("bw", single.ColorMode);
        var defaulted = Assert.Single(ManualDuplexPlanner.FilePlansForPages("a.pdf", new[] { 1, 2 }));
        Assert.Equal("", defaulted.ColorMode);
        Assert.Empty(ManualDuplexPlanner.FilePlansForPages("a.pdf", Array.Empty<int>(), colorMode: "color"));
    }
}
