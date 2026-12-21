using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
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

    private (decimal Simplex, decimal Duplex) ReadPrices()
    {
        decimal sp = 0.2m, dp = 0.3m;
        try
        {
            if (File.Exists(_options.PricingPath))
            {
                var node = JsonNode.Parse(File.ReadAllText(_options.PricingPath)) as JsonObject;
                if (node is not null)
                {
                    if (decimal.TryParse(JsonRead.Str(node, "simplex_price", "0.2"), NumberStyles.Number, CultureInfo.InvariantCulture, out var s) && s > 0 && s <= 1000) sp = s;
                    if (decimal.TryParse(JsonRead.Str(node, "duplex_price", "0.3"), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d > 0 && d <= 1000) dp = d;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return (sp, dp);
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
        var (sp, dp) = ReadPrices();
        var placeholders = string.Join(",", idList.Select((_, i) => "$p" + i));
        await using var q = conn.CreateCommand();
        q.CommandText = $"""
            SELECT order_id, id, file_name, COALESCE(copies,1), COALESCE(page_count,0), COALESCE(duplex,'on'), COALESCE(page_range,''),
                   COALESCE(simplex_pages,''), COALESCE(status,''), COALESCE(total_price,0), COALESCE(is_free,0), COALESCE(reject_reason,''), COALESCE(created_at,''),
                   CASE WHEN COALESCE(file_id,'')<>'' AND (EXISTS(SELECT 1 FROM file_previews p WHERE p.file_id=order_files.file_id)
                                                             OR EXISTS(SELECT 1 FROM cloud_file_thumbs t WHERE t.file_id=order_files.file_id)) THEN 1
                        WHEN COALESCE(file_id,'')='' AND EXISTS(SELECT 1 FROM local_order_thumbs lt JOIN orders o2 ON o2.order_number=lt.order_number
                                                                WHERE o2.id=order_files.order_id AND lower(trim(lt.file_name))=lower(trim(order_files.file_name))) THEN 1
                        ELSE 0 END
            FROM order_files WHERE order_id IN ({placeholders}) ORDER BY order_id, id
            """;
        for (var i = 0; i < idList.Count; i++) q.Parameters.AddWithValue("$p" + i, idList[i]);
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var status = r.GetString(8);
            if (childStatusFilter is not null && status != childStatusFilter) continue;
            var oid = r.GetInt64(0);
            var pc = r.GetInt32(4); var copies = r.GetInt32(3); var dx = r.GetString(5); var pr = r.GetString(6); var sim = r.GetString(7);
            var snap = OrderMath.Compute(pc, copies, dx, pr, sim, sp, dp);
            if (!map.TryGetValue(oid, out var list)) map[oid] = list = new List<JsonObject>();
            list.Add(new JsonObject
            {
                ["id"] = r.GetInt64(1), ["file_name"] = r.GetString(2), ["copies"] = copies, ["page_count"] = pc,
                ["duplex"] = dx, ["page_range"] = pr, ["simplex_pages"] = sim, ["status"] = status,
                ["total_price"] = Math.Round(r.GetDouble(9), 2), ["calc_price"] = snap.TotalPrice,
                ["is_free"] = r.GetInt32(10) != 0, ["reject_reason"] = r.GetString(11), ["created_at"] = r.GetString(12),
                ["effective_pages"] = snap.EffectivePagesPerCopy, ["sheets"] = snap.SheetsPerCopy,
                ["total_pages"] = snap.TotalPackedPages, ["total_sheets"] = snap.TotalSheets,
                ["calc_dup_sheets"] = snap.CalcDupSheets, ["calc_single_sheets"] = snap.CalcSingleSheets,
                ["has_preview"] = r.GetInt32(13) != 0,
            });
        }
        return map;
    }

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
                if (row.IsAdminPrint || f["is_free"]!.GetValue<bool>()) continue;
                var st = f["status"]!.GetValue<string>();
                if (st == "sent") revenue += f["calc_price"]!.GetValue<double>();
                else if (st is not ("canceled" or "abandoned" or "rejected" or "failed" or "timeout")) receivable += f["calc_price"]!.GetValue<double>();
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
            var rev = files.Where(f => f!["status"]!.GetValue<string>() == "sent" && !f["is_free"]!.GetValue<bool>()).Sum(f => f!["calc_price"]!.GetValue<double>());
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
            if (!row.IsAdminPrint)
                cur.Revenue += files.Where(f => f["status"]!.GetValue<string>() == "sent" && !f["is_free"]!.GetValue<bool>()).Sum(f => f["calc_price"]!.GetValue<double>());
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
        var (sp, dp) = ReadPrices();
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

    public async Task<ServiceResult> GetRecentOrdersAsync(string? limitRaw, string? pageRaw, string? perPageRaw, bool pagingRequested, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        long limit = 10;
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT value FROM app_flags WHERE key='recent_orders_limit'";
            var v = await q.ExecuteScalarAsync(ct) as string;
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
            if (!string.IsNullOrWhiteSpace(pageRaw) && (!int.TryParse(pageRaw.Trim(), out page) || page < 1)) return Fail(400, "page 必须为 ≥1 的整数");
            if (!string.IsNullOrWhiteSpace(perPageRaw) && (!int.TryParse(perPageRaw.Trim(), out perPage) || perPage is not (10 or 20 or 50 or 100)))
                return Fail(400, "per_page 只能取 10/20/50/100");
        }
        long total;
        await using (var cq = conn.CreateCommand())
        {
            cq.CommandText = "SELECT COUNT(*) FROM orders";
            total = Convert.ToInt64(await cq.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }
        var rows = new List<OrderRow>();
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = """
                SELECT o.id, o.order_number, o.source, o.openid, o.status, o.total_price, o.created_at, o.delivery_enabled,
                       o.delivery_location, o.urgency, o.cover_page, o.owner_name, o.is_admin_print, o.auto_print, o.remark,
                       o.print_started_at, o.received_client, o.delivery_percentage, o.urgency_price, o.cover_page_price,
                       o.pickup_address, o.manual_status_by, o.manual_status_at, o.manual_user_by, o.manual_user_at,
                       o.duplex_stage, o.duplex_note, o.coverage_avg, o.coverage_equiv, o.coverage_pages, o.coverage_source, o.scheduled_at
                FROM orders o ORDER BY o.created_at DESC, o.id DESC LIMIT $l OFFSET $off
                """;
            q.Parameters.AddWithValue("$l", pagingRequested ? perPage : (int)limit);
            q.Parameters.AddWithValue("$off", pagingRequested ? (page - 1) * perPage : 0);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add(ReadRow(r));
        }
        var filesByOrder = await LoadFileRowsAsync(conn, rows.Select(r => r.Id), null, ct);
        var arr = new JsonArray();
        foreach (var row in rows)
        {
            var files = filesByOrder.TryGetValue(row.Id, out var fs) ? fs : new List<JsonObject>();
            var agg = OrderStatusRules.Aggregate(files.Select(f => f["status"]!.GetValue<string>())) ?? row.Status;
            var pages = files.Sum(f => f["total_pages"]!.GetValue<int>());
            var sheets = files.Sum(f => f["total_sheets"]!.GetValue<int>());
            var reason = files.Select(f => f["reject_reason"]?.GetValue<string>() ?? "").FirstOrDefault(r => r.Length > 0)
                ?? (agg == "canceled" ? "用户取消了该订单" : agg == "failed" ? "打印失败" : "");
            arr.Add(new JsonObject
            {
                ["order_id"] = row.Id, ["order_number"] = row.OrderNumber, ["owner"] = row.Owner, ["owner_name"] = row.Owner,
                ["owner_masked"] = MaskOwner(row.Owner), ["openid"] = row.Openid, ["created_at"] = row.CreatedAt,
                ["file_count"] = files.Count, ["page_count"] = pages, ["sheet_count"] = sheets, ["total_sheets"] = sheets,
                ["total_price"] = Math.Round(row.TotalPrice, 2), ["status"] = agg, ["source"] = row.Source,
                ["is_admin_print"] = row.IsAdminPrint, ["status_reason"] = reason,
                ["remark"] = row.Remark, ["delivery_enabled"] = row.DeliveryEnabled, ["delivery_location"] = row.DeliveryLocation,
                ["urgency"] = row.Urgency, ["auto_print"] = row.AutoPrint, ["scheduled_at"] = row.ScheduledAt,
                ["manual_status_by"] = row.ManualStatusBy, ["manual_status_at"] = row.ManualStatusAt,
            });
        }
        var body = new JsonObject { ["success"] = true, ["limit"] = limit, ["orders"] = arr, ["total"] = total };
        if (pagingRequested)
        {
            body["page"] = page; body["per_page"] = perPage; body["total_pages"] = (int)Math.Ceiling(total / (double)perPage);
        }
        return Ok(body);
    }

    private static string MaskOwner(string owner)
    {
        if (string.IsNullOrEmpty(owner)) return "";
        if (owner.Length == 1) return owner + "*";
        return owner[0] + new string('*', Math.Min(3, owner.Length - 1));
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

    private static async Task<int> CountLocalThumbsAsync(SqliteConnection conn, string orderNumber, string name, CancellationToken ct)
    {
        return await Hn.Backend.Files.ThumbnailService.CountOrderThumbsAsync(conn, orderNumber, name, ct).ConfigureAwait(false);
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
            return new LocalThumbFetch(Fail(404, "该页没有缩略图"), null, "", page, pages);
        var fmt = r.IsDBNull(0) ? "jpeg" : r.GetString(0);
        return new LocalThumbFetch(null, (byte[])r[1], fmt == "webp" ? "image/webp" : "image/jpeg", page, pages);
    }
}
