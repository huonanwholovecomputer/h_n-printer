using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Hn.Core.Duplex;

namespace Hn.Persistence;

/// <summary>
/// 攒批台账 JSON 的容错读取辅助（口径对齐 Python <c>duplex_stack.py</c> 的 <c>from_dict</c>）。
/// 只服务库内部；任何坏字段都回落到默认值，不抛异常。
/// </summary>
internal static class DuplexStackJson
{
    internal static readonly JsonSerializerOptions CompactOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    internal static readonly JsonSerializerOptions IndentedOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    internal static readonly HashSet<string> StackKnownKeys = new(StringComparer.Ordinal)
    {
        "version", "batch_id", "created_at", "printer", "capacity", "warn_after_sec", "rotate", "first",
        "reverse_second", "tainted", "taint_reason", "present_sheet_count", "original_sheet_count",
        "pass2_inflight", "entries",
    };

    internal static readonly HashSet<string> EntryKnownKeys = new(StringComparer.Ordinal)
    {
        "seq", "title", "tab_key", "order_id", "order_number", "page_count", "sheet_count",
        "original_sheet_count", "state", "rotate", "created_at", "pdf", "paper", "file_plans",
        "pass1_pages", "pass2_pages", "tasks", "job_keys", "note", "first", "taken_plans",
    };

    internal static readonly HashSet<string> PlanKnownKeys = new(StringComparer.Ordinal)
    {
        "label", "pages", "duplex", "file_pages", "second_rotate",
    };

    internal static bool TryProp(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>Python <c>int(value)</c> 的容错版本：bool / 数字 / 数字字符串可转，失败返回 false。</summary>
    internal static bool TryToPyInt(JsonElement el, out int value)
    {
        value = 0;
        switch (el.ValueKind)
        {
            case JsonValueKind.Number:
                if (el.TryGetInt32(out var i))
                {
                    value = i;
                    return true;
                }

                if (el.TryGetDouble(out var d) && double.IsFinite(d))
                {
                    value = d >= int.MaxValue ? int.MaxValue
                        : d <= int.MinValue ? int.MinValue
                        : (int)Math.Truncate(d);
                    return true;
                }

                return false;
            case JsonValueKind.String:
            {
                var text = (el.GetString() ?? string.Empty).Trim();
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    value = parsed;
                    return true;
                }

                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wide))
                {
                    value = wide > int.MaxValue ? int.MaxValue : wide < int.MinValue ? int.MinValue : (int)wide;
                    return true;
                }

                return false;
            }
            case JsonValueKind.True:
                value = 1;
                return true;
            case JsonValueKind.False:
                value = 0;
                return true;
            default:
                return false;
        }
    }

    /// <summary>`d.get(name, fallback) or 0` 的容错口径：缺键/None/不可转都回落 fallback。</summary>
    internal static int PyIntOr(JsonElement? el, int fallback)
    {
        if (el is null || el.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return fallback;
        }

        return TryToPyInt(el.Value, out var value) ? value : fallback;
    }

    /// <summary>`str(value or "")` 的容错口径（None/False/0/空集合回落空串）。</summary>
    internal static string PyStr(JsonElement? el)
    {
        if (el is null)
        {
            return string.Empty;
        }

        var e = el.Value;
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                return e.GetString() ?? string.Empty;
            case JsonValueKind.True:
                return "True";
            case JsonValueKind.False:
                return string.Empty;
            case JsonValueKind.Number:
                return e.TryGetDouble(out var d) && d == 0 ? string.Empty : e.GetRawText();
            case JsonValueKind.Array:
                return e.GetArrayLength() == 0 ? string.Empty : e.GetRawText();
            case JsonValueKind.Object:
                return e.EnumerateObject().Any() ? e.GetRawText() : string.Empty;
            default:
                return string.Empty;
        }
    }

    /// <summary>Python <c>bool(value)</c> 的真值语义（用于 tainted 等未做三态保护的旧字段）。</summary>
    internal static bool PyTruthy(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False => false,
        JsonValueKind.True => true,
        JsonValueKind.Number => !(el.TryGetDouble(out var d) && d == 0),
        JsonValueKind.String => !string.IsNullOrEmpty(el.GetString()),
        JsonValueKind.Array => el.GetArrayLength() > 0,
        JsonValueKind.Object => el.EnumerateObject().Any(),
        _ => false,
    };

    /// <summary>Python <c>_bool_or</c>：只认 bool 与 0/1（含 0.0/1.0），其余回落 fallback。</summary>
    internal static bool PyBoolOr(JsonElement? el, bool fallback)
    {
        if (el is null)
        {
            return fallback;
        }

        var e = el.Value;
        switch (e.ValueKind)
        {
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Number:
                return e.TryGetDouble(out var d) && (d == 0 || d == 1) ? d == 1 : fallback;
            default:
                return fallback;
        }
    }

    /// <summary>只认 JSON 布尔字面量（None / 0 / 1 / 字符串都算"未定"）。</summary>
    internal static bool? BoolOnly(JsonElement? el) => el?.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    /// <summary>
    /// Python <c>_plan_rotate</c> 口径的三态读取：缺键/null → null；bool 原样；
    /// 数字非 0 为 true；字符串 1/true/yes/on 为 true；其它脏值按 false（与 Python 一致）。
    /// </summary>
    internal static bool? PlanRotate(JsonElement? el)
    {
        if (el is null)
        {
            return null;
        }

        var value = el.Value;
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Number:
                return value.TryGetDouble(out var number) && number != 0;
            case JsonValueKind.String:
                var text = (value.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                return text is "1" or "true" or "yes" or "on";
            default:
                return false;
        }
    }

    /// <summary>
    /// Python `[int(p) for p in (obj.get(name) or [])]`：缺键/NULL/假值 → 空列表；
    /// 数组里任意一项不可转整数 ⇒ 整个计划作废（返回 false），而不是留半截页序。
    /// </summary>
    internal static bool TryReadPages(JsonElement obj, string name, out List<int> pages)
    {
        pages = new List<int>();
        if (!TryProp(obj, name, out var el))
        {
            return true;
        }

        if (el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False)
        {
            return true;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var zero) && zero == 0)
        {
            return true;
        }

        if (el.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(el.GetString()))
        {
            return true;
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var item in el.EnumerateArray())
        {
            if (!TryToPyInt(item, out var page))
            {
                pages.Clear();
                return false;
            }

            pages.Add(page);
        }

        return true;
    }

    /// <summary>Python `_normalize_taken_plans`：返回合法下标（升序去重）与被丢弃项数。</summary>
    internal static (List<int> Kept, int Dropped) NormalizeTaken(JsonElement? raw, int planCount)
    {
        if (raw is null || raw.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return (new List<int>(), 0);
        }

        if (raw.Value.ValueKind != JsonValueKind.Array)
        {
            return (new List<int>(), 1);
        }

        var kept = new HashSet<int>();
        var dropped = 0;
        foreach (var item in raw.Value.EnumerateArray())
        {
            // 只认整数数字：bool / 字符串 / 小数（Python float）都不算合法下标。
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var index)
                || index < 0 || index >= planCount)
            {
                dropped++;
                continue;
            }

            kept.Add(index);
        }

        return (kept.OrderBy(x => x).ToList(), dropped);
    }

    internal static List<int?> ReadNullableInts(JsonElement? el)
    {
        var result = new List<int?>();
        if (el is null || el.Value.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in el.Value.EnumerateArray())
        {
            if (item.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                result.Add(null);
            }
            else
            {
                // Python `_int_or_none`：坏项变 None，不丢弃整行。
                result.Add(TryToPyInt(item, out var value) ? value : null);
            }
        }

        return result;
    }

    internal static JsonNode? ToNode(JsonElement element) =>
        element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? null
            : JsonNode.Parse(element.GetRawText());

    internal static JsonArray ToIntArray(IEnumerable<int>? values)
    {
        var array = new JsonArray();
        if (values is null)
        {
            return array;
        }

        foreach (var value in values)
        {
            array.Add(JsonValue.Create(value));
        }

        return array;
    }

    internal static JsonArray ToNullableIntArray(IEnumerable<int?>? values)
    {
        var array = new JsonArray();
        if (values is null)
        {
            return array;
        }

        foreach (var value in values)
        {
            array.Add(value.HasValue ? JsonValue.Create(value.Value) : null);
        }

        return array;
    }

    internal static string ReadColorMode(IReadOnlyDictionary<string, JsonElement>? extensionData)
    {
        if (extensionData is not null
            && extensionData.TryGetValue("color_mode", out var value)
            && value.ValueKind == JsonValueKind.String)
        {
            var raw = value.GetString();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                return Hn.Core.Printing.ColorModes.Normalize(raw);
            }
        }

        return string.Empty;
    }

    internal static void CopyExtensions(
        JsonObject target,
        IReadOnlyDictionary<string, JsonElement>? extensionData)
    {
        if (extensionData is null)
        {
            return;
        }

        foreach (var pair in extensionData)
        {
            if (!target.ContainsKey(pair.Key))
            {
                target[pair.Key] = ToNode(pair.Value);
            }
        }
    }
}

/// <summary>
/// 攒批里的一个文件计划。字段对应 Python <c>file_plans</c> 项的 label/pages/duplex[/file_pages]，
/// 另保留 <c>second_rotate</c>（逐文件 180° 补偿；null = 跟随整叠名义方向）与未知字段。
/// </summary>
public sealed class DuplexStackFilePlan
{
    private bool? _secondRotate;
    private bool _secondRotateSpecified;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    /// <summary>本单合并 PDF 的 1-based 页码（不是文件自己的页号）。</summary>
    [JsonPropertyName("pages")]
    public List<int> Pages { get; set; } = new();

    [JsonPropertyName("duplex")]
    public bool Duplex { get; set; } = true;

    /// <summary>仅显示用的"文件自己的页号"；null = 旧清单没有该字段或长度对不上，回落 Pages。</summary>
    [JsonPropertyName("file_pages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? FilePages { get; set; }

    /// <summary>null = 跟随整叠名义方向（旧清单没有该字段的情形）。</summary>
    [JsonPropertyName("second_rotate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SecondRotate
    {
        get => _secondRotate;
        set
        {
            _secondRotate = value;
            _secondRotateSpecified = true;
        }
    }

    /// <summary>JSON 里是否显式出现了 second_rotate 键（显式 null 与旧清单缺省区分，用于无损往返）。</summary>
    [JsonIgnore]
    internal bool SecondRotateSpecified => _secondRotateSpecified;

    internal void SetSecondRotate(bool? value, bool specified)
    {
        _secondRotate = value;
        _secondRotateSpecified = specified;
    }

    [JsonExtensionData]
    public Dictionary<string, JsonElement> ExtensionData { get; set; } = new();

    /// <summary>从旧清单的一项构建；pages 不是数组/含非法项/为空 ⇒ 丢弃返回 null。</summary>
    public static DuplexStackFilePlan? FromDict(JsonElement fp)
    {
        if (fp.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!DuplexStackJson.TryReadPages(fp, "pages", out var pages) || pages.Count == 0)
        {
            return null;
        }

        var plan = new DuplexStackFilePlan
        {
            Label = DuplexStackJson.PyStr(
                DuplexStackJson.TryProp(fp, "label", out var label) ? label : null),
            Pages = pages,
            Duplex = DuplexStackJson.TryProp(fp, "duplex", out var duplex)
                ? DuplexStackJson.PyTruthy(duplex)
                : true,
        };
        if (DuplexStackJson.TryProp(fp, "second_rotate", out var secondRotate))
        {
            plan.SetSecondRotate(DuplexStackJson.PlanRotate(secondRotate), specified: true);
        }

        if (DuplexStackJson.TryReadPages(fp, "file_pages", out var own) && own.Count == pages.Count)
        {
            // 空列表也会在 Python 的 len(own)==len(pages) 下被收（pages 非空 ⇒ 不相等）；
            // 这里保持"长度一致才收"，长度为 0 且 pages 非空时不会命中。
            plan.FilePages = own;
        }
        foreach (var prop in fp.EnumerateObject())
        {
            if (!DuplexStackJson.PlanKnownKeys.Contains(prop.Name))
            {
                plan.ExtensionData[prop.Name] = prop.Value.Clone();
            }
        }

        return plan;
    }

    public static DuplexStackFilePlan FromFilePlan(FilePlan plan, IReadOnlyList<int>? filePages = null)
    {
        var item = new DuplexStackFilePlan
        {
            Label = plan.Label ?? string.Empty,
            Pages = plan.Pages?.ToList() ?? new List<int>(),
            Duplex = plan.Duplex,
            SecondRotate = plan.SecondRotate,
        };
        if (filePages is not null)
        {
            item.FilePages = filePages.ToList();
        }

        if (!string.IsNullOrWhiteSpace(plan.ColorMode))
        {
            item.ExtensionData["color_mode"] = JsonSerializer.SerializeToElement(plan.ColorMode);
        }

        return item;
    }

    public DuplexStackFilePlan Clone()
    {
        var copy = new DuplexStackFilePlan
        {
            Label = Label,
            Pages = Pages?.ToList() ?? new List<int>(),
            Duplex = Duplex,
            FilePages = FilePages?.ToList(),
        };
        copy.SetSecondRotate(SecondRotate, SecondRotateSpecified);
        foreach (var pair in ExtensionData ?? new Dictionary<string, JsonElement>())
        {
            copy.ExtensionData[pair.Key] = pair.Value;
        }

        return copy;
    }

    public JsonObject ToDict()
    {
        var obj = new JsonObject
        {
            ["label"] = Label ?? string.Empty,
            ["pages"] = DuplexStackJson.ToIntArray(Pages),
            ["duplex"] = Duplex,
        };
        if (FilePages is not null)
        {
            obj["file_pages"] = DuplexStackJson.ToIntArray(FilePages);
        }

        // True/False 显式落盘；显式 null 也写回 null；旧清单缺键则省略（缺键读取仍为 null 兜底）。
        if (SecondRotate.HasValue || SecondRotateSpecified)
        {
            obj["second_rotate"] = SecondRotate.HasValue
                ? JsonValue.Create(SecondRotate.Value)
                : null;
        }

        DuplexStackJson.CopyExtensions(obj, ExtensionData);
        return obj;
    }
}

/// <summary>
/// 攒批纸叠里的一「单」= 一次打印请求的第 1 趟产出。数据结构与 Python <c>StackEntry</c> 对齐，
/// 未知字段原样保存在 <see cref="ExtensionData"/>。
/// </summary>
public sealed partial class DuplexStackEntry
{
    [JsonPropertyName("seq")]
    public int Seq { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("tab_key")]
    public string TabKey { get; set; } = string.Empty;

    [JsonPropertyName("order_id")]
    public int OrderId { get; set; }

    [JsonPropertyName("order_number")]
    public string OrderNumber { get; set; } = string.Empty;

    [JsonPropertyName("page_count")]
    public int PageCount { get; set; }

    [JsonPropertyName("sheet_count")]
    public int SheetCount { get; set; }

    /// <summary>第 1 趟实际打出的原始张数（0 = 未知，回落 SheetCount）。</summary>
    [JsonPropertyName("original_sheet_count")]
    public int OriginalSheetCount { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = DuplexStack.StatePrinting;

    [JsonPropertyName("rotate")]
    public bool Rotate { get; set; } = true;

    [JsonPropertyName("created_at")]
    public string CreatedAt { get; set; } = string.Empty;

    [JsonPropertyName("pdf")]
    public string Pdf { get; set; } = string.Empty;

    [JsonPropertyName("paper")]
    public string Paper { get; set; } = string.Empty;

    [JsonPropertyName("file_plans")]
    public List<DuplexStackFilePlan> FilePlans { get; set; } = new();

    [JsonPropertyName("pass1_pages")]
    public List<int?> Pass1Pages { get; set; } = new();

    [JsonPropertyName("pass2_pages")]
    public List<int?> Pass2Pages { get; set; } = new();

    /// <summary>任务快照（每个元素一项云端子任务；字段原样保留）。</summary>
    [JsonPropertyName("tasks")]
    public List<Dictionary<string, JsonElement>> Tasks { get; set; } = new();

    /// <summary>[(task_id, file_path)] 形状的数组；JSON 原样保留。</summary>
    [JsonPropertyName("job_keys")]
    public List<List<JsonElement>> JobKeys { get; set; } = new();

    [JsonPropertyName("note")]
    public string Note { get; set; } = string.Empty;

    [JsonPropertyName("taken_plans")]
    public List<int> TakenPlans { get; set; } = new();

    [JsonPropertyName("first")]
    public string First { get; set; } = ManualDuplexPlanner.FirstOdd;

    /// <summary>清单里 taken_plans 被丢弃的项数；只用于读入后标记整叠存疑，不落盘。</summary>
    [JsonIgnore]
    public int RawTakenCount { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement> ExtensionData { get; set; } = new();

    public static DuplexStackEntry FromDict(JsonElement data)
    {
        var entry = new DuplexStackEntry();
        if (data.ValueKind != JsonValueKind.Object)
        {
            return entry;
        }

        JsonElement? Prop(string name) =>
            DuplexStackJson.TryProp(data, name, out var value) ? value : null;

        entry.Seq = DuplexStackJson.PyIntOr(Prop("seq"), 0);
        entry.Title = DuplexStackJson.PyStr(Prop("title"));
        entry.TabKey = DuplexStackJson.PyStr(Prop("tab_key"));
        entry.OrderId = DuplexStackJson.PyIntOr(Prop("order_id"), 0);
        entry.OrderNumber = DuplexStackJson.PyStr(Prop("order_number"));
        entry.PageCount = DuplexStackJson.PyIntOr(Prop("page_count"), 0);

        var sheets = DuplexStackJson.PyIntOr(Prop("sheet_count"), 0);
        entry.SheetCount = sheets;

        var original = DuplexStackJson.PyIntOr(Prop("original_sheet_count"), 0);
        if (original < 0)
        {
            original = 0;
        }

        if (original == 0)
        {
            // 缺省/0/坏了：用清单里的 sheet_count（那时还没被撤走收缩过）。
            original = sheets;
        }

        entry.OriginalSheetCount = original;

        var plans = new List<DuplexStackFilePlan>();
        if (DuplexStackJson.TryProp(data, "file_plans", out var rawPlans)
            && rawPlans.ValueKind == JsonValueKind.Array)
        {
            foreach (var fp in rawPlans.EnumerateArray())
            {
                if (fp.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var plan = DuplexStackFilePlan.FromDict(fp);
                if (plan is not null)
                {
                    plans.Add(plan);
                }
            }
        }

        entry.FilePlans = plans;
        var (taken, dropped) = DuplexStackJson.NormalizeTaken(
            DuplexStackJson.TryProp(data, "taken_plans", out var rawTaken) ? rawTaken : null,
            plans.Count);
        entry.TakenPlans = taken;
        entry.RawTakenCount = dropped;

        entry.State = DuplexStackJson.PyStr(Prop("state"));
        if (string.IsNullOrEmpty(entry.State))
        {
            entry.State = DuplexStack.StatePrinting;
        }

        entry.Rotate = DuplexStackJson.PyBoolOr(Prop("rotate"), true);
        entry.CreatedAt = DuplexStackJson.PyStr(Prop("created_at"));
        entry.Pdf = DuplexStackJson.PyStr(Prop("pdf"));
        entry.Paper = DuplexStackJson.PyStr(Prop("paper"));
        entry.Pass1Pages = DuplexStackJson.ReadNullableInts(Prop("pass1_pages"));
        entry.Pass2Pages = DuplexStackJson.ReadNullableInts(Prop("pass2_pages"));
        entry.Note = DuplexStackJson.PyStr(Prop("note"));
        var first = DuplexStackJson.PyStr(Prop("first"));
        entry.First = DuplexStack.NormalizeFirst(first);

        if (DuplexStackJson.TryProp(data, "tasks", out var rawTasks)
            && rawTasks.ValueKind == JsonValueKind.Array)
        {
            foreach (var task in rawTasks.EnumerateArray())
            {
                if (task.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var prop in task.EnumerateObject())
                {
                    dict[prop.Name] = prop.Value.Clone();
                }

                entry.Tasks.Add(dict);
            }
        }

        if (DuplexStackJson.TryProp(data, "job_keys", out var rawKeys)
            && rawKeys.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in rawKeys.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var row = new List<JsonElement>();
                foreach (var cell in item.EnumerateArray())
                {
                    row.Add(cell.Clone());
                }

                entry.JobKeys.Add(row);
            }
        }

        foreach (var prop in data.EnumerateObject())
        {
            if (!DuplexStackJson.EntryKnownKeys.Contains(prop.Name))
            {
                entry.ExtensionData[prop.Name] = prop.Value.Clone();
            }
        }

        return entry;
    }

    public static DuplexStackEntry FromJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return FromDict(doc.RootElement);
        }
        catch (JsonException)
        {
            return new DuplexStackEntry();
        }
    }

}

/// <summary>整叠第 2 趟的持久化 inflight 痕迹（空/null = 没开打或已正常收尾）。</summary>
public sealed class DuplexStackPass2Inflight
{
    public string Stage { get; set; } = DuplexStack.Pass2InflightStage;

    public string BatchId { get; set; } = string.Empty;

    public string At { get; set; } = string.Empty;

    public double Ts { get; set; }

    public bool IsActive => string.Equals(Stage, DuplexStack.Pass2InflightStage, StringComparison.Ordinal);
}

/// <summary>准入判断结果（对应 Python <c>Admission</c>）。</summary>
public sealed class DuplexStackAdmission
{
    public bool Ok { get; init; }

    public string Reason { get; init; } = string.Empty;

    public int EstimatedSheets { get; init; }

    public bool UnknownPages { get; init; }

    public string Message(DuplexStack? stack = null)
    {
        if (Ok)
        {
            return string.Empty;
        }

        if (string.Equals(Reason, DuplexStack.ReasonRotate, StringComparison.Ordinal))
        {
            return "本单的装订方向（长边/短边）与当前纸叠不一致 —— 一叠纸的第 2 趟只能有一种旋转补偿，"
                + "混打会有一半页面倒置。请先打完/放弃当前纸叠。";
        }

        if (string.Equals(Reason, DuplexStack.ReasonCapacity, StringComparison.Ordinal))
        {
            var capacity = stack?.Capacity ?? DuplexStack.DefaultCapacity;
            var used = stack?.TotalSheets ?? 0;
            return $"出纸槽放不下：已堆 {used} 张，本单还要 {EstimatedSheets} 张，"
                + $"上限 {capacity} 张。请先打第 2 趟腾空出纸槽。";
        }

        return "本单暂不能入叠。";
    }
}

/// <summary>toggle_taken 等纯账本操作的结果（true + 空串 = 成功）。</summary>
public readonly record struct DuplexStackOperationResult(bool Ok, string Reason)
{
    public static DuplexStackOperationResult Success => new(true, string.Empty);

    public static DuplexStackOperationResult Fail(string reason) => new(false, reason);
}

/// <summary>load_latest / find_pending_batch 的结果：批次目录 + 清单路径 + 已解析的账本。</summary>
public sealed record DuplexStackLoadedBatch(
    string BatchDirectory,
    string ManifestPath,
    DuplexStack Stack);

/// <summary>取走/落机对账的纯数字快照（供 UI 或 Worker 做闸门判断）。</summary>
public sealed record DuplexStackReconciliation(
    int PresentSheets,
    int OriginalSheets,
    int TakenSheets,
    int EntryCount,
    int ActiveEntryCount,
    bool SecondPassIsEmpty);

/// <summary>常驻窗/攒批列表的一行（对应 Python <c>StackEntry.ui_lines</c> 的 dict）。</summary>
public sealed record DuplexStackUiLine(
    int Index,
    string Label,
    IReadOnlyList<int> Pages,
    IReadOnlyList<int> FilePages,
    bool Duplex,
    int Sheets,
    string Second,
    bool BlankSecond,
    bool Taken);
