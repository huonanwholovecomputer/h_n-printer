using Hn.Core.Duplex;

namespace Hn.Core.Tests.Duplex;

/// <summary>
/// Python 语义的定点回归（夹具没覆盖到的边界与显式文案）。
/// 夹具是主判据；这里补：参数校验、copies 下限、1-based/0-based 转换点、两条 notes 原文。
/// </summary>
public class ManualDuplexPlannerSemanticsTests
{
    [Theory]
    [InlineData(true, "short-edge", false)]
    [InlineData(false, "short-edge", true)]
    [InlineData(true, "", true)]
    [InlineData(true, "long-edge", true)]
    [InlineData(false, "long-edge", false)]
    [InlineData(true, null, true)]
    [InlineData(true, "Short-Edge", true)] // Python 是大小写敏感的精确比较
    public void RotateSecondFor_matches_python_truth_table(
        bool secondRotate180,
        string? duplexMode,
        bool expected)
    {
        Assert.Equal(expected, ManualDuplexPlanner.RotateSecondFor(secondRotate180, duplexMode));
    }

    [Fact]
    public void BuildSheets_pairs_duplex_pages_and_gives_each_simplex_page_its_own_sheet()
    {
        var files = new[]
        {
            new FilePlan("a.pdf", new[] { 1, 2, 3 }),
            new FilePlan("b.pdf", new[] { 1, 2, 3 }, Duplex: false),
            new FilePlan("c.pdf", new[] { 9 }, SecondRotate: false),
        };

        var sheets = ManualDuplexPlanner.BuildSheets(files, copies: 1, defaultRotate: true);

        Assert.Equal(
            new[]
            {
                new Sheet("a.pdf", 1, 2, true),
                new Sheet("a.pdf", 3, null, true),
                new Sheet("b.pdf", 1, null, true),
                new Sheet("b.pdf", 2, null, true),
                new Sheet("b.pdf", 3, null, true),
                new Sheet("c.pdf", 9, null, false),
            },
            sheets);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(1)]
    public void BuildSheets_treats_copies_below_one_as_one(int copies)
    {
        var sheets = ManualDuplexPlanner.BuildSheets(
            new[] { new FilePlan("a.pdf", new[] { 1, 2 }) },
            copies);

        Assert.Single(sheets);
    }

    [Fact]
    public void PlanPasses_even_swaps_sides_and_first_pass_never_rotates()
    {
        var files = new[] { new FilePlan("a.pdf", new[] { 1, 2, 3, 4 }, SecondRotate: true) };

        var plan = ManualDuplexPlanner.PlanPasses(
            files,
            copies: 1,
            first: ManualDuplexPlanner.FirstEven,
            reverseSecond: true,
            secondRotate180: false);

        Assert.Equal(2, plan.SheetCount);
        Assert.Equal(new int?[] { 2, 4 }, plan.PassPages(1));
        Assert.Equal(new int?[] { 3, 1 }, plan.PassPages(2)); // 先换面、再整体反转
        Assert.All(plan.FirstPass, slot => Assert.False(slot.Rotate));
        Assert.All(plan.SecondPass, slot => Assert.True(slot.Rotate));
        Assert.Equal(new[] { 1, 0 }, plan.SecondPass.Select(s => s.SheetIndex));
        Assert.Equal(1, plan.Copies);
        Assert.True(plan.ReverseSecond);
        Assert.Equal(ManualDuplexPlanner.FirstEven, plan.First);
    }

    [Fact]
    public void PlanPasses_without_reverse_keeps_second_pass_in_sheet_order()
    {
        var files = new[] { new FilePlan("a.pdf", new[] { 1, 2, 3, 4 }) };

        var plan = ManualDuplexPlanner.PlanPasses(
            files,
            copies: 1,
            reverseSecond: false,
            secondRotate180: false);

        Assert.Equal(new int?[] { 1, 3 }, plan.PassPages(1));
        Assert.Equal(new int?[] { 2, 4 }, plan.PassPages(2));
        Assert.Equal(new[] { 0, 1 }, plan.SecondPass.Select(s => s.SheetIndex));
        Assert.All(plan.SecondPass, slot => Assert.False(slot.Rotate));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ODD")]
    [InlineData("Even")]
    [InlineData("even ")]
    [InlineData("foo")]
    public void PlanPasses_rejects_unknown_first(string first)
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            ManualDuplexPlanner.PlanPasses(new[] { new FilePlan("a.pdf", new[] { 1 }) }, first: first));
        Assert.Equal("first", ex.ParamName);
    }

    [Fact]
    public void PlanPasses_rejects_null_first()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            ManualDuplexPlanner.PlanPasses(new[] { new FilePlan("a.pdf", new[] { 1 }) }, first: null!));
        Assert.Equal("first", ex.ParamName);
    }

    [Fact]
    public void SplitSimplexRuns_splits_on_simplex_pages_and_demotes_length_one_duplex_runs()
    {
        var runs = ManualDuplexPlanner.SplitSimplexRuns(new[] { 1, 2, 3, 4, 5, 6 }, new[] { 1, 6 });

        Assert.Equal(3, runs.Count);
        Assert.Equal(new[] { 1 }, runs[0].Pages);
        Assert.False(runs[0].Duplex);
        Assert.Equal(new[] { 2, 3, 4, 5 }, runs[1].Pages);
        Assert.True(runs[1].Duplex);
        Assert.Equal(new[] { 6 }, runs[2].Pages);
        Assert.False(runs[2].Duplex);

        var singles = ManualDuplexPlanner.SplitSimplexRuns(new[] { 1, 2, 3 }, new[] { 2 });
        Assert.Equal(3, singles.Count);
        Assert.All(singles, run => Assert.False(run.Duplex));
    }

    [Fact]
    public void FilePlansForPages_keeps_one_old_style_plan_when_there_is_nothing_to_split()
    {
        var nothingToSplit = ManualDuplexPlanner.FilePlansForPages(
            "a.pdf",
            new[] { 1, 2, 3, 4 },
            simplexPages: new[] { 9, 10 });

        var single = Assert.Single(nothingToSplit);
        Assert.Equal("a.pdf", single.Label);
        Assert.True(single.Duplex);
        Assert.Equal(new[] { 1, 2, 3, 4 }, single.Pages);
        Assert.Null(single.SecondRotate);

        var wholeSimplex = ManualDuplexPlanner.FilePlansForPages("a.pdf", new[] { 1, 2, 3 }, duplex: false);
        var singleSimplex = Assert.Single(wholeSimplex);
        Assert.False(singleSimplex.Duplex);
        Assert.Equal(new[] { 1, 2, 3 }, singleSimplex.Pages);

        Assert.Empty(ManualDuplexPlanner.FilePlansForPages("a.pdf", Array.Empty<int>()));
    }

    [Fact]
    public void FilePlansForPages_expands_mixed_runs_and_keeps_the_label_on_every_plan()
    {
        var plans = ManualDuplexPlanner.FilePlansForPages(
            "a.pdf",
            new[] { 1, 2, 3, 4, 5 },
            simplexPages: new[] { 1, 5 });

        Assert.Equal(3, plans.Count);
        Assert.All(plans, plan => Assert.Equal("a.pdf", plan.Label));
        Assert.Equal(new[] { 1 }, plans[0].Pages);
        Assert.False(plans[0].Duplex);
        Assert.Equal(new[] { 2, 3, 4 }, plans[1].Pages);
        Assert.True(plans[1].Duplex);
        Assert.Equal(new[] { 5 }, plans[2].Pages);
        Assert.False(plans[2].Duplex);
    }

    [Fact]
    public void CountSheets_and_ChargeUnits_follow_the_cover_split_example_from_python()
    {
        // 31 页：第 1 页单面、2-15 双面、16-23 单面、24-31 双面 ⇒ 20 张纸。
        var pages = Enumerable.Range(1, 31).ToList();
        var simplexPages = new[] { 1 }.Concat(Enumerable.Range(16, 8)).ToList();

        Assert.Equal(20, ManualDuplexPlanner.CountSheets(pages, simplexPages));
        var (duplexSheets, singleSheets) = ManualDuplexPlanner.ChargeUnits(pages, simplexPages);
        Assert.Equal(11, duplexSheets); // 7 + 4
        Assert.Equal(9, singleSheets);  // 1 + 8
        Assert.Equal(20, duplexSheets + singleSheets);
    }

    [Fact]
    public void ExpectedPairs_matches_the_sheet_pairing()
    {
        Assert.Equal(
            new (int?, int?)[] { (1, 2), (3, 4), (5, null) },
            ManualDuplexPlanner.ExpectedPairs(new[] { 1, 2, 3, 4, 5 }));
        Assert.Equal(
            new (int?, int?)[] { (1, null), (2, null) },
            ManualDuplexPlanner.ExpectedPairs(new[] { 1, 2 }, duplex: false));
    }

    [Fact]
    public void PassPageIndices_is_the_single_one_based_to_zero_based_conversion_point()
    {
        var plan = ManualDuplexPlanner.PlanPasses(new[] { new FilePlan("a.pdf", new[] { 1, 2, 3 }) });

        Assert.Equal(new int?[] { 1, 3 }, plan.PassPages(1));
        Assert.Equal(new int?[] { 0, 2 }, plan.PassPageIndices(1));
        Assert.Equal(new int?[] { null, 1 }, plan.PassPageIndices(2)); // 第 2 趟逆序：先空白、再 P2
    }

    [Fact]
    public void PlanPasses_copies_the_two_python_note_texts_verbatim()
    {
        var empty = ManualDuplexPlanner.PlanPasses(Array.Empty<FilePlan>());
        Assert.Equal("⚠ 没有任何页面可打（pages 全空？）", Assert.Single(empty.Notes));

        var allSimplex = ManualDuplexPlanner.PlanPasses(new[] { new FilePlan("a.pdf", new[] { 1, 2 }, Duplex: false) });
        Assert.Equal(
            "⚠ 整批都是单面文件：其中一趟全是空白占位页（白走一遍纸）——"
            + "这种情况应直接单面打印，不要走手动双面流程。",
            Assert.Single(allSimplex.Notes));
    }
}
