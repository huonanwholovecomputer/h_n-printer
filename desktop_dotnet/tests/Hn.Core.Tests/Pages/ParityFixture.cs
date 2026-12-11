using System.Text.Json;
using Xunit;

namespace Hn.Core.Tests;

/// <summary>
/// parity 夹具定位：从 <see cref="AppContext.BaseDirectory"/> 向上逐级找
/// <c>other/tests/fixtures/parity/&lt;file&gt;</c>，找不到就 Assert.Fail 并列出搜过的路径。
/// </summary>
internal static class ParityFixture
{
    internal static string Locate(string fileName)
    {
        var searched = new List<string>();
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "other", "tests", "fixtures", "parity", fileName);
            searched.Add(candidate);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        Assert.Fail($"找不到 parity 夹具 {fileName}，已搜索：\n" + string.Join("\n", searched));
        return string.Empty;
    }

    internal static JsonDocument Load(string fileName)
    {
        var path = Locate(fileName);
        return JsonDocument.Parse(File.ReadAllText(path));
    }
}
