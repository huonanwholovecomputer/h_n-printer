using System.Text.Json;

namespace Hn.Persistence.Tests;

internal sealed class DuplexStackTempDirectory : IDisposable
{
    public DuplexStackTempDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "hn-duplex-stack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(params string[] parts) =>
        System.IO.Path.Combine(new[] { Path }.Concat(parts).ToArray());

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响测试结论。
        }
        catch (UnauthorizedAccessException)
        {
            // 清理失败不影响测试结论。
        }
    }
}

internal static class DuplexStackTestSupport
{
    /// <summary>本地时区固定的 2026-12-18 10:00:00，测时间文本时跨时区也稳定。</summary>
    public static readonly DateTimeOffset FixedNow = new DateTimeOffset(
        2026,
        12,
        18,
        10,
        0,
        0,
        TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Unspecified)));

    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "desktop_dotnet", "Hn.Desktop.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("找不到仓库根：" + AppContext.BaseDirectory);
    }

    public static string FixturePath(string fileName)
        => Path.Combine(
            RepoRoot(),
            "desktop_dotnet",
            "tests",
            "Hn.Persistence.Tests",
            "Fixtures",
            "DuplexStack",
            fileName);

    public static JsonDocument LoadOracle()
    {
        var path = FixturePath("python_oracle.json");
        Assert.True(File.Exists(path), path);
        return JsonDocument.Parse(File.ReadAllText(path));
    }

    public static DuplexStackFilePlan Plan(
        string label,
        int[] pages,
        bool duplex = true,
        int[]? filePages = null,
        bool? secondRotate = null)
    {
        var plan = new DuplexStackFilePlan
        {
            Label = label,
            Pages = new List<int>(pages),
            Duplex = duplex,
            SecondRotate = secondRotate,
        };
        if (filePages is not null)
        {
            plan.FilePages = new List<int>(filePages);
        }

        return plan;
    }

    public static JsonElement ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public static string? DescribeJsonDifference(
        JsonElement expected,
        JsonElement actual,
        string path = "$")
    {
        if (expected.ValueKind == JsonValueKind.Number && actual.ValueKind == JsonValueKind.Number)
        {
            if (expected.TryGetDouble(out var expectedNumber) && actual.TryGetDouble(out var actualNumber))
            {
                return expectedNumber.Equals(actualNumber)
                    ? null
                    : $"{path}: 期望 {expected.GetRawText()}，实际 {actual.GetRawText()}";
            }

            return expected.GetRawText() == actual.GetRawText()
                ? null
                : $"{path}: 期望 {expected.GetRawText()}，实际 {actual.GetRawText()}";
        }

        if (expected.ValueKind != actual.ValueKind)
        {
            return $"{path}: 类型期望 {expected.ValueKind}，实际 {actual.ValueKind}"
                + $"（期望值 {expected.GetRawText()}，实际值 {actual.GetRawText()}）";
        }

        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var expectedNames = expected.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
                var actualNames = actual.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
                if (!expectedNames.SequenceEqual(actualNames, StringComparer.Ordinal))
                {
                    return $"{path}: 键不一致；期望 [{string.Join(", ", expectedNames)}]，实际 [{string.Join(", ", actualNames)}]";
                }

                foreach (var prop in expected.EnumerateObject())
                {
                    var nested = DescribeJsonDifference(
                        prop.Value,
                        actual.GetProperty(prop.Name),
                        path + "." + prop.Name);
                    if (nested is not null)
                    {
                        return nested;
                    }
                }

                return null;
            }
            case JsonValueKind.Array:
            {
                if (expected.GetArrayLength() != actual.GetArrayLength())
                {
                    return $"{path}: 数组长度期望 {expected.GetArrayLength()}，实际 {actual.GetArrayLength()}";
                }

                for (var i = 0; i < expected.GetArrayLength(); i++)
                {
                    var nested = DescribeJsonDifference(
                        expected[i],
                        actual[i],
                        path + "[" + i + "]");
                    if (nested is not null)
                    {
                        return nested;
                    }
                }

                return null;
            }
            case JsonValueKind.String:
                return expected.GetString() == actual.GetString()
                    ? null
                    : $"{path}: 期望 {expected.GetRawText()}，实际 {actual.GetRawText()}";
            default:
                return expected.GetRawText() == actual.GetRawText()
                    ? null
                    : $"{path}: 期望 {expected.GetRawText()}，实际 {actual.GetRawText()}";
        }
    }

    public static void AssertJsonEqual(string expectedJson, string actualJson)
    {
        var diff = DescribeJsonDifference(ParseJson(expectedJson), ParseJson(actualJson));
        Assert.True(diff is null, diff);
    }
}
