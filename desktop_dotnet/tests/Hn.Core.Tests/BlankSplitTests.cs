using System.Globalization;
using Hn.Core.Batching;
using Hn.Core.Duplex;

namespace Hn.Core.Tests;

/// <summary>
/// <c>local_print_tool/blank_split.py</c> 1:1 移植验收。
/// 所有期望值都来自 Python 模块实跑（硬编码 oracle），并覆盖
/// <c>verify_blank_split.py</c> / <c>verify_blank_block_order.py</c> 的纯逻辑关键用例：
/// 现场单 38 张 / 27 空 / 71%，阈值边界（人工 40% / 自动 60%），混排 simplex_pages，
/// 份数归一，除零与坏输入宽容，块合并/置顶保序，以及全部中文文案逐字比对。
/// </summary>
public sealed class BlankSplitTests
{
    private static int[] Pages(int first, int last)
        => Enumerable.Range(first, last - first + 1).ToArray();

    private static FileEntry E(
        string? label,
        IEnumerable<int>? pages,
        bool duplex = true,
        IEnumerable<int>? simplexPages = null,
        int copies = 1,
        string? blockId = "")
        => new(label, pages, duplex, simplexPages, copies, blockId);

    private static FileEntry[] SiteEntries() => new[]
    {
        E("37-拓交乐-Turtle与面向对象编程.docx", Pages(1, 7)),
        E("37-拓交乐-组合数据类型-字符串.docx", Pages(1, 9)),
        E("37-拓交乐-组合数据类型-列表.docx", Pages(1, 8)),
        E("方块消消乐课程设计报告.docx", Pages(1, 25), duplex: false),
    };

    [Fact]
    public void Site_case_matches_python_oracle()
    {
        var entries = SiteEntries();
        Assert.Equal(new[] { true, true, true, false },
            entries.Select(e => e.NeedsBackSide).ToArray());

        var stat = BlankSplit.Summarize(entries);
        Assert.Equal(38, stat.Sheets);
        Assert.Equal(27, stat.Blanks);
        Assert.Equal(25, stat.SimplexSheets);
        Assert.Equal(13, stat.DuplexSheets);
        Assert.Equal(new[] { "方块消消乐课程设计报告.docx" }, stat.SimplexLabels.ToArray());
        Assert.Equal(new[]
        {
            "37-拓交乐-Turtle与面向对象编程.docx",
            "37-拓交乐-组合数据类型-字符串.docx",
            "37-拓交乐-组合数据类型-列表.docx",
        }, stat.DuplexLabels.ToArray());
        Assert.Equal(0.7105263157894737, stat.Ratio);
        Assert.Equal(71.05263157894737, stat.Percent);
        Assert.True(stat.Splittable);

        Assert.Equal("共 38 张纸，其中 27 张有一面是空白（空白页率 71%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
            BlankSplit.Describe(stat, 0.40));
        Assert.Equal("共 38 张纸，其中 27 张有一面是空白（空白页率 71%，触发阈值：比例 ≥60% 或 张数 ≥30 张）。",
            BlankSplit.Describe(stat, 0.60));

        var hint = BlankSplit.Describe(stat, 0.40);
        var head = BlankSplit.AskHead(hint, stat.Percent, stat.Sheets, stat.Blanks);
        Assert.Equal("这一单共 38 张纸，其中 27 张有一面是空白（空白页率 71%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。", head);
        Assert.Equal(1, head.Split("71%").Length - 1);

        Assert.True(BlankSplit.ShouldSplit(stat, 0.40));
        Assert.True(BlankSplit.ShouldSplit(stat, 0.60));
        Assert.True(BlankSplit.ShouldSplit(stat, 0.71));
        Assert.True(BlankSplit.ShouldSplit(stat, stat.Ratio));
        Assert.False(BlankSplit.ShouldSplit(stat, 0.72));
        Assert.False(BlankSplit.ShouldSplit(stat, 0.0));
    }

    [Fact]
    public void All_simplex_and_all_duplex_entries_are_not_splittable()
    {
        var simplexOnly = BlankSplit.Summarize(new[]
        {
            E("a.docx", Pages(1, 5), duplex: false),
            E("b.docx", Pages(1, 3), duplex: false),
        });
        Assert.Equal(8, simplexOnly.Sheets);
        Assert.Equal(8, simplexOnly.Blanks);
        Assert.Equal(8, simplexOnly.SimplexSheets);
        Assert.Equal(0, simplexOnly.DuplexSheets);
        Assert.Equal(new[] { "a.docx", "b.docx" }, simplexOnly.SimplexLabels.ToArray());
        Assert.Empty(simplexOnly.DuplexLabels);
        Assert.Equal(1.0, simplexOnly.Ratio);
        Assert.Equal(100.0, simplexOnly.Percent);
        Assert.False(simplexOnly.Splittable);
        Assert.False(BlankSplit.ShouldSplit(simplexOnly, 0.40));
        Assert.Equal("共 8 张纸，其中 8 张有一面是空白（空白页率 100%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
            BlankSplit.Describe(simplexOnly, 0.40));

        var duplexOnly = BlankSplit.Summarize(new[]
        {
            E("c.docx", Pages(1, 7)),
            E("d.docx", Pages(1, 9)),
        });
        Assert.Equal(9, duplexOnly.Sheets);
        Assert.Equal(2, duplexOnly.Blanks);
        Assert.Equal(0, duplexOnly.SimplexSheets);
        Assert.Equal(9, duplexOnly.DuplexSheets);
        Assert.Empty(duplexOnly.SimplexLabels);
        Assert.Equal(new[] { "c.docx", "d.docx" }, duplexOnly.DuplexLabels.ToArray());
        Assert.Equal(0.2222222222222222, duplexOnly.Ratio);
        Assert.Equal(22.22222222222222, duplexOnly.Percent);
        Assert.False(duplexOnly.Splittable);
        Assert.False(BlankSplit.ShouldSplit(duplexOnly, 0.10));
        Assert.Equal("共 9 张纸，其中 2 张有一面是空白（空白页率 22%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
            BlankSplit.Describe(duplexOnly, 0.40));
    }

    [Fact]
    public void Copies_scale_sheets_and_blanks_and_nonpositive_copies_fall_back_to_one()
    {
        var multi = BlankSplit.Summarize(new[]
        {
            E("x.docx", Pages(1, 3), copies: 2),
            E("y.docx", Pages(1, 5), duplex: false, copies: 2),
        });
        Assert.Equal(14, multi.Sheets);
        Assert.Equal(12, multi.Blanks);
        Assert.Equal(10, multi.SimplexSheets);
        Assert.Equal(4, multi.DuplexSheets);
        Assert.Equal(new[] { "y.docx" }, multi.SimplexLabels.ToArray());
        Assert.Equal(new[] { "x.docx" }, multi.DuplexLabels.ToArray());
        Assert.Equal(0.8571428571428571, multi.Ratio);
        Assert.Equal(85.71428571428571, multi.Percent);
        Assert.True(multi.Splittable);

        foreach (var copies in new[] { 0, -3 })
        {
            var stat = BlankSplit.Summarize(new[]
            {
                E("a.docx", Pages(1, 3), copies: copies),
                E("b.docx", Pages(1, 2), duplex: false, copies: copies),
            });
            Assert.Equal(4, stat.Sheets);
            Assert.Equal(3, stat.Blanks);
            Assert.Equal(2, stat.SimplexSheets);
            Assert.Equal(2, stat.DuplexSheets);
            Assert.Equal(new[] { "b.docx" }, stat.SimplexLabels.ToArray());
            Assert.Equal(new[] { "a.docx" }, stat.DuplexLabels.ToArray());
            Assert.Equal(0.75, stat.Ratio);
        }
    }

    [Fact]
    public void Mixed_simplex_pages_route_through_manual_duplex_planning()
    {
        var mixed = E("mix.docx", Pages(1, 7), simplexPages: new[] { 1, 3 });
        Assert.True(mixed.NeedsBackSide);
        var stat = BlankSplit.Summarize(new[] { mixed });
        Assert.Equal(5, stat.Sheets);
        Assert.Equal(3, stat.Blanks);
        Assert.Equal(0, stat.SimplexSheets);
        Assert.Equal(5, stat.DuplexSheets);
        Assert.Empty(stat.SimplexLabels);
        Assert.Equal(new[] { "mix.docx" }, stat.DuplexLabels.ToArray());
        Assert.Equal(0.6, stat.Ratio);
        Assert.Equal(60.0, stat.Percent);
        Assert.False(stat.Splittable);
        Assert.False(BlankSplit.ShouldSplit(stat, 0.40));

        var outside = BlankSplit.Summarize(new[]
        {
            E("mix.docx", Pages(1, 7), simplexPages: new[] { 1, 3, 99 }),
        });
        Assert.Equal(5, outside.Sheets);
        Assert.Equal(3, outside.Blanks);
        Assert.Equal(new[] { "mix.docx" }, outside.DuplexLabels.ToArray());

        var defaultPairs = BlankSplit.Summarize(new[] { E("d", Pages(1, 7)) });
        Assert.Equal(4, defaultPairs.Sheets);
        Assert.Equal(1, defaultPairs.Blanks);

        var allSimplexPages = E("all-simp.docx", Pages(1, 3), simplexPages: new[] { 1, 2, 3 });
        Assert.True(allSimplexPages.NeedsBackSide);
        var allSimplexStat = BlankSplit.Summarize(new[] { allSimplexPages });
        Assert.Equal(3, allSimplexStat.Sheets);
        Assert.Equal(3, allSimplexStat.Blanks);
        Assert.Equal(0, allSimplexStat.SimplexSheets);
        Assert.Equal(3, allSimplexStat.DuplexSheets);
        Assert.Equal(new[] { "all-simp.docx" }, allSimplexStat.DuplexLabels.ToArray());
        Assert.Equal(1.0, allSimplexStat.Ratio);
        Assert.False(allSimplexStat.Splittable);

        var singleSidedWithSimplex = BlankSplit.Summarize(new[]
        {
            E("s", Pages(1, 3), duplex: false, simplexPages: new[] { 1, 2 }),
        });
        Assert.Equal(3, singleSidedWithSimplex.Sheets);
        Assert.Equal(3, singleSidedWithSimplex.Blanks);
        Assert.Equal(3, singleSidedWithSimplex.SimplexSheets);
        Assert.Equal(0, singleSidedWithSimplex.DuplexSheets);
        Assert.Equal(new[] { "s" }, singleSidedWithSimplex.SimplexLabels.ToArray());
    }

    [Fact]
    public void Single_page_empty_and_null_entries_do_not_divide_by_zero()
    {
        var one = E("one.docx", new[] { 1 });
        Assert.False(one.NeedsBackSide);
        var oneStat = BlankSplit.Summarize(new[] { one });
        Assert.Equal(1, oneStat.Sheets);
        Assert.Equal(1, oneStat.Blanks);
        Assert.Equal(1, oneStat.SimplexSheets);
        Assert.Equal(0, oneStat.DuplexSheets);
        Assert.Equal(new[] { "one.docx" }, oneStat.SimplexLabels.ToArray());
        Assert.Equal(1.0, oneStat.Ratio);
        Assert.Equal(100.0, oneStat.Percent);
        Assert.False(oneStat.Splittable);

        var emptyPages = BlankSplit.Summarize(new[]
        {
            E("empty-a", Array.Empty<int>()),
            E("empty-b", null),
        });
        Assert.Equal(0, emptyPages.Sheets);
        Assert.Equal(0, emptyPages.Blanks);
        Assert.Equal(0, emptyPages.SimplexSheets);
        Assert.Equal(0, emptyPages.DuplexSheets);
        Assert.Equal(0.0, emptyPages.Ratio);
        Assert.Equal(0.0, emptyPages.Percent);
        Assert.Empty(emptyPages.SimplexLabels);
        Assert.Empty(emptyPages.DuplexLabels);
        Assert.False(emptyPages.Splittable);
        Assert.False(BlankSplit.ShouldSplit(emptyPages, 0.40));
        Assert.Equal("没有可统计的纸张。", BlankSplit.Describe(emptyPages, 0.40));

        var nullStat = BlankSplit.Summarize(null);
        Assert.Equal(0, nullStat.Sheets);
        Assert.Equal(0, nullStat.Blanks);
        Assert.Equal(0.0, nullStat.Ratio);
        Assert.False(nullStat.Splittable);
        Assert.Equal("没有可统计的纸张。", BlankSplit.Describe(nullStat, 0.40));
        Assert.False(BlankSplit.ShouldSplit(nullStat, 0.40));

        var emptyStat = BlankSplit.Summarize(Array.Empty<FileEntry>());
        Assert.Equal(0, emptyStat.Sheets);
        Assert.Equal(0, emptyStat.Blanks);
        Assert.Equal(0.0, emptyStat.Ratio);
        Assert.False(emptyStat.Splittable);
        Assert.Equal("没有可统计的纸张。", BlankSplit.Describe(emptyStat, 0.40));
        Assert.False(BlankSplit.ShouldSplit(emptyStat, 0.40));
    }

    [Fact]
    public void Labels_are_deduplicated_in_first_occurrence_order()
    {
        var stat = BlankSplit.Summarize(new[]
        {
            E("same.docx", new[] { 1, 2 }, duplex: false),
            E("same.docx", new[] { 3, 4 }, duplex: false),
            E("same.docx", Pages(1, 4)),
        });
        Assert.Equal(6, stat.Sheets);
        Assert.Equal(4, stat.Blanks);
        Assert.Equal(4, stat.SimplexSheets);
        Assert.Equal(2, stat.DuplexSheets);
        Assert.Equal(new[] { "same.docx" }, stat.SimplexLabels.ToArray());
        Assert.Equal(new[] { "same.docx" }, stat.DuplexLabels.ToArray());
        Assert.Equal(0.6666666666666666, stat.Ratio);
        Assert.Equal(66.66666666666666, stat.Percent);
        Assert.True(stat.Splittable);

        var ordered = BlankSplit.Summarize(new[]
        {
            E("b", new[] { 1 }, duplex: false),
            E("a", new[] { 2 }, duplex: false),
            E("b", new[] { 3 }, duplex: false),
        });
        Assert.Equal(3, ordered.Sheets);
        Assert.Equal(3, ordered.Blanks);
        Assert.Equal(new[] { "b", "a" }, ordered.SimplexLabels.ToArray());
    }

    [Fact]
    public void Summarize_agrees_with_manual_duplex_plan_passes()
    {
        var siteEntries = SiteEntries();
        var stat = BlankSplit.Summarize(siteEntries);
        var plans = new List<FilePlan>();
        foreach (var e in siteEntries)
        {
            plans.AddRange(ManualDuplexPlanner.FilePlansForPages(
                e.Label, e.Pages, e.Duplex, e.SimplexPages, secondRotate: null));
        }

        var plan = ManualDuplexPlanner.PlanPasses(
            plans,
            copies: 1,
            first: ManualDuplexPlanner.FirstOdd,
            reverseSecond: true,
            secondRotate180: true);
        Assert.Equal(stat.Sheets, plan.SheetCount);
        Assert.Equal(stat.Blanks, plan.BlankSlotsFirst + plan.BlankSlotsSecond);
        Assert.Equal(38, plan.SheetCount);
        Assert.Equal(27, plan.BlankSlotsFirst + plan.BlankSlotsSecond);

        var mixed = new[]
        {
            E("mix.docx", Pages(1, 7), simplexPages: new[] { 1, 3 }),
        };
        var mixedStat = BlankSplit.Summarize(mixed);
        var mixedPlans = mixed.SelectMany(e => ManualDuplexPlanner.FilePlansForPages(
            e.Label, e.Pages, e.Duplex, e.SimplexPages, secondRotate: null)).ToList();
        var mixedPlan = ManualDuplexPlanner.PlanPasses(mixedPlans);
        Assert.Equal(mixedStat.Sheets, mixedPlan.SheetCount);
        Assert.Equal(mixedStat.Blanks, mixedPlan.BlankSlotsFirst + mixedPlan.BlankSlotsSecond);
        Assert.Equal(5, mixedPlan.SheetCount);
        Assert.Equal(3, mixedPlan.BlankSlotsFirst + mixedPlan.BlankSlotsSecond);
    }

    [Fact]
    public void Should_split_boundaries_for_manual_and_auto_thresholds()
    {
        var entries40 = Enumerable.Range(0, 4)
            .Select(i => E($"s{i}", new[] { 1 }, duplex: false))
            .Concat(Enumerable.Range(0, 3).Select(i => E($"d{i}", Pages(1, 4))))
            .ToArray();
        var stat40 = BlankSplit.Summarize(entries40);
        Assert.Equal(10, stat40.Sheets);
        Assert.Equal(4, stat40.Blanks);
        Assert.Equal(0.4, stat40.Ratio);
        Assert.Equal(40.0, stat40.Percent);
        Assert.True(stat40.Splittable);
        Assert.Equal(4, stat40.SimplexLabels.Count);
        Assert.Equal(3, stat40.DuplexLabels.Count);

        Assert.Equal(0.40, BlankSplit.ThresholdFor(false));
        Assert.Equal(0.60, BlankSplit.ThresholdFor(true));
        Assert.True(BlankSplit.ShouldSplit(stat40, 0.40));
        Assert.True(BlankSplit.ShouldSplit(stat40, BlankSplit.ThresholdFor(false)));
        Assert.True(BlankSplit.ShouldSplit(stat40, 0.39));
        Assert.True(BlankSplit.ShouldSplit(stat40, stat40.Ratio));
        Assert.True(BlankSplit.ShouldSplit(stat40, Math.BitDecrement(stat40.Ratio)));
        Assert.False(BlankSplit.ShouldSplit(stat40, Math.BitIncrement(stat40.Ratio)));
        Assert.False(BlankSplit.ShouldSplit(stat40, 0.4000000000000001));
        Assert.False(BlankSplit.ShouldSplit(stat40, BlankSplit.ThresholdFor(true)));

        var entries60 = Enumerable.Range(0, 6)
            .Select(i => E($"s{i}", new[] { 1 }, duplex: false))
            .Concat(Enumerable.Range(0, 2).Select(i => E($"d{i}", Pages(1, 4))))
            .ToArray();
        var stat60 = BlankSplit.Summarize(entries60);
        Assert.Equal(10, stat60.Sheets);
        Assert.Equal(6, stat60.Blanks);
        Assert.Equal(0.6, stat60.Ratio);
        Assert.Equal(60.0, stat60.Percent);
        Assert.True(stat60.Splittable);

        Assert.True(BlankSplit.ShouldSplit(stat60, 0.60));
        Assert.True(BlankSplit.ShouldSplit(stat60, BlankSplit.ThresholdFor(true)));
        Assert.True(BlankSplit.ShouldSplit(stat60, 0.5999999999999999));
        Assert.True(BlankSplit.ShouldSplit(stat60, Math.BitDecrement(stat60.Ratio)));
        Assert.True(BlankSplit.ShouldSplit(stat60, stat60.Ratio));
        Assert.False(BlankSplit.ShouldSplit(stat60, Math.BitIncrement(stat60.Ratio)));
        Assert.False(BlankSplit.ShouldSplit(stat60, 0.6000000000000001));
        Assert.True(BlankSplit.ShouldSplit(stat60, BlankSplit.ThresholdFor(false)));
        Assert.True(BlankSplit.ShouldSplit(stat60, 0.59));
    }

    [Fact]
    public void Should_split_requires_both_groups_and_rejects_nonpositive_or_nan_thresholds()
    {
        var site = BlankSplit.Summarize(SiteEntries());
        var allSimplex = BlankSplit.Summarize(new[] { E("s", Pages(1, 4), duplex: false) });
        var allDuplex = BlankSplit.Summarize(new[] { E("d", Pages(1, 4)) });

        Assert.False(BlankSplit.ShouldSplit(null, 0.40));
        Assert.False(BlankSplit.ShouldSplit(null, "0.40"));
        Assert.False(BlankSplit.ShouldSplit(null, null));
        Assert.False(BlankSplit.ShouldSplit(allSimplex, 0.01));
        Assert.False(BlankSplit.ShouldSplit(allDuplex, 0.01));
        Assert.False(BlankSplit.ShouldSplit(allSimplex, null));
        Assert.False(BlankSplit.ShouldSplit(site, 0.0));
        Assert.False(BlankSplit.ShouldSplit(site, -0.0));
        Assert.False(BlankSplit.ShouldSplit(site, -0.01));
        Assert.False(BlankSplit.ShouldSplit(site, double.NaN));
        Assert.False(BlankSplit.ShouldSplit(site, double.PositiveInfinity));
        Assert.False(BlankSplit.ShouldSplit(site, double.NegativeInfinity));
    }

    [Fact]
    public void Should_split_tolerant_overload_matches_python_float_conversion()
    {
        var site = BlankSplit.Summarize(SiteEntries());
        Assert.True(BlankSplit.ShouldSplit(site, "0.40"));
        Assert.True(BlankSplit.ShouldSplit(site, " 0.60 "));
        Assert.False(BlankSplit.ShouldSplit(site, "0.72"));
        Assert.False(BlankSplit.ShouldSplit(site, "nan"));
        Assert.False(BlankSplit.ShouldSplit(site, "inf"));
        Assert.False(BlankSplit.ShouldSplit(site, "-inf"));

        var half = new BlankStat(2, 1, 1, 1, new[] { "s" }, new[] { "d" });
        Assert.Equal(0.5, half.Ratio);
        Assert.True(BlankSplit.ShouldSplit(half, "0.5"));
        Assert.True(BlankSplit.ShouldSplit(half, 0.5));
        Assert.False(BlankSplit.ShouldSplit(half, "0.60"));
        Assert.False(BlankSplit.ShouldSplit(half, " 0.71 "));
        Assert.False(BlankSplit.ShouldSplit(half, "nan"));
        Assert.False(BlankSplit.ShouldSplit(half, "+nan"));
        Assert.False(BlankSplit.ShouldSplit(half, "inf"));
        Assert.False(BlankSplit.ShouldSplit(half, "-inf"));
        Assert.False(BlankSplit.ShouldSplit(half, "1_0"));
        Assert.False(BlankSplit.ShouldSplit(half, true));
        Assert.False(BlankSplit.ShouldSplit(half, false));
        Assert.False(BlankSplit.ShouldSplit(half, 0.0));

        // 转换失败（TypeError / ValueError）⇒ 回落人工翻纸默认阈值 40%（0.5 >= 0.4 ⇒ true）。
        Assert.True(BlankSplit.ShouldSplit(half, "abc"));
        Assert.True(BlankSplit.ShouldSplit(half, string.Empty));
        Assert.True(BlankSplit.ShouldSplit(half, (object?)null));
        Assert.True(BlankSplit.ShouldSplit(half, new object()));
        Assert.True(BlankSplit.ShouldSplit(half, new[] { 0.4 }));
    }

    [Fact]
    public void Threshold_constants_and_threshold_for_match_python()
    {
        Assert.Equal(0.40, BlankSplit.ThresholdManual);
        Assert.Equal(0.60, BlankSplit.ThresholdAuto);
        Assert.Equal(30, BlankSplit.ThresholdBlanks);
        Assert.Equal(0.40, BlankSplit.ThresholdFor(false));
        Assert.Equal(0.60, BlankSplit.ThresholdFor(true));
    }

    [Fact]
    public void Min_blanks_threshold_triggers_even_below_ratio_threshold()
    {
        // 2026-12-31 现场同款：60 页单面（60 张全空背面）+ 416 页双面（208 张）
        // ⇒ 268 张里 60 张空白 = 22%，不到 40% 但张数 ≥30，仍应触发拆单。
        var entries = new[]
        {
            E("simplex_60p.pdf", Pages(1, 60), duplex: false),
            E("duplex_416p.pdf", Pages(1, 416)),
        };
        var stat = BlankSplit.Summarize(entries);
        Assert.Equal(268, stat.Sheets);
        Assert.Equal(60, stat.Blanks);
        Assert.Equal(60, stat.SimplexSheets);
        Assert.Equal(208, stat.DuplexSheets);
        Assert.True(stat.Splittable);
        Assert.False(stat.Ratio >= 0.40);

        Assert.True(BlankSplit.ShouldSplit(stat, 0.40, 30));
        Assert.True(BlankSplit.ShouldSplit(stat, 0.40)); // 默认张数阈值 30
        Assert.True(BlankSplit.ShouldSplit(stat, BlankSplit.ThresholdFor(false)));
        Assert.True(BlankSplit.ShouldSplit(stat, 0.0, 30)); // 只靠张数触发
        Assert.True(BlankSplit.ShouldSplit(stat, 0.99, 30));
        Assert.True(BlankSplit.ShouldSplit(stat, 0.40, 60)); // 达到即触发
        Assert.False(BlankSplit.ShouldSplit(stat, 0.40, 61)); // 比例张数都没到
        Assert.False(BlankSplit.ShouldSplit(stat, 0.40, 0)); // 张数触发关掉
        Assert.False(BlankSplit.ShouldSplit(stat, 0.0, 0)); // 两条都关掉

        Assert.Equal(
            "共 268 张纸，其中 60 张有一面是空白（空白页率 22%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
            BlankSplit.Describe(stat, 0.40, 30));
        Assert.Equal(
            "共 268 张纸，其中 60 张有一面是空白（空白页率 22%，触发阈值：比例 ≥40%）。",
            BlankSplit.Describe(stat, 0.40, 0));
        Assert.Equal(
            "共 268 张纸，其中 60 张有一面是空白（空白页率 22%，触发阈值：张数 ≥30 张）。",
            BlankSplit.Describe(stat, 0, 30));
        Assert.Equal(
            "共 268 张纸，其中 60 张有一面是空白（空白页率 22%，触发阈值：已关闭）。",
            BlankSplit.Describe(stat, 0, 0));

        // Python 宽容口径：min_blanks=None / 坏值回落 30；字符串数字可转；0/负数关掉张数触发。
        Assert.True(BlankSplit.ShouldSplit(stat, "0.40", null));
        Assert.True(BlankSplit.ShouldSplit(stat, "0.40", "30"));
        Assert.True(BlankSplit.ShouldSplit(stat, "0.40", "30.9"));
        Assert.False(BlankSplit.ShouldSplit(stat, "0.40", "61"));
        Assert.False(BlankSplit.ShouldSplit(stat, "0.40", 0));
        Assert.False(BlankSplit.ShouldSplit(stat, "0.40", -5));
        Assert.True(BlankSplit.ShouldSplit(stat, "0.40", "abc")); // 坏值 ⇒ 默认 30
        Assert.True(BlankSplit.ShouldSplit(stat, "0.40", (object?)null));
        Assert.True(BlankSplit.ShouldSplit(stat, "nan", "nan")); // 比例坏值不触发，张数坏值回落 30 仍触发
        Assert.False(BlankSplit.ShouldSplit(stat, "nan", 0)); // 比例 NaN、张数关掉 ⇒ 不拆
        Assert.False(BlankSplit.ShouldSplit(stat, "0.40", (object?)61.9)); // 浮点按 int 截断 61
    }

    [Fact]
    public void Describe_matches_python_verbatim_and_rounds_half_even()
    {
        Assert.Equal("没有可统计的纸张。", BlankSplit.Describe(null, 0.40));
        Assert.Equal("没有可统计的纸张。", BlankSplit.Describe(new BlankStat(0, 0, 0, 0), 0.40));
        Assert.Equal("没有可统计的纸张。", BlankSplit.Describe(new BlankStat(0, 5, 0, 0), 0.40));

        Assert.Equal("共 10 张纸，其中 4 张有一面是空白（空白页率 40%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
            BlankSplit.Describe(new BlankStat(10, 4, 0, 0), 0.40));
        Assert.Equal("共 10 张纸，其中 6 张有一面是空白（空白页率 60%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
            BlankSplit.Describe(new BlankStat(10, 6, 0, 0), 0.40));
        Assert.Equal("共 8 张纸，其中 1 张有一面是空白（空白页率 12%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
            BlankSplit.Describe(new BlankStat(8, 1, 0, 0), 0.40)); // 12.5 → 12
        Assert.Equal("共 8 张纸，其中 7 张有一面是空白（空白页率 88%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
            BlankSplit.Describe(new BlankStat(8, 7, 0, 0), 0.40)); // 87.5 → 88
        Assert.Equal("共 3 张纸，其中 1 张有一面是空白（空白页率 33%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
            BlankSplit.Describe(new BlankStat(3, 1, 0, 0), 0.40));
        Assert.Equal("共 30 张纸，其中 26 张有一面是空白（空白页率 87%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
            BlankSplit.Describe(new BlankStat(30, 26, 0, 0), 0.40));
        Assert.Equal("共 10 张纸，其中 0 张有一面是空白（空白页率 0%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
            BlankSplit.Describe(new BlankStat(10, 0, 0, 0), 0.40));

        var site = BlankSplit.Summarize(SiteEntries());
        Assert.Equal("共 38 张纸，其中 27 张有一面是空白（空白页率 71%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
            BlankSplit.Describe(site, 0.405)); // 40.5 → 40
        Assert.Equal("共 38 张纸，其中 27 张有一面是空白（空白页率 71%，触发阈值：比例 ≥42% 或 张数 ≥30 张）。",
            BlankSplit.Describe(site, 0.415)); // 41.5 → 42
    }

    [Fact]
    public void Describe_handles_negative_stats_and_special_thresholds()
    {
        Assert.Equal("共 -5 张纸，其中 1 张有一面是空白（空白页率 -20%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
            BlankSplit.Describe(new BlankStat(-5, 1, 0, 0), 0.40));
        Assert.Equal("共 -5 张纸，其中 0 张有一面是空白（空白页率 -0%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
            BlankSplit.Describe(new BlankStat(-5, 0, 0, 0), 0.40));

        var site = BlankSplit.Summarize(SiteEntries());
        Assert.Equal("共 38 张纸，其中 27 张有一面是空白（空白页率 71%，触发阈值：张数 ≥30 张）。",
            BlankSplit.Describe(site, double.NaN));
        Assert.Equal("共 38 张纸，其中 27 张有一面是空白（空白页率 71%，触发阈值：比例 ≥inf% 或 张数 ≥30 张）。",
            BlankSplit.Describe(site, double.PositiveInfinity));
        Assert.Equal("共 38 张纸，其中 27 张有一面是空白（空白页率 71%，触发阈值：张数 ≥30 张）。",
            BlankSplit.Describe(site, double.NegativeInfinity));
        Assert.Equal("共 38 张纸，其中 27 张有一面是空白（空白页率 71%，触发阈值：张数 ≥30 张）。",
            BlankSplit.Describe(site, -0.001));
        Assert.Equal("共 38 张纸，其中 27 张有一面是空白（空白页率 71%，触发阈值：比例 ≥0% 或 张数 ≥30 张）。",
            BlankSplit.Describe(site, 0.001));
    }

    [Fact]
    public void Ask_head_matches_python_verbatim()
    {
        Assert.Equal("这一单共 30 张纸，其中 26 张有一面是空白（空白页率 87%）。",
            BlankSplit.AskHead(string.Empty, 87.0, 30, 26));
        Assert.Equal("这一单共 30 张纸，其中 26 张有一面是空白（空白页率 87%）。",
            BlankSplit.AskHead(null, 87.0, 30, 26));
        Assert.Equal("这一单共 30 张纸，其中 26 张有一面是空白（空白页率 87%）。",
            BlankSplit.AskHead("   ", 87.0, 30, 26));
        Assert.Equal("这一单共 1 张纸。",
            BlankSplit.AskHead("这一单共 1 张纸。", 0.0, 1, 0));
        Assert.Equal("这一单共 1 张纸。",
            BlankSplit.AskHead("  这一单共 1 张纸。 ", 0.0, 1, 0));
        Assert.Equal("这一单共 1 张纸。",
            BlankSplit.AskHead("\u001c这一单共 1 张纸。\u001f", 0.0, 1, 0));
        Assert.Equal("这一单共 1 张。",
            BlankSplit.AskHead("  共 1 张。 ", 0.0, 1, 0));
        Assert.Equal("这一单共 0 张纸，其中 0 张有一面是空白（空白页率 -5%）。",
            BlankSplit.AskHead(string.Empty, -5.0, -3, -7));
        Assert.Equal("这一单你好", BlankSplit.AskHead("你好", 12.5, 8, 1));
        Assert.Equal("这一单hello", BlankSplit.AskHead("  hello  ", 0.5, 0, 0));
        Assert.Equal("这一单共 1 张纸，其中 0 张有一面是空白（空白页率 nan%）。",
            BlankSplit.AskHead(string.Empty, double.NaN, 1, 0));
        Assert.Equal("这一单共 6 张纸，其中 4 张有一面是空白（空白页率 67%，阈值 40%）。",
            BlankSplit.AskHead(
                "共 6 张纸，其中 4 张有一面是空白（空白页率 67%，阈值 40%）。",
                66.66666666666666, 6, 4));
    }

    [Fact]
    public void Mode_label_split_copy_and_pickup_copy_match_python_verbatim()
    {
        Assert.Equal("人工翻纸", BlankSplit.ModeLabel(true));
        Assert.Equal("自动双面", BlankSplit.ModeLabel(false));

        Assert.Equal(
            (
                "拆成两次打：先打只需单面的那几个文件 → 你把这一叠取走 → 再打需要双面的文件。",
                "好处：单面那几份不必再陪着双面那叠白走第 2 趟，两叠也不会混在一起。",
                "代价：这一单会分成两段打印 —— 你要到机器前取一次纸，双面那叠打完还要翻一次纸。"
            ),
            BlankSplit.SplitCopy(true));
        Assert.Equal(
            (
                "拆成两次打：先打只需单面的那几个文件 → 你把这一叠取走 → 再打需要双面的文件。"
                + "这台打印机支持自动双面，双面文件一次成型、不用翻纸。",
                "好处：单面那叠先出来、可以先取走，不会和双面那叠混在一起。",
                "代价：这一单会分成两段打印，需要你到机器前取一次纸"
                + "（拆开只买「两叠不混」，纸一张不多、一张不少）。"
            ),
            BlankSplit.SplitCopy(false));

        Assert.Equal(
            "请把这一叠取走，再点「已取走」—— 接下来打需要双面的文件（打完要翻一次纸）。",
            BlankSplit.PickupCopy(true));
        Assert.Equal(
            "请把这一叠取走，再点「已取走」—— 接下来打需要双面的文件（自动双面，不用翻纸）。",
            BlankSplit.PickupCopy(false));
    }

    [Fact]
    public void Split_copy_wording_obeys_verify_invariants()
    {
        var manual = BlankSplit.SplitCopy(true);
        var auto = BlankSplit.SplitCopy(false);

        Assert.Contains("先打只需单面的那几个文件", manual.How);
        Assert.Contains("取走", manual.How);
        Assert.Contains("白走第 2 趟", manual.Good);
        Assert.Contains("翻一次纸", manual.Cost);

        var allAuto = auto.How + auto.Good + auto.Cost;
        Assert.Contains("不用翻纸", auto.How);
        Assert.DoesNotContain("翻纸",
            allAuto.Replace("不用翻纸", string.Empty, StringComparison.Ordinal));
        Assert.DoesNotContain("白走", allAuto);
        Assert.Contains("一张不多", auto.Cost);
        Assert.Contains("一张不少", auto.Cost);

        foreach (var part in new[]
                 {
                     manual.How, manual.Good, manual.Cost,
                     auto.How, auto.Good, auto.Cost,
                 })
        {
            Assert.DoesNotContain("省纸", part);
            Assert.DoesNotContain("省一整趟纸", part);
            Assert.DoesNotContain("省一趟", part);
        }

        Assert.Contains("翻一次纸", BlankSplit.PickupCopy(true));
        Assert.Contains("不用翻纸", BlankSplit.PickupCopy(false));
        Assert.Contains("已取走", BlankSplit.PickupCopy(true));
        Assert.Contains("已取走", BlankSplit.PickupCopy(false));
    }

    [Fact]
    public void Blocks_from_merges_same_block_id_at_first_occurrence()
    {
        var entries = new[]
        {
            E("a", Pages(1, 3), duplex: false, blockId: "B1"),
            E("b", new[] { 1, 2 }, duplex: false),
            E("c", Pages(1, 4), duplex: false, blockId: "B1"),
            E("d", new[] { 1, 2 }, duplex: true, blockId: "B2"),
            E("e", new[] { 1, 2 }, duplex: true),
        };
        var blocks = BlankSplit.BlocksFrom(entries);
        Assert.Equal(4, blocks.Count);
        Assert.Equal(new[] { "B1", string.Empty, "B2", string.Empty },
            blocks.Select(b => b.Id).ToArray());
        Assert.Equal(new[] { "a", "c" }, blocks[0].Entries.Select(e => e.Label).ToArray());
        Assert.Equal(new[] { "b" }, blocks[1].Entries.Select(e => e.Label).ToArray());
        Assert.Equal(new[] { "d" }, blocks[2].Entries.Select(e => e.Label).ToArray());
        Assert.Equal(new[] { "e" }, blocks[3].Entries.Select(e => e.Label).ToArray());
        Assert.Equal("a", blocks[0].Label);
        Assert.True(blocks[0].SimplexOnly);
        Assert.Equal(2, blocks[0].FileCount);
        Assert.Equal(7, blocks[0].PageCount);
        Assert.False(blocks[2].SimplexOnly);
        Assert.Equal(string.Empty, blocks[1].Id);
        Assert.Equal(1, blocks[1].FileCount);

        Assert.Empty(BlankSplit.BlocksFrom(null));
        Assert.Empty(BlankSplit.BlocksFrom(Array.Empty<FileEntry>()));

        var merged = BlankSplit.BlocksFrom(new[]
        {
            E("a", new[] { 1 }, blockId: "X"),
            E("b", new[] { 2 }),
            E("c", new[] { 3 }, blockId: "X"),
            E("d", new[] { 4 }, blockId: "X"),
        });
        Assert.Equal(2, merged.Count);
        Assert.Equal(new[] { "X", string.Empty }, merged.Select(b => b.Id).ToArray());
        Assert.Equal(new[] { "a", "c", "d" }, merged[0].Entries.Select(e => e.Label).ToArray());
        Assert.Equal(new[] { "b" }, merged[1].Entries.Select(e => e.Label).ToArray());

        var ids = BlankSplit.BlocksFrom(new[]
        {
            E("a", new[] { 1 }, blockId: "5"),
            E("b", new[] { 1 }, blockId: "5"),
            E("c", new[] { 1 }, blockId: string.Empty),
            E("d", new[] { 1 }, blockId: null),
        });
        Assert.Equal(3, ids.Count);
        Assert.Equal(new[] { "5", string.Empty, string.Empty }, ids.Select(b => b.Id).ToArray());
        Assert.Equal(new[] { "a", "b" }, ids[0].Entries.Select(e => e.Label).ToArray());
        Assert.Equal(new[] { "c" }, ids[1].Entries.Select(e => e.Label).ToArray());
        Assert.Equal(new[] { "d" }, ids[2].Entries.Select(e => e.Label).ToArray());
    }

    [Fact]
    public void Block_properties_match_python()
    {
        var empty = new Block("x", Array.Empty<FileEntry>());
        Assert.False(empty.SimplexOnly);
        Assert.Equal(string.Empty, empty.Label);
        Assert.Equal(0, empty.FileCount);
        Assert.Equal(0, empty.PageCount);

        var emptyNull = new Block(null, null);
        Assert.Equal(string.Empty, emptyNull.Id);
        Assert.Empty(emptyNull.Entries);
        Assert.False(emptyNull.SimplexOnly);
        Assert.Equal(string.Empty, emptyNull.Label);
        Assert.Equal(0, emptyNull.PageCount);

        var mixed = new Block("M", new[]
        {
            E("a", new[] { 1, 2 }, duplex: false),
            E("b", Pages(1, 3), duplex: true),
        });
        Assert.Equal("M", mixed.Id);
        Assert.Equal("a", mixed.Label);
        Assert.Equal(2, mixed.FileCount);
        Assert.Equal(5, mixed.PageCount);
        Assert.False(mixed.SimplexOnly);

        var singlePageBackless = new Block("M", new[]
        {
            E("a", new[] { 1 }, duplex: false),
            E("b", new[] { 1 }, duplex: true),
        });
        Assert.True(singlePageBackless.SimplexOnly);

        var backNeeded = new Block("M", new[]
        {
            E("a", new[] { 1 }, duplex: false),
            E("b", new[] { 1, 2 }, duplex: true),
        });
        Assert.False(backNeeded.SimplexOnly);
    }

    [Fact]
    public void Plan_blocks_puts_simplex_blocks_first_and_preserves_list_order()
    {
        var entries = new[]
        {
            E("d1", Pages(1, 5), duplex: true),
            E("s1", new[] { 1, 2 }, duplex: false, blockId: "S1"),
            E("s2", new[] { 1, 2, 3 }, duplex: false, blockId: "S1"),
            E("d2", new[] { 1, 2, 3 }, duplex: true),
            E("s3", new[] { 1, 2 }, duplex: false, blockId: "S3"),
            E("s4", new[] { 1, 2 }, duplex: false, blockId: "S4"),
            E("s5", new[] { 1, 2 }, duplex: false, blockId: "S5"),
            E("solo", new[] { 1 }, duplex: false),
        };
        var stat = BlankSplit.Summarize(entries);
        Assert.Equal(17, stat.Sheets);
        Assert.Equal(14, stat.Blanks);
        Assert.Equal(12, stat.SimplexSheets);
        Assert.Equal(5, stat.DuplexSheets);
        Assert.Equal(new[] { "s1", "s2", "s3", "s4", "s5", "solo" },
            stat.SimplexLabels.ToArray());
        Assert.Equal(new[] { "d1", "d2" }, stat.DuplexLabels.ToArray());
        Assert.Equal(0.8235294117647058, stat.Ratio);

        var blocks = BlankSplit.BlocksFrom(entries);
        Assert.Equal(7, blocks.Count);
        Assert.Equal(new[] { string.Empty, "S1", string.Empty, "S3", "S4", "S5", string.Empty },
            blocks.Select(b => b.Id).ToArray());
        Assert.Equal(new[] { "d1", "s1", "d2", "s3", "s4", "s5", "solo" },
            blocks.Select(b => b.Label).ToArray());

        var planned = BlankSplit.PlanBlocks(stat, blocks);
        Assert.Equal(new[] { "s1", "s3", "s4", "s5", "solo", "d1", "d2" },
            planned.Select(b => b.Label).ToArray());
        Assert.Equal(new[] { true, true, true, true, true, false, false },
            planned.Select(b => b.SimplexOnly).ToArray());
        Assert.Equal(new[] { "S1", "S3", "S4", "S5", string.Empty, string.Empty, string.Empty },
            planned.Select(b => b.Id).ToArray());

        // 输入块列表不被修改，结果里是同一批 Block 引用。
        Assert.Equal(new[] { "d1", "s1", "d2", "s3", "s4", "s5", "solo" },
            blocks.Select(b => b.Label).ToArray());
        Assert.NotSame(blocks, planned);
        Assert.Same(blocks[1], planned[0]);
        Assert.Same(blocks[3], planned[1]);
        Assert.Same(blocks[4], planned[2]);
        Assert.Same(blocks[6], planned[4]);
        Assert.Same(blocks[0], planned[5]);
        Assert.Same(blocks[2], planned[6]);

        // stat 只供上层使用；传 null 排序结果相同（Python 调用点就是这样传 None 的）。
        var plannedWithoutStat = BlankSplit.PlanBlocks(null, blocks);
        Assert.Equal(planned.Select(b => b.Label).ToArray(),
            plannedWithoutStat.Select(b => b.Label).ToArray());

        Assert.Empty(BlankSplit.PlanBlocks(null, null));
        Assert.Empty(BlankSplit.PlanBlocks(stat, Array.Empty<Block>()));

        // 少页数的独块不会被文件数多的集合挤到后面（不再按文件数/页数/名字重排）。
        var ents3 = new[]
        {
            E("z", new[] { 1 }, duplex: false),
            E("m1", new[] { 1, 2 }, duplex: false, blockId: "M1"),
            E("m2", new[] { 1, 2 }, duplex: false, blockId: "M1"),
            E("dx", new[] { 1, 2, 3 }, duplex: true),
        };
        var stat3 = BlankSplit.Summarize(ents3);
        Assert.Equal(7, stat3.Sheets);
        Assert.Equal(6, stat3.Blanks);
        Assert.Equal(5, stat3.SimplexSheets);
        Assert.Equal(2, stat3.DuplexSheets);
        var plan3 = BlankSplit.PlanBlocks(stat3, BlankSplit.BlocksFrom(ents3));
        Assert.Equal(new[] { "z", "m1", "dx" }, plan3.Select(b => b.Label).ToArray());
        Assert.False(plan3[^1].SimplexOnly);
    }

    [Fact]
    public void Plan_blocks_treats_empty_block_as_non_simplex()
    {
        var simplex = new Block(string.Empty, new[] { E("b", new[] { 1 }, duplex: false) });
        var empty = new Block(string.Empty, Array.Empty<FileEntry>());
        var duplex = new Block("x", new[] { E("a", new[] { 1, 2 }, duplex: true) });

        var planned = BlankSplit.PlanBlocks(null, new[] { simplex, empty, duplex });
        Assert.Equal(3, planned.Count);
        Assert.Same(simplex, planned[0]);
        Assert.Same(empty, planned[1]);
        Assert.Same(duplex, planned[2]);
        Assert.False(empty.SimplexOnly);
    }

    [Fact]
    public void Describe_plan_matches_python_verbatim()
    {
        Assert.Equal("没有可规划的文件。", BlankSplit.DescribePlan(null));
        Assert.Equal("没有可规划的文件。", BlankSplit.DescribePlan(Array.Empty<Block>()));

        var groupedDuplex = new Block("x", new[] { E("a", new[] { 1, 2 }, duplex: true) });
        var single = new Block(string.Empty, new[] { E("b", new[] { 1 }, duplex: false) });
        Assert.Equal("共 1 块、其中 1 个集合。", BlankSplit.DescribePlan(new[] { groupedDuplex }));
        Assert.Equal("共 1 块、单面块 1 个已置顶。", BlankSplit.DescribePlan(new[] { single }));
        Assert.Equal("共 2 块、其中 1 个集合、单面块 1 个已置顶。",
            BlankSplit.DescribePlan(new[] { groupedDuplex, single }));
        Assert.Equal("共 1 块。",
            BlankSplit.DescribePlan(new[] { new Block(string.Empty, Array.Empty<FileEntry>()) }));

        var entries2 = new[]
        {
            E("d1", Pages(1, 5), duplex: true),
            E("s1", new[] { 1, 2 }, duplex: false, blockId: "S1"),
            E("s2", new[] { 1, 2, 3 }, duplex: false, blockId: "S1"),
            E("d2", new[] { 1, 2, 3 }, duplex: true),
            E("s3", new[] { 1, 2 }, duplex: false, blockId: "S3"),
            E("s4", new[] { 1, 2 }, duplex: false, blockId: "S4"),
            E("s5", new[] { 1, 2 }, duplex: false, blockId: "S5"),
            E("solo", new[] { 1 }, duplex: false),
        };
        var blocks2 = BlankSplit.BlocksFrom(entries2);
        var planned2 = BlankSplit.PlanBlocks(BlankSplit.Summarize(entries2), blocks2);
        Assert.Equal("共 7 块、其中 4 个集合、单面块 5 个已置顶。",
            BlankSplit.DescribePlan(planned2));
        Assert.Equal("共 7 块、其中 4 个集合、单面块 5 个已置顶。",
            BlankSplit.DescribePlan(blocks2));

        var entries3 = new[]
        {
            E("z", new[] { 1 }, duplex: false),
            E("m1", new[] { 1, 2 }, duplex: false, blockId: "M1"),
            E("m2", new[] { 1, 2 }, duplex: false, blockId: "M1"),
            E("dx", new[] { 1, 2, 3 }, duplex: true),
        };
        var planned3 = BlankSplit.PlanBlocks(
            BlankSplit.Summarize(entries3), BlankSplit.BlocksFrom(entries3));
        Assert.Equal("共 3 块、其中 1 个集合、单面块 2 个已置顶。",
            BlankSplit.DescribePlan(planned3));
    }

    [Fact]
    public void Block_id_does_not_change_summarize()
    {
        var plain = BlankSplit.Summarize(new[]
        {
            E("x", new[] { 1, 2, 3 }, duplex: true),
            E("y", new[] { 1, 2 }, duplex: false),
        });
        var bundled = BlankSplit.Summarize(new[]
        {
            E("x", new[] { 1, 2, 3 }, duplex: true, blockId: "B1"),
            E("y", new[] { 1, 2 }, duplex: false, blockId: "B1"),
        });

        Assert.Equal(4, plain.Sheets);
        Assert.Equal(3, plain.Blanks);
        Assert.Equal(2, plain.SimplexSheets);
        Assert.Equal(2, plain.DuplexSheets);
        Assert.Equal(new[] { "y" }, plain.SimplexLabels.ToArray());
        Assert.Equal(new[] { "x" }, plain.DuplexLabels.ToArray());
        Assert.Equal(0.75, plain.Ratio);
        Assert.True(plain.Splittable);

        Assert.Equal(plain.Sheets, bundled.Sheets);
        Assert.Equal(plain.Blanks, bundled.Blanks);
        Assert.Equal(plain.SimplexSheets, bundled.SimplexSheets);
        Assert.Equal(plain.DuplexSheets, bundled.DuplexSheets);
        Assert.Equal(plain.SimplexLabels.ToArray(), bundled.SimplexLabels.ToArray());
        Assert.Equal(plain.DuplexLabels.ToArray(), bundled.DuplexLabels.ToArray());
        Assert.Equal(plain.Ratio, bundled.Ratio);
    }

    [Fact]
    public void Mixed_block_is_never_split_and_only_simplex_blocks_are_candidates()
    {
        // 全单面的集合 ⇒ 整块是单面块（两份一起进单面组）。
        var allSimplex = BlankSplit.BlocksFrom(new[]
        {
            E("a", Pages(1, 3), duplex: false, blockId: "B1"),
            E("b", new[] { 1, 2 }, duplex: false, blockId: "B1"),
        });
        Assert.Single(allSimplex);
        Assert.True(allSimplex[0].SimplexOnly);
        Assert.Equal(2, allSimplex[0].FileCount);
        Assert.Equal(new[] { "a", "b" }, allSimplex[0].Entries.Select(e => e.Label).ToArray());

        // 混着双面的集合：整块留在后面（单面成员也不进单面组），只拆普通单面文件 f。
        var mixedEntries = new[]
        {
            E("d 单面3页", Pages(1, 3), duplex: false, blockId: "B2"),
            E("e 双面4页", Pages(1, 4), duplex: true, blockId: "B2"),
            E("f 单面5页", Pages(1, 5), duplex: false),
        };
        var mixed = BlankSplit.BlocksFrom(mixedEntries);
        Assert.Equal(2, mixed.Count);
        Assert.Equal("B2", mixed[0].Id);
        Assert.False(mixed[0].SimplexOnly);
        Assert.Equal(new[] { "d 单面3页", "e 双面4页" },
            mixed[0].Entries.Select(e => e.Label).ToArray());
        Assert.True(mixed[1].SimplexOnly);
        var planned = BlankSplit.PlanBlocks(BlankSplit.Summarize(mixedEntries), mixed);
        Assert.Equal(new[] { "f 单面5页", "d 单面3页" },
            planned.Select(b => b.Label).ToArray());
        Assert.Single(planned.Where(b => b.SimplexOnly));
        Assert.Same(mixed[1], planned[0]);

        // 单面文件全被捆在带双面的集合里：没有「干净」的单面块 ⇒ 调用方不拆。
        var bundledEntries = new[]
        {
            E("g", Pages(1, 3), duplex: false, blockId: "B3"),
            E("h", Pages(1, 4), duplex: true, blockId: "B3"),
        };
        var stat = BlankSplit.Summarize(bundledEntries);
        Assert.Equal(5, stat.Sheets);
        Assert.Equal(3, stat.Blanks);
        Assert.True(stat.Splittable);
        Assert.True(BlankSplit.ShouldSplit(stat, 0.40));
        var bundledBlocks = BlankSplit.BlocksFrom(bundledEntries);
        Assert.Single(bundledBlocks);
        Assert.False(bundledBlocks[0].SimplexOnly);
        Assert.Empty(bundledBlocks.Where(b => b.SimplexOnly));

        // 变异自证：逐文件判定会把 A 挑进单面组；按块判定只剩 C 那一块（混合集合整块留下）。
        var mutationEntries = new[]
        {
            E("A", new[] { 1, 2, 3 }, duplex: false, blockId: "BM"),
            E("B", new[] { 1, 2, 3, 4 }, duplex: true, blockId: "BM"),
            E("C", new[] { 1, 2 }, duplex: false),
        };
        var mutationBlocks = BlankSplit.BlocksFrom(mutationEntries);
        Assert.Equal(2, mutationBlocks.Count);
        Assert.Equal(new[] { "BM", string.Empty }, mutationBlocks.Select(b => b.Id).ToArray());
        Assert.False(mutationBlocks[0].SimplexOnly);
        Assert.True(mutationBlocks[1].SimplexOnly);
        Assert.Equal(new[] { "C", "A" },
            BlankSplit.PlanBlocks(null, mutationBlocks).Select(b => b.Label).ToArray());
    }

    [Fact]
    public void Public_formatting_is_culture_invariant()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("sv-SE");
            var stat = new BlankStat(38, 27, 25, 13);
            Assert.Equal("共 38 张纸，其中 27 张有一面是空白（空白页率 71%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
                BlankSplit.Describe(stat, 0.40));
            Assert.Equal("共 -5 张纸，其中 1 张有一面是空白（空白页率 -20%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
                BlankSplit.Describe(new BlankStat(-5, 1, 0, 0), 0.40));
            Assert.Equal("这一单共 30 张纸，其中 26 张有一面是空白（空白页率 87%）。",
                BlankSplit.AskHead(string.Empty, 87.0, 30, 26));
            Assert.Equal("这一单共 0 张纸，其中 0 张有一面是空白（空白页率 -5%）。",
                BlankSplit.AskHead(string.Empty, -5.0, -3, -7));
            var block = new Block(string.Empty, new[] { E("a", new[] { 1, 2 }, duplex: false) });
            Assert.Equal("共 1 块、单面块 1 个已置顶。", BlankSplit.DescribePlan(new[] { block }));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Bad_inputs_follow_python_leniency_without_throwing()
    {
        var tolerant = new FileEntry(null, null, simplexPages: null, blockId: null);
        Assert.Equal(string.Empty, tolerant.Label);
        Assert.Empty(tolerant.Pages);
        Assert.Empty(tolerant.SimplexPages);
        Assert.Equal(string.Empty, tolerant.BlockId);
        Assert.False(tolerant.NeedsBackSide);
        Assert.Equal(0, BlankSplit.Summarize(new[] { tolerant }).Sheets);

        Assert.Empty(BlankSplit.BlocksFrom(null));
        Assert.Empty(BlankSplit.PlanBlocks(null, null));
        Assert.Equal("没有可规划的文件。", BlankSplit.DescribePlan(null));
        Assert.Equal("没有可统计的纸张。", BlankSplit.Describe(null, 0.40));
        Assert.False(BlankSplit.ShouldSplit(null, 0.40));

        var half = new BlankStat(2, 1, 1, 1, new[] { "s" }, new[] { "d" });
        Assert.True(BlankSplit.ShouldSplit(half, "abc"));
        Assert.True(BlankSplit.ShouldSplit(half, (string?)null));
        Assert.False(BlankSplit.ShouldSplit(half, double.NaN));
        Assert.False(BlankSplit.ShouldSplit(half, double.PositiveInfinity));
        Assert.False(BlankSplit.ShouldSplit(half, -1.0));
        Assert.Equal("这一单共 0 张纸，其中 0 张有一面是空白（空白页率 0%）。",
            BlankSplit.AskHead(null, 0.0, -1, -1));
    }

    [Fact]
    public void Pure_helpers_are_deterministic_and_leave_inputs_untouched()
    {
        var entries = SiteEntries();
        var pagesBefore = entries.Select(e => e.Pages.ToArray()).ToArray();

        var first = BlankSplit.Summarize(entries);
        var second = BlankSplit.Summarize(entries);
        Assert.Equal(first.Sheets, second.Sheets);
        Assert.Equal(first.Blanks, second.Blanks);
        Assert.Equal(first.SimplexSheets, second.SimplexSheets);
        Assert.Equal(first.DuplexSheets, second.DuplexSheets);
        Assert.Equal(first.SimplexLabels.ToArray(), second.SimplexLabels.ToArray());
        Assert.Equal(first.DuplexLabels.ToArray(), second.DuplexLabels.ToArray());
        Assert.True(BlankSplit.ShouldSplit(first, 0.40));
        Assert.True(BlankSplit.ShouldSplit(second, 0.40));

        for (var i = 0; i < entries.Length; i++)
        {
            Assert.Equal(pagesBefore[i], entries[i].Pages.ToArray());
        }
    }
}
