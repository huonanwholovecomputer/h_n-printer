using System.Text.Json;

namespace Hn.Persistence.Tests;

internal sealed class DuplexRemedyTempDirectory : IDisposable
{
    public DuplexRemedyTempDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "hn-duplex-remedy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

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

internal static class DuplexRemedyTestSupport
{
    public static readonly DateTime FixedNow = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Unspecified);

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
            "DuplexRemedy",
            fileName);

    public static DuplexRemedyFilePlan Plan(string label, int[] pages, bool duplex = true, bool? secondRotate = null)
        => new()
        {
            Label = label,
            Pages = new List<int>(pages),
            Duplex = duplex,
            SecondRotate = secondRotate,
        };

    public static DuplexRemedyRecord RecordWithPlan(
        string id = "",
        string stage = DuplexRemedyLedger.StagePass1Done,
        string pdf = "",
        DateTime? now = null)
    {
        var record = DuplexRemedyLedger.MakeRecord(
            stage: stage,
            reason: "翻纸未确认/被跳过（第 1 趟已打出，第 2 趟未打）",
            printer: "Fake Print",
            paper: "A4",
            sheetCount: 2,
            totalSides: 4,
            filePlans: new[] { Plan("a.pdf", new[] { 1, 2, 3, 4 }) },
            pdf: pdf,
            now: now ?? FixedNow);
        record.Id = id;
        return record;
    }

    public static DuplexRemedyRecord MakeWithoutPlans(string pdf)
    {
        return DuplexRemedyLedger.MakeRecord(
            stage: DuplexRemedyLedger.StagePass1Done,
            reason: "跳过",
            printer: "Fake Print",
            filePlans: Array.Empty<DuplexRemedyFilePlan>(),
            pdf: pdf,
            now: FixedNow);
    }

    public static string WriteFakePdf(string folder, string name = "half.pdf")
    {
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, "%PDF-1.4\n0000".Select(ch => (byte)ch).ToArray());
        return path;
    }

    public static List<int?> NullableInts(JsonElement element)
    {
        var list = new List<int?>();
        foreach (var item in element.EnumerateArray())
        {
            list.Add(item.ValueKind == JsonValueKind.Null ? null : item.GetInt32());
        }

        return list;
    }

    public static List<bool> Bools(JsonElement element)
        => element.EnumerateArray().Select(item => item.GetBoolean()).ToList();
}
