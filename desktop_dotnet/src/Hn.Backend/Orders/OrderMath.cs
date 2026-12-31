using Hn.Core.Duplex;
using Hn.Core.Pages;
using Hn.Core.Pricing;
using Hn.Core.Printing;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Backend.Orders;

/// <summary>
/// 订单状态/计费唯一口径桥：所有有效页数、摊纸、金额只调用 Hn.Core（PageRange / ManualDuplexPlanner.ChargeUnits / PrintPriceCalculator）。
/// 后端不再复制页码解析或双面/单面摊纸公式。
/// </summary>
public static class OrderStatusRules
{
    /// <summary>与结算页 ORDER_FIXABLE_STATUSES / Python MANUAL_FIX_STATUSES 完全同源（硬规矩 6）。</summary>
    public static readonly IReadOnlyList<string> ManualFixStatuses = new[] { "sent", "failed", "abandoned", "canceled", "rejected", "timeout" };
    public static readonly IReadOnlySet<string> ManualFixSet = new HashSet<string>(ManualFixStatuses, StringComparer.Ordinal);
    /// <summary>人工订正为这些终态后云端不再主动派发，但设备迟到的 print_success 仍是最终裁决。</summary>
    public static readonly IReadOnlySet<string> NoLongerPrintable = new HashSet<string>(new[] { "canceled", "abandoned", "rejected" }, StringComparer.Ordinal);
    public static readonly IReadOnlySet<string> Terminal = new HashSet<string>(ManualFixStatuses, StringComparer.Ordinal);

    private static readonly Dictionary<string, int> Priority = new(StringComparer.Ordinal)
    {
        ["timeout"] = 9, ["failed"] = 9, ["printing"] = 8, ["waiting"] = 7, ["accepted"] = 6,
        ["downloading"] = 5, ["offline_unknown"] = 5, ["scheduled"] = 4, ["queued"] = 4, ["sent"] = 3,
        ["abandoned"] = 2, ["rejected"] = 1, ["canceled"] = 0,
    };

    private static readonly HashSet<string> MixedTerminal = new(StringComparer.Ordinal)
    { "sent", "accepted", "offline_unknown", "abandoned", "canceled", "rejected", "timeout" };

    /// <summary>父订单状态聚合（对齐 app.py aggregate_status_from_statuses）。</summary>
    public static string? Aggregate(IEnumerable<string>? statuses)
    {
        var list = (statuses ?? Array.Empty<string>()).Select(s => (s ?? "").Trim()).ToList();
        if (list.Count == 0) return null;
        if (list.All(s => s == "sent")) return "sent";
        if (list.All(s => s == "rejected")) return "rejected";
        if (list.All(MixedTerminal.Contains))
        {
            if (list.Any(s => s == "canceled")) return "canceled";
            if (list.Any(s => s == "timeout")) return "timeout";
            if (list.Any(s => s == "sent")) return "sent";
            if (list.Any(s => s == "offline_unknown")) return "offline_unknown";
            if (list.Any(s => s == "accepted")) return "accepted";
            if (list.Any(s => s == "abandoned")) return "abandoned";
            if (list.Any(s => s == "rejected")) return "rejected";
            return "canceled";
        }
        var active = list.Where(s => !MixedTerminal.Contains(s)).ToList();
        if (active.Count == 0) return "sent";
        return active.OrderByDescending(s => Priority.TryGetValue(s, out var p) ? p : 0).First();
    }

    /// <summary>人工订正前置：父单当前与全部子任务必须都在终态集（硬规矩 6）。</summary>
    public static bool CanManuallyFix(string? parentStatus, IEnumerable<string>? childStatuses, out string current)
    {
        current = (parentStatus ?? "").Trim();
        var children = (childStatuses ?? Array.Empty<string>()).Select(s => (s ?? "").Trim()).ToList();
        if (!ManualFixSet.Contains(current)) return false;
        if (children.Any(s => !ManualFixSet.Contains(s))) return false;
        return true;
    }

    public static readonly IReadOnlySet<string> DeviceSuccessOverridable = new HashSet<string>(new[]
    {
        "printing", "accepted", "offline_unknown", "waiting", "downloading", "queued", "failed", "timeout", "canceled", "abandoned", "rejected", "sent"
    }, StringComparer.Ordinal);

    public static bool DeviceSuccessCanOverride(string? previous) => DeviceSuccessOverridable.Contains((previous ?? "").Trim());
}

public sealed record OrderPriceSnapshot(
    int EffectivePagesPerCopy,
    int SheetsPerCopy,
    int TotalPackedPages,
    int TotalSheets,
    double TotalPrice,
    int CalcDupSheets,
    int CalcSingleSheets)
{
    /// <summary>归一后的颜色模式（grayscale / bw / color）。</summary>
    public string ColorMode { get; init; } = ColorModes.Grayscale;
    /// <summary>彩色文件的物理页/张合计（含份数）；非彩色文件为 0。</summary>
    public int ColorPages { get; init; }
    public int ColorSheets { get; init; }
    /// <summary>灰度/黑白文件的物理页/张合计（含份数）；彩色文件为 0。</summary>
    public int BwPages { get; init; }
    public int BwSheets { get; init; }
}

/// <summary>计费/摊纸快照 —— 所有数值直接由 Hn.Core 单一真相计算（无第二套公式）。</summary>
public static class OrderMath
{
    /// <summary>与 Python PRICE_PENDING_LOCAL_EXTS 对齐并加入 M4 新格式（wps/et/rtf/dps/odp）。</summary>
    public static readonly IReadOnlyList<string> PricePendingLocalExtensionsList = new[]
    {
        "doc", "docx", "md", "txt", "csv", "xls", "xlsx", "wps", "et", "rtf", "ppt", "pptx", "dps", "odp",
    };

    public static readonly IReadOnlySet<string> PricePendingLocalExtensions =
        new HashSet<string>(PricePendingLocalExtensionsList, StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string NormalizeColorMode(string? raw) => ColorModes.Normalize(raw);

    public static string NormalizeColorMode(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out var s) ? NormalizeColorMode(s) : ColorModes.Grayscale;

    public static int NormalizePagesPerSheet(object? raw) => NupLayout.NormalizePagesPerSheet(raw);

    public static int NormalizePagesPerSheet(int raw) => NupLayout.NormalizePagesPerSheet(raw);

    public static int NormalizePagesPerSheet(JsonNode? node)
    {
        if (node is null) return 1;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b ? 1 : 1;
            if (v.TryGetValue<int>(out var i)) return NormalizePagesPerSheet((object)i);
            if (v.TryGetValue<long>(out var l)) return NormalizePagesPerSheet((object)l);
            if (v.TryGetValue<double>(out var d)) return NormalizePagesPerSheet((object)d);
            if (v.TryGetValue<decimal>(out var m)) return NormalizePagesPerSheet((object)m);
            if (v.TryGetValue<string>(out var s)) return NormalizePagesPerSheet((object)s);
        }
        return 1;
    }

    /// <summary>对照归一：null→true；bool/数字 0 非 0；字符串 0/false/no/off→false，其它→true。</summary>
    public static bool NormalizeCollate(object? raw)
    {
        if (raw is null || raw is DBNull) return true;
        if (raw is JsonNode node) return NormalizeCollateNode(node);
        switch (raw)
        {
            case bool b: return b;
            case byte or sbyte or short or ushort or int or uint or long or ulong:
                return Convert.ToDecimal(raw, System.Globalization.CultureInfo.InvariantCulture) != 0m;
            case float or double or decimal:
                return Convert.ToDecimal(raw, System.Globalization.CultureInfo.InvariantCulture) != 0m;
            case string s:
                return IsCollateTrueString(s);
            default:
                return true;
        }
    }

    public static bool NormalizeCollate(JsonNode? node) => node is null ? true : NormalizeCollateNode(node);

    private static bool IsCollateTrueString(string s)
    {
        var t = s.Trim().ToLowerInvariant();
        return t is not ("0" or "false" or "no" or "off");
    }

    private static bool NormalizeCollateNode(JsonNode node)
    {
        if (node is not JsonValue jv) return true;
        if (jv.TryGetValue<bool>(out var jb)) return jb;
        if (jv.TryGetValue<string>(out var js)) return IsCollateTrueString(js);
        if (jv.TryGetValue<int>(out var ji)) return ji != 0;
        if (jv.TryGetValue<long>(out var jl)) return jl != 0;
        if (jv.TryGetValue<double>(out var jd)) return jd != 0;
        if (jv.TryGetValue<decimal>(out var jm)) return jm != 0;
        return true;
    }

    /// <summary>
    /// ppt_options 归一为紧凑 JSON object 字符串：接受 object / JSON string / null；
    /// 对象保留原键值；非法/空/非对象 → "{}"。
    /// </summary>
    public static string NormalizePptOptions(JsonNode? node)
    {
        if (node is null) return "{}";
        if (node is JsonObject obj) return obj.ToJsonString(CompactJsonOptions);
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return NormalizePptOptionsString(s);
        return "{}";
    }

    public static string NormalizePptOptionsString(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return "{}";
        try
        {
            return JsonNode.Parse(text) is JsonObject obj ? obj.ToJsonString(CompactJsonOptions) : "{}";
        }
        catch (JsonException)
        {
            return "{}";
        }
    }

    public static string NormalizePptOptionsRaw(object? raw)
    {
        if (raw is null || raw is DBNull) return "{}";
        if (raw is JsonNode node) return NormalizePptOptions(node);
        if (raw is string s) return NormalizePptOptionsString(s);
        if (raw is JsonObject obj) return obj.ToJsonString(CompactJsonOptions);
        return NormalizePptOptionsString(raw.ToString());
    }

    /// <summary>把库里的 ppt_options 字符串解析成 API 输出用对象；解析失败/非对象给 {}。</summary>
    public static JsonObject ParsePptOptions(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return new JsonObject();
        try
        {
            return JsonNode.Parse(text) is JsonObject obj ? (JsonObject)obj.DeepClone() : new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    /// <summary>
    /// 金额是否只是「临时价」：isFree 不待定；pageCount<=0 待定；
    /// 未 verified 且扩展名属于本地待分析类型（或空扩展名）待定；图片/PDF 等可信。
    /// </summary>
    public static bool IsPricePending(string? fileName, int pageCount, int pageCountVerified, bool isFree = false)
    {
        if (isFree) return false;
        if (pageCount <= 0) return true;
        if (pageCountVerified != 0) return false;
        var ext = Path.GetExtension(fileName ?? "").TrimStart('.').ToLowerInvariant();
        if (ext.Length == 0) return true;
        return PricePendingLocalExtensions.Contains(ext);
    }

    public static OrderPriceSnapshot Compute(int pageCount, int copies, string? duplex, string? pageRange, string? simplexPages, decimal simplexPrice, decimal duplexPrice,
        string? colorMode = null, decimal colorSimplexPrice = 0.4m, decimal colorDuplexPrice = 0.6m, int pagesPerSheet = 1)
    {
        var count = Math.Max(0, pageCount);
        var n = Math.Max(1, copies);
        var mode = duplex == "on" ? "on" : "off";
        var cm = NormalizeColorMode(colorMode);
        var nup = NormalizePagesPerSheet((object)pagesPerSheet);
        var rawEffective = count <= 0 ? 0 : PageRange.EffectivePages(pageRange, count);
        int effective, sheetsPerCopy, dup, single;
        if (nup > 1)
        {
            effective = count <= 0 ? 0 : NupLayout.PageCount(rawEffective, nup);
            if (mode == "on" && effective > 1)
            {
                sheetsPerCopy = (effective + 1) / 2;
                dup = effective / 2;
                single = effective % 2;
            }
            else
            {
                sheetsPerCopy = effective;
                dup = 0;
                single = effective;
            }
        }
        else
        {
            effective = rawEffective;
            var selected = count <= 0 ? Array.Empty<int>() : PageRange.SelectedPages(pageRange, count);
            var simplex = count <= 0 ? new HashSet<int>() : PageRange.SimplexPageSet(pageRange, count, simplexPages);
            (dup, single) = mode == "on" ? ManualDuplexPlanner.ChargeUnits(selected, simplex)
                : (0, count <= 0 ? 0 : selected.Count);
            sheetsPerCopy = mode == "on" ? dup + single : (count <= 0 ? 0 : selected.Count);
        }
        var cost = PrintPriceCalculator.CalcCost(count, n, mode, simplexPrice, duplexPrice, pageRange, simplexPages,
            cm, colorSimplexPrice, colorDuplexPrice, nup).Cost;
        var totalPacked = effective * n;
        var totalSheets = sheetsPerCopy * n;
        var isColor = cm == ColorModes.Color;
        return new OrderPriceSnapshot(
            effective,
            sheetsPerCopy,
            totalPacked,
            totalSheets,
            (double)Math.Round(cost, 2, MidpointRounding.AwayFromZero),
            dup,
            single)
        {
            ColorMode = cm,
            ColorPages = isColor ? totalPacked : 0,
            ColorSheets = isColor ? totalSheets : 0,
            BwPages = isColor ? 0 : totalPacked,
            BwSheets = isColor ? 0 : totalSheets,
        };
    }
}
