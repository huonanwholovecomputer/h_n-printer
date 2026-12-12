using System.Text.Json;
using Hn.Engine.Client;

namespace Hn.Core.Tests.Engine;

/// <summary>
/// <c>queue.inspect</c> 的契约映射：队列批次/文件/resume/空批次过滤后的形状必须与引擎输出对上。
/// JSON 样本按 <c>desktop_dotnet/contract/engine-api.v1.md</c> §4.7 手写；引擎侧真值由
/// <c>other/tests/verify_engine_cli.py</c> 的 queue.inspect 段钉死。
/// </summary>
public sealed class QueueModelsTests
{
    private const string Sample = """
    {
      "configPath": "C:\\tmp\\print_config.json",
      "exists": true,
      "readable": true,
      "error": null,
      "hasQueue": true,
      "stackMode": true,
      "count": 2,
      "truncated": false,
      "items": [
        {
          "id": 1, "tab": "tab-a", "created": 99.0, "resume": true,
          "jobCount": 2, "pageCount": 7,
          "jobs": [
            { "label": "a.pdf", "pageCount": 5, "pageRange": "", "copies": 1, "duplex": "on" },
            { "label": "b.pdf", "pageCount": 2, "pageRange": "1-2", "copies": 3, "duplex": "off" }
          ]
        },
        {
          "id": 2, "tab": "tab-b", "created": 100.5, "resume": false,
          "jobCount": 1, "pageCount": 3,
          "jobs": [
            { "label": "c.docx", "pageCount": 3, "pageRange": "", "copies": 2, "duplex": "on" }
          ]
        }
      ]
    }
    """;

    [Fact]
    public void Deserialize_matches_contract_shape()
    {
        var result = JsonSerializer.Deserialize<QueueInspectResult>(Sample);
        Assert.NotNull(result);
        Assert.True(result!.Exists);
        Assert.True(result.Readable);
        Assert.Null(result.Error);
        Assert.True(result.HasQueue);
        Assert.True(result.StackMode);
        Assert.Equal(2, result.Count);
        Assert.False(result.Truncated);

        Assert.Equal(2, result.Items.Count);
        var first = result.Items[0];
        Assert.Equal(1, first.Id);
        Assert.Equal("tab-a", first.Tab);
        Assert.True(first.Resume);
        Assert.Equal(2, first.JobCount);
        Assert.Equal(7, first.PageCount);
        Assert.Equal(2, first.Jobs.Count);
        Assert.Equal("b.pdf", first.Jobs[1].Label);
        Assert.Equal(3, first.Jobs[1].Copies);
        Assert.Equal("off", first.Jobs[1].Duplex);

        Assert.False(result.Items[1].Resume);
        Assert.Equal("c.docx", result.Items[1].Jobs[0].Label);
    }
}
