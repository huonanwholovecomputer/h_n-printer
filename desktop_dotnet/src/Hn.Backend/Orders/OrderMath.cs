using Hn.Core.Duplex;
using Hn.Core.Pages;
using Hn.Core.Pricing;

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
    int CalcSingleSheets);

/// <summary>计费/摊纸快照 —— 所有数值直接由 Hn.Core 单一真相计算（无第二套公式）。</summary>
public static class OrderMath
{
    public static OrderPriceSnapshot Compute(int pageCount, int copies, string? duplex, string? pageRange, string? simplexPages, decimal simplexPrice, decimal duplexPrice)
    {
        var count = Math.Max(0, pageCount);
        var n = Math.Max(1, copies);
        var mode = duplex == "on" ? "on" : "off";
        var effective = count <= 0 ? 0 : PageRange.EffectivePages(pageRange, count);
        var selected = count <= 0 ? Array.Empty<int>() : PageRange.SelectedPages(pageRange, count);
        var simplex = count <= 0 ? new HashSet<int>() : PageRange.SimplexPageSet(pageRange, count, simplexPages);
        var (dup, single) = mode == "on" ? ManualDuplexPlanner.ChargeUnits(selected, simplex)
            : (0, count <= 0 ? 0 : selected.Count);
        var sheetsPerCopy = mode == "on" ? dup + single : (count <= 0 ? 0 : selected.Count);
        var cost = PrintPriceCalculator.CalcCost(count, n, mode, simplexPrice, duplexPrice, pageRange, simplexPages).Cost;
        return new OrderPriceSnapshot(
            effective,
            sheetsPerCopy,
            effective * n,
            sheetsPerCopy * n,
            (double)Math.Round(cost, 2, MidpointRounding.AwayFromZero),
            dup,
            single);
    }
}
