using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Files;
using Hn.Backend.Orders;
using Hn.Backend.Users;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Settlement;

/// <summary>
/// 定价与结算剩余域：财务配置、收支/归属/月度统计、用户月度页数、管理员订单视图与本地缩略图边界。
/// 所有页数/张数/金额快照只调用 OrderMath → Hn.Core，不在后端重复实现口径。
/// </summary>
public sealed class SettlementService
{
    private sealed class OwnerAgg
    {
        public int Orders, Own, Acc, OwnFiles, AccFiles;
        public long OwnPages, AccPages;
        public double OwnRev, AccRev;
    }

    private sealed class MonthAgg { public int Orders, Files; public double Revenue; }

    private static readonly string[] DefaultStatuses = { "sent", "printing", "queued", "failed", "timeout", "offline_unknown" };
    private static readonly HashSet<string> LegacyPreviewableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".pdf",
        ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
    };
    private readonly SqliteConnectionFactory _factory;
    private readonly TimeProvider _time;
    private readonly BackendOptions _options;

    public SettlementService(SqliteConnectionFactory factory, TimeProvider time, BackendOptions options)
    {
        _factory = factory;
        _time = time;
        _options = options;
    }

    private DateTime NowLocal => _time.GetUtcNow().ToOffset(OrderLifecycleService.ChinaOffset).DateTime;
    private static ServiceResult Ok(JsonObject b) => new(200, b);
    private static ServiceResult Fail(int status, string message, string? code = null)
    {
        var b = new JsonObject { ["success"] = false, ["message"] = message };
        if (!string.IsNullOrEmpty(code)) b["code"] = code;
        return new(status, b);
    }

    private (decimal Simplex, decimal Duplex, decimal ColorSimplex, decimal ColorDuplex) ReadPrices()
    {
        decimal sp = 0.2m, dp = 0.3m, csp = 0.4m, cdp = 0.6m;
        try
        {
            if (File.Exists(_options.PricingPath))
            {
                var node = JsonNode.Parse(File.ReadAllText(_options.PricingPath)) as JsonObject;
                if (node is not null)
                {
                    if (decimal.TryParse(JsonRead.Str(node, "simplex_price", "0.2"), NumberStyles.Number, CultureInfo.InvariantCulture, out var s) && s > 0 && s <= 1000) sp = s;
                    if (decimal.TryParse(JsonRead.Str(node, "duplex_price", "0.3"), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d > 0 && d <= 1000) dp = d;
                    if (decimal.TryParse(JsonRead.Str(node, "color_simplex_price", "0.4"), NumberStyles.Number, CultureInfo.InvariantCulture, out var cs) && cs > 0 && cs <= 1000) csp = cs;
                    if (decimal.TryParse(JsonRead.Str(node, "color_duplex_price", "0.6"), NumberStyles.Number, CultureInfo.InvariantCulture, out var cd) && cd > 0 && cd <= 1000) cdp = cd;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return (sp, dp, csp, cdp);
    }

    // ==================== finance config ====================

    public async Task<ServiceResult> GetFinanceConfigAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var q = conn.CreateCommand();
        q.CommandText = "SELECT data, COALESCE(rev,0) FROM finance_config WHERE id=1";
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return Ok(new JsonObject { ["success"] = true, ["data"] = null, ["server_version"] = 0 });
        var raw = r.GetString(0);
        var rev = r.GetInt32(1);
        if (string.IsNullOrEmpty(raw)) return Ok(new JsonObject { ["success"] = true, ["data"] = null, ["server_version"] = rev });
        try
        {
            var data = JsonNode.Parse(raw);
            return Ok(new JsonObject { ["success"] = true, ["data"] = data?.DeepClone(), ["server_version"] = rev });
        }
        catch (JsonException)
        {
            return Fail(500, "配置数据损坏");
        }
    }

    public async Task<ServiceResult> SaveFinanceConfigAsync(JsonObject body, CancellationToken ct = default)
    {
        if (!body.TryGetPropertyValue("data", out var payload) || payload is null) return Fail(400, "缺少 data");
        // FlexibleJson：data 可为任意合法 JSON 值（对象/数组/标量）；对象才处理 _filepath/meta.version。
        var stored = payload.DeepClone();
        if (stored is JsonObject dataObj) dataObj.Remove("_filepath");
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        int curRev = 0;
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT COALESCE(rev,0) FROM finance_config WHERE id=1";
            var v = await q.ExecuteScalarAsync(ct);
            if (v is not null && v is not DBNull) curRev = Convert.ToInt32(v, CultureInfo.InvariantCulture);
        }
        var newRev = curRev + 1;
        if (stored is JsonObject objWithMeta && objWithMeta["meta"] is JsonObject meta) meta["version"] = newRev;
        var json = stored.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO finance_config (id, data, updated_at, rev) VALUES (1, $d, $u, 1)
            ON CONFLICT(id) DO UPDATE SET data=excluded.data, updated_at=excluded.updated_at, rev=COALESCE(finance_config.rev,0)+1
            """;
        cmd.Parameters.AddWithValue("$d", json);
        cmd.Parameters.AddWithValue("$u", NowLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(ct);
        await using var rq = conn.CreateCommand();
        rq.Transaction = tx;
        rq.CommandText = "SELECT COALESCE(rev,0) FROM finance_config WHERE id=1";
        var rev = Convert.ToInt32(await rq.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await tx.CommitAsync(ct);
        return Ok(new JsonObject { ["success"] = true, ["server_version"] = rev, ["message"] = "配置已保存" });
    }

    // ==================== admin recent orders / limit ====================

    private static bool TryParseDate(string? raw, out DateTime dt)
        => DateTime.TryParseExact((raw ?? "").Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt);

    private static List<string> ParseStatuses(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DefaultStatuses.ToList();
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).Where(s => s.Length <= 32).ToList();
    }

    private async Task<List<string>> QueryAllowedStatusesAsync(SqliteConnection conn, string? raw, CancellationToken ct)
    {
        var list = ParseStatuses(raw);
        var known = new HashSet<string>(new[] { "reserved", "queued", "printing", "accepted", "sent", "failed", "timeout", "canceled", "abandoned", "rejected", "waiting", "downloading", "scheduled", "offline_unknown" }, StringComparer.Ordinal);
        return list.Where(known.Contains).ToList();
    }

    private sealed class OrderRow
    {
        public long Id;
        public string OrderNumber = "", Source = "", Openid = "", Status = "", CreatedAt = "", Owner = "", Remark = "";
        public string ScheduledAt = "", PrintStartedAt = "", ReceivedClient = "", ManualStatusBy = "", ManualStatusAt = "", ManualUserBy = "", ManualUserAt = "";
        public string DeliveryLocation = "", Urgency = "低", PickupAddress = "", DuplexStage = "", DuplexNote = "", CoverageSource = "", ScheduleMode = "now";
        public double TotalPrice, DeliveryPercentage, UrgencyPrice, CoverPagePrice, CoverageAvg, CoverageEquiv;
        public int CoverPage, CoveragePages, CoverageEstimatedPages;
        public bool IsAdminPrint, DeliveryEnabled, AutoPrint;
    }

    private static OrderRow ReadRow(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), OrderNumber = r.IsDBNull(1) ? "" : r.GetString(1), Source = r.IsDBNull(2) ? "" : r.GetString(2),
        Openid = r.IsDBNull(3) ? "" : r.GetString(3), Status = r.IsDBNull(4) ? "" : r.GetString(4), TotalPrice = r.IsDBNull(5) ? 0 : r.GetDouble(5),
        CreatedAt = r.IsDBNull(6) ? "" : r.GetString(6), DeliveryEnabled = !r.IsDBNull(7) && r.GetInt32(7) != 0,
        DeliveryLocation = r.IsDBNull(8) ? "" : r.GetString(8), Urgency = r.IsDBNull(9) ? "低" : r.GetString(9),
        CoverPage = r.IsDBNull(10) ? 0 : r.GetInt32(10), Owner = r.IsDBNull(11) ? "" : r.GetString(11),
        IsAdminPrint = !r.IsDBNull(12) && r.GetInt32(12) != 0, AutoPrint = !r.IsDBNull(13) && r.GetInt32(13) != 0,
        Remark = r.IsDBNull(14) ? "" : r.GetString(14), PrintStartedAt = r.IsDBNull(15) ? "" : r.GetString(15),
        ReceivedClient = r.IsDBNull(16) ? "" : r.GetString(16), DeliveryPercentage = r.IsDBNull(17) ? 0 : r.GetDouble(17),
        UrgencyPrice = r.IsDBNull(18) ? 0 : r.GetDouble(18), CoverPagePrice = r.IsDBNull(19) ? 0 : r.GetDouble(19),
        PickupAddress = r.IsDBNull(20) ? "" : r.GetString(20), ManualStatusBy = r.IsDBNull(21) ? "" : r.GetString(21),
        ManualStatusAt = r.IsDBNull(22) ? "" : r.GetString(22), ManualUserBy = r.IsDBNull(23) ? "" : r.GetString(23),
        ManualUserAt = r.IsDBNull(24) ? "" : r.GetString(24), DuplexStage = r.IsDBNull(25) ? "" : r.GetString(25),
        DuplexNote = r.IsDBNull(26) ? "" : r.GetString(26), CoverageAvg = r.IsDBNull(27) ? 0 : r.GetDouble(27),
        CoverageEquiv = r.IsDBNull(28) ? 0 : r.GetDouble(28), CoveragePages = r.IsDBNull(29) ? 0 : r.GetInt32(29),
        CoverageSource = r.IsDBNull(30) ? "" : r.GetString(30), ScheduledAt = r.IsDBNull(31) ? "" : r.GetString(31),
        ScheduleMode = r.FieldCount > 32 && !r.IsDBNull(32) ? r.GetString(32) : "now",
        CoverageEstimatedPages = r.FieldCount > 33 && !r.IsDBNull(33) ? r.GetInt32(33) : 0,
    };

    private async Task<Dictionary<long, List<JsonObject>>> LoadFileRowsAsync(SqliteConnection conn, IEnumerable<long> ids, string? childStatusFilter, CancellationToken ct)
    {
        var map = new Dictionary<long, List<JsonObject>>();
        var idList = ids.Distinct().ToList();
        if (idList.Count == 0) return map;
        var (sp, dp, csp, cdp) = ReadPrices();
        var placeholders = string.Join(",", idList.Select((_, i) => "$p" + i));
        await using var q = conn.CreateCommand();
        q.CommandText = ("""
            SELECT order_id, id, file_name, COALESCE(copies,1), COALESCE(page_count,0), COALESCE(duplex,'on'), COALESCE(page_range,''),
                   COALESCE(simplex_pages,''), COALESCE(status,''), COALESCE(total_price,0), COALESCE(is_free,0), COALESCE(reject_reason,''), COALESCE(created_at,''),
                   CASE WHEN COALESCE(file_id,'')<>'' AND (EXISTS(SELECT 1 FROM file_previews p WHERE p.file_id=order_files.file_id)
                                                             OR EXISTS(SELECT 1 FROM cloud_file_thumbs t WHERE t.file_id=order_files.file_id)) THEN 1
                        WHEN COALESCE(file_id,'')='' AND EXISTS(SELECT 1 FROM local_order_thumbs lt JOIN orders o2 ON o2.order_number=lt.order_number
                                                                WHERE o2.id=order_files.order_id AND lower(trim(lt.file_name))=lower(trim(order_files.file_name))) THEN 1
                        ELSE 0 END,
                   COALESCE(color_mode,'grayscale'), COALESCE("collate",1), COALESCE(pages_per_sheet,1), COALESCE(ppt_options,'{}'),
                   COALESCE(page_count_verified,1), COALESCE(md_engine,''), COALESCE(file_id,''), COALESCE(blank_tail_exclude,0),
                   COALESCE((SELECT order_number FROM orders WHERE orders.id=order_files.order_id),'')
            FROM order_files WHERE order_id IN ({placeholders}) ORDER BY order_id, sort_index, id
            """).Replace("{placeholders}", placeholders);
        for (var i = 0; i < idList.Count; i++) q.Parameters.AddWithValue("$p" + i, idList[i]);
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var status = r.GetString(8);
            if (childStatusFilter is not null && status != childStatusFilter) continue;
            var oid = r.GetInt64(0);
            var fileName = r.GetString(2);
            var pc = r.GetInt32(4); var copies = r.GetInt32(3); var dx = r.GetString(5); var pr = r.GetString(6); var sim = r.GetString(7);
            var isFree = r.GetInt32(10) != 0;
            var colorMode = OrderMath.NormalizeColorMode(r.IsDBNull(14) ? "" : r.GetString(14));
            var collate = OrderMath.NormalizeCollate(r.IsDBNull(15) ? 1 : r.GetInt32(15));
            var pagesPerSheet = OrderMath.NormalizePagesPerSheet(r.IsDBNull(16) ? 1 : r.GetInt32(16));
            var pptJson = r.IsDBNull(17) ? "{}" : r.GetString(17);
            var verified = r.IsDBNull(18) || r.GetInt32(18) != 0;
            var mdEngine = r.IsDBNull(19) ? "" : r.GetString(19);
            var fileId = r.IsDBNull(20) ? "" : r.GetString(20);
            var hasPreview = r.GetInt32(13) != 0;
            if (!hasPreview && fileId.Length > 0 && IsLegacyPreviewableFileName(fileName)) hasPreview = true;
            if (!hasPreview && fileId.Length == 0)
            {
                var orderNumber = r.IsDBNull(22) ? "" : r.GetString(22);
                if (orderNumber.Length > 0 && ThumbnailService.LocalThumbExistsOnDisk(_options, orderNumber, fileName, 1))
                    hasPreview = true;
            }
            var snap = OrderMath.Compute(pc, copies, dx, pr, sim, sp, dp, colorMode, csp, cdp, pagesPerSheet);
            if (!map.TryGetValue(oid, out var list)) map[oid] = list = new List<JsonObject>();
            list.Add(new JsonObject
            {
                ["id"] = r.GetInt64(1), ["file_id"] = fileId, ["file_name"] = fileName, ["copies"] = copies, ["page_count"] = pc, ["raw_page_count"] = pc,
                ["duplex"] = dx, ["duplex_label"] = dx == "on" ? "双面" : "单面", ["page_range"] = pr, ["simplex_pages"] = sim, ["status"] = status,
                ["color_mode"] = colorMode, ["collate"] = collate, ["is_collated"] = collate, ["pages_per_sheet"] = pagesPerSheet,
                ["ppt_options"] = OrderMath.ParsePptOptions(pptJson), ["ppt_options_json"] = pptJson,
                ["has_color"] = colorMode == "color",
                ["price_pending"] = OrderMath.IsPricePending(fileName, pc, verified ? 1 : 0, isFree),
                ["total_price"] = Math.Round(r.GetDouble(9), 2), ["calc_price"] = snap.TotalPrice,
                ["is_free"] = isFree, ["reject_reason"] = r.GetString(11), ["created_at"] = r.GetString(12),
                ["md_engine"] = mdEngine, ["blank_tail_exclude"] = r.IsDBNull(21) ? false : r.GetInt32(21) != 0,
                ["effective_pages"] = snap.EffectivePagesPerCopy, ["sheets"] = snap.SheetsPerCopy,
                ["total_pages"] = snap.TotalPackedPages, ["total_sheets"] = snap.TotalSheets,
                ["calc_dup_sheets"] = snap.CalcDupSheets, ["calc_single_sheets"] = snap.CalcSingleSheets,
                ["has_preview"] = hasPreview,
            });
        }
        return map;
    }

    private static bool IsLegacyPreviewableFileName(string? name)
        => LegacyPreviewableExtensions.Contains(Path.GetExtension((name ?? "").Trim()));

    public Task<(ServiceResult Result, List<JsonObject> Orders)> StatisticsRevenueAsync(string? start, string? end, string? status, CancellationToken ct = default)
        => StatisticsInternalAsync(start, end, status, ct);

    private async Task<(ServiceResult Result, List<JsonObject> Orders)> StatisticsInternalAsync(string? start, string? end, string? status, CancellationToken ct)
    {
        if (!TryParseDate(start, out var sd) || !TryParseDate(end, out var ed)) return (Fail(400, "缺少 start_date 或 end_date 参数"), new List<JsonObject>());
        if (ed < sd) return (Fail(400, "end_date 不能早于 start_date"), new List<JsonObject>());
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var allowed = await QueryAllowedStatusesAsync(conn, status, ct);
        if (allowed.Count == 0) return (Fail(400, "status 不合法"), new List<JsonObject>());
        var rows = new List<OrderRow>();
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = """
                SELECT o.id, o.order_number, o.source, o.openid, o.status, o.total_price, o.created_at, o.delivery_enabled,
                       o.delivery_location, o.urgency, o.cover_page, o.owner_name, o.is_admin_print, o.auto_print, o.remark,
                       o.print_started_at, o.received_client, o.delivery_percentage, o.urgency_price, o.cover_page_price,
                       o.pickup_address, o.manual_status_by, o.manual_status_at, o.manual_user_by, o.manual_user_at,
                       o.duplex_stage, o.duplex_note, o.coverage_avg, o.coverage_equiv, o.coverage_pages, o.coverage_source, o.scheduled_at,
                       COALESCE(o.schedule_mode,'now'), (SELECT COALESCE(SUM(r.estimated_pages),0) FROM print_runs r WHERE r.order_id=o.id)
                FROM orders o WHERE o.created_at >= $s AND o.created_at <= $e
                ORDER BY o.created_at DESC, o.id DESC
                """;
            q.Parameters.AddWithValue("$s", sd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " 00:00:00");
            q.Parameters.AddWithValue("$e", ed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " 23:59:59");
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var row = ReadRow(r);
                if (allowed.Contains(row.Status)) rows.Add(row);
            }
        }
        var filesByOrder = await LoadFileRowsAsync(conn, rows.Select(r => r.Id), null, ct);
        var profiles = new Dictionary<string, (string Nick, string Avatar)>(StringComparer.Ordinal);
        var openids = rows.Select(r => r.Openid).Where(s => s.Length > 0).Distinct().ToList();
        if (openids.Count > 0)
        {
            var ph = string.Join(",", openids.Select((_, i) => "$u" + i));
            await using var uq = conn.CreateCommand();
            uq.CommandText = $"SELECT openid, COALESCE(nickname,''), COALESCE(avatar_path,'') FROM users WHERE openid IN ({ph})";
            for (var i = 0; i < openids.Count; i++) uq.Parameters.AddWithValue("$u" + i, openids[i]);
            await using var ur = await uq.ExecuteReaderAsync(ct);
            while (await ur.ReadAsync(ct)) profiles[ur.GetString(0)] = (ur.GetString(1), ur.GetString(2));
        }
        var summary = new Dictionary<string, object>
        {
            ["total"] = 0.0, ["wechat"] = 0.0, ["app"] = 0.0, ["local"] = 0.0,
            ["wechat_orders"] = 0, ["app_orders"] = 0, ["local_orders"] = 0,
            ["wechat_files"] = 0, ["app_files"] = 0, ["local_files"] = 0,
            ["total_pages"] = 0, ["wechat_pages"] = 0, ["app_pages"] = 0, ["local_pages"] = 0,
            ["color_pages"] = 0, ["color_sheets"] = 0, ["color_revenue"] = 0.0,
            ["bw_pages"] = 0, ["bw_sheets"] = 0,
        };
        var byUser = new Dictionary<string, (double Revenue, int Orders, int Wechat, int App, int Files, long Pages, string Nick, string Avatar)>(StringComparer.Ordinal);
        var ordersJson = new List<JsonObject>();
        foreach (var row in rows)
        {
            var files = filesByOrder.TryGetValue(row.Id, out var fs) ? fs : new List<JsonObject>();
            var agg = OrderStatusRules.Aggregate(files.Select(f => f["status"]!.GetValue<string>())) ?? row.Status;
            double revenue = 0, receivable = 0;
            int freeFiles = 0;
            double savedFileSum = 0;
            foreach (var f in files)
            {
                var saved = f["total_price"]!.GetValue<double>();
                savedFileSum += saved;
                if (f["is_free"]!.GetValue<bool>()) freeFiles++;
                if (row.IsAdminPrint) continue;
                var st = f["status"]!.GetValue<string>();
                if (st == "sent") revenue += saved;
                else if (st is not ("canceled" or "abandoned" or "rejected" or "failed" or "timeout")) receivable += saved;
            }
            var extra = Math.Max(0, row.TotalPrice - savedFileSum);
            if (extra > 0 && !row.IsAdminPrint && files.Count > 0)
            {
                var active = files.Where(f => f["status"]!.GetValue<string>() is "sent" or not ("canceled" or "abandoned" or "rejected" or "failed" or "timeout")).ToList();
                if (active.Count > 0)
                {
                    if (active.All(f => f["status"]!.GetValue<string>() == "sent")) revenue += extra;
                    else receivable += extra;
                }
            }
            revenue = Math.Round(revenue, 2, MidpointRounding.AwayFromZero);
            receivable = Math.Round(receivable, 2, MidpointRounding.AwayFromZero);
            int totalPages = files.Sum(f => f["total_pages"]!.GetValue<int>());
            int totalSheets = files.Sum(f => f["total_sheets"]!.GetValue<int>());
            int colorPages = 0, colorSheets = 0, bwPages = 0, bwSheets = 0;
            bool hasColor = false, pricePending = false;
            double colorRevenue = 0;
            foreach (var f in files)
            {
                var fcm = f["color_mode"]?.GetValue<string>() ?? "grayscale";
                var fPages = f["total_pages"]?.GetValue<int>() ?? 0;
                var fSheets = f["total_sheets"]?.GetValue<int>() ?? 0;
                if (fcm == "color")
                {
                    hasColor = true;
                    colorPages += fPages; colorSheets += fSheets;
                }
                else
                {
                    bwPages += fPages; bwSheets += fSheets;
                }
                if (f["price_pending"]?.GetValue<bool>() == true) pricePending = true;
                var fst = f["status"]?.GetValue<string>() ?? "";
                if (!row.IsAdminPrint && fcm == "color" && fst is not ("canceled" or "abandoned" or "rejected" or "failed" or "timeout"))
                    colorRevenue += f["total_price"]?.GetValue<double>() ?? 0;
            }
            var prof = profiles.TryGetValue(row.Openid, out var p) ? p : ("", "");
            var src = row.Source is "wechat" or "app" or "local" ? row.Source : "wechat";
            double rev = revenue + receivable;
            summary["total"] = Math.Round((double)summary["total"] + rev, 2);
            summary[src] = Math.Round((double)summary[src] + rev, 2);
            foreach (var k in new[] { $"{src}_orders", $"{src}_files", $"{src}_pages", "total_pages" })
            {
                var inc = k.EndsWith("orders", StringComparison.Ordinal) ? 1 : k.EndsWith("files", StringComparison.Ordinal) ? files.Count : totalPages;
                summary[k] = (int)summary[k] + inc;
            }
            summary["color_pages"] = (int)summary["color_pages"] + colorPages;
            summary["color_sheets"] = (int)summary["color_sheets"] + colorSheets;
            summary["bw_pages"] = (int)summary["bw_pages"] + bwPages;
            summary["bw_sheets"] = (int)summary["bw_sheets"] + bwSheets;
            summary["color_revenue"] = Math.Round((double)summary["color_revenue"] + colorRevenue, 2);
            if (row.Openid.Length > 0 && row.Openid != "local")
            {
                var u = byUser.TryGetValue(row.Openid, out var existing) ? existing : (0, 0, 0, 0, 0, 0L, prof.Item1, prof.Item2);
                u.Revenue += rev; u.Orders += 1; u.Files += files.Count; u.Pages += totalPages;
                if (src == "wechat") u.Wechat += 1; else if (src == "app") u.App += 1;
                u.Nick = prof.Item1; u.Avatar = prof.Item2;
                byUser[row.Openid] = u;
            }
            var reason = files.Select(f => f["reject_reason"]?.GetValue<string>() ?? "").FirstOrDefault(x => x.Length > 0)
                ?? (agg == "canceled" ? "用户取消了该订单" : agg == "failed" ? "打印失败" : "");
            var firstFile = files.Count > 0 ? files[0] : null;
            var orderColorMode = hasColor ? "color" : (firstFile?["color_mode"]?.GetValue<string>() ?? "grayscale");
            var orderCollate = firstFile?["collate"]?.GetValue<bool>() ?? true;
            var orderNup = firstFile?["pages_per_sheet"]?.GetValue<int>() ?? 1;
            var orderPpt = firstFile?["ppt_options"] is JsonObject po ? (JsonObject)po.DeepClone() : new JsonObject();
            var orderPptJson = firstFile?["ppt_options_json"]?.GetValue<string>() ?? "{}";
            var orderJson = new JsonObject
            {
                ["order_id"] = row.Id, ["order_number"] = row.OrderNumber, ["source"] = src, ["openid"] = row.Openid,
                ["nickname"] = prof.Item1, ["avatar_url"] = string.IsNullOrEmpty(prof.Item2) ? "" : $"/api/avatar?openid={Uri.EscapeDataString(row.Openid)}",
                ["status"] = agg, ["total_price"] = Math.Round(row.TotalPrice, 2), ["created_at"] = row.CreatedAt,
                ["owner_name"] = row.Owner, ["is_admin_print"] = row.IsAdminPrint, ["delivery_enabled"] = row.DeliveryEnabled,
                ["delivery_location"] = row.DeliveryLocation, ["delivery_percentage"] = row.DeliveryPercentage, ["urgency"] = row.Urgency,
                ["urgency_price"] = row.UrgencyPrice, ["cover_page"] = row.CoverPage > 0, ["cover_page_price"] = row.CoverPagePrice,
                ["pickup_address"] = row.PickupAddress, ["remark"] = row.Remark, ["auto_print"] = row.AutoPrint,
                ["schedule_mode"] = row.ScheduleMode, ["scheduled_at"] = row.ScheduledAt, ["print_started_at"] = row.PrintStartedAt,
                ["wait_seconds"] = WaitSeconds(row.CreatedAt, row.PrintStartedAt), ["received_client"] = row.ReceivedClient,
                ["received_label"] = row.ReceivedClient.Length == 0 ? "—" : $"设备（{row.ReceivedClient}）",
                ["files_count"] = files.Count, ["total_page_count"] = totalPages, ["total_sheet_count"] = totalSheets,
                ["total_pages"] = totalPages, ["total_sheets"] = totalSheets,
                ["color_pages"] = colorPages, ["color_sheets"] = colorSheets, ["bw_pages"] = bwPages, ["bw_sheets"] = bwSheets,
                ["has_color"] = hasColor, ["price_pending"] = pricePending, ["color_mode"] = orderColorMode,
                ["collate"] = orderCollate, ["is_collated"] = orderCollate, ["pages_per_sheet"] = orderNup,
                ["ppt_options"] = orderPpt, ["ppt_options_json"] = orderPptJson,
                ["coverage_avg"] = Math.Round(row.CoverageAvg, 2), ["coverage_equiv"] = Math.Round(row.CoverageEquiv, 2),
                ["coverage_pages"] = row.CoveragePages, ["coverage_source"] = row.CoverageSource, ["coverage_estimated_pages"] = row.CoverageEstimatedPages,
                ["revenue"] = revenue, ["receivable"] = receivable, ["free_files"] = freeFiles,
                ["status_reason"] = reason, ["manual_status_by"] = row.ManualStatusBy, ["manual_status_at"] = row.ManualStatusAt,
                ["manual_user_by"] = row.ManualUserBy, ["manual_user_at"] = row.ManualUserAt,
                ["duplex_stage"] = row.DuplexStage, ["duplex_note"] = row.DuplexNote,
                ["files"] = new JsonArray(files.Select(f => f.DeepClone()).ToArray()),
            };
            ordersJson.Add(orderJson);
        }
        var usersArr = new JsonArray();
        foreach (var kv in byUser.OrderByDescending(k => k.Value.Revenue))
        {
            var u = kv.Value;
            usersArr.Add(new JsonObject
            {
                ["openid"] = kv.Key, ["nickname"] = u.Nick, ["avatar_url"] = string.IsNullOrEmpty(u.Avatar) ? "" : $"/api/avatar?openid={Uri.EscapeDataString(kv.Key)}",
                ["revenue"] = Math.Round(u.Revenue, 2), ["order_count"] = u.Orders, ["wechat_orders"] = u.Wechat,
                ["app_orders"] = u.App, ["file_count"] = u.Files, ["total_pages"] = u.Pages,
            });
        }
        var assignable = new JsonArray();
        await using (var aq = conn.CreateCommand())
        {
            aq.CommandText = "SELECT openid, COALESCE(nickname,''), COALESCE(role,'guest') FROM users WHERE openid<>'' AND openid<>'local' AND substr(openid,1,4)<>'dev_' AND (removed_at IS NULL OR removed_at='') ORDER BY nickname COLLATE NOCASE, openid LIMIT 500";
            await using var ar = await aq.ExecuteReaderAsync(ct);
            while (await ar.ReadAsync(ct))
                assignable.Add(new JsonObject { ["openid"] = ar.GetString(0), ["nickname"] = ar.GetString(1), ["role"] = ar.GetString(2) });
        }
        var result = new JsonObject
        {
            ["success"] = true,
            ["data"] = new JsonObject
            {
                ["period"] = new JsonObject { ["start"] = sd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["end"] = ed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
                ["revenue_summary"] = JsonSerializer.SerializeToNode(summary),
                ["by_user"] = usersArr,
                ["orders"] = new JsonArray(ordersJson.ToArray()),
                ["assignable_users"] = assignable,
            },
        };
        return (Ok(result), ordersJson);
    }

    private double? WaitSeconds(string createdAt, string startedAt)
    {
        if (!DateTime.TryParseExact(createdAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var made)) return null;
        var end = DateTime.TryParseExact(startedAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var started)
            ? started : NowLocal;
        return Math.Max(0, Math.Round((end - made).TotalSeconds, 1));
    }

    public async Task<ServiceResult> StatisticsOwnersAsync(string? start, string? end, string? status, CancellationToken ct = default)
    {
        var (res, orders) = await StatisticsInternalAsync(start, end, status, ct);
        if (res.Status != 200) return res;
        var owners = new Dictionary<string, OwnerAgg>(StringComparer.Ordinal);
        foreach (var o in orders)
        {
            var name = o["owner_name"]!.GetValue<string>().Trim();
            if (name.Length == 0) name = "未归属";
            var isOwn = o["is_admin_print"]!.GetValue<bool>();
            var files = o["files"]!.AsArray();
            if (!owners.TryGetValue(name, out var cur)) owners[name] = cur = new OwnerAgg();
            cur.Orders += 1;
            var pages = files.Where(f => f!["status"]!.GetValue<string>() is not ("canceled" or "abandoned" or "rejected")).Sum(f => f!["total_pages"]!.GetValue<int>());
            // 归属统计单列自打与接单两种口径；自打金额只统计展示，不进收益总额（与 Python 同义）。
            var rev = files.Where(f => f!["status"]!.GetValue<string>() == "sent").Sum(f => f!["total_price"]!.GetValue<double>());
            if (isOwn) { cur.Own += 1; cur.OwnFiles += files.Count; cur.OwnPages += pages; cur.OwnRev += rev; }
            else { cur.Acc += 1; cur.AccFiles += files.Count; cur.AccPages += pages; cur.AccRev += rev; }
        }
        var arr = new JsonArray();
        var tOrders = 0; var tOwn = 0; var tAcc = 0; var tOwnF = 0; var tAccF = 0; long tOwnP = 0; long tAccP = 0; double tOwnRev = 0; double tAccRev = 0;
        foreach (var (name, v) in owners.OrderByDescending(k => k.Value.Orders))
        {
            arr.Add(new JsonObject
            {
                ["owner_name"] = name, ["order_count"] = v.Orders, ["own_orders"] = v.Own, ["accepted_orders"] = v.Acc,
                ["own_ratio"] = v.Orders > 0 ? Math.Round((double)v.Own / v.Orders, 4) : 0,
                ["own_files"] = v.OwnFiles, ["accepted_files"] = v.AccFiles, ["own_pages"] = v.OwnPages, ["accepted_pages"] = v.AccPages,
                ["own_revenue"] = Math.Round(v.OwnRev, 2), ["accepted_revenue"] = Math.Round(v.AccRev, 2),
            });
            tOrders += v.Orders; tOwn += v.Own; tAcc += v.Acc; tOwnF += v.OwnFiles; tAccF += v.AccFiles;
            tOwnP += v.OwnPages; tAccP += v.AccPages; tOwnRev += v.OwnRev; tAccRev += v.AccRev;
        }
        return Ok(new JsonObject
        {
            ["success"] = true,
            ["data"] = new JsonObject
            {
                ["period"] = new JsonObject { ["start"] = start!.Trim(), ["end"] = end!.Trim() },
                ["owners"] = arr,
                ["summary"] = new JsonObject
                {
                    ["order_count"] = tOrders, ["own_orders"] = tOwn, ["accepted_orders"] = tAcc,
                    ["own_files"] = tOwnF, ["accepted_files"] = tAccF, ["own_pages"] = tOwnP, ["accepted_pages"] = tAccP,
                    ["own_revenue"] = Math.Round(tOwnRev, 2), ["accepted_revenue"] = Math.Round(tAccRev, 2),
                },
            },
        });
    }

    public async Task<ServiceResult> StatisticsMonthsAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var rows = new List<OrderRow>();
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = """
                SELECT o.id, o.order_number, o.source, o.openid, o.status, o.total_price, o.created_at, o.delivery_enabled,
                       o.delivery_location, o.urgency, o.cover_page, o.owner_name, o.is_admin_print, o.auto_print, o.remark,
                       o.print_started_at, o.received_client, o.delivery_percentage, o.urgency_price, o.cover_page_price,
                       o.pickup_address, o.manual_status_by, o.manual_status_at, o.manual_user_by, o.manual_user_at,
                       o.duplex_stage, o.duplex_note, o.coverage_avg, o.coverage_equiv, o.coverage_pages, o.coverage_source, o.scheduled_at
                FROM orders o WHERE o.created_at IS NOT NULL AND o.created_at<>'' ORDER BY o.created_at, o.id
                """;
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add(ReadRow(r));
        }
        var filesByOrder = await LoadFileRowsAsync(conn, rows.Select(r => r.Id), null, ct);
        var byMonth = new Dictionary<string, MonthAgg>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.CreatedAt.Length < 7) continue;
            var month = row.CreatedAt[..7];
            var files = filesByOrder.TryGetValue(row.Id, out var fs) ? fs : new List<JsonObject>();
            if (!byMonth.TryGetValue(month, out var cur)) byMonth[month] = cur = new MonthAgg();
            cur.Orders += 1;
            cur.Files += files.Count;
            cur.Revenue += files.Where(f => f["status"]!.GetValue<string>() == "sent").Sum(f => f["total_price"]!.GetValue<double>());
        }
        var months = new JsonArray();
        foreach (var (month, v) in byMonth.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            var label = month;
            var parts = month.Split('-');
            if (parts.Length == 2 && int.TryParse(parts[0], out var y) && int.TryParse(parts[1], out var m)) label = $"{y}年{m}月";
            months.Add(new JsonObject { ["month"] = month, ["label"] = label, ["orders"] = v.Orders, ["files"] = v.Files, ["revenue"] = Math.Round(v.Revenue, 2) });
        }
        return Ok(new JsonObject { ["success"] = true, ["data"] = new JsonObject { ["months"] = months } });
    }

    public async Task<ServiceResult> StatisticsMyAsync(AuthenticatedUser user, string? yearRaw, string? monthRaw, CancellationToken ct = default)
    {
        var now = NowLocal;
        var ys = string.IsNullOrWhiteSpace(yearRaw) ? now.Year.ToString(CultureInfo.InvariantCulture) : yearRaw.Trim();
        var ms = string.IsNullOrWhiteSpace(monthRaw) ? now.Month.ToString(CultureInfo.InvariantCulture) : monthRaw.Trim();
        if (!int.TryParse(ys, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) || year < 1970 || year > 2100
            || !int.TryParse(ms, NumberStyles.Integer, CultureInfo.InvariantCulture, out var month) || month < 1 || month > 12)
            return Fail(400, "参数非法：year 需为 1970-2100、month 需为 1-12");
        var prefix = $"{year:0000}-{month:00}";
        var (sp, dp, csp, cdp) = ReadPrices();
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var ids = new List<long>();
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT id FROM orders WHERE openid=$o AND substr(created_at,1,7)=$m AND status<>'canceled'";
            q.Parameters.AddWithValue("$o", user.OpenId);
            q.Parameters.AddWithValue("$m", prefix);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) ids.Add(r.GetInt64(0));
        }
        var filesByOrder = await LoadFileRowsAsync(conn, ids, null, ct);
        long totalPages = 0;
        foreach (var id in ids)
        {
            if (!filesByOrder.TryGetValue(id, out var fs)) continue;
            foreach (var f in fs)
            {
                if (f["status"]!.GetValue<string>() == "canceled") continue;
                totalPages += f["total_pages"]!.GetValue<int>();
            }
        }
        return Ok(new JsonObject
        {
            ["success"] = true, ["year"] = year, ["month"] = month,
            ["stats"] = new JsonObject { ["total_pages"] = totalPages, ["total_orders"] = ids.Count },
        });
    }

    // ==================== admin recent orders ====================

    public Task<ServiceResult> GetRecentOrdersAsync(string? limitRaw, string? pageRaw, string? perPageRaw, bool pagingRequested, CancellationToken ct = default)
        => GetRecentOrdersAsync(limitRaw, pageRaw, perPageRaw, pagingRequested, null, null, null, null, ct);

    public async Task<ServiceResult> GetRecentOrdersAsync(string? limitRaw, string? pageRaw, string? perPageRaw, bool pagingRequested,
        string? q, string? status, string? source, string? date, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        long limit = 10;
        await using (var qc = conn.CreateCommand())
        {
            qc.CommandText = "SELECT value FROM app_flags WHERE key='recent_orders_limit'";
            var v = await qc.ExecuteScalarAsync(ct) as string;
            if (int.TryParse(v, out var saved)) limit = Math.Clamp(saved, 1, 100);
        }
        if (!string.IsNullOrWhiteSpace(limitRaw))
        {
            if (!int.TryParse(limitRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lv) || lv < 1 || lv > 100)
                return Fail(400, "limit 必须为 1-100 的整数");
            limit = lv;
        }
        var page = 1; var perPage = (int)limit;
        if (pagingRequested)
        {
            if (!string.IsNullOrWhiteSpace(pageRaw) && (!int.TryParse(pageRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out page) || page < 1))
                return Fail(400, "page 必须为 ≥1 的整数");
            if (!string.IsNullOrWhiteSpace(perPageRaw) && (!int.TryParse(perPageRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out perPage) || perPage is not (10 or 20 or 50 or 100)))
                return Fail(400, "per_page 只能取 10/20/50/100");
        }
        var where = new List<string>();
        var parameters = new List<(string Name, object Value)>();
        var srcFilter = (source ?? "").Trim().ToLowerInvariant();
        if (srcFilter == "local") where.Add("(COALESCE(source,'')='local' OR COALESCE(openid,'')='local')");
        else if (srcFilter == "cloud") where.Add("(COALESCE(source,'')!='local' AND COALESCE(openid,'')!='local')");
        else if (srcFilter is "wechat" or "app") { where.Add("source=$src"); parameters.Add(("$src", srcFilter)); }
        var dateFilter = (date ?? "").Trim().ToLowerInvariant();
        if (dateFilter is "today" or "7d" or "30d" or "month")
        {
            var today = NowLocal.Date;
            if (dateFilter == "today") { where.Add("substr(created_at,1,10)=$dFrom"); parameters.Add(("$dFrom", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))); }
            else if (dateFilter == "7d") { where.Add("substr(created_at,1,10)>=$dFrom"); parameters.Add(("$dFrom", today.AddDays(-6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))); }
            else if (dateFilter == "30d") { where.Add("substr(created_at,1,10)>=$dFrom"); parameters.Add(("$dFrom", today.AddDays(-29).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))); }
            else { where.Add("substr(created_at,1,7)=$dMonth"); parameters.Add(("$dMonth", today.ToString("yyyy-MM", CultureInfo.InvariantCulture))); }
        }
        var statusFilter = (status ?? "").Trim().ToLowerInvariant();
        if (statusFilter == "active")
            where.Add("COALESCE(status,'') NOT IN ('sent','failed','timeout','canceled','rejected','abandoned')");
        else if (statusFilter == "abnormal")
            where.Add("COALESCE(status,'') IN ('failed','timeout','canceled','rejected','abandoned','offline_unknown')");
        else if (statusFilter is "sent" or "completed")
            where.Add("status='sent'");
        else if (statusFilter.Length > 0 && statusFilter != "all")
        {
            where.Add("status=$status"); parameters.Add(("$status", statusFilter));
        }
        var keyword = (q ?? "").Trim();
        if (keyword.Length > 64) keyword = keyword[..64];
        if (keyword.Length > 0)
        {
            var likePattern = "%" + keyword.ToLowerInvariant() + "%";
            parameters.Add(("$qLike", likePattern));
            var kwClauses = new List<string>
            {
                "LOWER(COALESCE(order_number,'')) LIKE $qLike",
                "LOWER(COALESCE(remark,'')) LIKE $qLike",
                "LOWER(COALESCE(owner_name,'')) LIKE $qLike",
                "EXISTS (SELECT 1 FROM order_files of_q WHERE of_q.order_id=orders.id AND LOWER(COALESCE(of_q.file_name,'')) LIKE $qLike)",
            };
            var matchedOpenids = new List<string>();
            await using (var uq = conn.CreateCommand())
            {
                uq.CommandText = "SELECT openid FROM users WHERE LOWER(COALESCE(nickname,'')) LIKE $qLike LIMIT 50";
                uq.Parameters.AddWithValue("$qLike", likePattern);
                await using var ur = await uq.ExecuteReaderAsync(ct);
                while (await ur.ReadAsync(ct))
                {
                    var oid = ur.IsDBNull(0) ? "" : ur.GetString(0);
                    if (oid.Length > 0) matchedOpenids.Add(oid);
                }
            }
            if (matchedOpenids.Count > 0)
            {
                var names = new List<string>();
                for (var i = 0; i < matchedOpenids.Count; i++)
                {
                    var p = "$qo" + i;
                    names.Add(p);
                    parameters.Add((p, matchedOpenids[i]));
                }
                kwClauses.Add("openid IN (" + string.Join(",", names) + ")");
            }
            where.Add("(" + string.Join(" OR ", kwClauses) + ")");
        }
        var whereSql = where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "";
        long allTotal;
        await using (var aq = conn.CreateCommand())
        {
            aq.CommandText = "SELECT COUNT(*) FROM orders";
            allTotal = Convert.ToInt64(await aq.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }
        long total;
        await using (var cq = conn.CreateCommand())
        {
            cq.CommandText = "SELECT COUNT(*) FROM orders" + whereSql;
            foreach (var (name, value) in parameters) cq.Parameters.AddWithValue(name, value);
            total = Convert.ToInt64(await cq.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }
        var rows = new List<OrderRow>();
        await using (var rq = conn.CreateCommand())
        {
            rq.CommandText = """
                SELECT o.id, o.order_number, o.source, o.openid, o.status, o.total_price, o.created_at, o.delivery_enabled,
                       o.delivery_location, o.urgency, o.cover_page, o.owner_name, o.is_admin_print, o.auto_print, o.remark,
                       o.print_started_at, o.received_client, o.delivery_percentage, o.urgency_price, o.cover_page_price,
                       o.pickup_address, o.manual_status_by, o.manual_status_at, o.manual_user_by, o.manual_user_at,
                       o.duplex_stage, o.duplex_note, o.coverage_avg, o.coverage_equiv, o.coverage_pages, o.coverage_source, o.scheduled_at
                FROM orders o
                """ + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where.Select(w => w.Replace("orders.id", "o.id")).Select(w => w
                    .Replace("(COALESCE(source", "(COALESCE(o.source").Replace("openid='local'", "o.openid='local'")
                    .Replace("COALESCE(openid", "COALESCE(o.openid").Replace("source=$src", "o.source=$src")
                    .Replace("substr(created_at", "substr(o.created_at").Replace("COALESCE(status", "COALESCE(o.status")
                    .Replace("status='sent'", "o.status='sent'").Replace("status=$status", "o.status=$status")
                    .Replace("order_number", "o.order_number").Replace("remark", "o.remark").Replace("owner_name", "o.owner_name")
                    .Replace("openid IN (", "o.openid IN ("))) : "")
                + " ORDER BY o.created_at DESC, o.id DESC LIMIT $l OFFSET $off";
            foreach (var (name, value) in parameters) rq.Parameters.AddWithValue(name, value);
            rq.Parameters.AddWithValue("$l", pagingRequested ? perPage : (int)limit);
            rq.Parameters.AddWithValue("$off", pagingRequested ? (page - 1) * perPage : 0);
            await using var r = await rq.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add(ReadRow(r));
        }
        var filesByOrder = await LoadFileRowsAsync(conn, rows.Select(r => r.Id), null, ct);
        var profiles = new Dictionary<string, string>(StringComparer.Ordinal);
        var openids = rows.Select(r => r.Openid).Where(x => x.Length > 0 && x != "local").Distinct().ToList();
        if (openids.Count > 0)
        {
            var ph = string.Join(",", openids.Select((_, i) => "$u" + i));
            await using var uq = conn.CreateCommand();
            uq.CommandText = $"SELECT openid, COALESCE(nickname,'') FROM users WHERE openid IN ({ph})";
            for (var i = 0; i < openids.Count; i++) uq.Parameters.AddWithValue("$u" + i, openids[i]);
            await using var ur = await uq.ExecuteReaderAsync(ct);
            while (await ur.ReadAsync(ct)) profiles[ur.GetString(0)] = ur.GetString(1);
        }
        var arr = new JsonArray();
        foreach (var row in rows)
        {
            var files = filesByOrder.TryGetValue(row.Id, out var fs) ? fs : new List<JsonObject>();
            var agg = OrderStatusRules.Aggregate(files.Select(f => f["status"]!.GetValue<string>())) ?? row.Status;
            var pages = files.Sum(f => f["total_pages"]!.GetValue<int>());
            var sheets = files.Sum(f => f["total_sheets"]!.GetValue<int>());
            var reason = files.Select(f => f["reject_reason"]?.GetValue<string>() ?? "").FirstOrDefault(r => r.Length > 0)
                ?? (agg == "canceled" ? "用户取消了该订单" : agg == "failed" ? "打印失败" : "");
            var ownerName = (row.Owner ?? "").Trim();
            string owner;
            if (row.Source == "local" || row.Openid is "" or "local")
                owner = ownerName.Length > 0 ? ownerName : "本机打印";
            else
            {
                var nick = profiles.TryGetValue(row.Openid, out var nn) ? (nn ?? "").Trim() : "";
                if (nick.Length > 0 && !IsPlaceholderNickname(nick)) owner = nick;
                else if (ownerName.Length > 0) owner = ownerName;
                else owner = row.Openid.Length >= 4 ? "用户" + row.Openid[^4..] : "微信用户";
            }
            var fixable = OrderStatusRules.ManualFixSet.Contains(agg.Trim()) && files.All(f =>
                OrderStatusRules.ManualFixSet.Contains((f["status"]?.GetValue<string>() ?? "").Trim()));
            var pricePending = files.Any(f => f["price_pending"]?.GetValue<bool>() == true);
            var recv = row.ReceivedClient;
            arr.Add(new JsonObject
            {
                ["order_id"] = row.Id, ["order_number"] = row.OrderNumber, ["owner"] = owner, ["owner_name"] = row.Owner,
                ["owner_masked"] = MaskOwner(owner), ["openid"] = row.Openid, ["created_at"] = row.CreatedAt,
                ["print_started_at"] = row.PrintStartedAt,
                ["file_count"] = files.Count > 0 ? files.Count : 1, ["page_count"] = pages, ["sheet_count"] = sheets,
                ["total_sheets"] = sheets, ["total_sheet_count"] = sheets, ["total_pages"] = pages,
                ["total_price"] = Math.Round(row.TotalPrice, 2), ["status"] = agg, ["fixable"] = fixable,
                ["files"] = new JsonArray(files.Select(f => f.DeepClone()).ToArray()),
                ["price_pending"] = pricePending, ["source"] = row.Source.Length > 0 ? row.Source : "wechat",
                ["is_admin_print"] = row.IsAdminPrint, ["status_reason"] = reason,
                ["received_client"] = recv, ["received_label"] = recv.Length > 0 ? $"设备（{recv}）" : "—",
                ["remark"] = row.Remark, ["delivery_enabled"] = row.DeliveryEnabled, ["delivery_location"] = row.DeliveryLocation,
                ["delivery_percentage"] = row.DeliveryPercentage, ["urgency"] = row.Urgency,
                ["urgency_price"] = Math.Round(row.UrgencyPrice, 2), ["cover_page"] = row.CoverPage,
                ["cover_page_price"] = Math.Round(row.CoverPagePrice, 2), ["pickup_address"] = row.PickupAddress,
                ["auto_print"] = row.AutoPrint, ["scheduled_at"] = row.ScheduledAt,
                ["manual_status_by"] = row.ManualStatusBy, ["manual_status_at"] = row.ManualStatusAt,
                ["manual_user_by"] = row.ManualUserBy, ["manual_user_at"] = row.ManualUserAt,
                ["duplex_stage"] = row.DuplexStage, ["duplex_note"] = row.DuplexNote,
                ["wait_seconds"] = WaitSeconds(row.CreatedAt, row.PrintStartedAt),
            });
        }
        var body = new JsonObject { ["success"] = true, ["limit"] = limit, ["orders"] = arr, ["total"] = total };
        if (pagingRequested)
        {
            double revSum; int abnormalCount, activeCount;
            await using (var sq = conn.CreateCommand())
            {
                sq.CommandText = """
                    SELECT COALESCE(SUM(CASE WHEN COALESCE(is_admin_print,0)=0 AND COALESCE(status,'')='sent' THEN total_price ELSE 0 END),0),
                           COALESCE(SUM(CASE WHEN COALESCE(status,'') IN ('failed','timeout','canceled','rejected','abandoned','offline_unknown') THEN 1 ELSE 0 END),0),
                           COALESCE(SUM(CASE WHEN COALESCE(status,'') NOT IN ('sent','failed','timeout','canceled','rejected','abandoned') THEN 1 ELSE 0 END),0)
                    FROM orders
                    """ + whereSql;
                foreach (var (name, value) in parameters) sq.Parameters.AddWithValue(name, value);
                await using var sr = await sq.ExecuteReaderAsync(ct);
                if (await sr.ReadAsync(ct)) { revSum = sr.GetDouble(0); abnormalCount = sr.GetInt32(1); activeCount = sr.GetInt32(2); }
                else { revSum = 0; abnormalCount = 0; activeCount = 0; }
            }
            var totalPages = perPage > 0 ? (int)((total + perPage - 1) / perPage) : 0;
            body["all_total"] = allTotal;
            body["page"] = page; body["per_page"] = perPage; body["total_pages"] = totalPages;
            body["has_more"] = page < totalPages;
            body["limit"] = perPage;
            body["summary"] = new JsonObject
            {
                ["total_orders"] = total, ["revenue_sum"] = Math.Round(revSum, 2, MidpointRounding.AwayFromZero),
                ["abnormal_count"] = abnormalCount, ["active_count"] = activeCount,
            };
        }
        return Ok(body);
    }

    private static string MaskOwner(string owner)
    {
        if (string.IsNullOrEmpty(owner)) return "";
        if (owner.Length == 1) return owner + "*";
        return owner[0] + new string('*', Math.Min(3, owner.Length - 1));
    }

    private static bool IsPlaceholderNickname(string nickname)
    {
        var n = nickname.Trim();
        if (n.Length != 13 || !n.StartsWith("user_", StringComparison.Ordinal)) return false;
        for (var i = 5; i < n.Length; i++)
            if (n[i] is not ((>= 'a' and <= 'z') or (>= '0' and <= '9'))) return false;
        return true;
    }

    public async Task<ServiceResult> GetRecentOrdersLimitAsync(AuthenticatedUser user, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var q = conn.CreateCommand();
        q.CommandText = "SELECT value FROM app_flags WHERE key='recent_orders_limit'";
        var raw = await q.ExecuteScalarAsync(ct) as string;
        var limit = int.TryParse(raw, out var v) ? Math.Clamp(v, 1, 100) : 10;
        return Ok(new JsonObject { ["success"] = true, ["limit"] = limit, ["range"] = new JsonArray(1, 100) });
    }

    public async Task<ServiceResult> SaveRecentOrdersLimitAsync(AuthenticatedUser user, JsonObject body, CancellationToken ct = default)
    {
        if (!user.IsSuperAdmin) return Fail(403, "需要超级管理员权限");
        if (!int.TryParse(JsonRead.Str(body, "limit"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit) || limit < 1 || limit > 100)
            return Fail(400, "limit 范围: 1-100");
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_flags (key, value, updated_at) VALUES ('recent_orders_limit', $v, $u)
            ON CONFLICT(key) DO UPDATE SET value=excluded.value, updated_at=excluded.updated_at
            """;
        cmd.Parameters.AddWithValue("$v", limit.ToString(CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$u", NowLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(ct);
        return Ok(new JsonObject { ["success"] = true, ["limit"] = limit, ["range"] = new JsonArray(1, 100), ["message"] = $"已更新为最近 {limit} 条" });
    }

    // ==================== 本地单缩略图（P4-D 落库：键=(order_number, name_key=md5(name.strip().lower())[:16])） ====================

    public async Task<ServiceResult> LocalThumbInfoAsync(AuthenticatedUser user, string? orderNumberRaw, string? nameRaw, CancellationToken ct = default)
    {
        var orderNumber = (orderNumberRaw ?? "").Trim(); if (orderNumber.Length > 64) orderNumber = orderNumber[..64];
        var name = (nameRaw ?? "").Trim(); if (name.Length > 200) name = name[..200];
        if (orderNumber.Length == 0 || name.Length == 0) return Fail(400, "缺少 order_number 或 name");
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var vis = await CheckLocalVisibilityAsync(conn, user, orderNumber, ct);
        if (vis.Status != 200) return vis;
        var pages = await CountLocalThumbsAsync(conn, orderNumber, name, ct);
        return Ok(new JsonObject
        {
            ["success"] = true, ["pages"] = pages, ["name"] = name, ["order_number"] = orderNumber,
            ["preview_url"] = pages > 0 ? $"/api/local_order_thumb?order_number={Uri.EscapeDataString(orderNumber)}&name={Uri.EscapeDataString(name)}" : "",
        });
    }

    private async Task<int> CountLocalThumbsAsync(SqliteConnection conn, string orderNumber, string name, CancellationToken ct)
    {
        var dbPages = await Hn.Backend.Files.ThumbnailService.CountOrderThumbsAsync(conn, orderNumber, name, ct).ConfigureAwait(false);
        var diskPages = Hn.Backend.Files.ThumbnailService.CountLocalThumbPagesOnDisk(_options, orderNumber, name);
        return Math.Max(dbPages, diskPages);
    }

    private static async Task<ServiceResult> CheckLocalVisibilityAsync(SqliteConnection conn, AuthenticatedUser user, string orderNumber, CancellationToken ct)
    {
        await using var q = conn.CreateCommand();
        q.CommandText = "SELECT COALESCE(openid,''), COALESCE(source,''), COALESCE(owner_name,'') FROM orders WHERE order_number=$n LIMIT 1";
        q.Parameters.AddWithValue("$n", orderNumber);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return Fail(403, "无权查看该订单");
        var openid = r.GetString(0); var source = r.GetString(1); var orderOwner = r.GetString(2);
        await r.DisposeAsync();
        if (user.IsAdmin || user.IsSuperAdmin || string.Equals(openid, user.OpenId, StringComparison.Ordinal)) return Ok(new JsonObject { ["success"] = true });
        // 本地单：与 Python _local_order_visible 同口径 —— finance_config 成员绑定名与 orders.owner_name 比对。
        if (source is "" or "local")
        {
            var bound = await BoundOwnerNameAsync(conn, user.OpenId, ct).ConfigureAwait(false);
            if (bound.Length > 0 && string.Equals(orderOwner, bound, StringComparison.Ordinal)) return Ok(new JsonObject { ["success"] = true });
        }
        return Fail(403, "无权查看该订单");
    }

    private static async Task<string> BoundOwnerNameAsync(SqliteConnection conn, string openid, CancellationToken ct)
    {
        try
        {
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT data FROM finance_config WHERE id=1";
            var raw = await q.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            if (string.IsNullOrWhiteSpace(raw) || JsonNode.Parse(raw) is not JsonObject root || root["config"] is not JsonObject cfg) return "";
            var members = new Dictionary<string, string>(StringComparer.Ordinal);
            if (cfg["members"] is JsonArray marr)
                foreach (var m in marr.OfType<JsonObject>())
                {
                    var id = m["id"]?.ToString()?.Trim() ?? "";
                    if (id.Length > 0) members[id] = (m["name"]?.ToString() ?? "").Trim();
                }
            if (cfg["memberBindings"] is JsonArray barr)
                foreach (var b in barr.OfType<JsonObject>())
                {
                    if (!string.Equals((b["openid"]?.ToString() ?? "").Trim(), openid, StringComparison.Ordinal)) continue;
                    var mid = (b["memberId"]?.ToString() ?? "").Trim();
                    if (mid.Length > 0 && members.TryGetValue(mid, out var name)) return name;
                }
            return "";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { return ""; }
    }

    public sealed record LocalThumbFetch(ServiceResult? Error, byte[]? Data, string Mime, int Page, int Pages);

    public async Task<LocalThumbFetch> FetchLocalThumbAsync(AuthenticatedUser user, string? orderNumberRaw, string? nameRaw, string? pageRaw, CancellationToken ct = default)
    {
        var orderNumber = (orderNumberRaw ?? "").Trim(); if (orderNumber.Length > 64) orderNumber = orderNumber[..64];
        var name = (nameRaw ?? "").Trim(); if (name.Length > 200) name = name[..200];
        if (orderNumber.Length == 0 || name.Length == 0) return new LocalThumbFetch(Fail(400, "缺少 order_number 或 name"), null, "", 1, 0);
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var vis = await CheckLocalVisibilityAsync(conn, user, orderNumber, ct);
        if (vis.Status != 200) return new LocalThumbFetch(vis, null, "", 1, 0);
        var page = int.TryParse((pageRaw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? Math.Clamp(parsed, 1, 999) : 1;
        var key = Hn.Backend.Files.ThumbnailService.NameKey(name);
        var pages = await CountLocalThumbsAsync(conn, orderNumber, name, ct).ConfigureAwait(false);
        await using var q = conn.CreateCommand();
        q.CommandText = "SELECT fmt, data FROM local_order_thumbs WHERE order_number=$o AND name_key=$k AND page=$p";
        q.Parameters.AddWithValue("$o", orderNumber); q.Parameters.AddWithValue("$k", key); q.Parameters.AddWithValue("$p", page);
        await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            await r.DisposeAsync();
            if (Hn.Backend.Files.ThumbnailService.TryReadLocalThumbFromDisk(_options, orderNumber, name, page, out var diskData, out var diskFmt))
                return new LocalThumbFetch(null, diskData, diskFmt == "webp" ? "image/webp" : "image/jpeg", page, pages);
            return new LocalThumbFetch(Fail(404, "该页没有缩略图"), null, "", page, pages);
        }
        var fmt = r.IsDBNull(0) ? "jpeg" : r.GetString(0);
        return new LocalThumbFetch(null, (byte[])r[1], fmt == "webp" ? "image/webp" : "image/jpeg", page, pages);
    }
}
