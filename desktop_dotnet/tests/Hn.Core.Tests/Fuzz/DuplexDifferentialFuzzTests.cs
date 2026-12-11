using Hn.Core.Duplex;
using Hn.Engine.Client;
using Xunit;

namespace Hn.Core.Tests.Fuzz;

/// <summary>
/// 差分模糊（第二班 B）：C# 纯逻辑 <see cref="ManualDuplexPlanner"/> 与 Python 引擎
/// （<c>plan.duplex</c>，**真实 IPC**）对同一批随机输入的输出必须逐字段一致。
///
/// 为什么不是再写一批固定夹具：夹具只能证明「这些输入一致」；这里用固定种子生成 2000 例，
/// 覆盖夹具没想到的组合（页数 0–80、单/多文件、随机 simplex、随机的 first/reverse/secondRotate）。
/// 出错时把输入**收缩到最小反例**再 fail，避免只丢一个巨大的 dump。
/// </summary>
public sealed class DuplexDifferentialFuzzTests
{
    // 默认 2000 例 / 种子 20261212；可用环境变量放大做一次性扫荡（不进 CI 的默认值）。
    private static readonly int CaseCount = ReadInt("HN_FUZZ_CASES", 2000);
    private static readonly int Seed = ReadInt("HN_FUZZ_SEED", 20261212);

    private static string RepositoryRoot { get; } = FindRepositoryRoot();

    [Fact(Timeout = 900_000)]
    public async Task CsCore_Matches_PythonEngine_For_2000_Random_Cases()
    {
        using var client = new EngineClient(EngineClientOptions.ForPythonEngine(RepositoryRoot));
        var ping = await client.PingAsync();
        Assert.True(ping.ApiVersion >= 2, $"引擎可达性兜底失败：apiVersion={ping.ApiVersion}");

        var cases = FuzzCase.Generate(Seed, CaseCount);
        Assert.Equal(CaseCount, cases.Count);

        for (var i = 0; i < cases.Count; i++)
        {
            var current = cases[i];
            var (core, coreFiles) = FuzzCase.ComputeCore(current);
            var actual = await client.PlanDuplexAsync(current.ToRequest());
            var diffs = FuzzCase.Diff(core, coreFiles, actual);
            if (diffs.Count == 0)
            {
                continue;
            }

            // —— 收缩：能变小就变小，直到「仍不一致的最小输入」 ——
            var minimal = current;
            var minimalDiffs = diffs;
            var improved = true;
            while (improved)
            {
                improved = false;
                foreach (var smaller in minimal.Shrink())
                {
                    var (mc, mf) = FuzzCase.ComputeCore(smaller);
                    var result = await client.PlanDuplexAsync(smaller.ToRequest());
                    var smallerDiffs = FuzzCase.Diff(mc, mf, result);
                    if (smallerDiffs.Count == 0)
                    {
                        continue;
                    }

                    minimal = smaller;
                    minimalDiffs = smallerDiffs;
                    improved = true;
                    break;
                }
            }

            Assert.Fail(BuildFailureMessage(i, minimal, minimalDiffs));
        }
    }

    private static string BuildFailureMessage(int index, FuzzCase minimal, IReadOnlyList<string> diffs)
    {
        var lines = new List<string>
        {
            $"差分模糊第 {index} 例失败；已收缩到最小反例：",
            "  " + minimal.Describe(),
            $"差异 {diffs.Count} 处（最多列 12）：",
        };
        lines.AddRange(diffs.Take(12).Select(d => "  " + d));
        return string.Join(Environment.NewLine, lines);
    }

    private static int ReadInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) && value > 0 ? value : fallback;

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "local_print_tool", "engine_cli.py")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            $"could not find repository root (local_print_tool/engine_cli.py) from {AppContext.BaseDirectory}");
    }
}

/// <summary>一条随机用例：1..3 个文件；<see cref="UseFromPages"/> 时只允许 1 个文件。</summary>
public sealed class FuzzCase
{
    public List<FuzzFile> Files = new();
    public List<int> SimplexPages = new();
    public bool UseFromPages;
    public int Copies = 1;
    public string First = ManualDuplexPlanner.FirstOdd;
    public bool ReverseSecond = true;
    public bool SecondRotate180 = true;

    public PlanDuplexRequest ToRequest()
    {
        if (UseFromPages)
        {
            var only = Files[0];
            return new PlanDuplexRequest
            {
                FromPages = new FromPagesSpec
                {
                    Label = only.Label,
                    Pages = new List<int>(only.Pages),
                    Duplex = only.Duplex,
                    SimplexPages = new List<int>(SimplexPages),
                    SecondRotate = only.SecondRotate,
                },
                Copies = Copies,
                First = First,
                ReverseSecond = ReverseSecond,
                SecondRotate180 = SecondRotate180,
            };
        }

        return new PlanDuplexRequest
        {
            Files = Files.Select(f => new PlanFileSpec
            {
                Label = f.Label,
                Pages = new List<int>(f.Pages),
                Duplex = f.Duplex,
                SecondRotate = f.SecondRotate,
            }).ToList(),
            Copies = Copies,
            First = First,
            ReverseSecond = ReverseSecond,
            SecondRotate180 = SecondRotate180,
        };
    }

    public string Describe()
    {
        var files = string.Join(" ; ", Files.Select(f =>
            $"{f.Label}:pages=[{string.Join(",", f.Pages)}] duplex={f.Duplex} secondRotate={(f.SecondRotate is null ? "null" : f.SecondRotate.ToString())}"));
        return $"{(UseFromPages ? "fromPages" : "files")} [ {files} ] simplex=[{string.Join(",", SimplexPages)}] "
               + $"copies={Copies} first={First} reverse={ReverseSecond} rot180={SecondRotate180}";
    }

    /// <summary>能变小就变小：删文件、删尾页、清 simplex、份数降到 1、secondRotate 回 null。</summary>
    public IEnumerable<FuzzCase> Shrink()
    {
        if (Files.Count > 1)
        {
            yield return Copy(files: Files.Take(Files.Count - 1).ToList(), simplex: new List<int>());
        }

        if (Files[0].Pages.Count > 1)
        {
            var trimmed = Files.ToList();
            trimmed[0] = Files[0].WithPages(Files[0].Pages.Take(Files[0].Pages.Count - 1).ToList());
            yield return Copy(files: trimmed);
        }

        if (SimplexPages.Count > 0)
        {
            yield return Copy(simplex: new List<int>());
        }

        if (Copies > 1)
        {
            yield return Copy(copies: 1);
        }

        if (Files.Any(f => f.SecondRotate is not null))
        {
            yield return Copy(clearSecondRotate: true);
        }
    }

    private FuzzCase Copy(
        List<FuzzFile>? files = null,
        List<int>? simplex = null,
        int? copies = null,
        bool clearSecondRotate = false) =>
        new FuzzCase
        {
            Files = files ?? Files.Select(f => f.Clone()).ToList(),
            SimplexPages = simplex ?? new List<int>(SimplexPages),
            UseFromPages = UseFromPages && (files is null || files.Count == 1),
            Copies = copies ?? Copies,
            First = First,
            ReverseSecond = ReverseSecond,
            SecondRotate180 = SecondRotate180,
        }
        .Let(c =>
        {
            if (clearSecondRotate)
            {
                c.Files = c.Files.Select(f => f.WithSecondRotate(null)).ToList();
            }

            return c;
        });

    // ============================================================
    // 生成
    // ============================================================

    public static List<FuzzCase> Generate(int seed, int count)
    {
        var rng = new Random(seed);
        var cases = new List<FuzzCase>(count);

        // 先放确定性边界用例（纯随机很难自己撞上的形状）。
        cases.Add(Single("empty.pdf", new List<int>(), true));                                  // 0 页
        cases.Add(Single("one.pdf", new List<int> { 1 }, true));                                // 单页双面
        cases.Add(Single("simplex7.pdf", Enumerable.Range(1, 7).ToList(), false));               // 全单面
        cases.Add(new FuzzCase                                                                    // 31 页封面拆单
        {
            Files = new List<FuzzFile> { new() { Label = "cover31.pdf", Pages = Enumerable.Range(1, 31).ToList(), Duplex = true } },
            UseFromPages = true,
            SimplexPages = new List<int> { 1 }.Concat(Enumerable.Range(16, 8)).ToList(),
        });
        cases.Add(new FuzzCase                                                                    // 多文件 × 多份
        {
            Files = new List<FuzzFile>
            {
                new() { Label = "a.pdf", Pages = Enumerable.Range(1, 5).ToList(), Duplex = true },
                new() { Label = "b.pdf", Pages = Enumerable.Range(1, 4).ToList(), Duplex = false },
            },
            Copies = 3,
        });
        cases.Add(Single("odd31.pdf", Enumerable.Range(1, 31).ToList(), true));                  // 段尾落单
        cases.Add(Single("even12.pdf", Enumerable.Range(1, 12).ToList(), true));                 // 偶数尾
        cases.Add(new FuzzCase                                                                    // 多文件 × 单面 first=even
        {
            Files = new List<FuzzFile>
            {
                new() { Label = "x.pdf", Pages = new List<int> { 1, 2, 3 }, Duplex = true, SecondRotate = false },
                new() { Label = "y.pdf", Pages = new List<int> { 4, 5 }, Duplex = true, SecondRotate = true },
            },
            First = ManualDuplexPlanner.FirstEven,
            ReverseSecond = false,
            Copies = 2,
        });

        while (cases.Count < count)
        {
            cases.Add(RandomCase(rng));
        }

        return cases;
    }

    private static FuzzCase Single(string label, List<int> pages, bool duplex) => new()
    {
        Files = new List<FuzzFile> { new() { Label = label, Pages = pages, Duplex = duplex } },
    };

    private static FuzzCase RandomCase(Random rng)
    {
        var fileCount = rng.Next(100) < 70 ? 1 : rng.Next(2, 4);
        var files = new List<FuzzFile>(fileCount);
        for (var i = 0; i < fileCount; i++)
        {
            var pageCount = rng.Next(0, 81);
            files.Add(new FuzzFile
            {
                Label = $"f{i}.pdf",
                Pages = Enumerable.Range(1, pageCount).ToList(),
                Duplex = rng.Next(2) == 0,
                SecondRotate = rng.Next(3) switch { 0 => true, 1 => false, _ => (bool?)null },
            });
        }

        var useFromPages = fileCount == 1 && rng.Next(100) < 40;
        var simplex = new List<int>();
        if (useFromPages && files[0].Pages.Count > 0)
        {
            var take = rng.Next(0, 6);
            for (var i = 0; i < take; i++)
            {
                simplex.Add(files[0].Pages[rng.Next(files[0].Pages.Count)]);
            }

            simplex = simplex.Distinct().OrderBy(p => p).ToList();
        }

        return new FuzzCase
        {
            Files = files,
            UseFromPages = useFromPages,
            SimplexPages = simplex,
            Copies = rng.Next(1, 4),
            First = rng.Next(2) == 0 ? ManualDuplexPlanner.FirstOdd : ManualDuplexPlanner.FirstEven,
            ReverseSecond = rng.Next(2) == 0,
            SecondRotate180 = rng.Next(2) == 0,
        };
    }

    // ============================================================
    // 计算与比对
    // ============================================================

    public static (PrintPlan Plan, List<FilePlan>? FilePlans) ComputeCore(FuzzCase c)
    {
        if (c.UseFromPages)
        {
            var only = c.Files[0];
            var plans = ManualDuplexPlanner.FilePlansForPages(
                only.Label, only.Pages, only.Duplex, c.SimplexPages, only.SecondRotate);
            return (ManualDuplexPlanner.PlanPasses(plans, c.Copies, c.First, c.ReverseSecond, c.SecondRotate180), plans);
        }

        var filePlans = c.Files.Select(f => new FilePlan(f.Label, new List<int>(f.Pages), f.Duplex, f.SecondRotate)).ToList();
        return (ManualDuplexPlanner.PlanPasses(filePlans, c.Copies, c.First, c.ReverseSecond, c.SecondRotate180), null);
    }

    public static List<string> Diff(PrintPlan core, List<FilePlan>? coreFiles, PlanDuplexResult engine)
    {
        var left = CanonCore(core, coreFiles);
        var right = CanonEngine(engine);
        var diffs = new List<string>();
        var max = Math.Max(left.Count, right.Count);
        for (var i = 0; i < max; i++)
        {
            var l = i < left.Count ? left[i] : "<缺失>";
            var r = i < right.Count ? right[i] : "<缺失>";
            if (l != r)
            {
                diffs.Add($"#{i} C#={l}  |  PY={r}");
            }
        }

        return diffs;
    }

    private static List<string> CanonCore(PrintPlan plan, List<FilePlan>? files)
    {
        var lines = new List<string>();
        if (files is not null)
        {
            lines.AddRange(files.Select(f =>
                $"fp|{f.Label}|{string.Join(",", f.Pages)}|{f.Duplex}|{Bool(f.SecondRotate)}"));
        }

        lines.AddRange(plan.Sheets.Select(s => $"sh|{s.Label}|{N(s.SideA)}|{N(s.SideB)}|{B(s.RotateSecond)}"));
        lines.AddRange(plan.FirstPass.Select(s => $"p1|{s.Label}|{N(s.Page)}|{s.SheetIndex}|{B(s.Rotate)}"));
        lines.AddRange(plan.SecondPass.Select(s => $"p2|{s.Label}|{N(s.Page)}|{s.SheetIndex}|{B(s.Rotate)}"));
        lines.Add($"meta|{plan.SheetCount}|{plan.BlankSlotsFirst}|{plan.BlankSlotsSecond}|{plan.Copies}|{plan.First}|{B(plan.ReverseSecond)}");
        return lines;
    }

    private static List<string> CanonEngine(PlanDuplexResult r)
    {
        var lines = new List<string>();
        if (r.FilePlans is not null)
        {
            lines.AddRange(r.FilePlans.Select(f =>
                $"fp|{f.Label}|{string.Join(",", f.Pages)}|{f.Duplex}|{Bool(f.SecondRotate)}"));
        }

        lines.AddRange(r.Sheets.Select(s => $"sh|{s.Label}|{N(s.A)}|{N(s.B)}|{B(s.Rot)}"));
        lines.AddRange(r.FirstPass.Select(s => $"p1|{s.Label}|{N(s.Page)}|{s.Sheet}|{B(s.Rot)}"));
        lines.AddRange(r.SecondPass.Select(s => $"p2|{s.Label}|{N(s.Page)}|{s.Sheet}|{B(s.Rot)}"));
        lines.Add($"meta|{r.SheetCount}|{r.BlankSlotsFirst}|{r.BlankSlotsSecond}|{r.Copies}|{r.First}|{B(r.ReverseSecond)}");
        return lines;
    }

    private static string N(int? value) => value is null ? "null" : value.Value.ToString();

    private static string B(bool value) => value ? "T" : "F";

    private static string Bool(bool? value) => value is null ? "null" : (value.Value ? "T" : "F");
}

/// <summary>随机用例里的一个文件。</summary>
public sealed class FuzzFile
{
    public string Label = "a.pdf";
    public List<int> Pages = new();
    public bool Duplex = true;
    public bool? SecondRotate;

    public FuzzFile Clone() => new() { Label = Label, Pages = new List<int>(Pages), Duplex = Duplex, SecondRotate = SecondRotate };

    public FuzzFile WithPages(List<int> pages) => new() { Label = Label, Pages = pages, Duplex = Duplex, SecondRotate = SecondRotate };

    public FuzzFile WithSecondRotate(bool? value) => new() { Label = Label, Pages = new List<int>(Pages), Duplex = Duplex, SecondRotate = value };
}

internal static class FuzzExtensions
{
    public static T Let<T>(this T value, Func<T, T> transform) => transform(value);
}
