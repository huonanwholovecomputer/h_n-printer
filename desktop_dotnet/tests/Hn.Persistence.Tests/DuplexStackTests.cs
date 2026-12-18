using System.Text.Json;
using Hn.Core.Duplex;

namespace Hn.Persistence.Tests;

public class DuplexStackTests
{
    private static int?[] NullableInts(JsonElement element) => element.EnumerateArray()
        .Select(item => item.ValueKind == JsonValueKind.Null ? (int?)null : item.GetInt32())
        .ToArray();

    private static List<(string Label, int? Page)> ExpectedSlots(JsonElement element) =>
        element.EnumerateArray()
            .Select(item => (
                Label: item[0].GetString()!,
                Page: item[1].ValueKind == JsonValueKind.Null ? (int?)null : item[1].GetInt32()))
            .ToList();

    private static List<(string Label, int? Page)> ActualSlots(IEnumerable<PassSlot> slots) =>
        slots.Select(slot => (slot.Label, slot.Page)).ToList();

    [Fact]
    public void From_dict_matches_python_oracle_cases()
    {
        using var oracle = DuplexStackTestSupport.LoadOracle();
        var cases = oracle.RootElement.GetProperty("from_dict_cases");
        Assert.Equal(16, cases.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in cases.EnumerateArray())
        {
            var name = item.GetProperty("name").GetString()!;
            seen.Add(name);
            var stack = DuplexStack.FromDict(item.GetProperty("input"));
            var actual = stack.ToDict().ToJsonString();
            var diff = DuplexStackTestSupport.DescribeJsonDifference(
                DuplexStackTestSupport.ParseJson(item.GetProperty("expected").GetRawText()),
                DuplexStackTestSupport.ParseJson(actual));
            Assert.True(diff is null, name + ": " + diff);
        }

        Assert.Contains("bad_fields", seen);
        Assert.Contains("taken_invalid_and_dups", seen);
        Assert.Contains("pass2_inflight_valid", seen);
        Assert.Contains("first_even_and_rotate", seen);
    }

    [Fact]
    public void Plan_and_taken_oracle_cases_match_python()
    {
        using var oracle = DuplexStackTestSupport.LoadOracle();
        var cases = oracle.RootElement.GetProperty("plan_cases");
        Assert.Equal(6, cases.GetArrayLength());
        foreach (var item in cases.EnumerateArray())
        {
            var name = item.GetProperty("name").GetString()!;
            var stack = DuplexStack.FromDict(item.GetProperty("input"));
            var expected = item.GetProperty("expected");
            var plan = stack.BuildPlan();
            Assert.Equal(expected.GetProperty("sheet_count").GetInt32(), plan.SheetCount);
            Assert.Equal(
                ExpectedSlots(expected.GetProperty("first_pass")),
                ActualSlots(plan.FirstPass));
            Assert.Equal(
                ExpectedSlots(expected.GetProperty("second_pass")),
                ActualSlots(plan.SecondPass));
            Assert.Equal(expected.GetProperty("present_sheet_count").GetInt32(), stack.PresentSheetCount);
            Assert.Equal(expected.GetProperty("original_sheet_count").GetInt32(), stack.OriginalSheetsCount);
            Assert.Equal(expected.GetProperty("total_sheets").GetInt32(), stack.TotalSheets);
            Assert.Equal(expected.GetProperty("taken_sheet_count").GetInt32(), stack.TakenSheetCount);
            Assert.Equal(expected.GetProperty("remaining").GetInt32(), stack.Remaining);
            Assert.Equal(
                expected.GetProperty("entry_present").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                stack.Entries.Select(e => e.PresentSheetValue()).ToArray());
            Assert.Equal(
                expected.GetProperty("entry_original").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                stack.Entries.Select(e => e.OriginalSheetValue()).ToArray());
            Assert.Equal(
                expected.GetProperty("entry_taken").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                stack.Entries.Select(e => e.TakenCount()).ToArray());
            Assert.Equal(expected.GetProperty("active_entries").GetInt32(), stack.ActiveEntries().Count);
            Assert.Equal(
                expected.GetProperty("reconcile_second_pass_empty").GetBoolean(),
                stack.Reconcile().SecondPassIsEmpty);
        }
    }

    [Fact]
    public void Entry_oracle_cases_match_python()
    {
        using var oracle = DuplexStackTestSupport.LoadOracle();
        var cases = oracle.RootElement.GetProperty("entry_cases");
        Assert.Equal(5, cases.GetArrayLength());
        foreach (var item in cases.EnumerateArray())
        {
            var name = item.GetProperty("name").GetString()!;
            var entryElement = item.GetProperty("entry");
            var entry = DuplexStackEntry.FromDict(entryElement);
            var expected = item.GetProperty("expected");
            for (var i = 0; i < entry.FilePlans.Count; i++)
            {
                Assert.Equal(NullableInts(expected.GetProperty("second_pages")[i]), entry.PlanSecondPages(i).ToArray());
                Assert.Equal(expected.GetProperty("blank_second")[i].GetBoolean(), entry.PlanBlankSecond(i));
                Assert.Equal(expected.GetProperty("second_text")[i].GetString(), entry.PlanSecondText(i));
            }

            Assert.Equal(
                NullableInts(expected.GetProperty("second_plan_second_pass")),
                entry.SecondPlan().PassPages(2).ToArray());
            Assert.Equal(expected.GetProperty("second_plan_sheet_count").GetInt32(), entry.SecondPlan().SheetCount);

            var uiRows = entry.UiLines();
            var expectedRows = expected.GetProperty("ui_lines");
            Assert.Equal(expectedRows.GetArrayLength(), uiRows.Count);
            for (var i = 0; i < uiRows.Count; i++)
            {
                var want = expectedRows[i];
                var got = uiRows[i];
                Assert.Equal(want.GetProperty("index").GetInt32(), got.Index);
                Assert.Equal(want.GetProperty("label").GetString(), got.Label);
                Assert.Equal(want.GetProperty("pages").EnumerateArray().Select(x => x.GetInt32()).ToArray(), got.Pages.ToArray());
                Assert.Equal(want.GetProperty("file_pages").EnumerateArray().Select(x => x.GetInt32()).ToArray(), got.FilePages.ToArray());
                Assert.Equal(want.GetProperty("duplex").GetBoolean(), got.Duplex);
                Assert.Equal(want.GetProperty("sheets").GetInt32(), got.Sheets);
                Assert.Equal(want.GetProperty("second").GetString(), got.Second);
                Assert.Equal(want.GetProperty("blank_second").GetBoolean(), got.BlankSecond);
                Assert.Equal(want.GetProperty("taken").GetBoolean(), got.Taken);
            }

            foreach (var toggle in expected.GetProperty("toggles").EnumerateArray())
            {
                var index = toggle.GetProperty("index").GetInt32();
                var fresh = DuplexStackEntry.FromDict(entryElement);
                var result = fresh.ToggleTaken(index, true);
                Assert.Equal(toggle.GetProperty("ok").GetBoolean(), result.Ok);
                Assert.Equal(toggle.GetProperty("reason").GetString(), result.Reason);
                Assert.Equal(
                    toggle.GetProperty("taken_plans").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                    fresh.TakenPlans.ToArray());
                Assert.Equal(toggle.GetProperty("sheet_count").GetInt32(), fresh.SheetCount);
                Assert.Equal(toggle.GetProperty("original_sheet_value").GetInt32(), fresh.OriginalSheetValue());
                Assert.Equal(toggle.GetProperty("present_sheet_value").GetInt32(), fresh.PresentSheetValue());
                Assert.Equal(toggle.GetProperty("taken_count").GetInt32(), fresh.TakenCount());
            }
        }
    }

    [Fact]
    public void Constants_and_clamps_match_python_defaults()
    {
        Assert.Equal(2, DuplexStack.BatchVersion);
        Assert.Equal("stack.json", DuplexStack.ManifestName);
        Assert.Equal(".keep", DuplexStack.KeepMarker);
        Assert.Equal(90, DuplexStack.DefaultCapacity);
        Assert.Equal(10, DuplexStack.MinCapacity);
        Assert.Equal(400, DuplexStack.MaxCapacity);
        Assert.Equal(1800, DuplexStack.DefaultWarnAfterSec);
        Assert.Equal(60, DuplexStack.MinWarnAfterSec);
        Assert.Equal(86400, DuplexStack.MaxWarnAfterSec);

        Assert.Equal(10, DuplexStack.ClampCapacity(0));
        Assert.Equal(400, DuplexStack.ClampCapacity(9999));
        Assert.Equal(42, DuplexStack.ClampCapacity(42));
        Assert.Equal(90, DuplexStack.ClampCapacity((int?)null));
        Assert.Equal(60, DuplexStack.ClampWarnAfter(1));
        Assert.Equal(86400, DuplexStack.ClampWarnAfter(1_000_000_000));
        Assert.Equal(1800, DuplexStack.ClampWarnAfter((int?)null));

        Assert.Equal("even", DuplexStack.NormalizeFirst("even"));
        Assert.Equal("odd", DuplexStack.NormalizeFirst("sideways"));
        Assert.Equal("odd", DuplexStack.NormalizeFirst(null));

        var stack = new DuplexStack(capacity: 9999, warnAfterSec: 1);
        Assert.Equal(400, stack.Capacity);
        Assert.Equal(60, stack.WarnAfterSec);
        stack.Capacity = 0;
        Assert.Equal(10, stack.Capacity);
        stack.Capacity = 9999;
        Assert.Equal(400, stack.Capacity);
        Assert.Equal("capacity", DuplexStack.ReasonCapacity);
        Assert.Equal("rotate", DuplexStack.ReasonRotate);
        Assert.Equal("empty", DuplexStack.ReasonEmpty);
        Assert.Equal("pass1_printing", DuplexStack.StatePrinting);
        Assert.Equal("pass1_done", DuplexStack.StateDone);
        Assert.Equal("pass1_failed", DuplexStack.StateFailed);
        Assert.Equal("pass2_inflight", DuplexStack.Pass2InflightStage);
    }

    [Fact]
    public void From_dict_clamps_and_tolerates_bad_values()
    {
        var stack = DuplexStack.FromDict(DuplexStackTestSupport.ParseJson(
            """
            {
              "capacity": 9999,
              "warn_after_sec": 1,
              "rotate": "yes",
              "first": "sideways",
              "reverse_second": null,
              "entries": [{
                "seq": "x",
                "order_id": "坏",
                "page_count": "坏",
                "sheet_count": "2",
                "rotate": null,
                "file_plans": [
                  {"label": "A", "pages": ["1", "坏"]},
                  {"pages": []},
                  {"label": "B", "pages": ["3", "4"]}
                ],
                "pass1_pages": ["2", null, "x"],
                "tasks": "不是列表",
                "job_keys": "不是列表",
                "taken_plans": "坏"
              }]
            }
            """));
        Assert.Equal(400, stack.Capacity);
        Assert.Equal(60, stack.WarnAfterSec);
        Assert.Equal("odd", stack.First);
        Assert.True(stack.ReverseSecond);
        Assert.True(stack.Rotate);
        Assert.Equal(1, stack.Count);
        var entry = stack.Entries[0];
        Assert.Equal(0, entry.Seq);
        Assert.Equal(0, entry.OrderId);
        Assert.Equal(0, entry.PageCount);
        Assert.Equal(2, entry.SheetCount);
        Assert.Equal(2, entry.OriginalSheetCount);
        var plan = Assert.Single(entry.FilePlans);
        Assert.Equal("B", plan.Label);
        Assert.Equal(new[] { 3, 4 }, plan.Pages.ToArray());
        Assert.Empty(entry.Tasks);
        Assert.Empty(entry.JobKeys);
        Assert.Equal(new int?[] { 2, null, null }, entry.Pass1Pages.ToArray());
        Assert.Equal(1, entry.RawTakenCount);
        Assert.True(stack.Tainted);
        Assert.Equal(
            "第 0 单的「已取走」标记有 1 个非法/越界项（已丢弃，请人工核对进纸盒里的纸）",
            stack.TaintReason);
    }

    [Fact]
    public void Entry_rotate_three_state_bool_defaults_to_true()
    {
        var cases = new (string Json, bool Expected)[]
        {
            ("{}", true),
            ("{\"rotate\": null}", true),
            ("{\"rotate\": \"\"}", true),
            ("{\"rotate\": \"no\"}", true),
            ("{\"rotate\": 0}", false),
            ("{\"rotate\": 1}", true),
            ("{\"rotate\": false}", false),
            ("{\"rotate\": true}", true),
        };
        foreach (var (json, expected) in cases)
        {
            var entry = DuplexStackEntry.FromJson(json);
            Assert.Equal(expected, entry.Rotate);
        }

        var stack = DuplexStack.FromDict(DuplexStackTestSupport.ParseJson(
            "{\"entries\":[{\"seq\":1,\"rotate\":null,\"file_plans\":[{\"label\":\"A\",\"pages\":[1,2]}]}]}"));
        Assert.True(stack.Rotate);
        Assert.True(stack.Entries[0].Rotate);
    }

    [Fact]
    public void Taken_normalization_marks_taint_with_exact_chinese_text()
    {
        var stack = DuplexStack.FromDict(DuplexStackTestSupport.ParseJson(
            """
            {"entries":[{"seq":4,"sheet_count":2,
              "file_plans":[{"label":"A","pages":[1,2]},{"label":"B","pages":[3,4]}],
              "taken_plans":[0,99]}]}
            """));
        var entry = Assert.Single(stack.Entries);
        Assert.Equal(new[] { 0 }, entry.TakenPlans.ToArray());
        Assert.Equal(1, entry.RawTakenCount);
        Assert.True(stack.Tainted);
        Assert.Equal(
            "第 4 单的「已取走」标记有 1 个非法/越界项（已丢弃，请人工核对进纸盒里的纸）",
            stack.TaintReason);
        Assert.Equal(1, entry.PresentSheetValue());
        Assert.Equal(2, entry.OriginalSheetValue());
        Assert.Equal(1, stack.PresentSheetCount);
        Assert.Equal(2, stack.OriginalSheetsCount);

        var duplicates = DuplexStack.FromDict(DuplexStackTestSupport.ParseJson(
            """
            {"entries":[{"seq":5,"sheet_count":1,
              "file_plans":[{"label":"A","pages":[1,2]},{"label":"B","pages":[3,4]}],
              "taken_plans":[0,0,0]}]}
            """));
        Assert.False(duplicates.Tainted);
        Assert.Equal(new[] { 0 }, duplicates.Entries[0].TakenPlans.ToArray());
        Assert.Equal(0, duplicates.Entries[0].RawTakenCount);

        var nonList = DuplexStack.FromDict(DuplexStackTestSupport.ParseJson(
            """
            {"entries":[{"seq":7,"sheet_count":1,
              "file_plans":[{"label":"A","pages":[1,2]}],
              "taken_plans":{"x":1}}]}
            """));
        Assert.True(nonList.Tainted);
        Assert.Equal(
            "第 7 单的「已取走」标记有 1 个非法/越界项（已丢弃，请人工核对进纸盒里的纸）",
            nonList.TaintReason);
        Assert.Empty(nonList.Entries[0].TakenPlans);
    }

    [Fact]
    public void First_normalization_and_taint_append_deduplicates()
    {
        var stack = new DuplexStack { First = "even" };
        Assert.Equal("even", stack.First);
        stack.First = "sideways";
        Assert.Equal("odd", stack.First);

        stack.Taint("原因一");
        stack.Taint("原因一");
        Assert.True(stack.Tainted);
        Assert.Equal("原因一", stack.TaintReason);
        stack.Taint("原因二");
        Assert.Equal("原因一；原因二", stack.TaintReason);
        stack.Taint(string.Empty);
        Assert.Equal("原因一；原因二", stack.TaintReason);
    }

    [Fact]
    public void Admit_capacity_threshold_and_messages()
    {
        var stack = new DuplexStack(capacity: 10);
        var empty = stack.Admit(50, true);
        Assert.True(empty.Ok);
        Assert.Equal(50, empty.EstimatedSheets);
        Assert.Equal(string.Empty, empty.Message(stack));

        var emptyZero = stack.Admit(0, true);
        Assert.False(emptyZero.Ok);
        Assert.Equal(DuplexStack.ReasonEmpty, emptyZero.Reason);
        Assert.Equal("本单暂不能入叠。", emptyZero.Message());

        stack.Add(new DuplexStackEntry
        {
            Seq = 1,
            SheetCount = 6,
            Rotate = true,
            FilePlans = { DuplexStackTestSupport.Plan("A", new[] { 1, 2, 3, 4, 5, 6 }, duplex: false) },
            PageCount = 6,
        });
        Assert.Equal(6, stack.TotalSheets);
        Assert.Equal(4, stack.Remaining);
        Assert.Equal("6/10 张", stack.SheetText());
        Assert.Equal(0, stack.TakenSheetCount);

        var atLimit = stack.Admit(4, true);
        Assert.True(atLimit.Ok);
        Assert.Equal(string.Empty, atLimit.Message(stack));

        var over = stack.Admit(5, true);
        Assert.False(over.Ok);
        Assert.Equal(DuplexStack.ReasonCapacity, over.Reason);
        Assert.Equal(5, over.EstimatedSheets);
        Assert.Equal(
            "出纸槽放不下：已堆 6 张，本单还要 5 张，上限 10 张。请先打第 2 趟腾空出纸槽。",
            over.Message(stack));

        var oppositeRotate = stack.Admit(1, false);
        Assert.True(oppositeRotate.Ok);
        Assert.Equal(string.Empty, oppositeRotate.Message(stack));

        var unknown = stack.Admit(1, true, true);
        Assert.True(unknown.Ok);
        Assert.True(unknown.UnknownPages);
    }

    [Fact]
    public void Add_sets_first_rotate_and_new_batch_resets_state()
    {
        var stack = new DuplexStack(capacity: 30);
        stack.NewBatch("batch_one", DuplexStackTestSupport.FixedNow);
        var first = new DuplexStackEntry
        {
            Seq = 1,
            SheetCount = 2,
            Rotate = false,
            FilePlans = { DuplexStackTestSupport.Plan("A", new[] { 1, 2, 3 }) },
        };
        stack.Add(first);
        Assert.False(stack.Rotate);
        Assert.False(first.Rotate);
        var second = new DuplexStackEntry
        {
            Seq = 2,
            SheetCount = 1,
            Rotate = true,
            FilePlans = { DuplexStackTestSupport.Plan("B", new[] { 1, 2 }) },
        };
        stack.Add(second);
        Assert.False(stack.Rotate);
        Assert.False(second.Rotate);
        stack.Taint("旧原因");

        var newId = stack.NewBatch("batch_two", DuplexStackTestSupport.FixedNow);
        Assert.Equal("batch_two", newId);
        Assert.Equal("batch_two", stack.BatchId);
        Assert.Equal("2026-12-18 10:00:00", stack.CreatedAt);
        Assert.True(stack.IsEmpty);
        Assert.Null(stack.Rotate);
        Assert.False(stack.Tainted);
        Assert.Equal(string.Empty, stack.TaintReason);
        Assert.False(stack.SecondPassCompleted);
        Assert.False(stack.SecondPassPartial);
    }

    [Fact]
    public void AddEntry_builds_pass1_plan_with_injected_now_seq_and_batch()
    {
        var stack = new DuplexStack(capacity: 30, printerName: "占位打印机");
        var first = stack.AddEntry(
            new[]
            {
                DuplexStackTestSupport.Plan("单面S", new[] { 1, 2, 3 }, duplex: false),
                DuplexStackTestSupport.Plan("双面D", new[] { 4, 5, 6, 7 }),
            },
            title: "第一单",
            pageCount: 7,
            now: DuplexStackTestSupport.FixedNow);
        Assert.Equal("batch_20261218_100000", stack.BatchId);
        Assert.Equal("2026-12-18 10:00:00", stack.CreatedAt);
        Assert.Equal(1, first.Seq);
        Assert.Equal(7, first.PageCount);
        Assert.Equal(5, first.SheetCount);
        Assert.Equal(5, first.OriginalSheetCount);
        Assert.Equal(DuplexStack.StatePrinting, first.State);
        Assert.Equal(DuplexStack.NormalizeFirst("odd"), first.First);
        Assert.Equal("2026-12-18 10:00:00", first.CreatedAt);
        Assert.Equal(new int?[] { 1, 2, 3, 4, 6 }, first.Pass1Pages.ToArray());
        Assert.Equal(new int?[] { 7, 5, null, null, null }, first.Pass2Pages.ToArray());

        var second = stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("双面B", new[] { 1, 2 }) },
            title: "第二单",
            pageCount: 2,
            seq: 7,
            now: DuplexStackTestSupport.FixedNow);
        Assert.Equal(7, second.Seq);
        Assert.Equal(1, second.SheetCount);
        Assert.Equal(1, second.OriginalSheetCount);
        Assert.Equal(6, stack.TotalSheets);
        Assert.Equal(24, stack.Remaining);
        Assert.Equal("6/30 张", stack.SheetText());
        Assert.Equal(8, stack.NextSeq());
        Assert.Equal(8, stack.LastSeq + 1);
        Assert.Equal(6, stack.PresentSheetCount);
        Assert.Equal(6, stack.OriginalSheetsCount);
        Assert.Equal(0, stack.TakenSheetCount);
    }

    [Fact]
    public void Pass1_done_does_not_mark_completed_until_pass2_done()
    {
        var stack = new DuplexStack(capacity: 30);
        stack.NewBatch("batch_state", DuplexStackTestSupport.FixedNow);
        var entry = stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("双面D", new[] { 1, 2, 3, 4 }) },
            title: "状态单",
            pageCount: 4,
            seq: 1);
        Assert.Equal(DuplexStack.StatePrinting, entry.State);
        Assert.False(stack.SecondPassCompleted);
        Assert.Null(stack.MarkPass1Done(99));
        var done = stack.MarkPass1Done(1);
        Assert.Same(entry, done);
        Assert.Equal(DuplexStack.StateDone, entry.State);
        Assert.False(stack.SecondPassCompleted);
        Assert.NotEmpty(stack.BuildPlan().SecondPass);
        Assert.Single(stack.Entries);

        stack.MarkPass2Inflight(DuplexStackTestSupport.FixedNow);
        Assert.True(stack.Pass2InflightActive());
        stack.MarkPass2Done();
        Assert.False(stack.Pass2InflightActive());
        Assert.Null(stack.Pass2Inflight);
        Assert.True(stack.SecondPassCompleted);
        Assert.False(stack.SecondPassPartial);
        Assert.Single(stack.Entries);

        var second = stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("单面S", new[] { 1, 2 }, duplex: false) },
            title: "新单",
            pageCount: 2,
            seq: 2);
        Assert.Equal(DuplexStack.StatePrinting, second.State);
        Assert.False(stack.SecondPassCompleted);
        stack.MarkPass2Inflight(DuplexStackTestSupport.FixedNow);
        stack.MarkPass2Partial("第 2 趟中途卡纸");
        Assert.False(stack.SecondPassCompleted);
        Assert.True(stack.SecondPassPartial);
        Assert.False(stack.Pass2InflightActive());
        Assert.True(stack.Tainted);
        Assert.Contains("第 2 趟中途卡纸", stack.TaintReason);
        Assert.Same(second, stack.MarkPass1Done(2));
        Assert.Equal(DuplexStack.StateDone, second.State);
    }

    [Fact]
    public void Failed_entry_is_skipped_from_second_pass_with_offset_preserved()
    {
        var stack = new DuplexStack(capacity: 30);
        stack.NewBatch("batch_failed", DuplexStackTestSupport.FixedNow);
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("A", new[] { 1, 2, 3 }, duplex: false) },
            title: "A单",
            pageCount: 3,
            seq: 1);
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("B", new[] { 1, 2 }) },
            title: "B单",
            pageCount: 2,
            seq: 2);
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("C", new[] { 1, 2, 3, 4 }) },
            title: "C单",
            pageCount: 4,
            seq: 3);
        Assert.Null(stack.MarkPass1Failed(99, "无此单"));
        var failed = stack.MarkPass1Failed(2, "卡纸");
        Assert.NotNull(failed);
        Assert.Equal(DuplexStack.StateFailed, failed!.State);
        Assert.Equal("卡纸", failed.Note);
        Assert.True(stack.Tainted);
        Assert.Equal("第 2 单（B单）第 1 趟未正常完成：卡纸", stack.TaintReason);

        var plan = stack.BuildPlan();
        Assert.Equal(5, plan.SheetCount);
        Assert.DoesNotContain("B", plan.Sheets.Select(s => s.Label));
        var second = ActualSlots(plan.SecondPass);
        Assert.Equal(
            new List<(string Label, int? Page)>
            {
                ("C", 9),
                ("C", 7),
                ("A", null),
                ("A", null),
                ("A", null),
            },
            second);
        var global = stack.FilePlans();
        Assert.Equal(new[] { 1, 2, 3, 6, 7, 8, 9 }, global.SelectMany(p => p.Pages).ToArray());
        Assert.Equal(6, stack.PresentSheetCount);
    }

    [Fact]
    public void ToggleTaken_freezes_original_before_shrinking_and_rejects_content_plan()
    {
        var entry = new DuplexStackEntry
        {
            Seq = 1,
            SheetCount = 6,
            FilePlans =
            {
                DuplexStackTestSupport.Plan("单面S", new[] { 1, 2, 3 }, duplex: false),
                DuplexStackTestSupport.Plan("双面D", new[] { 4, 5, 6, 7 }),
                DuplexStackTestSupport.Plan("单张C", new[] { 8 }),
            },
        };
        Assert.Equal(6, entry.PlanSheetCount());
        Assert.Equal(6, entry.SheetCount);

        var rejected = entry.ToggleTaken(1, true);
        Assert.False(rejected.Ok);
        Assert.Equal(
            "「双面D」不能这样取走：这一份第 2 趟还要打印（第 7、5 页）—— 取走它会让整叠第 2 趟错位串页。 只能整叠放弃，或把这些纸放回进纸盒。",
            rejected.Reason);
        Assert.Empty(entry.TakenPlans);
        Assert.Equal(6, entry.SheetCount);
        Assert.Equal(0, entry.OriginalSheetCount);
        Assert.Equal(6, entry.OriginalSheetValue());

        var ok = entry.ToggleTaken(0, true);
        Assert.True(ok.Ok);
        Assert.Equal(string.Empty, ok.Reason);
        Assert.Equal(new[] { 0 }, entry.TakenPlans.ToArray());
        Assert.Equal(6, entry.OriginalSheetCount);
        Assert.Equal(3, entry.SheetCount);
        Assert.Equal(3, entry.PresentSheetValue());
        Assert.Equal(1, entry.TakenCount());
        Assert.True(entry.IsPlanTaken(0));
        Assert.False(entry.IsPlanTaken(1));

        var again = entry.ToggleTaken(0, true);
        Assert.True(again.Ok);
        Assert.Equal(new[] { 0 }, entry.TakenPlans.ToArray());
        Assert.Equal(3, entry.SheetCount);

        var takeLast = entry.ToggleTaken(2, true);
        Assert.True(takeLast.Ok);
        Assert.Equal(new[] { 0, 2 }, entry.TakenPlans.ToArray());
        Assert.Equal(6, entry.OriginalSheetValue());
        Assert.Equal(2, entry.SheetCount);
        Assert.Equal(2, entry.PresentSheetValue());

        Assert.True(entry.ToggleTaken(0, false).Ok);
        Assert.True(entry.ToggleTaken(2, false).Ok);
        Assert.Empty(entry.TakenPlans);
        Assert.Equal(6, entry.SheetCount);
        Assert.Equal(6, entry.OriginalSheetValue());
    }

    [Fact]
    public void ToggleTaken_out_of_range_and_missing_seq_are_rejected_without_change()
    {
        var stack = new DuplexStack(capacity: 30);
        stack.NewBatch("batch_toggle", DuplexStackTestSupport.FixedNow);
        stack.AddEntry(
            new[]
            {
                DuplexStackTestSupport.Plan("单面S", new[] { 1, 2, 3 }, duplex: false),
                DuplexStackTestSupport.Plan("双面D", new[] { 4, 5, 6, 7 }),
            },
            pageCount: 7,
            seq: 1);
        var entry = stack.Entries[0];
        Assert.Equal(
            "没有第 99 个文件计划，无法标记取走",
            entry.ToggleTaken(99, true).Reason);
        Assert.Equal(
            "没有第 -1 个文件计划，无法标记取走",
            entry.ToggleTaken(-1, true).Reason);
        Assert.Equal(
            "没有第 99 个文件计划，无法标记取走",
            entry.ToggleTaken(99, false).Reason);
        Assert.Empty(entry.TakenPlans);
        Assert.Equal(5, entry.SheetCount);

        Assert.Equal(
            "纸叠里没有第 99 单",
            stack.ToggleTaken(99, 0, true).Reason);
        var missing = stack.ToggleTaken(99, 0, false);
        Assert.False(missing.Ok);
        Assert.Equal("纸叠里没有第 99 单", missing.Reason);
    }

    [Fact]
    public void Removable_plans_active_entries_and_all_taken_empty_plan()
    {
        var stack = new DuplexStack(capacity: 30);
        stack.NewBatch("batch_taken", DuplexStackTestSupport.FixedNow);
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("单面S", new[] { 1, 2, 3 }, duplex: false) },
            title: "单面S",
            pageCount: 3,
            seq: 1);
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("单张C", new[] { 1 }) },
            title: "单张C",
            pageCount: 1,
            seq: 2);
        Assert.Equal(new[] { (1, 0), (2, 0) }, stack.RemovablePlans().ToArray());

        var taken = stack.ToggleTaken(1, 0, true);
        Assert.True(taken.Ok);
        Assert.Equal(new[] { (2, 0) }, stack.RemovablePlans().ToArray());
        Assert.Equal(1, stack.PresentSheetCount);
        Assert.Equal(4, stack.OriginalSheetsCount);
        Assert.Equal(3, stack.TakenSheetCount);
        var active = stack.ActiveEntries();
        Assert.Equal(2, stack.Count);
        Assert.Single(active);
        Assert.Equal(2, active[0].Seq);

        Assert.True(stack.ToggleTaken(2, 0, true).Ok);
        Assert.Empty(stack.RemovablePlans());
        Assert.Empty(stack.ActiveEntries());
        Assert.Equal(0, stack.PresentSheetCount);
        Assert.Equal(0, stack.TotalSheets);
        Assert.Equal(4, stack.TakenSheetCount);
        Assert.Equal(30, stack.Remaining);
        var plan = stack.BuildPlan();
        Assert.Equal(0, plan.SheetCount);
        Assert.Empty(plan.SecondPass);
        Assert.True(stack.Reconcile().SecondPassIsEmpty);
        Assert.True(stack.ToggleTaken(1, 0, false).Ok);
        Assert.Equal(new[] { (1, 0) }, stack.RemovablePlans().ToArray());
        Assert.Equal(3, stack.PresentSheetCount);
        Assert.Equal(3, stack.TotalSheets);
    }

    [Fact]
    public void First_even_rejects_simplex_removal_with_exact_reason()
    {
        var entry = new DuplexStackEntry
        {
            Seq = 2,
            First = DuplexStack.NormalizeFirst("even"),
            SheetCount = 3,
            FilePlans = { DuplexStackTestSupport.Plan("单面S", new[] { 1, 2, 3 }, duplex: false) },
        };
        Assert.Equal(new int?[] { 3, 2, 1 }, entry.PlanSecondPages(0).ToArray());
        Assert.False(entry.PlanBlankSecond(0));
        Assert.Equal("第 3、2、1 页", entry.PlanSecondText(0));
        var rejected = entry.ToggleTaken(0, true);
        Assert.False(rejected.Ok);
        Assert.Equal(
            "「单面S」不能这样取走：这一份第 2 趟还要打印（第 3、2、1 页）—— 取走它会让整叠第 2 趟错位串页。 只能整叠放弃，或把这些纸放回进纸盒。",
            rejected.Reason);
        Assert.Empty(entry.TakenPlans);
        Assert.Equal(3, entry.PresentSheetValue());
        Assert.Equal(
            DuplexStack.NormalizeFirst("even"),
            DuplexStackEntry.FromDict(DuplexStackTestSupport.ParseJson(entry.ToJson())).First);
        Assert.Equal(DuplexStack.NormalizeFirst("odd"), DuplexStackEntry.FromJson("{\"first\":\"sideways\"}").First);
        Assert.Equal(DuplexStack.NormalizeFirst("odd"), DuplexStackEntry.FromJson("{}").First);
    }

    [Fact]
    public void PlanSecondText_formats_blank_mixed_placeholder_and_bad_index()
    {
        var entry = new DuplexStackEntry
        {
            Seq = 1,
            FilePlans =
            {
                DuplexStackTestSupport.Plan("单面S", new[] { 1, 2, 3 }, duplex: false),
                DuplexStackTestSupport.Plan("双面D", new[] { 4, 5, 6, 7 }),
                DuplexStackTestSupport.Plan("末张", new[] { 8, 9, 10 }),
            },
        };
        Assert.Equal("空白（无背面内容）", entry.PlanSecondText(0));
        Assert.Equal("第 7、5 页", entry.PlanSecondText(1));
        Assert.Equal("第 9 页（含 1 个空白占位）", entry.PlanSecondText(2));
        Assert.Equal("—", entry.PlanSecondText(99));
        Assert.Equal("—", entry.PlanSecondText(-1));
        Assert.Empty(entry.PlanSecondPages(99));
        Assert.False(entry.PlanBlankSecond(99));

        var withEmptyPlan = new DuplexStackEntry
        {
            FilePlans = { new DuplexStackFilePlan { Label = "空", Pages = new List<int>() } },
        };
        Assert.Equal("无", withEmptyPlan.PlanSecondText(0));
        Assert.False(withEmptyPlan.PlanBlankSecond(0));
    }

    [Fact]
    public void Sheet_plan_helpers_match_manual_duplex_planner()
    {
        for (var pages = 1; pages <= 9; pages++)
        {
            for (var duplex = 0; duplex <= 1; duplex++)
            {
                for (var copies = 1; copies <= 3; copies++)
                {
                    var file = new FilePlan("F", Enumerable.Range(1, pages).ToList(), duplex == 1);
                    var truth = ManualDuplexPlanner.BuildSheets(new[] { file }, copies).Count;
                    Assert.Equal(truth, DuplexStackPlans.SheetsFor(pages, duplex == 1, copies));
                }
            }
        }

        Assert.Equal(0, DuplexStackPlans.SheetsFor(-3, true, 0));
        Assert.Equal(
            3,
            DuplexStackPlans.SheetCountOfPlans(new[]
            {
                DuplexStackTestSupport.Plan("a", new[] { 1, 2, 3 }, duplex: false),
            }));
        Assert.Equal(
            2,
            DuplexStackPlans.SheetCountOfPlans(new[]
            {
                DuplexStackTestSupport.Plan("b", new[] { 1, 2, 3 }, duplex: true),
            }));
        Assert.Equal(0, DuplexStackPlans.SheetCountOfPlans(Array.Empty<DuplexStackFilePlan>()));
        Assert.Equal(
            -1,
            DuplexStackPlans.SheetCountOfPlans(new[] { new DuplexStackFilePlan { Label = "空", Pages = new() } }));

        var valid = DuplexStackTestSupport.Plan("A", new[] { 4, 5, 6 }, filePages: new[] { 1, 2, 3 });
        Assert.Equal(new[] { 1, 2, 3 }, DuplexStackPlans.PlanOwnPages(valid).ToArray());
        var misaligned = DuplexStackTestSupport.Plan("A", new[] { 4, 5, 6 }, filePages: new[] { 1, 2 });
        Assert.Equal(new[] { 4, 5, 6 }, DuplexStackPlans.PlanOwnPages(misaligned).ToArray());
        var noFilePages = DuplexStackTestSupport.Plan("A", new[] { 4, 5 });
        Assert.Equal(new[] { 4, 5 }, DuplexStackPlans.PlanOwnPages(noFilePages).ToArray());
        Assert.Empty(DuplexStackPlans.PlanOwnPages(null));
    }

    [Fact]
    public void Ui_lines_exposes_own_pages_sheets_and_taken_flag()
    {
        var stack = new DuplexStack(capacity: 30);
        stack.NewBatch("batch_ui", DuplexStackTestSupport.FixedNow);
        stack.AddEntry(
            new[]
            {
                DuplexStackTestSupport.Plan("单面S", new[] { 1, 2, 3 }, duplex: false, filePages: new[] { 1, 2, 3 }),
                DuplexStackTestSupport.Plan("双面D", new[] { 4, 5, 6, 7 }, duplex: true, filePages: new[] { 1, 2, 3, 4 }),
            },
            pageCount: 7,
            seq: 1);
        var entry = stack.Entries[0];
        var rows = entry.UiLines();
        Assert.Equal(2, rows.Count);
        Assert.Equal(0, rows[0].Index);
        Assert.Equal("单面S", rows[0].Label);
        Assert.Equal(new[] { 1, 2, 3 }, rows[0].Pages.ToArray());
        Assert.Equal(new[] { 1, 2, 3 }, rows[0].FilePages.ToArray());
        Assert.False(rows[0].Duplex);
        Assert.Equal(3, rows[0].Sheets);
        Assert.Equal("空白（无背面内容）", rows[0].Second);
        Assert.True(rows[0].BlankSecond);
        Assert.False(rows[0].Taken);
        Assert.Equal("双面D", rows[1].Label);
        Assert.Equal(new[] { 1, 2, 3, 4 }, rows[1].FilePages.ToArray());
        Assert.True(rows[1].Duplex);
        Assert.Equal(2, rows[1].Sheets);
        Assert.Equal("第 7、5 页", rows[1].Second);
        Assert.False(rows[1].BlankSecond);

        Assert.True(stack.ToggleTaken(1, 0, true).Ok);
        var after = stack.Entries[0].UiLines();
        Assert.True(after[0].Taken);
        Assert.Equal(3, after[0].Sheets);
        Assert.Equal("单面S", after[0].Label);
    }

    [Fact]
    public void Describe_lines_marks_status_and_limits()
    {
        var stack = new DuplexStack(capacity: 30);
        stack.NewBatch("batch_describe", DuplexStackTestSupport.FixedNow);
        var single = stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("单面S", new[] { 1, 2, 3 }, duplex: false) },
            title: "单面S",
            pageCount: 3,
            seq: 1);
        stack.MarkPass1Done(1);
        Assert.True(single.ToggleTaken(0, true).Ok);
        var failed = stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("双面F", new[] { 1, 2 }) },
            title: string.Empty,
            pageCount: 2,
            seq: 2);
        failed.State = DuplexStack.StateFailed;
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("双面P", new[] { 1, 2 }) },
            title: "状态未知",
            pageCount: 2,
            seq: 3);
        var lines = stack.DescribeLines();
        Assert.Equal(
            new[]
            {
                "  #1 单面S —— 0 张（原始 3 张，已取走 3 张）",
                "  #2 第 2 单 —— 1 张（第 1 趟失败）",
                "  #3 状态未知 —— 1 张（第 1 趟状态未知）",
            },
            lines.ToArray());
        var limited = stack.DescribeLines(limit: 2);
        Assert.Equal(
            new[]
            {
                "  #1 单面S —— 0 张（原始 3 张，已取走 3 张）",
                "  #2 第 2 单 —— 1 张（第 1 趟失败）",
                "  …另有 1 单",
            },
            limited.ToArray());
    }

    [Fact]
    public void Admission_messages_legacy_rotate_and_fallback()
    {
        var rotate = new DuplexStackAdmission { Ok = false, Reason = DuplexStack.ReasonRotate };
        Assert.Equal(
            "本单的装订方向（长边/短边）与当前纸叠不一致 —— 一叠纸的第 2 趟只能有一种旋转补偿，混打会有一半页面倒置。请先打完/放弃当前纸叠。",
            rotate.Message());
        var generic = new DuplexStackAdmission { Ok = false, Reason = "other" };
        Assert.Equal("本单暂不能入叠。", generic.Message());
        var capacity = new DuplexStackAdmission
        {
            Ok = false,
            Reason = DuplexStack.ReasonCapacity,
            EstimatedSheets = 7,
        };
        Assert.Equal(
            "出纸槽放不下：已堆 0 张，本单还要 7 张，上限 90 张。请先打第 2 趟腾空出纸槽。",
            capacity.Message());
        Assert.Equal(string.Empty, new DuplexStackAdmission { Ok = true }.Message());
    }

    [Fact]
    public void Pass2_inflight_mark_load_clear_and_resume_hazards()
    {
        var stack = new DuplexStack(capacity: 20);
        stack.NewBatch("batch_inflight", DuplexStackTestSupport.FixedNow);
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("双面D", new[] { 1, 2 }) },
            pageCount: 2,
            seq: 1);
        var inflight = stack.MarkPass2Inflight(DuplexStackTestSupport.FixedNow);
        Assert.Equal(DuplexStack.Pass2InflightStage, inflight.Stage);
        Assert.Equal("batch_inflight", inflight.BatchId);
        Assert.Equal("2026-12-18 10:00:00", inflight.At);
        Assert.Equal(
            DuplexStackTestSupport.FixedNow.ToUnixTimeMilliseconds() / 1000.0,
            inflight.Ts,
            3);
        Assert.True(stack.Pass2InflightActive());

        var json = stack.ToJson();
        var parsed = DuplexStackTestSupport.ParseJson(json);
        Assert.Equal("pass2_inflight", parsed.GetProperty("pass2_inflight").GetProperty("stage").GetString());
        Assert.Equal("batch_inflight", parsed.GetProperty("pass2_inflight").GetProperty("batch_id").GetString());
        Assert.Equal("2026-12-18 10:00:00", parsed.GetProperty("pass2_inflight").GetProperty("at").GetString());

        var loaded = DuplexStack.FromJson(json);
        Assert.NotNull(loaded);
        var reloaded = loaded!;
        Assert.True(reloaded.Pass2InflightActive());
        Assert.Equal(inflight.Ts, reloaded.Pass2Inflight!.Ts, 3);
        Assert.Equal("batch_inflight", reloaded.Pass2Inflight.BatchId);
        Assert.Equal("2026-12-18 10:00:00", reloaded.Pass2Inflight.At);
        var hazards = reloaded.ResumeHazards();
        Assert.Single(hazards);
        Assert.Equal(
            "上次第 2 趟可能只打了一半（2026-12-18 10:00:00 开打） —— 这一叠是在打第 2 趟的过程中被强杀/断电的，出纸槽里可能混着只打了单面或打了背面的纸。不能直接整叠重打（会重复出纸），请先人工核对出纸槽；确认纸叠作废就选「否」放弃后整单重打。",
            hazards[0]);

        reloaded.ClearPass2Inflight();
        Assert.False(reloaded.Pass2InflightActive());
        Assert.Null(reloaded.Pass2Inflight);
        Assert.Empty(reloaded.ResumeHazards());
        var cleared = DuplexStackTestSupport.ParseJson(reloaded.ToJson())
            .GetProperty("pass2_inflight");
        Assert.Equal(JsonValueKind.Object, cleared.ValueKind);
        Assert.Empty(cleared.EnumerateObject());

        var badStage = DuplexStack.FromDict(DuplexStackTestSupport.ParseJson(
            "{\"pass2_inflight\":{\"stage\":\"other\",\"batch_id\":\"x\",\"at\":\"y\",\"ts\":\"z\"}}"));
        Assert.False(badStage.Pass2InflightActive());
        Assert.Null(badStage.Pass2Inflight);
    }

    [Fact]
    public void To_json_is_snake_case_unicode_and_keeps_python_shape()
    {
        var stack = new DuplexStack(capacity: 20, printerName: "占位打印机");
        stack.NewBatch("batch_json", DuplexStackTestSupport.FixedNow);
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("单面S", new[] { 1, 2, 3 }, duplex: false) },
            title: "中文标题",
            pageCount: 3,
            seq: 1);
        var compact = stack.ToJson(indented: false);
        Assert.Contains("\"file_plans\"", compact);
        Assert.Contains("\"taken_plans\"", compact);
        Assert.Contains("\"batch_id\"", compact);
        Assert.DoesNotContain("FilePlans", compact);
        Assert.Contains("单面S", compact);
        Assert.Contains("中文标题", compact);
        Assert.Contains("占位打印机", compact);
        Assert.DoesNotContain("\\u", compact);
        Assert.DoesNotContain("\n", compact);
        var indented = stack.ToJson();
        Assert.Contains("\n", indented);

        var parsed = DuplexStackTestSupport.ParseJson(indented);
        Assert.Equal(2, parsed.GetProperty("version").GetInt32());
        Assert.Equal("batch_json", parsed.GetProperty("batch_id").GetString());
        Assert.Equal("占位打印机", parsed.GetProperty("printer").GetString());
        Assert.Equal("2026-12-18 10:00:00", parsed.GetProperty("created_at").GetString());
        var inflight = parsed.GetProperty("pass2_inflight");
        Assert.Equal(JsonValueKind.Object, inflight.ValueKind);
        Assert.Empty(inflight.EnumerateObject());
        Assert.Equal(3, parsed.GetProperty("present_sheet_count").GetInt32());
        Assert.Equal(3, parsed.GetProperty("original_sheet_count").GetInt32());
        Assert.Equal("odd", parsed.GetProperty("first").GetString());
        Assert.True(parsed.GetProperty("reverse_second").GetBoolean());
        Assert.Equal("pass1_printing", parsed.GetProperty("entries")[0].GetProperty("state").GetString());
    }

    [Fact]
    public void Unknown_fields_survive_dict_json_and_second_rotate_is_kept()
    {
        const string rawJson =
            """
            {
              "version": 2,
              "batch_id": "batch_unknown_fields",
              "printer": "占位打印机",
              "capacity": 33,
              "warn_after_sec": 600,
              "rotate": true,
              "first": "odd",
              "reverse_second": true,
              "tainted": false,
              "taint_reason": "",
              "future_top": {"keep": [1, 2]},
              "entries": [{
                "seq": 1,
                "title": "未知字段单",
                "page_count": 3,
                "sheet_count": 2,
                "original_sheet_count": 2,
                "state": "pass1_done",
                "rotate": true,
                "file_plans": [{
                  "label": "双面A",
                  "pages": [1, 2, 3],
                  "duplex": true,
                  "second_rotate": true,
                  "future_plan": {"keep": "是"},
                  "file_pages": [1, 2, 3]
                }],
                "tasks": [{"task_id": 101, "future_task": [true, null]}],
                "job_keys": [[101, "占位文件.pdf"]],
                "future_entry": "保留"
              }]
            }
            """;
        var stack = DuplexStack.FromJson(rawJson);
        Assert.NotNull(stack);
        var loaded = stack!;
        Assert.Equal("batch_unknown_fields", loaded.BatchId);
        Assert.True(loaded.ExtensionData.ContainsKey("future_top"));
        var entry = Assert.Single(loaded.Entries);
        Assert.True(entry.ExtensionData.ContainsKey("future_entry"));
        var plan = Assert.Single(entry.FilePlans);
        Assert.Equal<bool?>(true, plan.SecondRotate);
        Assert.True(plan.ExtensionData.ContainsKey("future_plan"));
        Assert.Equal(new[] { 1, 2, 3 }, plan.FilePages!.ToArray());
        Assert.Equal(new[] { 1, 2, 3 }, DuplexStackPlans.PlanOwnPages(plan).ToArray());
        Assert.Single(entry.Tasks);
        Assert.True(entry.Tasks[0].ContainsKey("future_task"));
        Assert.Equal(101, entry.Tasks[0]["task_id"].GetInt32());
        Assert.Single(entry.JobKeys);
        Assert.Equal(101, entry.JobKeys[0][0].GetInt32());
        Assert.Equal("占位文件.pdf", entry.JobKeys[0][1].GetString());

        var parsed = DuplexStackTestSupport.ParseJson(loaded.ToJson());
        Assert.Equal(1, parsed.GetProperty("future_top").GetProperty("keep")[0].GetInt32());
        var savedEntry = parsed.GetProperty("entries")[0];
        Assert.Equal("保留", savedEntry.GetProperty("future_entry").GetString());
        var savedPlan = savedEntry.GetProperty("file_plans")[0];
        Assert.True(savedPlan.GetProperty("second_rotate").GetBoolean());
        Assert.Equal("是", savedPlan.GetProperty("future_plan").GetProperty("keep").GetString());
        Assert.Equal(new[] { 1, 2, 3 }, savedPlan.GetProperty("file_pages").EnumerateArray().Select(x => x.GetInt32()).ToArray());
        Assert.True(savedEntry.GetProperty("tasks")[0].GetProperty("future_task")[0].GetBoolean());
        Assert.Equal(JsonValueKind.Null, savedEntry.GetProperty("tasks")[0].GetProperty("future_task")[1].ValueKind);
        Assert.Equal(101, savedEntry.GetProperty("job_keys")[0][0].GetInt32());
        Assert.Equal("占位文件.pdf", savedEntry.GetProperty("job_keys")[0][1].GetString());

        var roundTripped = DuplexStack.FromJson(loaded.ToJson());
        Assert.NotNull(roundTripped);
        Assert.Equal(
            loaded.ToJson(indented: false),
            roundTripped!.ToJson(indented: false));
    }

    [Fact]
    public void Reconcile_and_message_match_gui_text()
    {
        var stack = new DuplexStack(capacity: 30);
        stack.NewBatch("batch_reconcile", DuplexStackTestSupport.FixedNow);
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("单面S", new[] { 1, 2, 3 }, duplex: false) },
            title: "单面S",
            pageCount: 3,
            seq: 1);
        stack.MarkPass1Done(1);
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("双面D", new[] { 1, 2, 3, 4 }) },
            title: "双面D",
            pageCount: 4,
            seq: 2);
        stack.MarkPass1Done(2);
        Assert.True(stack.ToggleTaken(1, 0, true).Ok);

        var recon = stack.Reconcile();
        Assert.Equal(new DuplexStackReconciliation(2, 5, 3, 2, 1, false), recon);
        var expected =
            "<b>请数清楚进纸盒里现在有多少张纸：应是 2 张</b>（第 1 趟共 5 张 − 已取走 3 张）。\n\n"
            + "已登记取走 3 张：这些纸不要放进进纸盒（它们已是成品，不在第 2 趟的送纸计划里）。\n\n"
            + "⚠ 少一张/多一张都会让整叠错位：整叠的第 2 趟按逆序配对，进纸盒里张数不对，后面每一张的背面都会串到别的页上。\n\n"
            + "本叠 2 单（其中 1 单已全部取走）：\n"
            + "  #1 单面S —— 0 张（原始 3 张，已取走 3 张）\n"
            + "  #2 双面D —— 2 张\n\n"
            + "点「是」= 继续打印整叠的第 2 趟；点「否」= 取消（不出纸，纸叠原样保留）。";
        Assert.Equal(expected, stack.BuildReconcileMessage());
    }

    [Fact]
    public void Remove_requires_confirmation_and_abandon_clears_inflight()
    {
        var stack = new DuplexStack(capacity: 20);
        var generated = stack.NewBatch(string.Empty, DuplexStackTestSupport.FixedNow);
        Assert.Equal("batch_20261218_100000", generated);
        Assert.Equal("2026-12-18 10:00:00", stack.CreatedAt);
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("单面S", new[] { 1, 2, 3 }, duplex: false) },
            title: "待移除",
            pageCount: 3,
            seq: 1);
        var refused = stack.Remove(1);
        Assert.False(refused.Ok);
        Assert.Contains("confirmedNoPaper=true", refused.Reason);
        Assert.Single(stack.Entries);
        Assert.False(stack.Remove(99, confirmedNoPaper: true).Ok);
        var removed = stack.Remove(1, confirmedNoPaper: true);
        Assert.True(removed.Ok);
        Assert.Equal(string.Empty, removed.Reason);
        Assert.Empty(stack.Entries);
        Assert.Null(stack.Rotate);

        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("双面D", new[] { 1, 2 }) },
            title: "放弃",
            pageCount: 2,
            seq: 2);
        stack.MarkPass2Inflight(DuplexStackTestSupport.FixedNow);
        stack.Clear();
        Assert.True(stack.IsEmpty);
        Assert.Equal(string.Empty, stack.BatchId);
        Assert.True(stack.Pass2InflightActive()); // Python clear 不动 pass2_inflight
        stack.MarkPass2Inflight(DuplexStackTestSupport.FixedNow);
        stack.Abandon();
        Assert.True(stack.IsEmpty);
        Assert.Equal(string.Empty, stack.BatchId);
        Assert.Null(stack.Rotate);
        Assert.False(stack.Tainted);
        Assert.Null(stack.Pass2Inflight);
        Assert.False(stack.Pass2InflightActive());
    }

    [Fact]
    public void Warn_after_seconds_is_advisory_and_never_drops_or_completes_entries()
    {
        var stack = new DuplexStack(capacity: 20, warnAfterSec: 60);
        stack.NewBatch("batch_warn", DuplexStackTestSupport.FixedNow);
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("双面D", new[] { 1, 2, 3, 4 }) },
            title: "等待翻纸",
            pageCount: 4,
            seq: 1,
            now: DuplexStackTestSupport.FixedNow);
        Assert.Equal(60, stack.WarnAfterSec);

        // 远超预警阈值之后继续操作：账本没有任何"超时即跳过/自动放弃"的路径。
        var muchLater = DuplexStackTestSupport.FixedNow.AddDays(30);
        var planBefore = stack.BuildPlan();
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("单面S", new[] { 1, 2 }, duplex: false) },
            title: "后来的一单",
            pageCount: 2,
            seq: 2,
            now: muchLater);
        Assert.Equal(2, stack.Count);
        Assert.Equal(DuplexStack.StatePrinting, stack.Entries[0].State);
        Assert.Equal(DuplexStack.StatePrinting, stack.Entries[1].State);
        Assert.False(stack.SecondPassCompleted);
        Assert.False(stack.SecondPassPartial);
        Assert.False(stack.Pass2InflightActive());
        Assert.Null(stack.Pass2Inflight);
        Assert.Equal(planBefore.PassPages(1).ToArray(), stack.Entries[0].SecondPlan().PassPages(1).ToArray());
        Assert.Equal(2, stack.BuildPlan().SecondPass.Count - planBefore.SheetCount);

        var reloaded = DuplexStack.FromJson(stack.ToJson());
        Assert.NotNull(reloaded);
        Assert.Equal(2, reloaded!.Count);
        Assert.False(reloaded.SecondPassCompleted);
    }

    [Fact]
    public void Entry_pdfs_uses_pdf_name_or_default_seq_name()
    {
        var stack = new DuplexStack(capacity: 20);
        stack.NewBatch("batch_pdfs", DuplexStackTestSupport.FixedNow);
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("A", new[] { 1, 2 }) },
            pageCount: 2,
            seq: 1,
            pdf: "custom_单.pdf");
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("B", new[] { 1, 2 }) },
            pageCount: 2,
            seq: 3);
        var paths = stack.EntryPdfs("批次目录");
        Assert.Equal(2, paths.Count);
        Assert.Equal(Path.Combine("批次目录", "custom_单.pdf"), paths[0]);
        Assert.Equal(Path.Combine("批次目录", "entry_0003.pdf"), paths[1]);
    }
}
