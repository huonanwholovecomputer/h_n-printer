using System.Text.Json;
using Hn.Engine.Client;

namespace Hn.Core.Tests.Engine;

/// <summary>
/// <c>stack.inspect</c> 的契约映射：字段名/可空 secondPages/取走标记必须与引擎输出一一对上。
/// JSON 样本按 <c>desktop_dotnet/contract/engine-api.v1.md</c> §4.6 的形状手写（引擎侧真值
/// 由 <c>other/tests/verify_engine_cli.py</c> 的 stack.inspect 段对照真实 duplex_stack 钉死）。
/// </summary>
public sealed class StackModelsTests
{
    private const string Sample = """
    {
      "storeRoot": "C:\\tmp\\stack",
      "hasBatch": true,
      "batchId": "batch_test",
      "capacity": 40,
      "warnAfterSec": 600,
      "first": "odd",
      "rotate": true,
      "tainted": false,
      "taintReason": "",
      "pass2Inflight": false,
      "entryCount": 2,
      "totalSheets": 2,
      "presentSheetCount": 2,
      "originalSheetCount": 5,
      "takenSheetCount": 3,
      "remaining": 38,
      "entries": [
        {
          "seq": 1, "title": "单1", "orderNumber": "HN20261212-0001", "state": "pass1_done",
          "pageCount": 4, "sheetCount": 2, "presentSheets": 2, "originalSheets": 2,
          "takenPlans": [], "rotate": true, "createdAt": "2026-12-12 13:00:00",
          "filePlans": [
            { "label": "a.pdf", "pages": [1, 2, 3, 4], "duplex": true, "secondRotate": true,
              "taken": false, "secondBlank": false, "secondPages": [2, 4] }
          ]
        },
        {
          "seq": 2, "title": "单2", "orderNumber": "", "state": "pass1_done",
          "pageCount": 3, "sheetCount": 0, "presentSheets": 0, "originalSheets": 3,
          "takenPlans": [0], "rotate": true, "createdAt": "2026-12-12 13:01:00",
          "filePlans": [
            { "label": "b.pdf", "pages": [1, 2, 3], "duplex": false, "secondRotate": null,
              "taken": true, "secondBlank": true, "secondPages": [null, null, null] }
          ]
        }
      ]
    }
    """;

    [Fact]
    public void Deserialize_matches_contract_shape()
    {
        var result = JsonSerializer.Deserialize<StackInspectResult>(Sample);
        Assert.NotNull(result);
        Assert.True(result!.HasBatch);
        Assert.Equal("batch_test", result.BatchId);
        Assert.Equal(40, result.Capacity);
        Assert.Equal(2, result.EntryCount);
        Assert.Equal(5, result.OriginalSheetCount);
        Assert.Equal(3, result.TakenSheetCount);
        Assert.True(result.Rotate);

        Assert.Equal(2, result.Entries.Count);
        var first = result.Entries[0];
        Assert.Equal("HN20261212-0001", first.OrderNumber);
        Assert.Equal(new[] { 1, 2, 3, 4 }, first.FilePlans[0].Pages);
        Assert.Equal(new int?[] { 2, 4 }, first.FilePlans[0].SecondPages);

        var second = result.Entries[1];
        Assert.Equal(new[] { 0 }, second.TakenPlans);
        Assert.True(second.FilePlans[0].Taken);
        Assert.True(second.FilePlans[0].SecondBlank);
        Assert.Null(second.FilePlans[0].SecondRotate);
        Assert.Equal(new int?[] { null, null, null }, second.FilePlans[0].SecondPages);
    }
}
