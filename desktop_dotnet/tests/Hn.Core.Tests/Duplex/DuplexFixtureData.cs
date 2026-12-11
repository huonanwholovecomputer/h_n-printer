using System.Text.Json;
using Hn.Core.Duplex;

namespace Hn.Core.Tests.Duplex;

/// <summary>夹具里的一个 FilePlan（input.files[] / expected.filePlans[]）。</summary>
internal sealed record FixtureFilePlan(
    string Label,
    IReadOnlyList<int> Pages,
    bool Duplex,
    bool? SecondRotate);

/// <summary>夹具里 fromPages 形态的输入。</summary>
internal sealed record FromPagesInput(
    string Label,
    IReadOnlyList<int> Pages,
    bool Duplex,
    IReadOnlyList<int> SimplexPages,
    bool? SecondRotate);

internal sealed record ExpectedSheet(string Label, int? A, int? B, bool Rot);

internal sealed record ExpectedSlot(string Label, int? Page, int Sheet, bool Rot);

internal sealed record ExpectedPlan(
    IReadOnlyList<ExpectedSheet> Sheets,
    IReadOnlyList<ExpectedSlot> FirstPass,
    IReadOnlyList<ExpectedSlot> SecondPass,
    int SheetCount,
    int BlankSlotsFirst,
    int BlankSlotsSecond,
    bool HasNotes,
    IReadOnlyList<FixtureFilePlan> FilePlans);

internal sealed record DuplexPlanCase(
    string Id,
    IReadOnlyList<FixtureFilePlan>? Files,
    FromPagesInput? FromPages,
    int Copies,
    string First,
    bool ReverseSecond,
    bool SecondRotate180,
    ExpectedPlan Expected);

internal sealed record SheetCountCase(
    string Id,
    IReadOnlyList<int> Pages,
    IReadOnlyList<int> SimplexPages,
    int SheetCount,
    int DuplexSheets,
    int SingleSheets);

/// <summary>
/// parity 夹具的唯一入口。夹具在仓库里（other/tests/fixtures/parity/），不在测试输出目录；
/// 从 <see cref="AppContext.BaseDirectory"/> 逐级向上找，找不到就断言失败并列出搜过的路径。
/// </summary>
internal static class DuplexFixtureData
{
    private const string FixtureRelativeDirectory = "other/tests/fixtures/parity";
    private const string PlansFileName = "duplex_plans.json";
    private const string SheetCountsFileName = "sheet_counts.json";

    private static readonly Lazy<IReadOnlyList<DuplexPlanCase>> PlanCases = new(LoadPlanCases);
    private static readonly Lazy<IReadOnlyList<SheetCountCase>> SheetCountCases = new(LoadSheetCountCases);

    public static int PlanCaseCount => PlanCases.Value.Count;

    public static int SheetCountCaseCount => SheetCountCases.Value.Count;

    public static IEnumerable<object[]> FilesCaseIds =>
        PlanCases.Value.Where(c => c.Files is not null).Select(c => new object[] { c.Id });

    public static IEnumerable<object[]> FromPagesCaseIds =>
        PlanCases.Value.Where(c => c.FromPages is not null).Select(c => new object[] { c.Id });

    public static IEnumerable<object[]> SheetCountCaseIds =>
        SheetCountCases.Value.Select(c => new object[] { c.Id });

    public static DuplexPlanCase GetPlanCase(string id) =>
        PlanCases.Value.FirstOrDefault(c => c.Id == id)
        ?? throw new ArgumentException($"夹具里没有 case id={id}", nameof(id));

    public static SheetCountCase GetSheetCountCase(string id) =>
        SheetCountCases.Value.FirstOrDefault(c => c.Id == id)
        ?? throw new ArgumentException($"夹具里没有 case id={id}", nameof(id));

    /// <summary>向上逐级查找夹具文件；返回绝对路径。</summary>
    private static string Locate(string fileName)
    {
        var searched = new List<string>();
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, FixtureRelativeDirectory, fileName);
            searched.Add(candidate);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        Assert.Fail($"找不到 parity 夹具 {fileName}；已搜索：\n{string.Join("\n", searched)}");
        throw new InvalidOperationException("unreachable");
    }

    private static IReadOnlyList<DuplexPlanCase> LoadPlanCases()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Locate(PlansFileName)));
        var cases = new List<DuplexPlanCase>();
        foreach (var element in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            cases.Add(ParsePlanCase(element));
        }

        return cases;
    }

    private static DuplexPlanCase ParsePlanCase(JsonElement element)
    {
        var id = element.GetProperty("id").GetString()!;
        var input = element.GetProperty("input");
        var expected = ParseExpected(element.GetProperty("expected"));

        if (input.TryGetProperty("files", out var filesElement))
        {
            return new DuplexPlanCase(
                id,
                ParseFilePlans(filesElement),
                null,
                GetIntOrDefault(input, "copies", 1),
                GetStringOrDefault(input, "first", ManualDuplexPlanner.FirstOdd),
                GetBoolOrDefault(input, "reverseSecond", true),
                GetBoolOrDefault(input, "secondRotate180", true),
                expected);
        }

        if (input.TryGetProperty("fromPages", out var fromPagesElement))
        {
            var fromPages = new FromPagesInput(
                fromPagesElement.TryGetProperty("label", out var label) ? label.GetString()! : string.Empty,
                ParseInts(fromPagesElement.GetProperty("pages")),
                GetBoolOrDefault(fromPagesElement, "duplex", true),
                fromPagesElement.TryGetProperty("simplexPages", out var simplex)
                    ? ParseInts(simplex)
                    : Array.Empty<int>(),
                GetNullableBool(fromPagesElement, "secondRotate"));
            return new DuplexPlanCase(
                id,
                null,
                fromPages,
                1,
                ManualDuplexPlanner.FirstOdd,
                true,
                true,
                expected);
        }

        throw new InvalidOperationException($"case {id} 的 input 既没有 files 也没有 fromPages");
    }

    private static ExpectedPlan ParseExpected(JsonElement element)
    {
        var sheets = element.GetProperty("sheets").EnumerateArray()
            .Select(s => new ExpectedSheet(
                s.GetProperty("label").GetString()!,
                GetNullableInt(s, "a"),
                GetNullableInt(s, "b"),
                s.GetProperty("rot").GetBoolean()))
            .ToList();
        var firstPass = ParseSlots(element.GetProperty("firstPass"));
        var secondPass = ParseSlots(element.GetProperty("secondPass"));
        var hasNotes = element.TryGetProperty("notes", out var notes) && notes.GetArrayLength() > 0;
        var filePlans = element.TryGetProperty("filePlans", out var plansElement)
            ? ParseFilePlans(plansElement)
            : new List<FixtureFilePlan>();

        return new ExpectedPlan(
            sheets,
            firstPass,
            secondPass,
            element.GetProperty("sheetCount").GetInt32(),
            element.GetProperty("blankSlotsFirst").GetInt32(),
            element.GetProperty("blankSlotsSecond").GetInt32(),
            hasNotes,
            filePlans);
    }

    private static IReadOnlyList<ExpectedSlot> ParseSlots(JsonElement element) =>
        element.EnumerateArray()
            .Select(s => new ExpectedSlot(
                s.GetProperty("label").GetString()!,
                GetNullableInt(s, "page"),
                s.GetProperty("sheet").GetInt32(),
                s.GetProperty("rot").GetBoolean()))
            .ToList();

    private static List<FixtureFilePlan> ParseFilePlans(JsonElement element) =>
        element.EnumerateArray()
            .Select(f => new FixtureFilePlan(
                f.GetProperty("label").GetString()!,
                ParseInts(f.GetProperty("pages")),
                GetBoolOrDefault(f, "duplex", true),
                GetNullableBool(f, "secondRotate")))
            .ToList();

    private static IReadOnlyList<SheetCountCase> LoadSheetCountCases()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Locate(SheetCountsFileName)));
        var cases = new List<SheetCountCase>();
        foreach (var element in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            var input = element.GetProperty("input");
            var expected = element.GetProperty("expected");
            cases.Add(new SheetCountCase(
                element.GetProperty("id").GetString()!,
                ParseInts(input.GetProperty("pages")),
                input.TryGetProperty("simplexPages", out var simplex) ? ParseInts(simplex) : Array.Empty<int>(),
                expected.GetProperty("sheetCount").GetInt32(),
                expected.GetProperty("duplexSheets").GetInt32(),
                expected.GetProperty("singleSheets").GetInt32()));
        }

        return cases;
    }

    private static IReadOnlyList<int> ParseInts(JsonElement element) =>
        element.EnumerateArray().Select(v => v.GetInt32()).ToList();

    private static int? GetNullableInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetInt32()
            : null;

    private static bool? GetNullableBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetBoolean()
            : null;

    private static int GetIntOrDefault(JsonElement element, string name, int fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetInt32()
            : fallback;

    private static bool GetBoolOrDefault(JsonElement element, string name, bool fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetBoolean()
            : fallback;

    private static string GetStringOrDefault(JsonElement element, string name, string fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetString()!
            : fallback;
}
