using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Hn.Core.Duplex;

namespace Hn.Persistence;

/// <summary>
/// 攒批页面/张数的纯函数（与 Python <c>duplex_stack.py</c> 模块级函数同源）。
/// 所有页序与张数最终都交给 <see cref="ManualDuplexPlanner"/>，这里不另立配对规则。
/// </summary>
public static class DuplexStackPlans
{
    /// <summary>一个文件在纸叠里占几张纸（双面 ceil(n/2)、单面 n，再乘份数）。</summary>
    public static int SheetsFor(int pages, bool duplex = true, int copies = 1)
    {
        var n = Math.Max(0, pages);
        var per = duplex ? (n + 1) / 2 : n;
        return per * Math.Max(1, copies);
    }

    /// <summary>
    /// 一组文件计划占几张纸（空 → 0；给了计划但全坏 → -1）。走 <see cref="ManualDuplexPlanner"/>。
    /// </summary>
    public static int SheetCountOfPlans(IEnumerable<DuplexStackFilePlan?>? plans)
    {
        var core = new List<FilePlan>();
        var given = 0;
        foreach (var fp in plans ?? Enumerable.Empty<DuplexStackFilePlan?>())
        {
            if (fp is null)
            {
                continue;
            }

            given++;
            var pages = fp.Pages ?? new List<int>();
            if (pages.Count == 0)
            {
                continue;
            }

            core.Add(new FilePlan(fp.Label ?? string.Empty, pages.ToList(), fp.Duplex, fp.SecondRotate));
        }

        if (core.Count == 0)
        {
            return given > 0 ? -1 : 0;
        }

        try
        {
            return ManualDuplexPlanner.PlanPasses(core, copies: 1).SheetCount;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    /// <summary>文件计划在自己文件里的页号（优先 file_pages；缺失/长度对不上回落 pages）。</summary>
    public static List<int> PlanOwnPages(DuplexStackFilePlan? plan)
    {
        if (plan is null)
        {
            return new List<int>();
        }

        var merged = plan.Pages ?? new List<int>();
        var own = plan.FilePages;
        if (own is not null && own.Count > 0 && own.Count == merged.Count)
        {
            return own.ToList();
        }

        return merged.ToList();
    }

    /// <summary>
    /// 计算某个文件计划第 2 趟的页序（null = 空白占位）。参数口径与 Python
    /// <c>plan_second_pages</c> / <c>plan_passes</c> 一致：second_rotate_180 由 <paramref name="rotate"/>
    /// 传入，文件自带的 second_rotate 优先；<paramref name="reverseSecond"/> 默认 True。
    /// </summary>
    public static List<int?> ComputeSecondPages(
        DuplexStackFilePlan? plan,
        string first = ManualDuplexPlanner.FirstOdd,
        bool rotate = true,
        bool reverseSecond = true)
    {
        if (plan is null)
        {
            return new List<int?>();
        }

        var pages = plan.Pages ?? new List<int>();
        if (pages.Count == 0)
        {
            return new List<int?>();
        }

        var core = new FilePlan(
            plan.Label ?? string.Empty,
            pages.ToList(),
            plan.Duplex,
            plan.SecondRotate,
            DuplexStackJson.ReadColorMode(plan.ExtensionData));
        var printPlan = ManualDuplexPlanner.PlanPasses(
            new[] { core },
            copies: 1,
            first: DuplexStack.NormalizeFirst(first),
            reverseSecond: reverseSecond,
            secondRotate180: rotate);
        return printPlan.PassPages(2).ToList();
    }
}

/// <summary>
/// 攒批纸叠账本（P1-02e）：模型、准入、取走对账、两趟页序（走 ManualDuplexPlanner）与清单持久化。
/// 行为与 Python <c>duplex_stack.py</c> 的 <c>DuplexStack</c> 对齐；清单保持 snake_case 与未知字段。
/// 本类不碰真实 <c>%APPDATA%</c>、不调用打印机；所有路径由调用方显式传入。
/// </summary>
public sealed class DuplexStack
{
    public const int BatchVersion = 2;
    public const string ManifestName = "stack.json";
    public const string KeepMarker = ".keep";

    public const int DefaultCapacity = 90;
    public const int MinCapacity = 10;
    public const int MaxCapacity = 400;

    public const int DefaultWarnAfterSec = 1800;
    public const int MinWarnAfterSec = 60;
    public const int MaxWarnAfterSec = 24 * 3600;

    public const string ReasonCapacity = "capacity";
    public const string ReasonRotate = "rotate";
    public const string ReasonEmpty = "empty";

    public const string StatePrinting = "pass1_printing";
    public const string StateDone = "pass1_done";
    public const string StateFailed = "pass1_failed";

    public const string Pass2InflightStage = "pass2_inflight";

    private int _capacity = DefaultCapacity;
    private int _warnAfterSec = DefaultWarnAfterSec;
    private string _first = ManualDuplexPlanner.FirstOdd;

    public DuplexStack(
        int capacity = DefaultCapacity,
        int warnAfterSec = DefaultWarnAfterSec,
        string printerName = "")
    {
        Capacity = capacity;
        WarnAfterSec = warnAfterSec;
        PrinterName = printerName ?? string.Empty;
    }

    [JsonPropertyName("batch_id")]
    public string BatchId { get; set; } = string.Empty;

    [JsonPropertyName("created_at")]
    public string CreatedAt { get; set; } = string.Empty;

    [JsonPropertyName("printer")]
    public string PrinterName { get; set; } = string.Empty;

    /// <summary>Python 属性名 <c>printer_name</c> 的别名；清单里仍是 <c>printer</c>。</summary>
    [JsonIgnore]
    public string Printer
    {
        get => PrinterName;
        set => PrinterName = value ?? string.Empty;
    }

    [JsonPropertyName("capacity")]
    public int Capacity
    {
        get => _capacity;
        set => _capacity = ClampCapacity(value);
    }

    [JsonPropertyName("warn_after_sec")]
    public int WarnAfterSec
    {
        get => _warnAfterSec;
        set => _warnAfterSec = ClampWarnAfter(value);
    }

    /// <summary>本叠统一的第 2 趟旋转补偿；null = 未定（取第一单的 rotate）。</summary>
    [JsonPropertyName("rotate")]
    public bool? Rotate { get; set; }

    [JsonPropertyName("first")]
    public string First
    {
        get => _first;
        set => _first = NormalizeFirst(value);
    }

    [JsonPropertyName("reverse_second")]
    public bool ReverseSecond { get; set; } = true;

    [JsonPropertyName("tainted")]
    public bool Tainted { get; set; }

    [JsonPropertyName("taint_reason")]
    public string TaintReason { get; set; } = string.Empty;

    [JsonIgnore]
    public DuplexStackPass2Inflight? Pass2Inflight { get; set; }

    [JsonPropertyName("entries")]
    public List<DuplexStackEntry> Entries { get; set; } = new();

    [JsonExtensionData]
    public Dictionary<string, JsonElement> ExtensionData { get; set; } = new();

    /// <summary>
    /// 运行时（不落盘）的完成位：只有显式调用 <see cref="MarkPass2Done"/> 才置真。
    /// 清单被重新读入、或又加入新单时都是"未完成" —— 崩溃续打绝不能把第 1 趟当成品。
    /// </summary>
    [JsonIgnore]
    public bool SecondPassCompleted { get; private set; }

    /// <summary>运行时（不落盘）：第 2 趟走过但中途失败（纸叠可能混着半成品）。</summary>
    [JsonIgnore]
    public bool SecondPassPartial { get; private set; }

    public static int ClampCapacity(int value) => Math.Max(MinCapacity, Math.Min(MaxCapacity, value));

    public static int ClampCapacity(int? value) => value.HasValue ? ClampCapacity(value.Value) : DefaultCapacity;

    public static int ClampWarnAfter(int value) => Math.Max(MinWarnAfterSec, Math.Min(MaxWarnAfterSec, value));

    public static int ClampWarnAfter(int? value) => value.HasValue ? ClampWarnAfter(value.Value) : DefaultWarnAfterSec;

    public static string NormalizeFirst(string? value) =>
        string.Equals(value, ManualDuplexPlanner.FirstEven, StringComparison.Ordinal)
            ? ManualDuplexPlanner.FirstEven
            : ManualDuplexPlanner.FirstOdd;

    public static string FormatTimestamp(DateTimeOffset now) =>
        now.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static string NowText() => FormatTimestamp(DateTimeOffset.Now);

    public static DuplexStack? FromJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return FromDict(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>从 JSON 对象宽容构建（坏字段回落默认值，不抛）。</summary>
    public static DuplexStack FromDict(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            return new DuplexStack();
        }

        JsonElement? Prop(string name) =>
            DuplexStackJson.TryProp(data, name, out var value) ? value : null;

        var capacityElement = Prop("capacity");
        var capacity = capacityElement.HasValue
            && DuplexStackJson.TryToPyInt(capacityElement.Value, out var cap)
            ? cap
            : DefaultCapacity;
        var warnElement = Prop("warn_after_sec");
        var warn = warnElement.HasValue
            && DuplexStackJson.TryToPyInt(warnElement.Value, out var warnValue)
            ? warnValue
            : DefaultWarnAfterSec;
        var stack = new DuplexStack(
            capacity: capacity,
            warnAfterSec: warn,
            printerName: DuplexStackJson.PyStr(Prop("printer")));
        stack.BatchId = DuplexStackJson.PyStr(Prop("batch_id"));
        stack.CreatedAt = DuplexStackJson.PyStr(Prop("created_at"));
        stack.Rotate = DuplexStackJson.BoolOnly(Prop("rotate"));
        stack.First = NormalizeFirst(DuplexStackJson.PyStr(Prop("first")));
        stack.ReverseSecond = DuplexStackJson.PyBoolOr(Prop("reverse_second"), true);
        stack.Tainted = Prop("tainted") is JsonElement taintedEl && DuplexStackJson.PyTruthy(taintedEl);
        stack.TaintReason = DuplexStackJson.PyStr(Prop("taint_reason"));

        if (Prop("pass2_inflight") is JsonElement inflightEl && inflightEl.ValueKind == JsonValueKind.Object)
        {
            var stage = DuplexStackJson.TryProp(inflightEl, "stage", out var stageEl)
                ? DuplexStackJson.PyStr(stageEl)
                : string.Empty;
            if (string.Equals(stage, Pass2InflightStage, StringComparison.Ordinal))
            {
                var ts = 0.0;
                if (DuplexStackJson.TryProp(inflightEl, "ts", out var tsEl))
                {
                    if (tsEl.ValueKind == JsonValueKind.Number && tsEl.TryGetDouble(out var d)
                        && double.IsFinite(d))
                    {
                        ts = d;
                    }
                    else if (tsEl.ValueKind == JsonValueKind.True)
                    {
                        ts = 1.0;
                    }
                }

                stack.Pass2Inflight = new DuplexStackPass2Inflight
                {
                    Stage = Pass2InflightStage,
                    BatchId = DuplexStackJson.PyStr(
                        DuplexStackJson.TryProp(inflightEl, "batch_id", out var batchEl) ? batchEl : null),
                    At = DuplexStackJson.PyStr(
                        DuplexStackJson.TryProp(inflightEl, "at", out var atEl) ? atEl : null),
                    Ts = ts,
                };
            }
        }

        if (Prop("entries") is JsonElement entriesEl && entriesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var raw in entriesEl.EnumerateArray())
            {
                if (raw.ValueKind == JsonValueKind.Object)
                {
                    stack.Entries.Add(DuplexStackEntry.FromDict(raw));
                }
            }
        }

        foreach (var entry in stack.Entries)
        {
            var dropped = Math.Max(0, entry.RawTakenCount);
            if (dropped > 0)
            {
                stack.Taint(
                    $"第 {entry.Seq} 单的「已取走」标记有 {dropped} 个非法/越界项"
                    + "（已丢弃，请人工核对进纸盒里的纸）");
            }
        }

        if (stack.Entries.Count > 0 && stack.Rotate is null)
        {
            stack.Rotate = stack.Entries[0].Rotate;
        }

        foreach (var prop in data.EnumerateObject())
        {
            if (!DuplexStackJson.StackKnownKeys.Contains(prop.Name))
            {
                stack.ExtensionData[prop.Name] = prop.Value.Clone();
            }
        }

        return stack;
    }

    // ── 只读视图 ──

    [JsonIgnore]
    public bool IsEmpty => Entries.Count == 0;

    [JsonIgnore]
    public int Count => Entries.Count;

    /// <summary>当前在叠张数（sum max(0, entry.sheet_count)；撤走后会变小）。</summary>
    [JsonIgnore]
    public int TotalSheets => Entries.Sum(e => Math.Max(0, e.SheetCount));

    /// <summary>第 2 趟要送的纸数（进纸盒里应该有的张数；按各单计划实算）。</summary>
    [JsonIgnore]
    public int PresentSheetCount => Entries.Sum(e => Math.Max(0, e.PresentSheetValue()));

    /// <summary>第 1 趟总共打出的原始张数（含之后被取走的）。</summary>
    [JsonIgnore]
    public int OriginalSheetsCount => Entries.Sum(e => Math.Max(0, e.OriginalSheetValue()));

    [JsonIgnore]
    public int TakenSheetCount => Math.Max(0, OriginalSheetsCount - PresentSheetCount);

    [JsonIgnore]
    public int Remaining => Math.Max(0, Capacity - TotalSheets);

    [JsonIgnore]
    public int LastSeq => Entries.Count == 0 ? 0 : Entries.Max(e => e.Seq);

    public string SheetText() => $"{TotalSheets}/{Capacity} 张";

    public int NextSeq() => LastSeq + 1;

    // ── 第 2 趟 inflight 痕迹（L2-2）──

    /// <summary>打第 2 趟之前落一个持久化记号；调用方必须紧接着保存清单。</summary>
    public DuplexStackPass2Inflight MarkPass2Inflight(DateTimeOffset? now = null)
    {
        var moment = now ?? DateTimeOffset.Now;
        var inflight = new DuplexStackPass2Inflight
        {
            Stage = Pass2InflightStage,
            BatchId = BatchId ?? string.Empty,
            At = FormatTimestamp(moment),
            Ts = moment.ToUnixTimeMilliseconds() / 1000.0,
        };
        Pass2Inflight = inflight;
        return new DuplexStackPass2Inflight
        {
            Stage = inflight.Stage,
            BatchId = inflight.BatchId,
            At = inflight.At,
            Ts = inflight.Ts,
        };
    }

    /// <summary>第 2 趟结束（成功/失败/取消）后清掉痕迹（调用方负责落盘）。</summary>
    public void ClearPass2Inflight() => Pass2Inflight = null;

    /// <summary>清单是否声称「这一叠开打过第 2 趟、但没走到结束路径」（= 崩溃痕迹）。</summary>
    public bool Pass2InflightActive() => Pass2Inflight is not null && Pass2Inflight.IsActive;

    /// <summary>还有在叠文件计划的单（第 2 趟真正要处理的单）。</summary>
    public List<DuplexStackEntry> ActiveEntries() =>
        Entries.Where(e => e.ActivePlans().Count > 0).ToList();

    /// <summary>[(seq, plan_index)]：可以整份取走（第 2 趟无内容且尚未取走）的文件计划。</summary>
    public List<(int Seq, int PlanIndex)> RemovablePlans()
    {
        var result = new List<(int Seq, int PlanIndex)>();
        foreach (var entry in Entries)
        {
            var plans = entry.FilePlans ?? new List<DuplexStackFilePlan>();
            for (var i = 0; i < plans.Count; i++)
            {
                if (entry.IsPlanTaken(i))
                {
                    continue;
                }

                if (entry.PlanBlankSecond(i))
                {
                    result.Add((entry.Seq, i));
                }
            }
        }

        return result;
    }

    /// <summary>把某单里的某个文件计划标记为"纸已被取走/放回"（纯账本操作，调用方负责保存）。</summary>
    public DuplexStackOperationResult ToggleTaken(int seq, int planIndex, bool taken)
    {
        var entry = Find(seq);
        if (entry is null)
        {
            return DuplexStackOperationResult.Fail($"纸叠里没有第 {seq} 单");
        }

        return entry.ToggleTaken(planIndex, taken);
    }

    // ── 准入判断 ──

    /// <summary>
    /// 判断新单能不能收进当前纸叠：空叠永远能收（哪怕超容量）；非空叠只剩容量门槛。
    /// <paramref name="rotate"/> 仅为兼容旧调用保留，不再参与裁决（逐张纸补偿）。
    /// </summary>
    public DuplexStackAdmission Admit(int sheets, bool? rotate = null, bool unknownPages = false)
    {
        var normalized = Math.Max(0, sheets);
        if (normalized <= 0)
        {
            return new DuplexStackAdmission
            {
                Ok = false,
                Reason = ReasonEmpty,
                EstimatedSheets = normalized,
                UnknownPages = unknownPages,
            };
        }

        if (IsEmpty)
        {
            return new DuplexStackAdmission
            {
                Ok = true,
                EstimatedSheets = normalized,
                UnknownPages = unknownPages,
            };
        }

        if (TotalSheets + normalized > Capacity)
        {
            return new DuplexStackAdmission
            {
                Ok = false,
                Reason = ReasonCapacity,
                EstimatedSheets = normalized,
                UnknownPages = unknownPages,
            };
        }

        return new DuplexStackAdmission
        {
            Ok = true,
            EstimatedSheets = normalized,
            UnknownPages = unknownPages,
        };
    }

    // ── 变更 ──

    /// <summary>开一批新叠（清空并重置旋转/污染标记），返回 batch_id。</summary>
    public string NewBatch(string batchId = "", DateTimeOffset? now = null)
    {
        var moment = now ?? DateTimeOffset.Now;
        Entries = new List<DuplexStackEntry>();
        Rotate = null;
        Tainted = false;
        TaintReason = string.Empty;
        SecondPassCompleted = false;
        SecondPassPartial = false;
        CreatedAt = FormatTimestamp(moment);
        if (string.IsNullOrEmpty(batchId))
        {
            batchId = "batch_"
                + moment.ToLocalTime().ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        }

        BatchId = batchId;
        return batchId;
    }

    /// <summary>把一单收进纸叠（第一单定下本叠的装订方向）。</summary>
    public DuplexStackEntry Add(DuplexStackEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (Entries.Count == 0)
        {
            if (string.IsNullOrEmpty(BatchId) || string.IsNullOrEmpty(CreatedAt))
            {
                var keep = BatchId;
                NewBatch(keep);
            }

            Rotate = entry.Rotate;
            if (string.IsNullOrEmpty(CreatedAt))
            {
                CreatedAt = FormatTimestamp(DateTimeOffset.Now);
            }
        }

        entry.Rotate = Rotate ?? false;
        Entries.Add(entry);
        SecondPassCompleted = false;
        SecondPassPartial = false;
        return entry;
    }

    /// <summary>
    /// 从文件计划直接构建并加入一单（规划进入第 1 趟）：张数/两趟页序统一走
    /// <see cref="ManualDuplexPlanner"/>；seq / now / batch_id 可注入；原始张数在入叠时定格。
    /// </summary>
    public DuplexStackEntry AddEntry(
        IReadOnlyList<DuplexStackFilePlan> filePlans,
        string title = "",
        int pageCount = 0,
        int? seq = null,
        DateTimeOffset? now = null,
        string? first = null,
        bool? rotate = null,
        string state = StatePrinting,
        string tabKey = "",
        int orderId = 0,
        string orderNumber = "",
        string pdf = "",
        string paper = "",
        string note = "",
        IEnumerable<Dictionary<string, JsonElement>>? tasks = null,
        IEnumerable<IEnumerable<JsonElement>>? jobKeys = null,
        string? batchId = null)
    {
        ArgumentNullException.ThrowIfNull(filePlans);
        var moment = now ?? DateTimeOffset.Now;
        var plans = filePlans.Where(p => p is not null).Select(p => p.Clone()).ToList();
        var effectiveFirst = first is null ? First : NormalizeFirst(first);

        if (Entries.Count == 0 && batchId is not null)
        {
            NewBatch(batchId, moment);
        }
        else if (Entries.Count == 0 && (string.IsNullOrEmpty(BatchId) || string.IsNullOrEmpty(CreatedAt)))
        {
            NewBatch(BatchId, moment);
        }

        var sheets = DuplexStackPlans.SheetCountOfPlans(plans);
        if (sheets < 0)
        {
            sheets = 0;
        }

        var computedPageCount = pageCount;
        if (computedPageCount <= 0)
        {
            computedPageCount = plans
                .SelectMany(p => p.Pages ?? new List<int>())
                .DefaultIfEmpty(0)
                .Max();
        }

        var entry = new DuplexStackEntry
        {
            Seq = seq ?? NextSeq(),
            Title = title ?? string.Empty,
            TabKey = tabKey ?? string.Empty,
            OrderId = orderId,
            OrderNumber = orderNumber ?? string.Empty,
            PageCount = computedPageCount,
            SheetCount = sheets,
            OriginalSheetCount = sheets,
            State = string.IsNullOrEmpty(state) ? StatePrinting : state,
            Rotate = rotate ?? Rotate ?? true,
            CreatedAt = FormatTimestamp(moment),
            Pdf = pdf ?? string.Empty,
            Paper = paper ?? string.Empty,
            FilePlans = plans,
            Note = note ?? string.Empty,
            First = effectiveFirst,
        };
        if (tasks is not null)
        {
            foreach (var task in tasks)
            {
                if (task is not null)
                {
                    entry.Tasks.Add(new Dictionary<string, JsonElement>(task, StringComparer.Ordinal));
                }
            }
        }

        if (jobKeys is not null)
        {
            foreach (var row in jobKeys)
            {
                if (row is not null)
                {
                    entry.JobKeys.Add(row.ToList());
                }
            }
        }

        Add(entry);

        var corePlans = entry.FilePlans
            .Select(fp => new FilePlan(
                fp.Label ?? string.Empty,
                (fp.Pages ?? new List<int>()).ToList(),
                fp.Duplex,
                fp.SecondRotate,
                DuplexStackJson.ReadColorMode(fp.ExtensionData)))
            .ToList();
        var plan = ManualDuplexPlanner.PlanPasses(
            corePlans,
            copies: 1,
            first = entry.First,
            reverseSecond: ReverseSecond,
            secondRotate180: entry.Rotate);
        entry.Pass1Pages = plan.PassPages(1).ToList();
        entry.Pass2Pages = plan.PassPages(2).ToList();
        return entry;
    }

    public DuplexStackEntry? Find(int seq) =>
        Entries.FirstOrDefault(e => e.Seq == seq);

    /// <summary>清空并重置旋转/污染/batch_id（与 Python clear 一致：不动 pass2_inflight）。</summary>
    public void Clear()
    {
        Entries = new List<DuplexStackEntry>();
        Rotate = null;
        Tainted = false;
        TaintReason = string.Empty;
        BatchId = string.Empty;
        CreatedAt = string.Empty;
        SecondPassCompleted = false;
        SecondPassPartial = false;
    }

    /// <summary>放弃整叠：Python clear 的语义 + 清掉 inflight 痕迹（内存态；调用方须丢弃批次目录）。</summary>
    public void Abandon()
    {
        Clear();
        ClearPass2Inflight();
    }

    /// <summary>标记整叠页序存疑（只提示，不自动放弃）；相同原因不重复追加。</summary>
    public void Taint(string reason)
    {
        Tainted = true;
        if (!string.IsNullOrEmpty(reason) && !(TaintReason ?? string.Empty).Contains(reason, StringComparison.Ordinal))
        {
            TaintReason = string.IsNullOrEmpty(TaintReason) ? reason : TaintReason + "；" + reason;
        }
    }

    // ── 第 2 趟全局页序（唯一真相）──

    /// <summary>
    /// 把在叠的文件计划偏移成整叠合并 PDF 的全局页码（1-based）。
    /// 已被取走的计划不进来；第 1 趟失败的单整单不进第 2 趟页序，但仍按原始页数推进偏移。
    /// </summary>
    public List<FilePlan> FilePlans()
    {
        var plans = new List<FilePlan>();
        var offset = 0;
        foreach (var entry in Entries)
        {
            if (string.Equals(entry.State, StateFailed, StringComparison.Ordinal))
            {
                offset += Math.Max(0, entry.PageCount);
                continue;
            }

            foreach (var fp in entry.ActivePlans())
            {
                var pages = (fp.Pages ?? new List<int>())
                    .Select(p => offset + p)
                    .ToList();
                if (pages.Count == 0)
                {
                    continue;
                }

                plans.Add(new FilePlan(
                    fp.Label ?? string.Empty,
                    pages,
                    fp.Duplex,
                    fp.SecondRotate,
                    DuplexStackJson.ReadColorMode(fp.ExtensionData)));
            }

            offset += Math.Max(0, entry.PageCount);
        }

        return plans;
    }

    /// <summary>整叠的第 2 趟计划（只吃在叠计划；全部取走时返回 0 张纸的空计划）。</summary>
    public PrintPlan BuildPlan() => ManualDuplexPlanner.PlanPasses(
        FilePlans(),
        copies: 1,
        first: NormalizeFirst(First),
        reverseSecond: ReverseSecond,
        secondRotate180: Rotate is null || Rotate.Value);

    /// <summary>按加入顺序给出各单合并 PDF 的绝对路径（合并成整叠 PDF 用）。</summary>
    public List<string> EntryPdfs(string batchDir) => Entries
        .Select(e => Path.Combine(
            batchDir,
            string.IsNullOrEmpty(e.Pdf) ? $"entry_{e.Seq:D4}.pdf" : e.Pdf))
        .ToList();

    /// <summary>给翻纸窗/日志用的每单摘要（已取走一部分的单写明 原始→在叠）。</summary>
    public List<string> DescribeLines(int limit = 12)
    {
        var take = Math.Max(1, limit);
        var lines = new List<string>();
        foreach (var entry in Entries.Take(take))
        {
            var mark = string.Empty;
            if (string.Equals(entry.State, StateFailed, StringComparison.Ordinal))
            {
                mark = "（第 1 趟失败）";
            }
            else if (string.Equals(entry.State, StatePrinting, StringComparison.Ordinal))
            {
                mark = "（第 1 趟状态未知）";
            }

            var title = string.IsNullOrEmpty(entry.Title) ? $"第 {entry.Seq} 单" : entry.Title;
            var original = entry.OriginalSheetValue();
            var current = entry.PresentSheetValue();
            var sheets = current == original
                ? $"{current} 张"
                : $"{current} 张（原始 {original} 张，已取走 {original - current} 张）";
            lines.Add($"  #{entry.Seq} {title} —— {sheets}{mark}");
        }

        if (Entries.Count > take)
        {
            lines.Add($"  …另有 {Entries.Count - take} 单");
        }

        return lines;
    }

    // ── 状态流转（库层；字段形状仍与 Python 清单一致）──

    /// <summary>某单第 1 趟正常收尾 → state=pass1_done。找不到返回 null。</summary>
    public DuplexStackEntry? MarkPass1Done(int seq)
    {
        var entry = Find(seq);
        if (entry is null)
        {
            return null;
        }

        entry.State = StateDone;
        return entry;
    }

    /// <summary>
    /// 某单第 1 趟失败/崩溃 → state=pass1_failed、note=message，并整叠 taint
    /// （文案逐字对齐 GUI：<c>第 {seq} 单（{title}）第 1 趟未正常完成：{message}</c>）。
    /// 失败的纸可能只出了一部分，不自动放弃、也不进第 2 趟页序。
    /// </summary>
    public DuplexStackEntry? MarkPass1Failed(int seq, string message = "")
    {
        var entry = Find(seq);
        if (entry is null)
        {
            return null;
        }

        entry.State = StateFailed;
        entry.Note = message ?? string.Empty;
        Taint($"第 {seq} 单（{entry.Title}）第 1 趟未正常完成：{message}");
        return entry;
    }

    /// <summary>
    /// 整叠第 2 趟走完 → 清 inflight、置运行时完成位。不代替调用方逐单回报后调用
    /// <see cref="Clear"/>；未调用本方法前 <see cref="SecondPassCompleted"/> 恒为 false。
    /// </summary>
    public void MarkPass2Done()
    {
        ClearPass2Inflight();
        SecondPassPartial = false;
        SecondPassCompleted = true;
    }

    /// <summary>
    /// 第 2 趟中途失败/被取消（可能已出部分纸）→ 清 inflight，标 partial、保持未完成；
    /// 可选原因并入整叠 taint。纸叠作废前应先把清单快照交给补救台账，再 <see cref="Clear"/>。
    /// </summary>
    public void MarkPass2Partial(string reason = "")
    {
        ClearPass2Inflight();
        SecondPassPartial = true;
        SecondPassCompleted = false;
        if (!string.IsNullOrEmpty(reason))
        {
            Taint(reason);
        }
    }

    /// <summary>
    /// 仅用于"这一单还没出纸"的规划回滚：必须显式 <paramref name="confirmedNoPaper"/>=true。
    /// 已出纸的单删除会改变纸叠账实/后续偏移，应走放弃整叠，故默认拒绝并给中文原因。
    /// </summary>
    public DuplexStackOperationResult Remove(int seq, bool confirmedNoPaper = false)
    {
        if (!confirmedNoPaper)
        {
            return DuplexStackOperationResult.Fail(
                "移除已入叠的单会改变纸叠账实与后续偏移；只有确认这一单从未出纸时才可用 confirmedNoPaper=true，已出纸请放弃整叠。");
        }

        var index = Entries.FindIndex(e => e.Seq == seq);
        if (index < 0)
        {
            return DuplexStackOperationResult.Fail($"纸叠里没有第 {seq} 单");
        }

        Entries.RemoveAt(index);
        if (Entries.Count == 0)
        {
            Rotate = null;
        }

        SecondPassCompleted = false;
        SecondPassPartial = false;
        return DuplexStackOperationResult.Success;
    }

    // ── 取走对账 / 崩溃续打提示（纯函数）──

    /// <summary>取走对账的数字快照（present / original / taken / 单数 / 主动单数 / 第 2 趟是否空）。</summary>
    public DuplexStackReconciliation Reconcile()
    {
        var plan = BuildPlan();
        return new DuplexStackReconciliation(
            PresentSheets: PresentSheetCount,
            OriginalSheets: OriginalSheetsCount,
            TakenSheets: TakenSheetCount,
            EntryCount: Count,
            ActiveEntryCount: ActiveEntries().Count,
            SecondPassIsEmpty: plan.SheetCount == 0);
    }

    /// <summary>落机对账提示文案（逐字移植 GUI <c>_stack_reconcile_gate</c> 的纯文本部分）。</summary>
    public string BuildReconcileMessage()
    {
        var present = PresentSheetCount;
        var original = OriginalSheetsCount;
        var taken = Math.Max(0, original - present);
        var active = ActiveEntries().Count;
        var text = new StringBuilder();
        text.Append($"<b>请数清楚进纸盒里现在有多少张纸：应是 {present} 张</b>")
            .Append($"（第 1 趟共 {original} 张 − 已取走 {taken} 张）。\n\n");
        if (taken > 0)
        {
            text.Append($"已登记取走 {taken} 张：这些纸不要放进进纸盒")
                .Append("（它们已是成品，不在第 2 趟的送纸计划里）。\n\n");
        }

        text.Append("⚠ 少一张/多一张都会让整叠错位：整叠的第 2 趟按逆序配对，进纸盒里张数不对，")
            .Append("后面每一张的背面都会串到别的页上。\n\n");
        text.Append($"本叠 {Count} 单");
        if (active < Count)
        {
            text.Append($"（其中 {Count - active} 单已全部取走）");
        }

        text.Append("：\n")
            .Append(string.Join("\n", DescribeLines()))
            .Append("\n\n点「是」= 继续打印整叠的第 2 趟；点「否」= 取消（不出纸，纸叠原样保留）。");
        return text.ToString();
    }

    /// <summary>启动续打前必须让操作员看见的风险（pass2_inflight 崩溃痕迹；空列表 = 无额外风险）。</summary>
    public List<string> ResumeHazards()
    {
        var risks = new List<string>();
        if (!Pass2InflightActive())
        {
            return risks;
        }

        var at = Pass2Inflight?.At ?? string.Empty;
        risks.Add(
            "上次第 2 趟可能只打了一半"
            + (string.IsNullOrEmpty(at) ? string.Empty : $"（{at} 开打）")
            + " —— 这一叠是在打第 2 趟的过程中被强杀/断电的，出纸槽里可能混着"
            + "只打了单面或打了背面的纸。不能直接整叠重打（会重复出纸），"
            + "请先人工核对出纸槽；确认纸叠作废就选「否」放弃后整单重打。");
        return risks;
    }

    // ── 持久化序列化（snake_case，与 Python to_dict/to_json 兼容）──

    public JsonObject ToDict()
    {
        var pass2 = new JsonObject
        {
            ["stage"] = Pass2InflightStage,
            ["batch_id"] = Pass2Inflight?.BatchId ?? string.Empty,
            ["at"] = Pass2Inflight?.At ?? string.Empty,
            ["ts"] = Pass2Inflight?.Ts ?? 0.0,
        };
        if (Pass2Inflight is null || !string.Equals(
                Pass2Inflight.Stage, Pass2InflightStage, StringComparison.Ordinal))
        {
            pass2 = new JsonObject();
        }

        var entries = new JsonArray();
        foreach (var entry in Entries ?? new List<DuplexStackEntry>())
        {
            if (entry is not null)
            {
                entries.Add(entry.ToDict());
            }
        }

        var obj = new JsonObject
        {
            ["version"] = BatchVersion,
            ["batch_id"] = BatchId ?? string.Empty,
            ["created_at"] = CreatedAt ?? string.Empty,
            ["printer"] = PrinterName ?? string.Empty,
            ["capacity"] = Capacity,
            ["warn_after_sec"] = WarnAfterSec,
            ["rotate"] = Rotate.HasValue ? JsonValue.Create(Rotate.Value) : null,
            ["first"] = NormalizeFirst(First),
            ["reverse_second"] = ReverseSecond,
            ["tainted"] = Tainted,
            ["taint_reason"] = TaintReason ?? string.Empty,
            ["present_sheet_count"] = PresentSheetCount,
            ["original_sheet_count"] = OriginalSheetsCount,
            ["pass2_inflight"] = pass2,
            ["entries"] = entries,
        };
        DuplexStackJson.CopyExtensions(obj, ExtensionData);
        return obj;
    }

    public string ToJson(bool indented = true) =>
        ToDict().ToJsonString(indented ? DuplexStackJson.IndentedOptions : DuplexStackJson.CompactOptions);

    public DuplexStack Clone()
    {
        var copy = new DuplexStack(Capacity, WarnAfterSec, PrinterName)
        {
            BatchId = BatchId,
            CreatedAt = CreatedAt,
            Rotate = Rotate,
            First = First,
            ReverseSecond = ReverseSecond,
            Tainted = Tainted,
            TaintReason = TaintReason,
            Pass2Inflight = Pass2Inflight is null ? null : new DuplexStackPass2Inflight
            {
                Stage = Pass2Inflight.Stage,
                BatchId = Pass2Inflight.BatchId,
                At = Pass2Inflight.At,
                Ts = Pass2Inflight.Ts,
            },
            Entries = (Entries ?? new List<DuplexStackEntry>())
                .Select(e => e?.Clone()!).ToList(),
        };
        copy.SecondPassCompleted = SecondPassCompleted;
        copy.SecondPassPartial = SecondPassPartial;
        foreach (var pair in ExtensionData ?? new Dictionary<string, JsonElement>())
        {
            copy.ExtensionData[pair.Key] = pair.Value;
        }

        return copy;
    }
}
