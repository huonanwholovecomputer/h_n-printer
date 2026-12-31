using System.Globalization;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Hn.Backend.Orders;
using Hn.Backend.Pricing;
using Hn.Backend.Realtime;
using Hn.Backend.Users;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Publisher;

/// <summary>
/// publisher 域（P4-E）：本机设备 token（非 legacy admin scope + X-Client-Id）提交内部单。
/// 建出来 openid='local'、source='local'、is_admin_print=1 的内部单；立即单可空目标，定时单必须指定目标。
/// 金额/摊纸复用 OrderMath → Hn.Core 唯一口径（硬规矩 7）；来源固定 local（硬规矩 5）。
/// </summary>
public sealed class PublisherService
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private readonly SqliteConnectionFactory _factory;
    private readonly PricingConfigService _pricing;
    private readonly RealtimeHub _realtime;
    private readonly TimeProvider _clock;

    public PublisherService(SqliteConnectionFactory factory, PricingConfigService pricing, RealtimeHub realtime, TimeProvider? clock = null)
    { _factory = factory; _pricing = pricing; _realtime = realtime; _clock = clock ?? TimeProvider.System; }

    private DateTimeOffset Now => _clock.GetUtcNow().ToOffset(Beijing);
    private string NowText() => Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private JsonObject TimeFields() => new() { ["server_ts"] = Now.ToUnixTimeSeconds(), ["server_time"] = NowText(), ["tz"] = "UTC+08:00" };
    private static ServiceResult Fail(int status, string code, string message) => new(status, new JsonObject { ["success"] = false, ["code"] = code, ["message"] = message });
    private static ServiceResult Ok(string code, string message, JsonObject? extra = null)
    {
        var body = new JsonObject { ["success"] = true, ["code"] = code, ["message"] = message };
        if (extra is not null) foreach (var kv in extra.ToList()) { extra.Remove(kv.Key); body[kv.Key] = kv.Value; }
        return new ServiceResult(200, body);
    }
    private ServiceResult OkTime(string code, string message, JsonObject? extra = null)
    {
        var body = extra is null ? new JsonObject() : (JsonObject)extra.DeepClone();
        body["success"] = true; body["code"] = code; body["message"] = message;
        foreach (var kv in TimeFields()) body[kv.Key] = kv.Value?.DeepClone();
        return new ServiceResult(200, body);
    }

    public ServiceResult Time() => OkTime("OK", "ok");

    public async Task<ServiceResult> CreateOrderAsync(string clientId, JsonObject data, CancellationToken ct = default)
    {
        if (data.Count == 0) return Fail(400, "BAD_REQUEST", "请提供 JSON 数据");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        string ownerName = "";
        await using (var oq = conn.CreateCommand())
        {
            oq.CommandText = "SELECT COALESCE(owner_name,'') FROM devices WHERE client_id=$c"; oq.Parameters.AddWithValue("$c", clientId);
            ownerName = ((await oq.ExecuteScalarAsync(ct).ConfigureAwait(false) as string) ?? "").Trim();
        }
        if (ownerName.Length == 0) return Fail(409, "OWNER_NOT_BOUND", "本机尚未绑定所有者：请在 收支清算 → 授权 页面绑定后再提交");
        if (ownerName.Length > 100) ownerName = ownerName[..100];
        var scheduleMode = (data["schedule_mode"]?.ToString() ?? "now").Trim();
        if (scheduleMode is not ("now" or "at" or "countdown")) scheduleMode = "now";
        var targetClient = (data["target_client_id"]?.ToString() ?? "").Trim(); if (targetClient.Length > 64) targetClient = targetClient[..64];
        if (scheduleMode != "now" && targetClient.Length == 0) return Fail(400, "BAD_REQUEST", "定时单必须指定目标设备 target_client_id");
        var now = Now; var scheduledAt = "";
        if (scheduleMode == "at")
        {
            var rawAt = (data["scheduled_at"]?.ToString() ?? "").Trim();
            if (!DateTime.TryParseExact(rawAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var target))
                return Fail(400, "SCHEDULE_INVALID", "预约时间格式不正确（应为 YYYY-MM-DD HH:MM:SS）");
            // target 是北京时间墙钟（Unspecified），必须与同样墙钟的 now.DateTime 比较；
            // 直接 DateTimeOffset.Compare 会把 Unspecified 按系统本地时区（Linux UTC）解释，偏 8 小时。
            if (target <= now.DateTime.AddSeconds(60)) return Fail(400, "SCHEDULE_IN_PAST", "预约时间已过或太近（至少需提前 1 分钟）");
            if (target > now.DateTime.AddDays(7)) return Fail(400, "SCHEDULE_TOO_FAR", "预约时间最远只能选 7 天内");
            scheduledAt = target.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        else if (scheduleMode == "countdown")
        {
            if (!int.TryParse((data["countdown_seconds"]?.ToString() ?? "0").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) || seconds < 1 || seconds > 604800)
                return Fail(400, "COUNTDOWN_RANGE", "倒计时时长必须在 1 秒到 7 天之间");
            scheduledAt = now.AddSeconds(seconds).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        var clientRequestId = (data["client_request_id"]?.ToString() ?? "").Trim(); if (clientRequestId.Length > 128) clientRequestId = clientRequestId[..128];
        if (clientRequestId.Length > 0)
        {
            await using var dup = conn.CreateCommand();
            dup.CommandText = "SELECT id, COALESCE(order_number,''), status FROM orders WHERE openid='local' AND submitted_by_client=$c AND client_request_id=$r ORDER BY id DESC LIMIT 1";
            dup.Parameters.AddWithValue("$c", clientId); dup.Parameters.AddWithValue("$r", clientRequestId);
            await using var dr = await dup.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await dr.ReadAsync(ct).ConfigureAwait(false))
            {
                var existingId = dr.GetInt64(0); var existingNumber = dr.IsDBNull(1) ? "" : dr.GetString(1); var existingStatus = dr.IsDBNull(2) ? "" : dr.GetString(2);
                await dr.DisposeAsync().ConfigureAwait(false);
                return OkTime("OK", "已存在相同请求，返回原单", new JsonObject { ["order_id"] = existingId, ["order_number"] = existingNumber, ["status"] = existingStatus, ["reused"] = true });
            }
        }
        var filesInput = data["files"] as JsonArray;
        if (filesInput is null || filesInput.Count == 0) return Fail(400, "BAD_REQUEST", "files 字段必须是非空数组");
        if (filesInput.Count > 20) return Fail(400, "BAD_REQUEST", "单次最多提交 20 个文件");
        var pricing = await _pricing.GetAsync(ct).ConfigureAwait(false);
        var pricingNode = pricing.Body["pricing"] as JsonObject ?? new JsonObject();
        var simplexPrice = decimal.TryParse(pricingNode["simplex_price"]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sp) ? sp : 0.2m;
        var duplexPrice = decimal.TryParse(pricingNode["duplex_price"]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dp) ? dp : 0.3m;
        var colorSimplexPrice = decimal.TryParse(pricingNode["color_simplex_price"]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var csp) ? csp : 0.4m;
        var colorDuplexPrice = decimal.TryParse(pricingNode["color_duplex_price"]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var cdp) ? cdp : 0.6m;

        var planned = new List<(string FileId, string FileName, int Copies, int PageCount, bool Verified, string PageRange, string Duplex, string Simplex, string Orientation, int SortIndex, OrderPriceSnapshot Snap, string Status, string ColorMode, int PagesPerSheet, bool Collate, string PptOptions)>();
        var pos = 0;
        foreach (var raw in filesInput)
        {
            if (raw is not JsonObject item) return Fail(400, "BAD_REQUEST", "files 元素必须是对象");
            var fileId = (item["file_id"]?.ToString() ?? "").Trim();
            var fileName = (item["file"]?.ToString() ?? item["file_name"]?.ToString() ?? "").Trim();
            var pageCount = 0; var verified = false;
            if (fileId.Length > 0)
            {
                await using var f = conn.CreateCommand();
                f.CommandText = "SELECT COALESCE(original_name,''), COALESCE(page_count,0), COALESCE(page_count_verified,0) FROM files WHERE id=$id AND deleted_at=''";
                f.Parameters.AddWithValue("$id", fileId);
                await using var fr = await f.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await fr.ReadAsync(ct).ConfigureAwait(false)) return Fail(400, "BAD_REQUEST", "文件不存在：" + fileId);
                if (fileName.Length == 0) fileName = fr.GetString(0);
                pageCount = fr.GetInt32(1); verified = fr.GetInt32(2) != 0;
            }
            if (fileName.Length == 0) return Fail(400, "BAD_REQUEST", "files 元素缺少文件名");
            if (fileName.Length > 200) fileName = fileName[..200];
            var copies = 1;
            if (item["copies"] is not null && (!int.TryParse(item["copies"]!.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out copies) || copies < 1 || copies > 99))
                return Fail(400, "BAD_REQUEST", "copies 必须在 1-99 之间");
            if (item["page_count"] is not null && int.TryParse(item["page_count"]!.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pc) && pc >= 0) pageCount = pc;
            if (pageCount <= 0) pageCount = 1;
            var duplexRaw = (item["duplex"]?.ToString() ?? data["duplex"]?.ToString() ?? "on").Trim().ToLowerInvariant();
            var duplex = duplexRaw == "on" ? "on" : "off";
            if (pageCount <= 1) duplex = "off";
            var pageRange = (item["page_range"]?.ToString() ?? "").Trim();
            var simplex = (item["simplex_pages"]?.ToString() ?? "").Trim();
            var orientation = (item["image_orientation"]?.ToString() ?? "auto").Trim(); if (orientation.Length == 0) orientation = "auto";
            var sortIndex = item["sort_index"] is not null && int.TryParse(item["sort_index"]!.ToString(), out var si) ? si : pos;
            var colorMode = OrderMath.NormalizeColorMode(item["color_mode"]);
            var pagesPerSheet = OrderMath.NormalizePagesPerSheet(item["pages_per_sheet"]);
            var collate = OrderMath.NormalizeCollate(item["collate"]);
            var pptOptions = OrderMath.NormalizePptOptions(item["ppt_options"]);
            var snap = OrderMath.Compute(pageCount, copies, duplex, pageRange, simplex, simplexPrice, duplexPrice,
                colorMode, colorSimplexPrice, colorDuplexPrice, pagesPerSheet);
            var initialStatus = scheduleMode == "now" ? "queued" : "scheduled";
            planned.Add((fileId, fileName, copies, pageCount, verified, pageRange, duplex, simplex, orientation, sortIndex, snap, initialStatus,
                colorMode, pagesPerSheet, collate, pptOptions));
            pos++;
        }
        var baseTotal = planned.Sum(p => p.Snap.TotalPrice);
        var totalPages = planned.Sum(p => p.Snap.TotalPackedPages);
        var totalSheets = planned.Sum(p => p.Snap.TotalSheets);

        // is_admin_print：未传时默认 1（向后兼容内部单）；显式传入 0/false 时为标准接单（计入营收）。
        var isAdminPrint = 1;
        if (data.ContainsKey("is_admin_print") && data["is_admin_print"] is { } apNode)
        {
            isAdminPrint = ParseBoolFlag(apNode, defaultValue: true) ? 1 : 0;
        }
        var autoPrint = scheduleMode != "now"
            ? 1
            : (data.ContainsKey("auto_print") && data["auto_print"] is { } autoNode && ParseBoolFlag(autoNode, defaultValue: false) ? 1 : 0);
        var remark = (data["remark"]?.ToString() ?? "").Trim();
        if (remark.Length > 100) remark = remark[..100];

        var deliveryEnabled = data.ContainsKey("delivery_enabled") && data["delivery_enabled"] is { } deNode && ParseBoolFlag(deNode, defaultValue: false) ? 1 : 0;
        var deliveryLocation = deliveryEnabled != 0 ? (data["delivery_location"]?.ToString() ?? "").Trim() : "";
        if (deliveryLocation.Length > 64) deliveryLocation = deliveryLocation[..64];
        var deliveryPct = 0.0;
        if (deliveryEnabled != 0)
        {
            if (data["delivery_percentage"] is { } dpNode && double.TryParse(dpNode.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedPct) && double.IsFinite(parsedPct) && parsedPct >= 0)
            {
                deliveryPct = parsedPct;
            }
            else if (pricingNode["delivery_percentages"] is JsonObject pctMap && deliveryLocation.Length > 0
                     && pctMap[deliveryLocation] is { } cfgPct && double.TryParse(cfgPct.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var cfgParsed) && double.IsFinite(cfgParsed))
            {
                deliveryPct = Math.Max(0.0, cfgParsed);
            }
        }

        var urgency = (data["urgency"]?.ToString() ?? "").Trim();
        if (urgency.Length == 0) urgency = "低";
        if (urgency.Length > 20) urgency = urgency[..20];
        var urgencyPrice = 0.0;
        if (data["urgency_price"] is { } upNode && double.TryParse(upNode.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedUp) && double.IsFinite(parsedUp) && parsedUp >= 0)
        {
            urgencyPrice = parsedUp;
        }
        else if (pricingNode["urgency_prices"] is JsonObject upMap && upMap[urgency] is { } cfgUp
                 && double.TryParse(cfgUp.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var cfgUpVal) && double.IsFinite(cfgUpVal))
        {
            urgencyPrice = Math.Max(0.0, cfgUpVal);
        }

        var coverPage = data.ContainsKey("cover_page") && data["cover_page"] is { } cpNode && ParseBoolFlag(cpNode, defaultValue: false) ? 1 : 0;
        var coverPagePrice = 0.10;
        if (data["cover_page_price"] is { } cppNode && double.TryParse(cppNode.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedCpp) && double.IsFinite(parsedCpp) && parsedCpp >= 0)
        {
            coverPagePrice = parsedCpp;
        }
        else if (pricingNode["cover_page_price"] is { } cfgCpp && double.TryParse(cfgCpp.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var cfgCppVal) && double.IsFinite(cfgCppVal))
        {
            coverPagePrice = Math.Max(0.0, cfgCppVal);
        }

        var pickupAddress = (data["pickup_address"]?.ToString() ?? "").Trim();
        if (pickupAddress.Length > 120) pickupAddress = pickupAddress[..120];

        var extraFee = 0.0;
        if (deliveryEnabled != 0 && deliveryPct > 0) extraFee += Math.Round(baseTotal * deliveryPct / 100.0, 2, MidpointRounding.AwayFromZero);
        if (urgencyPrice > 0) extraFee += urgencyPrice;
        if (coverPage != 0 && coverPagePrice > 0) extraFee += coverPagePrice;
        var total = Math.Round(baseTotal + extraFee, 2, MidpointRounding.AwayFromZero);

        var first = planned[0];
        var orderNumber = "P" + now.ToString("yyMMddHHmmss", CultureInfo.InvariantCulture) + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();
        var nowText = NowText();
        await using var tx = conn.BeginTransaction(deferred: false);
        long orderId;
        await using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO orders(file_id, file, copies, status, created_at, openid, duplex, page_count, price_per_page, total_price, is_free,
                    order_number, remark, schedule_mode, scheduled_at, auto_print, owner_name, is_admin_print, source, client_request_id,
                    target_client, submitted_by_client,
                    delivery_enabled, delivery_location, delivery_percentage, urgency, urgency_price, cover_page, cover_page_price, pickup_address)
                VALUES($fid,$file,$copies,$status,$now,'local',$duplex,$pages,$pp,$total,0,$num,$remark,$mode,$sat,$auto,$owner,$adminPrint,'local',$req,$target,$client,
                    $delivEn,$delivLoc,$delivPct,$urg,$urgPrice,$cover,$coverPrice,$pickup)
                """;
            ins.Parameters.AddWithValue("$fid", first.FileId.Length > 0 ? first.FileId : DBNull.Value);
            ins.Parameters.AddWithValue("$file", first.FileName); ins.Parameters.AddWithValue("$copies", first.Copies); ins.Parameters.AddWithValue("$status", scheduleMode == "now" ? "queued" : "scheduled");
            ins.Parameters.AddWithValue("$now", nowText); ins.Parameters.AddWithValue("$duplex", first.Duplex); ins.Parameters.AddWithValue("$pages", first.PageCount);
            var firstPerPage = first.ColorMode == "color"
                ? (first.Duplex == "on" ? colorDuplexPrice : colorSimplexPrice)
                : (first.Duplex == "on" ? duplexPrice : simplexPrice);
            ins.Parameters.AddWithValue("$pp", (double)firstPerPage); ins.Parameters.AddWithValue("$total", total); ins.Parameters.AddWithValue("$num", orderNumber);
            ins.Parameters.AddWithValue("$remark", remark); ins.Parameters.AddWithValue("$mode", scheduleMode); ins.Parameters.AddWithValue("$sat", scheduledAt);
            ins.Parameters.AddWithValue("$auto", autoPrint); ins.Parameters.AddWithValue("$owner", ownerName); ins.Parameters.AddWithValue("$adminPrint", isAdminPrint);
            ins.Parameters.AddWithValue("$req", clientRequestId); ins.Parameters.AddWithValue("$target", targetClient); ins.Parameters.AddWithValue("$client", clientId);
            ins.Parameters.AddWithValue("$delivEn", deliveryEnabled); ins.Parameters.AddWithValue("$delivLoc", deliveryLocation); ins.Parameters.AddWithValue("$delivPct", deliveryPct);
            ins.Parameters.AddWithValue("$urg", urgency); ins.Parameters.AddWithValue("$urgPrice", urgencyPrice);
            ins.Parameters.AddWithValue("$cover", coverPage); ins.Parameters.AddWithValue("$coverPrice", coverPage != 0 ? coverPagePrice : 0.0);
            ins.Parameters.AddWithValue("$pickup", pickupAddress);
            await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using (var idq = conn.CreateCommand())
        {
            idq.Transaction = tx; idq.CommandText = "SELECT last_insert_rowid()";
            orderId = Convert.ToInt64(await idq.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }
        foreach (var p in planned)
        {
            await using var fi = conn.CreateCommand();
            fi.Transaction = tx;
            fi.CommandText = """
                INSERT INTO order_files(order_id, file_id, file_name, copies, page_count, price_per_page, total_price, is_free, status, created_at,
                    page_range, duplex, sort_index, page_range_original, image_orientation, simplex_pages, page_count_verified,
                    color_mode, pages_per_sheet, "collate", ppt_options)
                VALUES($oid,$fid,$name,$copies,$pages,$pp,$total,0,$status,$now,$range,$duplex,$sort,'',$orient,$simplex,$verified,
                    $cm,$nup,$col,$ppt)
                """;
            fi.Parameters.AddWithValue("$oid", orderId); fi.Parameters.AddWithValue("$fid", p.FileId.Length > 0 ? p.FileId : DBNull.Value);
            fi.Parameters.AddWithValue("$name", p.FileName); fi.Parameters.AddWithValue("$copies", p.Copies); fi.Parameters.AddWithValue("$pages", p.PageCount);
            var perPage = p.ColorMode == "color"
                ? (p.Duplex == "on" ? colorDuplexPrice : colorSimplexPrice)
                : (p.Duplex == "on" ? duplexPrice : simplexPrice);
            fi.Parameters.AddWithValue("$pp", (double)perPage); fi.Parameters.AddWithValue("$total", p.Snap.TotalPrice); fi.Parameters.AddWithValue("$status", p.Status);
            fi.Parameters.AddWithValue("$now", nowText); fi.Parameters.AddWithValue("$range", p.PageRange); fi.Parameters.AddWithValue("$duplex", p.Duplex);
            fi.Parameters.AddWithValue("$sort", p.SortIndex); fi.Parameters.AddWithValue("$orient", p.Orientation); fi.Parameters.AddWithValue("$simplex", p.Simplex);
            fi.Parameters.AddWithValue("$verified", p.Verified ? 1 : 0);
            fi.Parameters.AddWithValue("$cm", p.ColorMode);
            fi.Parameters.AddWithValue("$nup", p.PagesPerSheet);
            fi.Parameters.AddWithValue("$col", p.Collate ? 1 : 0);
            fi.Parameters.AddWithValue("$ppt", p.PptOptions);
            await fi.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        var extra = new JsonObject
        {
            ["order_id"] = orderId, ["order_number"] = orderNumber, ["status"] = scheduleMode == "now" ? "queued" : "scheduled",
            ["count"] = planned.Count, ["target_client_id"] = targetClient, ["scheduled_at"] = scheduledAt, ["total_price"] = total,
            ["total_page_count"] = totalPages, ["total_sheet_count"] = totalSheets,
        };
        if (targetClient.Length > 0 || scheduleMode == "now")
        {
            var payload = new JsonObject { ["order_id"] = orderId, ["order_number"] = orderNumber, ["target_client_id"] = targetClient, ["status"] = extra["status"]!.DeepClone(), ["server_ts"] = Now.ToUnixTimeSeconds() };
            if (targetClient.Length > 0) await _realtime.SendEventAsync(targetClient, "print_task", payload, ct).ConfigureAwait(false);
            else await _realtime.BroadcastAsync("print_task", payload, ct).ConfigureAwait(false);
        }
        return OkTime("OK", "下单成功", extra);
    }

    public async Task<ServiceResult> ListOrdersAsync(string clientId, string? idsRaw, string? requestIdRaw, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var where = new List<string> { "openid='local'", "submitted_by_client=$c" };
        var args = new List<(string, object)> { ("$c", clientId) };
        var idsRawTrim = (idsRaw ?? "").Trim();
        if (idsRawTrim.Length > 0)
        {
            var ids = new List<long>();
            foreach (var part in idsRawTrim.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) ids.Add(id); else return Fail(400, "BAD_REQUEST", "ids 必须是逗号分隔的数字");
            if (ids.Count == 0) return Fail(400, "BAD_REQUEST", "ids 必须是逗号分隔的数字");
            ids = ids.Take(200).ToList();
            where.Add("id IN (" + string.Join(",", ids.Select((_, i) => "$id" + i)) + ")");
            for (var i = 0; i < ids.Count; i++) args.Add(("$id" + i, ids[i]));
        }
        var reqId = (requestIdRaw ?? "").Trim();
        if (reqId.Length > 0) { where.Add("client_request_id=$rid"); args.Add(("$rid", reqId.Length > 128 ? reqId[..128] : reqId)); }
        var orders = new JsonArray();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, COALESCE(order_number,''), COALESCE(status,''), COALESCE(source,''), COALESCE(is_admin_print,0), COALESCE(owner_name,''), COALESCE(target_client,''), COALESCE(schedule_mode,'now'), COALESCE(scheduled_at,''), COALESCE(total_price,0), COALESCE(created_at,''), COALESCE(client_request_id,''), COALESCE(received_client,''), COALESCE(auto_print,0), COALESCE(remark,'') FROM orders WHERE " + string.Join(" AND ", where) + " ORDER BY id DESC LIMIT 500";
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = r.GetInt64(0);
                var target = r.IsDBNull(6) ? "" : r.GetString(6);
                var recv = r.IsDBNull(12) ? "" : r.GetString(12);
                var online = false;
                var targetLabel = "";
                var recvLabel = "";
                if (target.Length > 0)
                {
                    (targetLabel, online) = await ReadDeviceLabelAndOnlineAsync(conn, target, ct).ConfigureAwait(false);
                }
                if (recv.Length > 0)
                {
                    (recvLabel, _) = await ReadDeviceLabelAndOnlineAsync(conn, recv, ct).ConfigureAwait(false);
                }
                orders.Add(new JsonObject
                {
                    ["id"] = id, ["order_id"] = id,
                    ["order_number"] = r.IsDBNull(1) ? "" : r.GetString(1), ["status"] = r.IsDBNull(2) ? "" : r.GetString(2),
                    ["source"] = r.IsDBNull(3) ? "" : r.GetString(3), ["is_admin_print"] = !r.IsDBNull(4) && r.GetInt64(4) != 0,
                    ["owner_name"] = r.IsDBNull(5) ? "" : r.GetString(5),
                    ["target_client_id"] = target, ["target_label"] = targetLabel, ["target_online"] = online,
                    ["received_client"] = recv, ["received_label"] = recvLabel,
                    ["auto_print"] = r.IsDBNull(13) ? 0 : (int)r.GetInt64(13),
                    ["remark"] = r.IsDBNull(14) ? "" : r.GetString(14).Trim(),
                    ["schedule_mode"] = r.IsDBNull(7) ? "now" : r.GetString(7), ["scheduled_at"] = r.IsDBNull(8) ? "" : r.GetString(8),
                    ["total_price"] = r.IsDBNull(9) ? 0 : r.GetDouble(9), ["created_at"] = r.IsDBNull(10) ? "" : r.GetString(10),
                    ["client_request_id"] = r.IsDBNull(11) ? "" : r.GetString(11),
                });
            }
        }
        var (sp, dp, csp, cdp) = await ReadPricesAsync(ct).ConfigureAwait(false);
        await using (var files = conn.CreateCommand())
        {
            files.CommandText = """
                SELECT order_id, id, COALESCE(file_id,''), file_name, COALESCE(copies,1), COALESCE(page_count,1), COALESCE(duplex,'on'),
                       COALESCE(page_range,''), COALESCE(status,''), COALESCE(total_price,0), COALESCE(color_mode,'grayscale'),
                       COALESCE("collate",1), COALESCE(pages_per_sheet,1), COALESCE(ppt_options,'{}'), COALESCE(page_count_verified,1),
                       COALESCE(is_free,0), COALESCE(reject_reason,''), COALESCE(md_engine,'')
                FROM order_files WHERE order_id IN (SELECT id FROM orders WHERE openid='local' AND submitted_by_client=$c) ORDER BY sort_index ASC, id ASC
                """;
            files.Parameters.AddWithValue("$c", clientId);
            var byOrder = new Dictionary<long, JsonArray>();
            foreach (var node in orders) byOrder[(long)node!["id"]!] = new JsonArray();
            await using var fr = await files.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await fr.ReadAsync(ct).ConfigureAwait(false))
            {
                var oid = fr.GetInt64(0);
                if (!byOrder.TryGetValue(oid, out var arr)) continue;
                var fileName = fr.IsDBNull(3) ? "" : fr.GetString(3);
                var pageCount = fr.IsDBNull(5) ? 1 : fr.GetInt32(5);
                var copies = fr.IsDBNull(4) ? 1 : fr.GetInt32(4);
                var duplex = fr.IsDBNull(6) ? "on" : fr.GetString(6);
                var pageRange = fr.IsDBNull(7) ? "" : fr.GetString(7);
                var colorMode = OrderMath.NormalizeColorMode(fr.IsDBNull(10) ? "" : fr.GetString(10));
                var collate = OrderMath.NormalizeCollate(fr.IsDBNull(11) ? 1 : fr.GetInt32(11));
                var nup = OrderMath.NormalizePagesPerSheet(fr.IsDBNull(12) ? 1 : fr.GetInt32(12));
                var pptJson = fr.IsDBNull(13) ? "{}" : fr.GetString(13);
                var verified = !fr.IsDBNull(14) && fr.GetInt32(14) != 0;
                var isFree = !fr.IsDBNull(15) && fr.GetInt32(15) != 0;
                var snap = OrderMath.Compute(pageCount, copies, duplex, pageRange, "", sp, dp, colorMode, csp, cdp, nup);
                arr.Add(new JsonObject
                {
                    ["id"] = fr.GetInt64(1), ["task_id"] = fr.GetInt64(1), ["file_id"] = fr.IsDBNull(2) ? "" : fr.GetString(2),
                    ["file_name"] = fileName, ["copies"] = copies, ["page_count"] = pageCount, ["raw_page_count"] = pageCount,
                    ["duplex"] = duplex, ["page_range"] = pageRange, ["status"] = fr.IsDBNull(8) ? "" : fr.GetString(8),
                    ["total_price"] = Math.Round(fr.IsDBNull(9) ? 0 : fr.GetDouble(9), 2),
                    ["color_mode"] = colorMode, ["collate"] = collate, ["is_collated"] = collate, ["pages_per_sheet"] = nup,
                    ["ppt_options"] = OrderMath.ParsePptOptions(pptJson), ["ppt_options_json"] = pptJson,
                    ["has_color"] = colorMode == "color",
                    ["price_pending"] = OrderMath.IsPricePending(fileName, pageCount, verified ? 1 : 0, isFree),
                    ["effective_pages"] = snap.EffectivePagesPerCopy, ["sheets"] = snap.SheetsPerCopy,
                    ["total_pages"] = snap.TotalPackedPages, ["total_sheets"] = snap.TotalSheets,
                    ["page_count_verified"] = verified, ["is_free"] = isFree,
                    ["reject_reason"] = fr.IsDBNull(16) ? "" : fr.GetString(16),
                    ["md_engine"] = fr.IsDBNull(17) ? "" : fr.GetString(17),
                    ["stage"] = "",
                });
            }
            foreach (var node in orders)
            {
                var oid = (long)node!["id"]!;
                var arr = byOrder[oid];
                node["files"] = arr;
                long totalPages = 0, totalSheets = 0;
                bool hasColor = false, pricePending = false;
                foreach (var fn in arr)
                {
                    if (fn is not JsonObject fo) continue;
                    totalPages += fo["total_pages"]?.GetValue<int>() ?? 0;
                    totalSheets += fo["total_sheets"]?.GetValue<int>() ?? 0;
                    if (fo["has_color"]?.GetValue<bool>() == true) hasColor = true;
                    if (fo["price_pending"]?.GetValue<bool>() == true) pricePending = true;
                }
                node["total_page_count"] = totalPages;
                node["total_sheet_count"] = totalSheets;
                node["total_pages"] = totalPages;
                node["total_sheets"] = totalSheets;
                node["file_count"] = arr.Count;
                node["has_color"] = hasColor;
                node["price_pending"] = pricePending;
            }
        }
        return OkTime("OK", "ok", new JsonObject { ["orders"] = orders });
    }

    public async Task<ServiceResult> CancelAsync(string clientId, JsonObject data, CancellationToken ct = default)
    {
        if (!long.TryParse((data["order_id"]?.ToString() ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var orderId) || orderId <= 0)
            return Fail(400, "BAD_REQUEST", "缺少或非法的 order_id");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        string status, openid, submittedBy, target;
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT COALESCE(status,''), COALESCE(openid,''), COALESCE(submitted_by_client,''), COALESCE(target_client,'') FROM orders WHERE id=$id";
            q.Parameters.AddWithValue("$id", orderId);
            await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) { await tx.RollbackAsync(ct).ConfigureAwait(false); return Fail(404, "ORDER_NOT_FOUND", "订单不存在"); }
            status = r.GetString(0); openid = r.GetString(1); submittedBy = r.GetString(2); target = r.GetString(3);
        }
        if (openid != "local" || (submittedBy != clientId && target != clientId)) { await tx.RollbackAsync(ct).ConfigureAwait(false); return Fail(403, "FORBIDDEN", "无权取消该订单"); }
        if (status is "sent" or "canceled" or "failed" or "abandoned" or "rejected" or "timeout") { await tx.RollbackAsync(ct).ConfigureAwait(false); return Fail(409, status == "sent" ? "CANCEL_AFTER_PAPER" : "ORDER_FINAL", "订单已出纸或已终结，无法取消"); }
        var printed = false;
        await using (var chk = conn.CreateCommand())
        {
            chk.Transaction = tx; chk.CommandText = "SELECT COUNT(*) FROM order_files WHERE order_id=$id AND status IN ('printing','accepted','sent')"; chk.Parameters.AddWithValue("$id", orderId);
            printed = Convert.ToInt64(await chk.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0;
        }
        if (printed) { await tx.RollbackAsync(ct).ConfigureAwait(false); return Fail(409, "CANCEL_AFTER_PAPER", "订单已进入打印流程，无法取消"); }
        await using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = "UPDATE order_files SET status='canceled', locked_at='' WHERE order_id=$id AND status IN ('queued','scheduled','reserved','waiting','downloading'); UPDATE orders SET status='canceled' WHERE id=$id; DELETE FROM order_claims WHERE order_file_id IN (SELECT id FROM order_files WHERE order_id=$id);";
            upd.Parameters.AddWithValue("$id", orderId);
            await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return OkTime("OK", "订单已取消", new JsonObject { ["order_id"] = orderId, ["status"] = "canceled" });
    }

    private static bool ParseBoolFlag(JsonNode node, bool defaultValue)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<int>(out var i)) return i != 0;
            if (v.TryGetValue<long>(out var l)) return l != 0;
            if (v.TryGetValue<double>(out var d)) return d != 0;
            if (v.TryGetValue<string>(out var s))
            {
                var norm = s.Trim().ToLowerInvariant();
                if (norm is "0" or "false" or "no" or "off") return false;
                if (norm is "1" or "true" or "yes" or "on") return true;
            }
        }

        return defaultValue;
    }

    private async Task<(string Label, bool Online)> ReadDeviceLabelAndOnlineAsync(SqliteConnection conn, string cid, CancellationToken ct)
    {
        await using var dq = conn.CreateCommand();
        dq.CommandText = "SELECT COALESCE(device_name,''), COALESCE(last_seen,'') FROM devices WHERE client_id=$c AND deleted_at=''";
        dq.Parameters.AddWithValue("$c", cid);
        await using var dr = await dq.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await dr.ReadAsync(ct).ConfigureAwait(false))
        {
            return (cid, false);
        }

        var name = dr.IsDBNull(0) ? "" : dr.GetString(0).Trim();
        var last = dr.IsDBNull(1) ? "" : dr.GetString(1);
        var online = last.Length > 0 && string.CompareOrdinal(last, Now.AddSeconds(-120).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)) >= 0;
        var label = name.Length > 0 && !string.Equals(name, cid, StringComparison.Ordinal)
            ? $"{name} ({cid})"
            : cid;
        return (label, online);
    }

    private async Task<(decimal Simplex, decimal Duplex, decimal ColorSimplex, decimal ColorDuplex)> ReadPricesAsync(CancellationToken ct)
    {
        var pricing = await _pricing.GetAsync(ct).ConfigureAwait(false);
        var node = pricing.Body["pricing"] as JsonObject ?? new JsonObject();
        static decimal Parse(JsonObject n, string key, decimal fallback)
            => decimal.TryParse(n[key]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : fallback;
        return (Parse(node, "simplex_price", 0.2m), Parse(node, "duplex_price", 0.3m),
            Parse(node, "color_simplex_price", 0.4m), Parse(node, "color_duplex_price", 0.6m));
    }
}
