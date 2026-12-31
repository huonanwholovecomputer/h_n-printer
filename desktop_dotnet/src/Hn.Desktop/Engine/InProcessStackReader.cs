using System.IO;
using System.Text.Json;
using Hn.Core.Duplex;
using Hn.Engine.Client;

namespace Hn.Desktop.Engine;

/// <summary>
/// stack.inspect 的进程内只读实现（P1-01b）：读 <c>duplex_stack/&lt;batch&gt;/stack.json</c>，
/// 口径逐项对齐 Python <c>duplex_stack.load_manifest/find_pending_batch</c> 与 engine_cli._stack_entry_json：
/// 只读、零写入、不创建目录；清单容错与「存疑」taint 判定同 Python；损坏/空批次跳过。
/// </summary>
internal static class InProcessStackReader
{
    public const int DefaultCapacity = 90;
    public const int MinCapacity = 10;
    public const int MaxCapacity = 400;
    public const int DefaultWarnAfterSec = 1800;
    public const int MinWarnAfterSec = 60;
    public const int MaxWarnAfterSec = 24 * 3600;

    private const string ManifestName = "stack.json";
    private const string Pass2InflightStage = "pass2_inflight";

    public static StackInspectResult Read(string? storeRoot)
    {
        string root;
        if (storeRoot is null)
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            root = Path.Combine(appData, "HN打印工具", "duplex_stack");
        }
        else
        {
            if (!Path.IsPathFullyQualified(storeRoot))
            {
                throw new FormatException("args.storeRoot: must be an absolute path");
            }

            root = storeRoot;
        }

        root = Path.GetFullPath(root);
        var result = new StackInspectResult
        {
            StoreRoot = root,
            HasBatch = false,
            BatchId = string.Empty,
            Capacity = DefaultCapacity,
            WarnAfterSec = DefaultWarnAfterSec,
            First = "odd",
            Rotate = null,
            Tainted = false,
            TaintReason = string.Empty,
            Pass2Inflight = false,
            EntryCount = 0,
            TotalSheets = 0,
            PresentSheetCount = 0,
            OriginalSheetCount = 0,
            TakenSheetCount = 0,
            Remaining = DefaultCapacity,
            Entries = new List<StackEntryInfo>(),
        };

        string? bestDir = null;
        ParsedStack? bestStack = null;
        var bestMtime = double.NegativeInfinity;
        try
        {
            if (!Directory.Exists(root))
            {
                return result;
            }

            foreach (var dir in Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
            {
                var stack = TryLoadManifest(dir);
                if (stack is null)
                {
                    continue;
                }

                double mtime;
                try
                {
                    mtime = new FileInfo(Path.Combine(dir, ManifestName)).LastWriteTimeUtc.Subtract(DateTime.UnixEpoch).TotalSeconds;
                }
                catch (Exception)
                {
                    mtime = 0.0;
                }

                if (bestStack is null || mtime > bestMtime)
                {
                    bestMtime = mtime;
                    bestDir = dir;
                    bestStack = stack;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return result;
        }

        if (bestStack is null || bestDir is null)
        {
            return result;
        }

        var chosen = bestStack;
        var entries = chosen.Entries;
        var totalSheets = entries.Sum(e => Math.Max(0, e.SheetCount));
        var presentSheets = entries.Sum(e => Math.Max(0, PresentSheetValue(e)));
        var originalSheets = entries.Sum(e => Math.Max(0, OriginalSheetValue(e)));
        var takenSheets = Math.Max(0, originalSheets - presentSheets);
        result.HasBatch = true;
        result.BatchId = string.IsNullOrEmpty(chosen.BatchId) ? Path.GetFileName(bestDir) : chosen.BatchId;
        result.Capacity = ClampCapacity(chosen.Capacity);
        result.WarnAfterSec = ClampWarnAfter(chosen.WarnAfterSec);
        result.First = chosen.First;
        result.Rotate = chosen.Rotate;
        result.Tainted = chosen.Tainted;
        result.TaintReason = chosen.TaintReason;
        result.Pass2Inflight = chosen.Pass2Inflight;
        result.EntryCount = entries.Count;
        result.TotalSheets = totalSheets;
        result.PresentSheetCount = presentSheets;
        result.OriginalSheetCount = originalSheets;
        result.TakenSheetCount = takenSheets;
        result.Remaining = Math.Max(0, result.Capacity - totalSheets);
        result.Entries = entries.Select(e => ToEntryInfo(e, chosen)).ToList();
        return result;
    }

    private static StackEntryInfo ToEntryInfo(ParsedEntry e, ParsedStack stack)
    {
        var info = new StackEntryInfo
        {
            Seq = e.Seq,
            Title = e.Title,
            OrderNumber = e.OrderNumber,
            State = e.State,
            PageCount = e.PageCount,
            SheetCount = e.SheetCount,
            PresentSheets = PresentSheetValue(e),
            OriginalSheets = OriginalSheetValue(e),
            TakenPlans = e.TakenPlans.OrderBy(x => x).Distinct().ToList(),
            Rotate = e.Rotate,
            CreatedAt = e.CreatedAt,
            FilePlans = new List<StackFilePlanInfo>(),
        };

        for (var i = 0; i < e.FilePlans.Count; i++)
        {
            var fp = e.FilePlans[i];
            var second = ComputeSecondPages(fp, e.First, stack.Rotate);
            info.FilePlans.Add(new StackFilePlanInfo
            {
                Label = fp.Label,
                Pages = new List<int>(fp.Pages),
                Duplex = fp.Duplex,
                SecondRotate = fp.SecondRotate,
                Taken = e.TakenPlans.Contains(i),
                SecondBlank = second.Count > 0 && second.All(p => p is null),
                SecondPages = second,
            });
        }

        return info;
    }

    /// <summary>plan_second_pages：单内第 2 趟槽位（None=空白占位），reverse_second 默认 true。</summary>
    private static List<int?> ComputeSecondPages(ParsedPlan fp, string first, bool? stackRotate)
    {
        if (fp.Pages.Count == 0)
        {
            return new List<int?>();
        }

        var plan = ManualDuplexPlanner.PlanPasses(
            new[] { new FilePlan(fp.Label, fp.Pages, fp.Duplex, fp.SecondRotate) },
            copies: 1,
            first: first,
            reverseSecond: true,
            secondRotate180: stackRotate ?? false);
        return plan.PassPages(2).ToList();
    }

    private static int PresentSheetValue(ParsedEntry e)
    {
        if (e.FilePlans.Count > 0)
        {
            var total = 0;
            for (var i = 0; i < e.FilePlans.Count; i++)
            {
                if (e.TakenPlans.Contains(i))
                {
                    continue;
                }

                var fp = e.FilePlans[i];
                total += fp.Duplex ? (fp.Pages.Count + 1) / 2 : fp.Pages.Count;
            }

            return total;
        }

        return e.SheetCount;
    }

    private static int OriginalSheetValue(ParsedEntry e) =>
        e.OriginalSheetCount > 0 ? e.OriginalSheetCount : e.SheetCount;

    private sealed class ParsedStack
    {
        public int Capacity { get; set; } = DefaultCapacity;
        public int WarnAfterSec { get; set; } = DefaultWarnAfterSec;
        public string BatchId { get; set; } = string.Empty;
        public string First { get; set; } = "odd";
        public bool? Rotate { get; set; }
        public bool Tainted { get; set; }
        public string TaintReason { get; set; } = string.Empty;
        public bool Pass2Inflight { get; set; }
        public List<ParsedEntry> Entries { get; } = new();

        public void Taint(string reason)
        {
            Tainted = true;
            if (!string.IsNullOrEmpty(reason) && !(TaintReason ?? string.Empty).Contains(reason, StringComparison.Ordinal))
            {
                TaintReason = string.IsNullOrEmpty(TaintReason) ? reason : TaintReason + "；" + reason;
            }
        }
    }

    private sealed class ParsedEntry
    {
        public int Seq { get; set; }
        public string Title { get; set; } = string.Empty;
        public string OrderNumber { get; set; } = string.Empty;
        public int PageCount { get; set; }
        public int SheetCount { get; set; }
        public int OriginalSheetCount { get; set; }
        public string State { get; set; } = string.Empty;
        public bool Rotate { get; set; } = true;
        public string CreatedAt { get; set; } = string.Empty;
        public string First { get; set; } = "odd";
        public List<ParsedPlan> FilePlans { get; set; } = new();
        public List<int> TakenPlans { get; set; } = new();
        public int RawTakenCount { get; set; }
    }

    private sealed class ParsedPlan
    {
        public string Label { get; set; } = string.Empty;
        public List<int> Pages { get; set; } = new();
        public bool Duplex { get; set; } = true;
        public bool? SecondRotate { get; set; }
    }

    private static ParsedStack? TryLoadManifest(string batchDir)
    {
        var path = Path.Combine(batchDir, ManifestName);
        JsonDocument doc;
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            doc = JsonDocument.Parse(File.ReadAllText(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            try
            {
                var stack = new ParsedStack
                {
                    Capacity = ClampCapacity(GetInt(root, "capacity", DefaultCapacity)),
                    WarnAfterSec = ClampWarnAfter(GetInt(root, "warn_after_sec", DefaultWarnAfterSec)),
                    BatchId = GetString(root, "batch_id"),
                    First = NormalizeFirst(GetString(root, "first")),
                    Rotate = GetNullableBoolOnly(root, "rotate"),
                    Tainted = GetBoolPy(root, "tainted", false),
                    TaintReason = GetString(root, "taint_reason"),
                    Pass2Inflight = IsPass2Inflight(root),
                };

                if (root.TryGetProperty("entries", out var rawEntriesEl) && rawEntriesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var raw in rawEntriesEl.EnumerateArray())
                    {
                        if (raw.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var entry = ParseEntry(raw);
                        stack.Entries.Add(entry);
                    }
                }

                if (stack.Entries.Count == 0)
                {
                    return null;
                }

                // 与 DuplexStack.from_dict 一致：坏 taken 计数 → 标存疑。
                foreach (var entry in stack.Entries)
                {
                    if (entry.RawTakenCount > 0)
                    {
                        stack.Taint($"第 {entry.Seq} 单的「已取走」标记有 {entry.RawTakenCount} 个非法/越界项（已丢弃，请人工核对进纸盒里的纸）");
                    }
                }

                if (stack.Rotate is null)
                {
                    stack.Rotate = stack.Entries[0].Rotate;
                }

                // load_manifest 自洽校验（与 Python 同文案）。
                var rawDicts = rawEntriesEl.ValueKind == JsonValueKind.Array
                    ? rawEntriesEl.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).ToList()
                    : new List<JsonElement>();
                for (var i = 0; i < stack.Entries.Count; i++)
                {
                    var entry = stack.Entries[i];
                    if (i >= rawDicts.Count)
                    {
                        stack.Taint($"第 {entry.Seq} 单的清单条目缺失");
                        break;
                    }

                    var rawEntry = rawDicts[i];
                    var rawPlansValid = rawEntry.TryGetProperty("file_plans", out var rawPlans) && rawPlans.ValueKind == JsonValueKind.Array;
                    var rawPlanCount = rawPlansValid ? rawPlans.GetArrayLength() : 0;
                    if (!rawPlansValid || rawPlanCount != entry.FilePlans.Count)
                    {
                        stack.Taint($"第 {entry.Seq} 单的文件计划有损坏（{entry.FilePlans.Count}/{rawPlanCount}）");
                        continue;
                    }

                    var got = PresentByPlansOnly(entry);
                    if (got != entry.SheetCount)
                    {
                        stack.Taint($"第 {entry.Seq} 单的纸张数与页序不一致（清单 {entry.SheetCount} / 实算 {got}）");
                    }
                }

                return stack;
            }
            catch (Exception exception) when (exception is InvalidOperationException or FormatException or OverflowException)
            {
                return null;
            }
        }
    }

    private static int PresentByPlansOnly(ParsedEntry e)
    {
        var total = 0;
        for (var i = 0; i < e.FilePlans.Count; i++)
        {
            if (e.TakenPlans.Contains(i))
            {
                continue;
            }

            var fp = e.FilePlans[i];
            total += fp.Duplex ? (fp.Pages.Count + 1) / 2 : fp.Pages.Count;
        }

        return total;
    }

    private static ParsedEntry ParseEntry(JsonElement raw)
    {
        var entry = new ParsedEntry();
        var plans = new List<ParsedPlan>();
        if (raw.TryGetProperty("file_plans", out var rawPlans) && rawPlans.ValueKind == JsonValueKind.Array)
        {
            foreach (var fpEl in rawPlans.EnumerateArray())
            {
                if (fpEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!TryPages(fpEl, "pages", out var pages) || pages.Count == 0)
                {
                    continue;
                }

                plans.Add(new ParsedPlan
                {
                    Label = GetString(fpEl, "label"),
                    Pages = pages,
                    Duplex = GetBoolPy(fpEl, "duplex", true),
                    SecondRotate = GetPlanSecondRotate(fpEl),
                });
            }
        }

        entry.FilePlans = plans;
        entry.Seq = GetInt(raw, "seq", 0);
        entry.Title = GetString(raw, "title");
        entry.OrderNumber = GetString(raw, "order_number");
        entry.PageCount = GetInt(raw, "page_count", 0);
        entry.SheetCount = GetInt(raw, "sheet_count", 0);
        var original = Math.Max(0, GetInt(raw, "original_sheet_count", 0));
        entry.OriginalSheetCount = original == 0 ? entry.SheetCount : original;
        entry.State = GetString(raw, "state");
        if (string.IsNullOrEmpty(entry.State))
        {
            entry.State = "pass1_printing";
        }

        entry.Rotate = GetBoolOr(raw, "rotate", true);
        entry.CreatedAt = GetString(raw, "created_at");
        entry.First = NormalizeFirst(GetString(raw, "first"));
        var (kept, dropped) = NormalizeTaken(raw, plans.Count);
        entry.TakenPlans = kept;
        entry.RawTakenCount = dropped;
        return entry;
    }

    private static (List<int> Kept, int Dropped) NormalizeTaken(JsonElement raw, int planCount)
    {
        if (!raw.TryGetProperty("taken_plans", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return (new List<int>(), 0);
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            return (new List<int>(), 1);
        }

        var kept = new HashSet<int>();
        var dropped = 0;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var index) || index < 0 || index >= planCount)
            {
                dropped++;
                continue;
            }

            kept.Add(index);
        }

        return (kept.OrderBy(x => x).ToList(), dropped);
    }

    private static bool TryPages(JsonElement obj, string name, out List<int> pages)
    {
        pages = new List<int>();
        if (!obj.TryGetProperty(name, out var el))
        {
            return true;
        }

        if (el.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var p in el.EnumerateArray())
        {
            if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v))
            {
                pages.Add(v);
            }
            else if (p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var d))
            {
                pages.Add((int)d);
            }
            else if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), out var s))
            {
                pages.Add(s);
            }
            else
            {
                // Python 整条 plan 被跳过（ValueError/TypeError）
                pages.Clear();
                return false;
            }
        }

        return true;
    }

    private static bool IsPass2Inflight(JsonElement root)
    {
        return root.TryGetProperty("pass2_inflight", out var inflight)
               && inflight.ValueKind == JsonValueKind.Object
               && inflight.TryGetProperty("stage", out var stage)
               && stage.ValueKind == JsonValueKind.String
               && stage.GetString() == Pass2InflightStage;
    }

    private static string NormalizeFirst(string value) => value is "even" ? "even" : "odd";

    private static int ClampCapacity(int value) => Math.Max(MinCapacity, Math.Min(MaxCapacity, value));
    private static int ClampWarnAfter(int value) => Math.Max(MinWarnAfterSec, Math.Min(MaxWarnAfterSec, value));

    internal static int GetInt(JsonElement obj, string name, int fallback)
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            return fallback;
        }

        switch (el.ValueKind)
        {
            case JsonValueKind.Number:
                if (el.TryGetInt32(out var i)) return i;
                if (el.TryGetDouble(out var d) && !double.IsNaN(d) && !double.IsInfinity(d)) return (int)d;
                return fallback;
            case JsonValueKind.String:
                return int.TryParse(el.GetString(), out var parsed) ? parsed : fallback;
            case JsonValueKind.True:
                return 1;
            case JsonValueKind.False:
                return 0;
            default:
                return fallback;
        }
    }

    internal static string GetString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            return string.Empty;
        }

        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString() ?? string.Empty,
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            JsonValueKind.True => "True",
            JsonValueKind.False => "False",
            _ => el.GetRawText(),
        };
    }

    private static bool GetBoolPy(JsonElement obj, string name, bool defaultValueIfMissing)
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            return defaultValueIfMissing;
        }

        return PyTruthy(el);
    }

    private static bool GetBoolOr(JsonElement obj, string name, bool fallback)
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            return fallback;
        }

        if (el.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return el.GetBoolean();
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d) && (d == 0 || d == 1))
        {
            return d == 1;
        }

        return fallback;
    }

    private static bool? GetNullableBoolOnly(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return el.GetBoolean();
        }

        return null;
    }

    /// <summary>
    /// 文件计划逐份 second_rotate：缺键/null => null（继承整叠 rotate）；
    /// bool/数值/字符串按 Python _plan_rotate 同口径转 bool，未知类型按 False。
    /// </summary>
    private static bool? GetPlanSecondRotate(JsonElement obj)
    {
        if (!obj.TryGetProperty("second_rotate", out var el)
            || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => el.TryGetDouble(out var d) && d != 0,
            JsonValueKind.String => (el.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                is "1" or "true" or "yes" or "on",
            _ => false,
        };
    }

    private static bool PyTruthy(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.False or JsonValueKind.Undefined => false,
        JsonValueKind.True => true,
        JsonValueKind.Number => !(el.TryGetDouble(out var d) && d == 0),
        JsonValueKind.String => !string.IsNullOrEmpty(el.GetString()),
        JsonValueKind.Array => el.GetArrayLength() > 0,
        JsonValueKind.Object => el.EnumerateObject().Any(),
        _ => false,
    };
}
