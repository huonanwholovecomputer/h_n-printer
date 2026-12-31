using System.Globalization;
using System.Text.Json.Nodes;
using Hn.Core.Duplex;
using Hn.Core.Pages;
using Hn.PrintWatch;

namespace Hn.LocalServer;

/// <summary>外部单订正结果（对齐 stats_server.set_external_order_status/meta 的 (ok, code, message, info)）。</summary>
public sealed record ExternalMutationResult(bool Ok, string Code, string Message, JsonObject Info)
{
    public int HttpStatus => Ok ? 200 : Code == "not_found" ? 404 : 400;
}

/// <summary>
/// 本地结算口径（W4b 承接 stats_server.py 的纯函数；不碰 HTTP/不读真实路径）：
///   · 有效页数一律 Hn.Core.Pages.PageRange.Count（唯一实现，对齐 Python printer_config._count_pages_in_range）；
///   · 张数一律 Hn.Core.Duplex.ManualDuplexPlanner.ChargeUnits（唯一实现，对齐 manual_duplex.charge_units）；
///     双面 + simplex_pages 的封面单独打印会各占 1 张单面，绝不另写 ceil(n/2)；
///   · 外部打印账本 payload 对齐 stats_server.build_external_prints_payload（逐键同名）：
///     只纳入监视状态 confirmed；start/end_date 按 detected_at 前 10 位 YYYY-MM-DD；
///     金额用 ExternalPrintRules.AmountFor（未知页数/单双面→null，跳过并计入 skipped，绝不按 0 元算）；
///   · 外部单人工订正只允许终态 sent/pending/failed/cancelled，且只认 confirmed 记录；类型只允许 receive/self。
/// </summary>
public static class SettlementMath
{
    public static double ReadPrice(JsonObject? root, string key, double fallback)
    {
        if (root?[key] is JsonValue value)
        {
            if (value.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
            if (value.TryGetValue<decimal>(out var m)) return (double)m;
            if (value.TryGetValue<int>(out var i)) return i;
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)) return parsed;
        }
        return fallback;
    }

    public static (double SimplexPrice, double DuplexPrice) PricesFromConfig(string? printConfigPath)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(printConfigPath) && File.Exists(printConfigPath))
            {
                var root = JsonNode.Parse(File.ReadAllText(printConfigPath)) as JsonObject;
                return (ReadPrice(root, "simplex_price", 0.2), ReadPrice(root, "duplex_price", 0.3));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
        }
        return (0.2, 0.3);
    }

    /// <summary>有效页数：只调用 PageRange.Count（对齐 _count_pages_in_range；空/非法范围回落整份）。</summary>
    public static int EffectivePages(string? pageRange, int pageCount) => PageRange.Count(pageRange, pageCount);

    /// <summary>每版打印 N 页归一（对齐 printer_config.normalize_pages_per_sheet）：只认 {1,2,4,6,8,16}，其余回落 1。</summary>
    public static int NormalizePagesPerSheet(int pagesPerSheet) =>
        pagesPerSheet is 1 or 2 or 4 or 6 or 8 or 16 ? pagesPerSheet : 1;

    /// <summary>拼版后的物理面数（对齐 printer_config.nup_page_count）：ceil(sourcePages / N)，N=1 原样。</summary>
    public static int NupPageCount(int sourcePages, int pagesPerSheet = 1)
    {
        var pages = Math.Max(0, sourcePages);
        if (pages == 0) return 0;
        var nup = NormalizePagesPerSheet(pagesPerSheet);
        return nup <= 1 ? pages : (pages + nup - 1) / nup;
    }

    /// <summary>
    /// 单个文件的 (有效页数, 张数)：对齐 stats_server._file_sheets。
    ///   · N-up（pages_per_sheet &gt; 1）：先按 ceil(eff / N) 得物理面数；单面或物理面 ≤1 张数=面数，否则 (phys+1)/2；
    ///   · 1 合 1：双面走 _simplex_set + charge_units（封面单面页各占 1 张单面），单面按有效页数。
    /// </summary>
    public static (int EffectivePages, int Sheets) FileSheets(int pageCount, string? duplex, string? pageRange = "", string? simplexPages = "", int pagesPerSheet = 1)
    {
        var eff = EffectivePages(pageRange, pageCount);
        var nup = NormalizePagesPerSheet(pagesPerSheet);
        if (nup > 1 && eff > 0)
        {
            var physical = NupPageCount(eff, nup);
            if (!string.Equals(duplex, "on", StringComparison.Ordinal) || physical <= 1) return (physical, physical);
            return (physical, (physical + 1) / 2);
        }
        if (!string.Equals(duplex, "on", StringComparison.Ordinal)) return (eff, eff);
        var selected = PageRange.SelectedPages(pageRange, pageCount);
        var simplex = PageRange.SimplexPageSet(pageRange, pageCount, simplexPages);
        var (doubleSheets, singleSheets) = ManualDuplexPlanner.ChargeUnits(selected, simplex);
        return (eff, doubleSheets + singleSheets);
    }

    public static (bool Ok, int JobId, string DetectedAt) ParseExternalOrderId(string? orderId)
    {
        var text = orderId ?? "";
        if (!text.StartsWith("ext:", StringComparison.Ordinal)) return (false, 0, "");
        var rest = text[4..];
        var split = rest.IndexOf(':');
        if (split <= 0) return (false, 0, "");
        var jobRaw = rest[..split];
        var detected = rest[(split + 1)..].Trim();
        if (detected.Length == 0 || jobRaw.Length == 0 || !jobRaw.All(char.IsAsciiDigit) || !int.TryParse(jobRaw, NumberStyles.None, CultureInfo.InvariantCulture, out var jobId))
        {
            return (false, 0, "");
        }

        return (true, jobId, detected);
    }

    public static ExternalMutationResult SetExternalOrderStatus(ExternalPrintStore store, string? orderId, string? status, string? by = "", string? at = "")
    {
        ArgumentNullException.ThrowIfNull(store);
        var st = (status ?? "").Trim();
        if (!ExternalPrintConstants.ManualStatuses.Contains(st))
        {
            return new(false, "bad_status", $"不允许订正为「{(st.Length == 0 ? "空" : st)}」（只允许终态：{string.Join(" / ", ExternalPrintConstants.ManualStatuses)}）", new JsonObject());
        }

        var parsed = ParseExternalOrderId(orderId);
        if (!parsed.Ok) return new(false, "bad_order_id", "外部订单号格式非法（应为 ext:<作业号>:<检测时间>）", new JsonObject());
        var items = store.Load(force: true);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (item.JobId != parsed.JobId || !string.Equals(item.DetectedAt, parsed.DetectedAt, StringComparison.Ordinal)) continue;
            if (!string.Equals(item.Status, "confirmed", StringComparison.Ordinal))
            {
                return new(false, "not_confirmed", "该作业还没被确认为已处理，不能订正订单状态", new JsonObject());
            }

            var previous = string.IsNullOrWhiteSpace(item.ManualStatus) ? "sent" : item.ManualStatus;
            var when = string.IsNullOrWhiteSpace(at) ? DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) : at;
            ExternalPrintRecord? updated;
            try { updated = store.SetManualStatus(index, st, (by ?? "").Trim(), when); }
            catch (ArgumentException exception) { return new(false, "bad_status", exception.Message, new JsonObject()); }
            if (updated is null) return new(false, "not_found", "账本里找不到该订单", new JsonObject());
            return new(true, "", "", new JsonObject
            {
                ["order_id"] = $"ext:{parsed.JobId}:{parsed.DetectedAt}",
                ["status"] = st,
                ["previous_status"] = previous,
                ["manual_status_by"] = updated.ManualStatusBy,
                ["manual_status_at"] = updated.ManualStatusAt,
            });
        }

        return new(false, "not_found", "账本里找不到该订单（可能已被清理）", new JsonObject());
    }

    public static ExternalMutationResult SetExternalOrderMeta(ExternalPrintStore store, string? orderId, string? owner = null, string? orderType = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        var hasOwner = owner is not null;
        var hasType = orderType is not null;
        if (!hasOwner && !hasType) return new(false, "bad_request", "没有要修改的字段", new JsonObject());
        if (hasType)
        {
            var ot = (orderType ?? "").Trim();
            if (!ExternalPrintConstants.ManualOrderTypes.Contains(ot))
            {
                return new(false, "bad_type", $"不允许改为「{(ot.Length == 0 ? "空" : ot)}」（只允许：{string.Join(" / ", ExternalPrintConstants.ManualOrderTypes)}）", new JsonObject());
            }
        }

        var parsed = ParseExternalOrderId(orderId);
        if (!parsed.Ok) return new(false, "bad_order_id", "外部订单号格式非法（应为 ext:<作业号>:<检测时间>）", new JsonObject());
        var items = store.Load(force: true);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (item.JobId != parsed.JobId || !string.Equals(item.DetectedAt, parsed.DetectedAt, StringComparison.Ordinal)) continue;
            if (!string.Equals(item.Status, "confirmed", StringComparison.Ordinal))
            {
                return new(false, "not_confirmed", "该作业还没被确认为已处理，不能调整用户/类型", new JsonObject());
            }

            var trimmedOwner = hasOwner ? (owner ?? "").Trim() : null;
            if (trimmedOwner is { Length: > 32 }) trimmedOwner = trimmedOwner[..32];
            var type = hasType ? (orderType ?? "").Trim() : null;
            ExternalPrintRecord? updated;
            try { updated = store.SetManualMeta(index, trimmedOwner, type); }
            catch (ArgumentException exception) { return new(false, "bad_type", exception.Message, new JsonObject()); }
            if (updated is null) return new(false, "not_found", "账本里找不到该订单", new JsonObject());
            return new(true, "", "", new JsonObject
            {
                ["order_id"] = $"ext:{parsed.JobId}:{parsed.DetectedAt}",
                ["owner_name"] = updated.ManualOwner,
                ["order_type"] = updated.ManualType,
            });
        }

        return new(false, "not_found", "账本里找不到该订单（可能已被清理）", new JsonObject());
    }

    public static JsonObject BuildExternalOrderRow(ExternalPrintRecord item, double amount, string ownerName)
    {
        var jobId = item.JobId;
        var detected = item.DetectedAt ?? "";
        var pages = Math.Max(0, item.Pages);
        var copies = item.Copies <= 0 ? 1 : item.Copies;
        var duplex = item.Duplex ?? "";
        var sheets = string.Equals(duplex, "on", StringComparison.Ordinal) ? (pages + 1) / 2 : pages;
        var day = detected.Length >= 10 ? detected[..10].Replace("-", "") : "";
        var clock = detected.Length >= 19 ? detected[11..19].Replace(":", "") : "";
        var orderNumber = day.Length == 8 && clock.Length == 6 ? $"EXT-{day}-{clock}-{jobId}" : $"EXT-{jobId}";
        var manualStatus = ExternalPrintConstants.ManualStatuses.Contains(item.ManualStatus ?? "") ? item.ManualStatus : "";
        var orderStatus = string.IsNullOrEmpty(manualStatus) ? "sent" : manualStatus;
        var manualOwner = (item.ManualOwner ?? "").Trim();
        var manualType = ExternalPrintConstants.ManualOrderTypes.Contains(item.ManualType ?? "") ? item.ManualType : "";
        var rounded = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
        return new JsonObject
        {
            ["order_id"] = $"ext:{jobId}:{detected}",
            ["order_number"] = orderNumber,
            ["created_at"] = detected,
            ["total_price"] = rounded,
            ["total_page_count"] = pages * copies,
            ["total_sheet_count"] = sheets * copies,
            ["owner_name"] = string.IsNullOrEmpty(manualOwner) ? ownerName : manualOwner,
            ["is_admin_print"] = string.Equals(manualType, "self", StringComparison.Ordinal),
            ["manual_owner"] = manualOwner,
            ["manual_type"] = manualType,
            ["source"] = "external",
            ["openid"] = "local",
            ["nickname"] = "",
            ["auto_print"] = false,
            ["schedule_mode"] = null,
            ["delivery_enabled"] = false,
            ["urgency"] = "低",
            ["cover_page"] = false,
            ["status"] = orderStatus,
            ["manual_status_by"] = item.ManualStatusBy ?? "",
            ["manual_status_at"] = item.ManualStatusAt ?? "",
            ["unsynced"] = false,
            ["sync_status"] = "synced",
            ["external"] = true,
            ["printer_name"] = item.Printer ?? "",
            ["files"] = new JsonArray(new JsonObject
            {
                ["id"] = $"ext-{jobId}",
                ["file_name"] = item.Document ?? "",
                ["copies"] = copies,
                ["page_count"] = pages,
                ["duplex"] = duplex,
                ["page_range"] = "",
                ["total_price"] = rounded,
                ["status"] = orderStatus,
                ["manual_status_by"] = item.ManualStatusBy ?? "",
                ["manual_status_at"] = item.ManualStatusAt ?? "",
                ["is_free"] = false,
                ["effective_pages"] = pages,
                ["sheets"] = sheets,
                ["total_pages"] = pages * copies,
                ["total_sheets"] = sheets * copies,
            }),
        };
    }

    public static JsonObject MostUsedPrinter(IReadOnlyList<ExternalPrintRecord> items)
    {
        var tally = new Dictionary<string, (int Pages, int Orders)>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (!string.Equals(item.Status, "confirmed", StringComparison.Ordinal) || item.PrinterVirtual) continue;
            var name = (item.Printer ?? "").Trim();
            if (name.Length == 0) continue;
            var (pages, orders) = tally.TryGetValue(name, out var row) ? row : (0, 0);
            tally[name] = (pages + Math.Max(0, item.Pages), orders + 1);
        }

        if (tally.Count == 0) return new JsonObject();
        var best = tally.OrderByDescending(pair => pair.Value.Pages).ThenByDescending(pair => pair.Value.Orders).ThenByDescending(pair => pair.Key, StringComparer.Ordinal).First();
        return new JsonObject { ["name"] = best.Key, ["pages"] = best.Value.Pages, ["orders"] = best.Value.Orders };
    }

    public static (List<JsonObject> Orders, int Skipped) BuildExternalOrders(IReadOnlyList<ExternalPrintRecord> items, double simplexPrice, double duplexPrice, string ownerName = "", string startDate = "", string endDate = "")
    {
        var orders = new List<JsonObject>();
        var skipped = 0;
        var start = (startDate ?? "").Trim();
        var end = (endDate ?? "").Trim();
        foreach (var item in items)
        {
            if (!string.Equals(item.Status, "confirmed", StringComparison.Ordinal)) continue;
            var detected = item.DetectedAt ?? "";
            var day = detected.Length >= 10 ? detected[..10] : "";
            if (start.Length > 0 && string.CompareOrdinal(day, start) < 0) continue;
            if (end.Length > 0 && string.CompareOrdinal(day, end) > 0) continue;
            var amount = ExternalPrintRules.AmountFor(item, simplexPrice, duplexPrice);
            if (amount is null) { skipped++; continue; }
            orders.Add(BuildExternalOrderRow(item, amount.Value, ownerName ?? ""));
        }

        orders = orders.OrderByDescending(order => order["created_at"]?.GetValue<string>() ?? "", StringComparer.Ordinal).ToList();
        return (orders, skipped);
    }

    public static JsonObject BuildExternalPrintsPayload(IReadOnlyList<ExternalPrintRecord> items, double simplexPrice, double duplexPrice, string ownerName = "", string startDate = "", string endDate = "")
    {
        var (orders, skipped) = BuildExternalOrders(items, simplexPrice, duplexPrice, ownerName, startDate, endDate);
        return new JsonObject
        {
            ["success"] = true,
            ["orders"] = new JsonArray(orders.ToArray<JsonNode?>()),
            ["count"] = orders.Count,
            ["skipped"] = skipped,
            ["simplex_price"] = simplexPrice,
            ["duplex_price"] = duplexPrice,
            ["owner_name"] = ownerName ?? "",
            ["default_printer"] = MostUsedPrinter(items),
        };
    }
}
