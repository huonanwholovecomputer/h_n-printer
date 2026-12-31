using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Persistence;

namespace Hn.Persistence.Tests;

public class M3DuplexStackRotateTests
{
    private static readonly JsonElement RawStack = DuplexStackTestSupport.ParseJson(
        """
        {
          "version": 2,
          "batch_id": "batch_mixed",
          "created_at": "2026-12-30 10:00:00",
          "printer": "TEST-Queue",
          "capacity": 90,
          "warn_after_sec": 1800,
          "rotate": true,
          "first": "odd",
          "reverse_second": true,
          "entries": [{
            "seq": 1,
            "title": "mixed",
            "page_count": 6,
            "sheet_count": 3,
            "original_sheet_count": 3,
            "state": "pass1_done",
            "rotate": true,
            "first": "odd",
            "file_plans": [
              {"label": "L", "pages": [1, 2], "duplex": true, "second_rotate": false},
              {"label": "M", "pages": [3, 4], "duplex": true, "second_rotate": true},
              {"label": "N", "pages": [5, 6], "duplex": true, "second_rotate": null}
            ]
          }]
        }
        """);

    [Fact]
    public void File_plan_second_rotate_true_false_null_roundtrips_and_mixed_build_plan_rotations_are_per_file()
    {
        var stack = DuplexStack.FromJson(RawStack.GetRawText());
        Assert.NotNull(stack);
        var entry = Assert.Single(stack!.Entries);
        Assert.Equal(new bool?[] { false, true, null }, entry.FilePlans.Select(p => p.SecondRotate).ToArray());

        var plan = stack.BuildPlan();
        Assert.Equal(new[] { true, true, false }, plan.SecondPass.Select(slot => slot.Rotate).ToArray());

        var json = stack.ToJson();
        var root = DuplexStackTestSupport.ParseJson(json);
        var savedPlans = root.GetProperty("entries")[0].GetProperty("file_plans");
        Assert.Equal(JsonValueKind.False, savedPlans[0].GetProperty("second_rotate").ValueKind);
        Assert.Equal(JsonValueKind.True, savedPlans[1].GetProperty("second_rotate").ValueKind);
        Assert.True(savedPlans[2].TryGetProperty("second_rotate", out var nullRotate));
        Assert.Equal(JsonValueKind.Null, nullRotate.ValueKind);

        var roundTripped = DuplexStack.FromJson(json);
        Assert.NotNull(roundTripped);
        var roundEntry = Assert.Single(roundTripped!.Entries);
        Assert.Equal(new bool?[] { false, true, null }, roundEntry.FilePlans.Select(p => p.SecondRotate).ToArray());
        Assert.Equal(new[] { true, true, false }, roundTripped.BuildPlan().SecondPass.Select(slot => slot.Rotate).ToArray());
    }

    [Fact]
    public void Entry_second_plan_and_add_entry_preserve_per_file_second_rotate_and_stack_rotate_is_only_fallback()
    {
        var stack = DuplexStack.FromJson(RawStack.GetRawText())!;
        var entry = stack.Entries[0];
        var second = entry.SecondPlan();
        Assert.Equal(new[] { true, true, false }, second.SecondPass.Select(slot => slot.Rotate).ToArray());

        // AddEntry 同样保留逐文件三态（null 由本叠 rotate 兜底）。
        var added = new DuplexStack();
        added.NewBatch("batch_add");
        var addedEntry = added.AddEntry(
            new[]
            {
                new DuplexStackFilePlan { Label = "L", Pages = new List<int> { 1, 2 }, Duplex = true, SecondRotate = false },
                new DuplexStackFilePlan { Label = "M", Pages = new List<int> { 3, 4 }, Duplex = true, SecondRotate = true },
                new DuplexStackFilePlan { Label = "N", Pages = new List<int> { 5, 6 }, Duplex = true, SecondRotate = null },
            },
            title: "mixed",
            pageCount: 6,
            seq: 1);
        Assert.Equal(new bool?[] { false, true, null }, addedEntry.FilePlans.Select(p => p.SecondRotate).ToArray());
        Assert.Equal(new[] { true, true, false }, added.BuildPlan().SecondPass.Select(slot => slot.Rotate).ToArray());

        var roundTripped = DuplexStack.FromJson(added.ToJson())!;
        Assert.Equal(new bool?[] { false, true, null }, roundTripped.Entries[0].FilePlans.Select(p => p.SecondRotate).ToArray());
    }

    [Fact]
    public void Legacy_plan_missing_second_rotate_falls_back_to_stack_rotate()
    {
        const string rawTemplate = """
            {
              "batch_id": "legacy",
              "rotate": {0},
              "first": "odd",
              "reverse_second": true,
              "entries": [{
                "seq": 1, "title": "legacy", "page_count": 4, "sheet_count": 2,
                "original_sheet_count": 2, "state": "pass1_done", "rotate": true,
                "file_plans": [
                  {"label": "old1", "pages": [1, 2], "duplex": true},
                  {"label": "old2", "pages": [3, 4], "duplex": true}
                ]
              }]
            }
            """;
        foreach (var rotate in new[] { "true", "false" })
        {
            var stack = DuplexStack.FromJson(rawTemplate.Replace("{0}", rotate))!;
            Assert.All(stack.Entries[0].FilePlans, plan => Assert.Null(plan.SecondRotate));
            Assert.All(stack.BuildPlan().SecondPass, slot => Assert.Equal(rotate == "true", slot.Rotate));
        }

        // Python _plan_rotate 脏类型口径：数字/字符串可转 bool，但 null/missing 仍保持 null。
        var dirty = DuplexStack.FromJson(
            """
            {"rotate": false, "entries":[{"seq":1,"page_count":4,"sheet_count":2,"file_plans":[
              {"label":"d1","pages":[1,2],"second_rotate":"false"},
              {"label":"d2","pages":[3,4],"second_rotate":1},
              {"label":"d3","pages":[5,6],"second_rotate":null}
            ]}]}
            """)!;
        Assert.Equal(new bool?[] { false, true, null }, dirty.Entries[0].FilePlans.Select(p => p.SecondRotate).ToArray());
        var rotations = dirty.BuildPlan().SecondPass.Select(slot => slot.Rotate).ToArray();
        Assert.Equal(new[] { false, true, false }, rotations); // reverse: d3 fallback false, d2 true, d1 false
    }
}
