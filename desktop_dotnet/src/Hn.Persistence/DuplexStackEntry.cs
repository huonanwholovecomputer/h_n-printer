using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Core.Duplex;

namespace Hn.Persistence;

public sealed partial class DuplexStackEntry
{
    /// <summary>剔除已取走的计划后仍在纸叠里的文件计划（克隆，保留 label/pages/duplex 与未知字段）。</summary>
    public List<DuplexStackFilePlan> ActivePlans()
    {
        var taken = new HashSet<int>((TakenPlans ?? new List<int>()).Where(x => x >= 0));
        var result = new List<DuplexStackFilePlan>();
        var plans = FilePlans ?? new List<DuplexStackFilePlan>();
        for (var i = 0; i < plans.Count; i++)
        {
            var fp = plans[i];
            if (fp is null || taken.Contains(i))
            {
                continue;
            }

            result.Add(fp.Clone());
        }

        return result;
    }

    /// <summary>当前在叠张数（按 active_plans 实算，与 ManualDuplexPlanner 同源）。</summary>
    public int PlanSheetCount()
    {
        var plans = ActivePlans();
        if (plans.Count == 0)
        {
            return 0;
        }

        return Math.Max(0, DuplexStackPlans.SheetCountOfPlans(plans));
    }

    /// <summary>原始张数（第 1 趟实际打出多少张）：写坏/缺省时回落 sheet_count。</summary>
    public int OriginalSheetValue() => OriginalSheetCount > 0 ? OriginalSheetCount : SheetCount;

    /// <summary>当前在叠张数：优先按计划实算；没有计划（异常清单）时回落 sheet_count。</summary>
    public int PresentSheetValue() =>
        (FilePlans ?? new List<DuplexStackFilePlan>()).Count > 0 ? PlanSheetCount() : SheetCount;

    public int TakenCount() =>
        new HashSet<int>((TakenPlans ?? new List<int>()).Where(x => x >= 0)).Count;

    public bool IsPlanTaken(int index) =>
        (TakenPlans ?? new List<int>()).Any(x => x >= 0 && x == index);

    /// <summary>按下标取文件计划；越界/非法返回 null（对应 Python <c>_plan</c>）。</summary>
    public DuplexStackFilePlan? PlanAt(int index)
    {
        var plans = FilePlans ?? new List<DuplexStackFilePlan>();
        if (index < 0 || index >= plans.Count)
        {
            return null;
        }

        return plans[index];
    }

    /// <summary>该文件计划第 2 趟的槽位序列（单内页码 / null=空白占位）。越界返回空。</summary>
    public List<int?> PlanSecondPages(int index)
    {
        var fp = PlanAt(index);
        if (fp is null)
        {
            return new List<int?>();
        }

        return DuplexStackPlans.ComputeSecondPages(fp, First, Rotate);
    }

    /// <summary>该文件计划第 2 趟是否全为空白占位（按本单当初打印时的 first 约定算）。</summary>
    public bool PlanBlankSecond(int index)
    {
        var pages = PlanSecondPages(index);
        return pages.Count > 0 && pages.All(p => p is null);
    }

    /// <summary>该文件计划第 2 趟内容的人话摘要（常驻窗/日志用，文案与 Python 逐字一致）。</summary>
    public string PlanSecondText(int index)
    {
        var fp = PlanAt(index);
        if (fp is null)
        {
            return "—";
        }

        var pages = PlanSecondPages(index);
        if (pages.Count == 0)
        {
            return "无";
        }

        var shown = pages.Where(p => p.HasValue)
            .Select(p => p!.Value.ToString(CultureInfo.InvariantCulture))
            .ToList();
        var blanks = pages.Count(p => !p.HasValue);
        if (shown.Count == 0)
        {
            return "空白（无背面内容）";
        }

        var tail = blanks > 0 ? $"（含 {blanks} 个空白占位）" : string.Empty;
        return "第 " + string.Join("、", shown) + " 页" + tail;
    }

    /// <summary>
    /// 切换某个文件计划的"已取走"状态 → (ok, 中文拒绝原因)。
    /// 只允许取走第 2 趟完全没有内容的计划；成功后先定格原始张数、再收缩 sheet_count。
    /// </summary>
    public DuplexStackOperationResult ToggleTaken(int index, bool taken)
    {
        var fp = PlanAt(index);
        if (fp is null)
        {
            return DuplexStackOperationResult.Fail($"没有第 {index} 个文件计划，无法标记取走");
        }

        if (taken && !PlanBlankSecond(index))
        {
            var label = string.IsNullOrEmpty(fp.Label) ? "这一份" : fp.Label;
            var why = $"这一份第 2 趟还要打印（{PlanSecondText(index)}）"
                + "—— 取走它会让整叠第 2 趟错位串页。";
            return DuplexStackOperationResult.Fail(
                $"「{label}」不能这样取走：{why} 只能整叠放弃，或把这些纸放回进纸盒。");
        }

        // 顺序很关键：先定格"原始张数"，再重算"在叠张数"。
        // original_sheet_value() 的兜底是 sheet_count —— 先收缩会静默失真。
        if (OriginalSheetCount <= 0)
        {
            OriginalSheetCount = SheetCount;
        }

        var cur = new HashSet<int>((TakenPlans ?? new List<int>()).Where(x => x >= 0));
        if (taken)
        {
            cur.Add(index);
        }
        else
        {
            cur.Remove(index);
        }

        TakenPlans = cur.OrderBy(x => x).ToList();
        SheetCount = PlanSheetCount();
        return DuplexStackOperationResult.Success;
    }

    /// <summary>本单第 2 趟的槽位计划（只含在叠计划，页码为单内页码，reverse_second 默认 true）。</summary>
    public PrintPlan SecondPlan()
    {
        var files = ActivePlans().Select(ToCorePlan).ToList();
        if (files.Count == 0)
        {
            return ManualDuplexPlanner.PlanPasses(
                Array.Empty<FilePlan>(),
                first: DuplexStack.NormalizeFirst(First),
                secondRotate180: true);
        }

        return ManualDuplexPlanner.PlanPasses(
            files,
            copies: 1,
            first: DuplexStack.NormalizeFirst(First),
            reverseSecond: true,
            secondRotate180: Rotate);
    }

    /// <summary>常驻窗用：一行一个文件计划（谁、哪几页、占几张纸、第 2 趟打什么、是否已取走）。</summary>
    public List<DuplexStackUiLine> UiLines()
    {
        var rows = new List<DuplexStackUiLine>();
        var plans = FilePlans ?? new List<DuplexStackFilePlan>();
        for (var i = 0; i < plans.Count; i++)
        {
            var fp = plans[i];
            if (fp is null)
            {
                continue;
            }

            var pages = fp.Pages ?? new List<int>();
            if (pages.Count == 0)
            {
                continue;
            }

            var label = string.IsNullOrEmpty(fp.Label) ? $"文件{i + 1}" : fp.Label;
            var one = new DuplexStackFilePlan
            {
                Label = label,
                Pages = pages.ToList(),
                Duplex = fp.Duplex,
            };
            rows.Add(new DuplexStackUiLine(
                Index: i,
                Label: label,
                Pages: pages.ToList(),
                FilePages: DuplexStackPlans.PlanOwnPages(fp),
                Duplex: fp.Duplex,
                Sheets: DuplexStackPlans.SheetCountOfPlans(new[] { one }),
                Second: PlanSecondText(i),
                BlankSecond: PlanBlankSecond(i),
                Taken: IsPlanTaken(i)));
        }

        return rows;
    }

    public string SheetsText() => $"第 {Seq} 单 · {SheetCount} 张";

    public string PresentSheetsText()
    {
        var original = OriginalSheetValue();
        var current = PresentSheetValue();
        if (current == original)
        {
            return $"第 {Seq} 单 · {current} 张";
        }

        return $"第 {Seq} 单 · {current} 张（原始 {original} 张，已取走 {original - current} 张）";
    }

    public JsonObject ToDict()
    {
        var obj = new JsonObject
        {
            ["seq"] = Seq,
            ["title"] = Title ?? string.Empty,
            ["tab_key"] = TabKey ?? string.Empty,
            ["order_id"] = OrderId,
            ["order_number"] = OrderNumber ?? string.Empty,
            ["page_count"] = PageCount,
            ["sheet_count"] = SheetCount,
            ["original_sheet_count"] = OriginalSheetValue(),
            ["state"] = State ?? DuplexStack.StatePrinting,
            ["rotate"] = Rotate,
            ["created_at"] = CreatedAt ?? string.Empty,
            ["pdf"] = Pdf ?? string.Empty,
            ["paper"] = Paper ?? string.Empty,
            ["file_plans"] = BuildFilePlansJson(),
            ["pass1_pages"] = DuplexStackJson.ToNullableIntArray(Pass1Pages),
            ["pass2_pages"] = DuplexStackJson.ToNullableIntArray(Pass2Pages),
            ["tasks"] = BuildTasksJson(),
            ["job_keys"] = BuildJobKeysJson(),
            ["note"] = Note ?? string.Empty,
            ["first"] = DuplexStack.NormalizeFirst(First),
            ["taken_plans"] = DuplexStackJson.ToIntArray(
                (TakenPlans ?? new List<int>()).Where(x => x >= 0)),
        };
        DuplexStackJson.CopyExtensions(obj, ExtensionData);
        return obj;
    }

    public string ToJson(bool indented = true) =>
        ToDict().ToJsonString(indented ? DuplexStackJson.IndentedOptions : DuplexStackJson.CompactOptions);

    public DuplexStackEntry Clone()
    {
        var copy = new DuplexStackEntry
        {
            Seq = Seq,
            Title = Title,
            TabKey = TabKey,
            OrderId = OrderId,
            OrderNumber = OrderNumber,
            PageCount = PageCount,
            SheetCount = SheetCount,
            OriginalSheetCount = OriginalSheetCount,
            State = State,
            Rotate = Rotate,
            CreatedAt = CreatedAt,
            Pdf = Pdf,
            Paper = Paper,
            FilePlans = (FilePlans ?? new List<DuplexStackFilePlan>())
                .Select(p => p?.Clone()!).ToList(),
            Pass1Pages = (Pass1Pages ?? new List<int?>()).ToList(),
            Pass2Pages = (Pass2Pages ?? new List<int?>()).ToList(),
            Tasks = CloneTasks(),
            JobKeys = CloneJobKeys(),
            Note = Note,
            TakenPlans = (TakenPlans ?? new List<int>()).ToList(),
            First = First,
            RawTakenCount = RawTakenCount,
        };
        foreach (var pair in ExtensionData ?? new Dictionary<string, JsonElement>())
        {
            copy.ExtensionData[pair.Key] = pair.Value;
        }

        return copy;
    }

    private FilePlan ToCorePlan(DuplexStackFilePlan plan) => new(
        plan.Label ?? string.Empty,
        (plan.Pages ?? new List<int>()).ToList(),
        plan.Duplex,
        plan.SecondRotate,
        DuplexStackJson.ReadColorMode(plan.ExtensionData));

    private JsonArray BuildFilePlansJson()
    {
        var array = new JsonArray();
        foreach (var fp in FilePlans ?? new List<DuplexStackFilePlan>())
        {
            if (fp is not null)
            {
                array.Add(fp.ToDict());
            }
        }

        return array;
    }

    private JsonArray BuildTasksJson()
    {
        var array = new JsonArray();
        foreach (var task in Tasks ?? new List<Dictionary<string, JsonElement>>())
        {
            if (task is null)
            {
                continue;
            }

            var obj = new JsonObject();
            foreach (var pair in task)
            {
                obj[pair.Key] = DuplexStackJson.ToNode(pair.Value);
            }

            array.Add(obj);
        }

        return array;
    }

    private JsonArray BuildJobKeysJson()
    {
        var array = new JsonArray();
        foreach (var row in JobKeys ?? new List<List<JsonElement>>())
        {
            if (row is null)
            {
                continue;
            }

            var cell = new JsonArray();
            foreach (var value in row)
            {
                cell.Add(DuplexStackJson.ToNode(value));
            }

            array.Add(cell);
        }

        return array;
    }

    private List<Dictionary<string, JsonElement>> CloneTasks() =>
        (Tasks ?? new List<Dictionary<string, JsonElement>>())
        .Where(t => t is not null)
        .Select(t => new Dictionary<string, JsonElement>(t, StringComparer.Ordinal))
        .ToList();

    private List<List<JsonElement>> CloneJobKeys() =>
        (JobKeys ?? new List<List<JsonElement>>())
        .Where(k => k is not null)
        .Select(k => k.ToList())
        .ToList();
}
