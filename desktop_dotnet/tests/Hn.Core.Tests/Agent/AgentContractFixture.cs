using System.Text.Json;
using Xunit;

namespace Hn.Core.Tests.Agent;

/// <summary>
/// agent op 契约夹具定位：从 <see cref="AppContext.BaseDirectory"/> 向上逐级找
/// <c>other/tests/fixtures/agent/agent_ops.json</c>（由
/// <c>other/tools/gen_agent_ops_fixture.py</c> 从 Python 真实 <c>_OPS</c> 生成）。
/// </summary>
internal static class AgentContractFixture
{
    internal static string Locate(string fileName = "agent_ops.json")
    {
        var searched = new List<string>();
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "other", "tests", "fixtures", "agent", fileName);
            searched.Add(candidate);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        Assert.Fail($"找不到 agent 契约夹具 {fileName}，已搜索：\n" + string.Join("\n", searched));
        return string.Empty;
    }

    internal static IReadOnlySet<string> Ops()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Locate()));
        Assert.Equal("agent_ops.v1", document.RootElement.GetProperty("schema").GetString());
        var ops = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in document.RootElement.GetProperty("ops").EnumerateArray())
        {
            ops.Add(item.GetString() ?? string.Empty);
        }

        Assert.NotEmpty(ops);
        return ops;
    }
}
