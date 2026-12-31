using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Users;
using Hn.Contracts.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Hn.Backend.Orders;

/// <summary>
/// 订单/父子单状态机与人工订正核心。来源硬规矩 5、终态人工订正与设备终裁硬规矩 6、统一计价硬规矩 7。
/// 所有 SQLite 写路径使用 BEGIN IMMEDIATE；仅写本地配置库，不触达生产或桌面打印端。
/// </summary>
public sealed class OrderLifecycleService
{
    public static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);
    private readonly SqliteConnectionFactory _factory;
    private readonly ILogger<OrderLifecycleService> _logger;
    private readonly TimeProvider _time;
    private readonly BackendOptions _options;

    public OrderLifecycleService(SqliteConnectionFactory factory, ILogger<OrderLifecycleService> logger, TimeProvider time, BackendOptions options)
    {
        _factory = factory;
        _logger = logger;
        _time = time;
        _options = options;
    }

    private DateTime NowLocal => _time.GetUtcNow().ToOffset(ChinaOffset).DateTime;
    private string NowText => NowLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private sealed record PriceConfig(decimal Simplex, decimal Duplex, decimal ColorSimplex, decimal ColorDuplex, Dictionary<string, decimal> Delivery, Dictionary<string, decimal> Urgency, decimal CoverDefault);

    private PriceConfig ReadPrices()
    {
        decimal sp = 0.2m, dp = 0.3m, csp = 0.4m, cdp = 0.6m, cover = 0.10m;
        var delivery = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var urgency = new Dictionary<string, decimal>(StringComparer.Ordinal);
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
                    if (node["cover_page_price"] is JsonValue cv && decimal.TryParse(cv.ToJsonString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var c) && c >= 0) cover = c;
                    if (node["delivery_percentages"] is JsonObject djo)
                        foreach (var kv in djo) if (decimal.TryParse(kv.Value?.ToJsonString() ?? "", NumberStyles.Number, CultureInfo.InvariantCulture, out var p) && p >= 0) delivery[kv.Key] = p;
                    if (node["urgency_prices"] is JsonObject ujo)
                        foreach (var kv in ujo) if (decimal.TryParse(kv.Value?.ToJsonString() ?? "", NumberStyles.Number, CultureInfo.InvariantCulture, out var p) && p >= 0) urgency[kv.Key] = p;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("order pricing config unreadable type={Type}; using defaults", ex.GetType().Name);
        }
        return new PriceConfig(sp, dp, csp, cdp, delivery, urgency, cover);
    }

    private static ServiceResult Ok(JsonObject body) => new(200, body);
    private static ServiceResult Fail(int status, string message, string? code = null)
    {
        var b = new JsonObject { ["success"] = false, ["message"] = message };
        if (!string.IsNullOrEmpty(code)) b["code"] = code;
        return new(status, b);
    }

    private static bool TryBool(JsonNode? node, out bool value)
    {
        value = false;
        if (node is null) return false;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) { value = b; return true; }
            if (v.TryGetValue<int>(out var i)) { value = i != 0; return true; }
            if (v.TryGetValue<double>(out var d)) { value = d != 0; return true; }
            if (v.TryGetValue<string>(out var s))
            {
                var t = s.Trim().ToLowerInvariant();
                if (t is "true" or "1" or "yes" or "on") { value = true; return true; }
                if (t is "false" or "0" or "no" or "off") { value = false; return true; }
            }
        }
        return false;
    }

    private static bool TryInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is null) return false;
        var s = node is JsonValue ? node.ToString() : "";
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static string Text(JsonObject? o, string key, string fallback = "")
        => o is not null && o.TryGetPropertyValue(key, out var n) && n is not null ? JsonRead.Str(o, key, fallback) : fallback;

    private static bool TryParseCanonicalId(JsonNode? node, out long id)
    {
        id = 0;
        if (node is not JsonValue v) return false;
        string raw;
        if (v.TryGetValue<long>(out var l)) { id = l; return l > 0 && l <= long.MaxValue; }
        if (v.TryGetValue<string>(out var s)) raw = s; else return false;
        if (raw.Length == 0 || (raw.Length > 1 && raw[0] == '0') || raw.Any(c => c < '0' || c > '9')) return false;
        return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }

    private static string DateText(DateTime dt) => dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private async Task<string> NextNumberInTransactionAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        var date = NowLocal.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var prefix = "HN" + date + "-";
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT order_number FROM orders WHERE order_number LIKE $p || '%' ORDER BY order_number DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$p", prefix);
        var last = await cmd.ExecuteScalarAsync(ct) as string;
        var seq = 0;
        if (!string.IsNullOrEmpty(last) && last.Length > prefix.Length && int.TryParse(last[prefix.Length..], out var n)) seq = n;
        return prefix + (seq + 1).ToString("0000", CultureInfo.InvariantCulture);
    }

    private async Task<JsonObject?> ReadOrderBasicAsync(SqliteConnection conn, SqliteTransaction? tx, string orderNumber, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT id, order_number, openid, source, status, owner_name FROM orders WHERE order_number=$n LIMIT 1";
        cmd.Parameters.AddWithValue("$n", orderNumber);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new JsonObject
        {
            ["id"] = r.GetInt64(0), ["order_number"] = r.GetString(1), ["openid"] = r.GetString(2),
            ["source"] = r.IsDBNull(3) ? "" : r.GetString(3), ["status"] = r.GetString(4),
            ["owner_name"] = r.IsDBNull(5) ? "" : r.GetString(5),
        };
    }

    private static bool IsLocalOrder(string openid, string source)
        => string.Equals(openid, "local", StringComparison.Ordinal) || source is "" or "local";

    // ==================== next_order_number ====================

    public async Task<ServiceResult> NextOrderNumberAsync(string clientId, JsonObject? input, CancellationToken ct = default)
    {
        var data = input ?? new JsonObject();
        var requestId = Text(data, "request_id").Trim();
        if (requestId.Length > 128) requestId = requestId[..128];
        var owner = Text(data, "owner_name").Trim();
        if (owner.Length > 100) owner = owner[..100];
        if (owner.Length == 0) owner = "门店管理员";
        var isAdminPrint = 1;
        if (data.TryGetPropertyValue("is_admin_print", out var iapNode) && iapNode is not null)
            isAdminPrint = TryBool(iapNode, out var b) ? (b ? 1 : 0) : (iapNode.ToString() is "" or "0" or "false" or "False" ? 0 : 1);

        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        try
        {
            if (requestId.Length > 0)
            {
                await using var q = conn.CreateCommand();
                q.Transaction = tx;
                q.CommandText = "SELECT order_number, status FROM orders WHERE openid='local' AND client_request_id=$r ORDER BY id DESC LIMIT 1";
                q.Parameters.AddWithValue("$r", requestId);
                await using var qr = await q.ExecuteReaderAsync(ct);
                if (await qr.ReadAsync(ct))
                {
                    var existingNo = qr.GetString(0);
                    var st = qr.GetString(1);
                    await qr.DisposeAsync();
                    if (st == "reserved")
                    {
                        await tx.CommitAsync(ct);
                        return Ok(new JsonObject { ["success"] = true, ["order_number"] = existingNo, ["reused"] = true });
                    }
                    // 同一把钥匙已绑定终态订单：新单必须换号且不携带旧幂等键（由唯一索引兜底）。
                    requestId = "";
                }
            }
            var number = await NextNumberInTransactionAsync(conn, tx, ct);
            await using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO orders (file, copies, status, created_at, openid, order_number, source, owner_name,
                                    is_admin_print, client_request_id, page_count, total_price)
                VALUES ('（预留位置）', 1, 'reserved', $c, 'local', $n, 'local', $o, $a, $rid, 0, 0)
                """;
            ins.Parameters.AddWithValue("$c", NowText);
            ins.Parameters.AddWithValue("$n", number);
            ins.Parameters.AddWithValue("$o", owner);
            ins.Parameters.AddWithValue("$a", isAdminPrint);
            ins.Parameters.AddWithValue("$rid", requestId);
            await ins.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return Ok(new JsonObject
            {
                ["success"] = true, ["order_number"] = number, ["reused"] = false,
                ["status"] = "reserved", ["server_ts"] = NowText,
            });
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19 && requestId.Length > 0)
        {
            await tx.RollbackAsync(ct);
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT order_number, status FROM orders WHERE openid='local' AND client_request_id=$r ORDER BY id DESC LIMIT 1";
            q.Parameters.AddWithValue("$r", requestId);
            await using var qr = await q.ExecuteReaderAsync(ct);
            if (await qr.ReadAsync(ct) && qr.GetString(1) == "reserved")
                return Ok(new JsonObject { ["success"] = true, ["order_number"] = qr.GetString(0), ["reused"] = true });
            return Fail(500, "服务器内部错误");
        }
    }

    // ==================== submit_order ====================

    private sealed record PlannedFile(string FileId, string FileName, int Copies, int PageCount, bool Verified, string PageRange, string Duplex,
        string SimplexPages, int BlankTailExclude, string ImageOrientation, int SortIndex, string BundleId, string BundleLabel,
        OrderPriceSnapshot Snapshot, string Status, string ColorMode, int PagesPerSheet, bool Collate, string PptOptions);

    public async Task<ServiceResult> CreateOrderAsync(AuthenticatedUser user, JsonObject data, CancellationToken ct = default)
    {
        // 来源只由创建入口和显式 client 决定；payload 内的 source 永不参与写入（硬规矩 5）。
        var client = Text(data, "client", "wechat").Trim().ToLowerInvariant();
        var source = client is "wechat" or "app" ? client : "wechat";
        var prices = ReadPrices();
        var duplexDefault = Text(data, "duplex", "on").Trim().ToLowerInvariant() == "on" ? "on" : "off";

        // 附加服务：类型不合法 400；数值边界按 Python 钳制，服务端定价覆盖客户端金额。
        bool deliveryEnabled;
        string deliveryLocation;
        decimal deliveryPercent;
        string urgency;
        decimal urgencyPrice;
        int coverPage;
        decimal coverPagePrice;
        string pickupAddress;
        try
        {
            // 兼容 JSON 布尔 true/false 与旧 0/1（Python int(True)==1 同口径）。
            deliveryEnabled = data.TryGetPropertyValue("delivery_enabled", out var de) && de is not null
                && (TryBool(de, out var deb) ? deb : (TryInt(de, out var dei) && dei != 0));
            deliveryLocation = FlexibleValues.ReadString(JsonSerializer.SerializeToElement(data["delivery_location"] ?? JsonValue.Create(""))).Trim();
            deliveryPercent = ClampDecimal(data["delivery_percentage"], 0m, 100m);
            urgency = Text(data, "urgency", "低");
            urgencyPrice = ClampDecimal(data["urgency_price"], 0m, 100m);
            // cover_page 是「首页数量」整数，不是布尔：仅真正 JSON 布尔 true/false 映射 1/0，
            // 数字（含 2、3…）必须原样交给 TryInt，不能被 TryBool 的「非零即真」压成 1。
            coverPage = data["cover_page"] is null ? 0
                : data["cover_page"] is JsonValue cpv && cpv.TryGetValue<bool>(out var cpb) ? (cpb ? 1 : 0)
                : TryInt(data["cover_page"], out var cpi) ? cpi
                : throw new FormatException();
            coverPagePrice = ClampDecimal(data["cover_page_price"], 0m, 100m);
            pickupAddress = Text(data, "pickup_address");
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidOperationException or ArgumentException)
        {
            return Fail(400, "附加服务参数格式不正确");
        }
        if (!deliveryEnabled) deliveryPercent = 0m;
        if (prices.Delivery.TryGetValue(deliveryLocation, out var dpOverride)) deliveryPercent = deliveryEnabled ? dpOverride : 0m;
        if (prices.Urgency.TryGetValue(urgency, out var upOverride)) urgencyPrice = upOverride;
        if (coverPage > 0) coverPagePrice = prices.CoverDefault;
        if (coverPage < 0) coverPage = 0;
        var remark = Text(data, "remark").Trim();
        if (remark.Length > 100) remark = remark[..100];
        var ownerName = Text(data, "owner_name").Trim();
        if (ownerName.Length > 100) ownerName = ownerName[..100];
        // 仅管理员可设置管理员自打；普通用户/顾客 payload 里带 is_admin_print=true 一律强制 0（防伪造逃避营收统计）。
        int isAdminPrint = user.IsAdmin ? 1 : 0;
        if (data.TryGetPropertyValue("is_admin_print", out var adminNode) && adminNode is not null && user.IsAdmin)
            isAdminPrint = TryBool(adminNode, out var ab) && ab ? 1 : 0;
        if (!user.IsAdmin) isAdminPrint = 0;
        var autoPrint = data.TryGetPropertyValue("auto_print", out var apNode) && apNode is not null && TryBool(apNode, out var ap) && ap;
        var targetClient = Text(data, "target_client_id").Trim();
        if (targetClient.Length > 64) targetClient = targetClient[..64];
        var clientRequestId = Text(data, "client_request_id").Trim();
        if (clientRequestId.Length > 128) clientRequestId = clientRequestId[..128];

        // 预约折算（服务器 +08:00 为唯一锚点）。
        var scheduleMode = Text(data, "schedule_mode", "now").Trim();
        if (scheduleMode is not ("now" or "at" or "countdown")) scheduleMode = "now";
        var scheduledAt = "";
        var now = NowLocal;
        if (scheduleMode == "at")
        {
            var rawAt = Text(data, "scheduled_at").Trim();
            DateTime target;
            if (rawAt.Length > 0)
            {
                if (!DateTime.TryParseExact(rawAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out target))
                    return Fail(400, "预约时间格式不正确（应为 YYYY-MM-DD HH:MM:SS）", "SCHEDULE_INVALID");
            }
            else
            {
                var dayText = Text(data, "schedule_day", "0").Trim();
                var timeText = Text(data, "schedule_time").Trim();
                if (!int.TryParse(dayText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var day) || day is < 0 or > 2)
                    return Fail(400, "预约日期格式不正确");
                var parts = timeText.Split(':');
                if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hh)
                    || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mm) || hh > 23 || mm > 59 || parts[1].Length != 2)
                    return Fail(400, "预约时间格式不正确");
                target = now.Date.AddDays(day).AddHours(hh).AddMinutes(mm);
                if (target <= now) return Fail(400, "预约时间已过，请重新选择");
                scheduledAt = DateText(target);
            }
            if (scheduledAt.Length == 0)
            {
                if (target <= now.AddSeconds(60)) return Fail(400, "预约时间已过或太近（至少需提前 1 分钟）", "SCHEDULE_IN_PAST");
                if (target > now.AddDays(7)) return Fail(400, "预约时间最远只能选 7 天内", "SCHEDULE_TOO_FAR");
                scheduledAt = DateText(target);
            }
        }
        else if (scheduleMode == "countdown")
        {
            var rawCd = Text(data, "countdown_seconds", "0").Trim();
            if (!int.TryParse(rawCd, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)) return Fail(400, "倒计时时长必须是数字");
            if (seconds < 1 || seconds > 604800) return Fail(400, "倒计时时长必须在 1 秒到 7 天之间", "COUNTDOWN_RANGE");
            scheduledAt = DateText(now.AddSeconds(seconds));
        }
        if (scheduleMode != "now") autoPrint = true;
        var initialStatus = scheduleMode == "now" ? "queued" : "scheduled";

        // files 规划（原始数组最多 20 项；读盘/解析在写事务前完成）。
        var filesInput = data["files"] as JsonArray;
        if (filesInput is null)
        {
            var legacy = new JsonObject
            {
                ["file_id"] = data["file_id"]?.DeepClone(), ["file"] = data["file"]?.DeepClone(),
                ["copies"] = data["copies"]?.DeepClone(),
            };
            if (Text(legacy, "file").Length == 0 && Text(legacy, "file_id").Length == 0)
                return Fail(400, "请提供 files 或 file_id 字段");
            filesInput = new JsonArray(legacy);
        }
        if (filesInput.Count == 0) return Fail(400, "files 字段必须是非空数组");
        if (filesInput.Count > 20) return Fail(400, "单次最多提交 20 个文件");

        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        var planned = new List<PlannedFile>();
        var pos = 0;
        foreach (var raw in filesInput)
        {
            if (raw is not JsonObject item) return Fail(400, "files 元素必须是对象");
            var fileId = Text(item, "file_id").Trim();
            var fileName = Text(item, "file").Trim();
            if (fileName.Length == 0) fileName = Text(item, "file_name").Trim();
            var dbPages = 0;
            var dbVerified = false;
            if (fileId.Length > 0)
            {
                await using var f = conn.CreateCommand();
                f.CommandText = "SELECT original_name, COALESCE(page_count,0), COALESCE(page_count_verified,0) FROM files WHERE id=$id";
                f.Parameters.AddWithValue("$id", fileId);
                await using var fr = await f.ExecuteReaderAsync(ct);
                if (await fr.ReadAsync(ct))
                {
                    if (fileName.Length == 0) fileName = fr.GetString(0);
                    dbPages = fr.GetInt32(1);
                    dbVerified = fr.GetInt32(2) != 0;
                }
            }
            if (fileName.Length == 0) return Fail(400, "files 元素缺少文件名");
            if (fileName.Length > 200) fileName = fileName[..200];

            var copies = 1;
            if (item["copies"] is not null && !TryInt(item["copies"], out copies)) return Fail(400, "copies 不合法");
            if (copies < 1 || copies > 99) return Fail(400, "copies 必须在 1-99 之间");

            var pageCount = dbPages;
            if (item["page_count"] is not null)
            {
                if (!TryInt(item["page_count"], out pageCount) || pageCount < 0) return Fail(400, "page_count 不合法");
            }
            if (pageCount <= 0) pageCount = 1;
            bool verified;
            if (item.TryGetPropertyValue("page_count_verified", out var pv) && pv is not null) verified = TryBool(pv, out var vb) && vb;
            else verified = dbVerified || item["page_count"] is not null;
            var pageRange = Text(item, "page_range").Trim();
            if (pageRange.Length > 500) return Fail(400, "page_range 过长");
            var mode = item.TryGetPropertyValue("duplex", out var dnode) && dnode is not null
                ? (Text(item, "duplex").Trim().ToLowerInvariant() == "on" ? "on" : "off")
                : duplexDefault;
            // 硬规矩 1：1 页文件的生效值永远是 off（与是否已确认无关）。
            if (pageCount <= 1) mode = "off";
            var simplex = Text(item, "simplex_pages").Trim();
            if (simplex.Length > 500) return Fail(400, "simplex_pages 过长");
            var blankTail = 0;
            if (item.TryGetPropertyValue("blank_tail_exclude", out var bt) && bt is not null && TryBool(bt, out var btb) && btb) blankTail = 1;
            var orientation = Text(item, "image_orientation", "auto").Trim();
            if (orientation.Length == 0) orientation = "auto";
            var sortIndex = pos;
            if (item["sort_index"] is not null && TryInt(item["sort_index"], out var si)) sortIndex = si;
            var bundleId = Text(item, "bundle_id").Trim(); if (bundleId.Length > 64) bundleId = bundleId[..64];
            var bundleLabel = Text(item, "bundle_label").Trim(); if (bundleLabel.Length > 64) bundleLabel = bundleLabel[..64];

            var colorMode = OrderMath.NormalizeColorMode(item["color_mode"]);
            var pagesPerSheet = OrderMath.NormalizePagesPerSheet(item["pages_per_sheet"]);
            var collate = OrderMath.NormalizeCollate(item["collate"]);
            var pptOptions = OrderMath.NormalizePptOptions(item["ppt_options"]);

            var snap = OrderMath.Compute(pageCount, copies, mode, pageRange, simplex, prices.Simplex, prices.Duplex,
                colorMode, prices.ColorSimplex, prices.ColorDuplex, pagesPerSheet);
            planned.Add(new PlannedFile(fileId, fileName, copies, pageCount, verified, pageRange, mode, simplex, blankTail,
                orientation, sortIndex, bundleId, bundleLabel, snap, initialStatus, colorMode, pagesPerSheet, collate, pptOptions));
            pos++;
        }

        var baseTotal = planned.Sum(p => (decimal)p.Snapshot.TotalPrice);
        decimal urgencyFee = urgencyPrice;
        decimal coverFee = coverPage > 0 ? Math.Round(coverPagePrice * coverPage, 2, MidpointRounding.AwayFromZero) : 0m;
        decimal deliveryFee = deliveryPercent > 0 ? Math.Round(baseTotal * deliveryPercent / 100m, 2, MidpointRounding.AwayFromZero) : 0m;
        var total = (double)Math.Round(baseTotal + urgencyFee + coverFee + deliveryFee, 2, MidpointRounding.AwayFromZero);
        var totalPageCount = planned.Sum(p => p.Snapshot.TotalPackedPages);
        var totalSheets = planned.Sum(p => p.Snapshot.TotalSheets);

        await using var tx = conn.BeginTransaction(deferred: false);
        try
        {
            // 幂等：同 openid + client_request_id 10 分钟内且未取消返回原单。
            if (clientRequestId.Length > 0)
            {
                await using var dup = conn.CreateCommand();
                dup.Transaction = tx;
                dup.CommandText = "SELECT id, status, created_at FROM orders WHERE openid=$o AND client_request_id=$r ORDER BY id DESC LIMIT 1";
                dup.Parameters.AddWithValue("$o", user.OpenId);
                dup.Parameters.AddWithValue("$r", clientRequestId);
                await using var dr = await dup.ExecuteReaderAsync(ct);
                if (await dr.ReadAsync(ct))
                {
                    var dupId = dr.GetInt64(0);
                    var dupStatus = dr.GetString(1);
                    var dupCreated = dr.GetString(2);
                    await dr.DisposeAsync();
                    if (dupStatus != "canceled" && DateTime.TryParseExact(dupCreated, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var made)
                        && made >= now.AddMinutes(-10))
                    {
                        await tx.CommitAsync(ct);
                        var original = await ReadOrderByIdAsync(conn, null, dupId, user, ct);
                        if (original is not null)
                        {
                            original["duplicate"] = true;
                            original["message"] = "重复提交，返回原订单";
                            return Ok(original);
                        }
                    }
                    // 已取消或超时：换新幂等键，避免撞唯一索引。
                    clientRequestId = clientRequestId + "-r" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
                }
            }

            var orderNumber = await NextNumberInTransactionAsync(conn, tx, ct);
            var createdAt = NowText;
            decimal orderPerPage = planned[0].ColorMode == "color"
                ? (planned[0].Duplex == "on" ? prices.ColorDuplex : prices.ColorSimplex)
                : (planned[0].Duplex == "on" ? prices.Duplex : prices.Simplex);
            await using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO orders (file_id, file, copies, status, created_at, openid, duplex, page_count, price_per_page, total_price,
                        is_free, order_number, source, owner_name, is_admin_print, remark, client_request_id,
                        delivery_enabled, delivery_location, delivery_percentage, urgency, urgency_price, cover_page, cover_page_price, pickup_address,
                        auto_print, schedule_mode, scheduled_at, target_client)
                    VALUES ($fid, $file, 0, $status, $created, $openid, $duplex, 0, $pp, $total, 0, $num, $source, $owner, $admin, $remark, $rid,
                        $de, $dl, $dp, $ur, $up, $cp, $cpp, $pa, $ap, $sm, $sa, $tc)
                    """;
                ins.Parameters.AddWithValue("$fid", planned[0].FileId.Length == 0 ? DBNull.Value : planned[0].FileId);
                ins.Parameters.AddWithValue("$file", planned[0].FileName);
                ins.Parameters.AddWithValue("$status", initialStatus);
                ins.Parameters.AddWithValue("$created", createdAt);
                ins.Parameters.AddWithValue("$openid", user.OpenId);
                ins.Parameters.AddWithValue("$duplex", duplexDefault);
                ins.Parameters.AddWithValue("$total", total);
                ins.Parameters.AddWithValue("$pp", (double)orderPerPage);
                ins.Parameters.AddWithValue("$num", orderNumber);
                ins.Parameters.AddWithValue("$source", source);
                ins.Parameters.AddWithValue("$owner", ownerName);
                ins.Parameters.AddWithValue("$admin", isAdminPrint);
                ins.Parameters.AddWithValue("$remark", remark);
                ins.Parameters.AddWithValue("$rid", clientRequestId);
                ins.Parameters.AddWithValue("$de", deliveryEnabled ? 1 : 0);
                ins.Parameters.AddWithValue("$dl", deliveryLocation);
                ins.Parameters.AddWithValue("$dp", (double)deliveryPercent);
                ins.Parameters.AddWithValue("$ur", urgency);
                ins.Parameters.AddWithValue("$up", (double)urgencyPrice);
                ins.Parameters.AddWithValue("$cp", coverPage);
                ins.Parameters.AddWithValue("$cpp", (double)coverPagePrice);
                ins.Parameters.AddWithValue("$pa", pickupAddress);
                ins.Parameters.AddWithValue("$ap", autoPrint ? 1 : 0);
                ins.Parameters.AddWithValue("$sm", scheduleMode);
                ins.Parameters.AddWithValue("$sa", scheduledAt);
                ins.Parameters.AddWithValue("$tc", targetClient);
                await ins.ExecuteNonQueryAsync(ct);
            }
            await using var idCmd = conn.CreateCommand();
            idCmd.Transaction = tx;
            idCmd.CommandText = "SELECT last_insert_rowid()";
            var orderId = (long)(await idCmd.ExecuteScalarAsync(ct))!;

            foreach (var p in planned)
            {
                await using var of = conn.CreateCommand();
                of.Transaction = tx;
                of.CommandText = """
                    INSERT INTO order_files (order_id, file_id, file_name, copies, page_count, price_per_page, total_price, status, created_at,
                        page_range, page_range_original, duplex, sort_index, bundle_id, bundle_label, image_orientation, simplex_pages,
                        blank_tail_exclude, page_count_verified, reject_reason, locked_at, last_operator_client,
                        color_mode, pages_per_sheet, "collate", ppt_options)
                    VALUES ($oid, $fid, $fn, $copies, $pc, $pp, $tp, $st, $created, $pr, $pr, $dx, $si, $bi, $bl, $io, $sp, $bt, $ver, '', '', '',
                        $cm, $nup, $col, $ppt)
                    """;
                of.Parameters.AddWithValue("$oid", orderId);
                of.Parameters.AddWithValue("$fid", p.FileId.Length == 0 ? DBNull.Value : p.FileId);
                of.Parameters.AddWithValue("$fn", p.FileName);
                of.Parameters.AddWithValue("$copies", p.Copies);
                of.Parameters.AddWithValue("$pc", p.PageCount);
                of.Parameters.AddWithValue("$tp", p.Snapshot.TotalPrice);
                var perPage = p.ColorMode == "color"
                    ? (p.Duplex == "on" ? prices.ColorDuplex : prices.ColorSimplex)
                    : (p.Duplex == "on" ? prices.Duplex : prices.Simplex);
                of.Parameters.AddWithValue("$pp", (double)perPage);
                of.Parameters.AddWithValue("$st", p.Status == "scheduled" ? "scheduled" : "queued");
                of.Parameters.AddWithValue("$created", createdAt);
                of.Parameters.AddWithValue("$pr", p.PageRange);
                of.Parameters.AddWithValue("$dx", p.Duplex);
                of.Parameters.AddWithValue("$si", p.SortIndex);
                of.Parameters.AddWithValue("$bi", p.BundleId);
                of.Parameters.AddWithValue("$bl", p.BundleLabel);
                of.Parameters.AddWithValue("$io", p.ImageOrientation);
                of.Parameters.AddWithValue("$sp", p.SimplexPages);
                of.Parameters.AddWithValue("$bt", p.BlankTailExclude);
                of.Parameters.AddWithValue("$ver", p.Verified ? 1 : 0);
                of.Parameters.AddWithValue("$cm", p.ColorMode);
                of.Parameters.AddWithValue("$nup", p.PagesPerSheet);
                of.Parameters.AddWithValue("$col", p.Collate ? 1 : 0);
                of.Parameters.AddWithValue("$ppt", p.PptOptions);
                await of.ExecuteNonQueryAsync(ct);
            }
            await using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE orders SET page_count=$pc WHERE id=$id";
                upd.Parameters.AddWithValue("$pc", totalPageCount);
                upd.Parameters.AddWithValue("$id", orderId);
                await upd.ExecuteNonQueryAsync(ct);
            }
            await RefreshStatusAsync(conn, tx, orderId, ct);
            // 临时授权一次性消费（对齐 Python 11578-11605）：与建单同一事务，条件 UPDATE 防并发重复下单；
            // 消费失败/临时授权已过期 → 整单回滚拒绝（400），并回写最近一条未关联 order_id 的许可历史。
            if (!user.IsAdmin)
            {
                string? tempUntil = null;
                await using (var tq = conn.CreateCommand())
                {
                    tq.Transaction = tx;
                    tq.CommandText = "SELECT COALESCE(temp_until,'') FROM users WHERE openid=$o";
                    tq.Parameters.AddWithValue("$o", user.OpenId);
                    tempUntil = await tq.ExecuteScalarAsync(ct) as string;
                }
                if (!string.IsNullOrEmpty(tempUntil))
                {
                    await using var consume = conn.CreateCommand();
                    consume.Transaction = tx;
                    consume.CommandText = "UPDATE users SET temp_until=NULL, updated_at=$now WHERE openid=$o AND temp_until IS NOT NULL AND temp_until > $now";
                    consume.Parameters.AddWithValue("$now", createdAt);
                    consume.Parameters.AddWithValue("$o", user.OpenId);
                    if (await consume.ExecuteNonQueryAsync(ct) != 1)
                    {
                        await tx.RollbackAsync(ct);
                        return Fail(400, "临时授权已失效或被其他订单使用，请重新出示许可");
                    }
                    await using var link = conn.CreateCommand();
                    link.Transaction = tx;
                    link.CommandText = "UPDATE license_keys SET order_id=$oid WHERE id=(SELECT id FROM license_keys WHERE used_by=$o AND order_id IS NULL ORDER BY id DESC LIMIT 1)";
                    link.Parameters.AddWithValue("$oid", orderId);
                    link.Parameters.AddWithValue("$o", user.OpenId);
                    if (await link.ExecuteNonQueryAsync(ct) == 0)
                        _logger.LogWarning("temporary license consumed without matching unused historical key");
                }
            }
            await tx.CommitAsync(ct);

            var result = await ReadOrderByIdAsync(conn, null, orderId, user, ct) ?? new JsonObject();
            result["message"] = "任务已接收，排队等待打印";
            result["server_ts"] = createdAt;
            return Ok(result);
        }
        catch (SqliteException ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogWarning("submit_order failed type={Type} code={Code}", ex.GetType().Name, ex.SqliteErrorCode);
            return Fail(500, "服务器内部错误");
        }
    }

    private static decimal ClampDecimal(JsonNode? node, decimal min, decimal max)
    {
        if (node is null) return min;
        if (node is JsonValue v && v.TryGetValue<bool>(out _)) throw new FormatException();
        var s = node is JsonValue val && val.TryGetValue<string>(out var str) ? str : node.ToJsonString();
        if (string.IsNullOrWhiteSpace(s)) return min;
        var d = decimal.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (d < min) return min;
        if (d > max) return max;
        return d;
    }

    // ==================== lifecycle ====================

    private async Task<string?> RefreshStatusAsync(SqliteConnection conn, SqliteTransaction? tx, long orderId, CancellationToken ct)
    {
        var statuses = new List<string>();
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT status FROM order_files WHERE order_id=$id ORDER BY id";
            q.Parameters.AddWithValue("$id", orderId);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) statuses.Add(r.GetString(0));
        }
        var agg = OrderStatusRules.Aggregate(statuses);
        if (agg is null) return null;
        await using var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE orders SET status=$s WHERE id=$id";
        upd.Parameters.AddWithValue("$s", agg);
        upd.Parameters.AddWithValue("$id", orderId);
        await upd.ExecuteNonQueryAsync(ct);
        return agg;
    }

    public async Task<ServiceResult> AcceptOrderAsync(long orderId, string clientId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        var status = await ScalarStatusAsync(conn, tx, orderId, ct);
        if (status is null) return Fail(404, "任务不存在");
        if (status is "canceled" or "abandoned" or "rejected") return Fail(409, "订单已被取消，无法接受");
        var now = NowText;
        int changed;
        await using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE order_files SET status='accepted', locked_at=$now,
                    last_operator_client=CASE WHEN $cid<>'' THEN $cid ELSE last_operator_client END,
                    operator_client=CASE WHEN $cid<>'' THEN $cid ELSE operator_client END
                WHERE order_id=$id AND status IN ('queued','printing')
                """;
            upd.Parameters.AddWithValue("$now", now);
            upd.Parameters.AddWithValue("$id", orderId);
            upd.Parameters.AddWithValue("$cid", clientId);
            changed = await upd.ExecuteNonQueryAsync(ct);
            if (changed > 0)
            {
            await using var p = conn.CreateCommand();
            p.Transaction = tx;
            p.CommandText = "UPDATE orders SET status='accepted' WHERE id=$id AND status IN ('queued','printing')";
            p.Parameters.AddWithValue("$id", orderId);
            await p.ExecuteNonQueryAsync(ct);
            }
        }
        await tx.CommitAsync(ct);
        return Ok(new JsonObject { ["success"] = true, ["message"] = "订单已接受" });
    }

    private static async Task<string?> ScalarStatusAsync(SqliteConnection conn, SqliteTransaction? tx, long orderId, CancellationToken ct)
    {
        await using var q = conn.CreateCommand();
        q.Transaction = tx;
        q.CommandText = "SELECT status FROM orders WHERE id=$id";
        q.Parameters.AddWithValue("$id", orderId);
        return await q.ExecuteScalarAsync(ct) as string;
    }

    public async Task<ServiceResult> RejectOrderAsync(long orderId, string clientId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        var status = await ScalarStatusAsync(conn, tx, orderId, ct);
        if (status is null) return Fail(404, "任务不存在");
        if (status is "canceled" or "abandoned") return Fail(409, "订单已被取消，无法打回");
        await using var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE order_files SET status='rejected', reject_reason=$r, locked_at='' WHERE order_id=$id AND status IN ('queued','printing')";
        upd.Parameters.AddWithValue("$id", orderId);
        upd.Parameters.AddWithValue("$r", "设备拒绝接单");
        var changed = await upd.ExecuteNonQueryAsync(ct);
        if (changed > 0)
        {
            await using var p = conn.CreateCommand();
            p.Transaction = tx;
            p.CommandText = "UPDATE orders SET status='rejected' WHERE id=$id";
            p.Parameters.AddWithValue("$id", orderId);
            await p.ExecuteNonQueryAsync(ct);
        }
        await using (var cl = conn.CreateCommand())
        {
            cl.Transaction = tx;
            cl.CommandText = "DELETE FROM order_claims WHERE order_file_id IN (SELECT id FROM order_files WHERE order_id=$id)";
            cl.Parameters.AddWithValue("$id", orderId);
            await cl.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Ok(new JsonObject { ["success"] = true, ["message"] = "订单已打回" });
    }

    public async Task<ServiceResult> AbandonOrderAsync(long orderId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        if (await ScalarStatusAsync(conn, tx, orderId, ct) is null) return Fail(404, "任务不存在");
        await using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE order_files SET status='abandoned', locked_at=''
                WHERE order_id=$id AND status IN ('queued','printing','accepted','offline_unknown','waiting','downloading','failed','scheduled')
                """;
            upd.Parameters.AddWithValue("$id", orderId);
            await upd.ExecuteNonQueryAsync(ct);
        }
        await RefreshStatusAsync(conn, tx, orderId, ct);
        await using (var cl = conn.CreateCommand())
        {
            cl.Transaction = tx;
            cl.CommandText = "DELETE FROM order_claims WHERE order_file_id IN (SELECT id FROM order_files WHERE order_id=$id)";
            cl.Parameters.AddWithValue("$id", orderId);
            await cl.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Ok(new JsonObject { ["success"] = true, ["message"] = "订单已标记为放弃打印" });
    }

    public async Task<ServiceResult> AbandonReservedAsync(JsonObject data, CancellationToken ct = default)
    {
        var orderNumber = Text(data, "order_number").Trim();
        if (orderNumber.Length == 0) return Fail(400, "缺少 order_number");
        var hasPrice = data.TryGetPropertyValue("total_price", out var tpNode) && tpNode is not null;
        decimal price = 0;
        if (hasPrice)
        {
            var raw = tpNode is JsonValue ? tpNode.ToString() : "";
            if (!decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out price) || price < 0)
                return Fail(400, "total_price 不合法");
        }
        var ownerIn = Text(data, "owner_name").Trim();
        if (ownerIn.Length > 100) ownerIn = ownerIn[..100];
        int? adminIn = null;
        if (data.TryGetPropertyValue("is_admin_print", out var ai) && ai is not null) adminIn = TryBool(ai, out var ab) && ab ? 1 : 0;
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        int count;
        if (hasPrice)
        {
            await using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE orders SET status='abandoned', total_price=$p,
                    owner_name=COALESCE(NULLIF($o,''), NULLIF(owner_name,''), '门店管理员'),
                    is_admin_print=COALESCE($a, CASE WHEN is_admin_print=0 THEN 1 ELSE is_admin_print END)
                WHERE order_number=$n AND status='reserved'
                """;
            upd.Parameters.AddWithValue("$p", (double)price);
            upd.Parameters.AddWithValue("$o", ownerIn);
            upd.Parameters.AddWithValue("$a", adminIn is null ? DBNull.Value : adminIn.Value);
            upd.Parameters.AddWithValue("$n", orderNumber);
            count = await upd.ExecuteNonQueryAsync(ct);
        }
        else
        {
            await using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = """
                DELETE FROM orders WHERE order_number=$n AND status='reserved' AND file='（预留位置）' AND total_price<=0
                    AND NOT EXISTS (SELECT 1 FROM order_files f WHERE f.order_id=orders.id)
                """;
            del.Parameters.AddWithValue("$n", orderNumber);
            count = await del.ExecuteNonQueryAsync(ct);
        }
        await using (var st = conn.CreateCommand())
        {
            st.Transaction = tx;
            st.CommandText = "UPDATE order_files SET status='abandoned' WHERE order_id IN (SELECT id FROM orders WHERE order_number=$n) AND status IN ('reserved','queued','printing','scheduled')";
            st.Parameters.AddWithValue("$n", orderNumber);
            await st.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Ok(new JsonObject { ["success"] = true, ["message"] = $"已处理 {count} 个预留订单", ["order_number"] = orderNumber });
    }

    public async Task<ServiceResult> CancelUserOrderAsync(AuthenticatedUser user, JsonObject data, CancellationToken ct = default)
    {
        if (!TryParseCanonicalId(data["order_id"], out var orderId)) return Fail(400, "order_id 不合法");
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        string status, owner;
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT status, COALESCE(openid,'') FROM orders WHERE id=$id";
            q.Parameters.AddWithValue("$id", orderId);
            await using var r = await q.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return Fail(404, "任务不存在");
            status = r.GetString(0); owner = r.GetString(1);
        }
        if (!string.Equals(owner, user.OpenId, StringComparison.Ordinal)) return Fail(403, "无权操作此任务");
        if (status is not ("queued" or "printing" or "waiting" or "downloading" or "scheduled" or "accepted" or "offline_unknown" or "timeout"))
            return Fail(400, $"任务状态为 {status}，无法取消");
        await using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE order_files SET status='canceled', locked_at='' WHERE order_id=$id
                  AND status NOT IN ('sent','failed','canceled','rejected','abandoned')
                """;
            upd.Parameters.AddWithValue("$id", orderId);
            await upd.ExecuteNonQueryAsync(ct);
        }
        await using (var cl = conn.CreateCommand())
        {
            cl.Transaction = tx;
            cl.CommandText = "DELETE FROM order_claims WHERE order_file_id IN (SELECT id FROM order_files WHERE order_id=$id)";
            cl.Parameters.AddWithValue("$id", orderId);
            await cl.ExecuteNonQueryAsync(ct);
        }
        // 统一走聚合口径：已 sent 的子任务保留，canceled 优先；timeout 也在用户取消时转 canceled。
        await using (var p = conn.CreateCommand())
        {
            p.Transaction = tx;
            p.CommandText = "UPDATE orders SET status='canceled' WHERE id=$id";
            p.Parameters.AddWithValue("$id", orderId);
            await p.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Ok(new JsonObject { ["success"] = true, ["message"] = "任务已取消" });
    }

    // ==================== device print_success 最终裁决 ====================

    /// <summary>
    /// 设备成功回报（硬规矩 6）：仅任务归属设备可调用；sent/failed/timeout/canceled/abandoned/rejected 等任何终态均可被覆盖为 sent。
    /// 人工状态订正痕迹在「救回」时清空（manual_user_* 属于人工归属调整，绝不清）；本地单/云端单均走同一真实事务。
    /// </summary>
    public Task<(ServiceResult Result, long OrderId, string PreviousStatus)> ApplyDevicePrintSuccessAsync(int taskId, string clientId, string? ownerName = null, int? isAdminPrint = null, CancellationToken ct = default)
        => ApplyDevicePrintSuccessAsync(taskId, clientId, report: null, ownerName, isAdminPrint, ct);

    /// <summary>
    /// 带完整设备回报载荷的成功回报（RealtimeHub/Station 共用）：同步实际打印参数、重算父子单价格快照、
    /// 落覆盖率明细并刷新订单缓存；绝不改写 source（硬规矩 5），终裁覆盖保持不变（硬规矩 6）。
    /// </summary>
    public async Task<(ServiceResult Result, long OrderId, string PreviousStatus)> ApplyDevicePrintSuccessAsync(int taskId, string clientId, JsonObject? report, string? ownerName = null, int? isAdminPrint = null, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        long orderId;
        string fileId, fileName, status, claimed, last;
        int copies, pageCount, pagesPerSheet; string duplex, pageRange, simplexPages, colorMode;
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = """
                SELECT order_id, COALESCE(file_id,''), file_name, COALESCE(status,''), COALESCE(operator_client,''), COALESCE(last_operator_client,''),
                       COALESCE(copies,1), COALESCE(page_count,0), COALESCE(duplex,'on'), COALESCE(page_range,''), COALESCE(simplex_pages,''),
                       COALESCE(color_mode,'grayscale'), COALESCE(pages_per_sheet,1)
                FROM order_files WHERE id=$id
                """;
            q.Parameters.AddWithValue("$id", taskId);
            await using var r = await q.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return (Fail(404, "任务不存在"), 0, "");
            orderId = r.GetInt64(0); fileId = r.GetString(1); fileName = r.GetString(2); status = r.GetString(3);
            claimed = r.GetString(4).Trim(); last = r.GetString(5).Trim();
            copies = r.IsDBNull(6) ? 1 : r.GetInt32(6); pageCount = r.IsDBNull(7) ? 0 : r.GetInt32(7);
            duplex = r.IsDBNull(8) ? "on" : r.GetString(8); pageRange = r.IsDBNull(9) ? "" : r.GetString(9);
            simplexPages = r.IsDBNull(10) ? "" : r.GetString(10);
            colorMode = r.IsDBNull(11) ? "grayscale" : r.GetString(11);
            pagesPerSheet = r.IsDBNull(12) ? 1 : r.GetInt32(12);
        }
        if (!OrderStatusRules.DeviceSuccessCanOverride(status))
            return (Fail(403, "任务不归属本设备或状态不可裁决"), orderId, status);
        // fail-closed 归属：当前领取者优先，空则上次领取者，均空拒绝（不得任意设备猜 id 改单）。
        var owner = claimed.Length > 0 ? claimed : last;
        if (owner.Length == 0 || !string.Equals(owner, clientId, StringComparison.Ordinal))
            return (Fail(403, "任务不归属本设备"), orderId, status);

        // 解析设备上报的实际打印参数（非法/缺省字段与 Python _sync_subtask_config 一样跳过，绝不让成功回报失败）。
        var configChanged = false; var pageCountReported = false;
        if (report is not null)
        {
            if (report.TryGetPropertyValue("owner_name", out var ownNode) && ownNode is not null)
            {
                var repOwner = NodeText(ownNode).Trim();
                if (repOwner.Length > 0) ownerName = repOwner.Length > 100 ? repOwner[..100] : repOwner;
            }
            if (report.TryGetPropertyValue("is_admin_print", out var apNode) && apNode is not null && TryBool(apNode, out var apBool))
                isAdminPrint = apBool ? 1 : 0;
            if (report.TryGetPropertyValue("copies", out var copiesNode) && copiesNode is not null && TryInt(copiesNode, out var reportedCopies) && reportedCopies is >= 1 and <= 999)
            { copies = reportedCopies; configChanged = true; }
            if (report.TryGetPropertyValue("duplex", out var dxNode) && dxNode is JsonValue dxv && dxv.TryGetValue<string>(out var reportedDuplex)
                && reportedDuplex is "on" or "off")
            { duplex = reportedDuplex; configChanged = true; }
            if (report.TryGetPropertyValue("page_range", out var prNode) && prNode is not null)
            {
                var reportedRange = NodeText(prNode);
                if (reportedRange.Length > 500) reportedRange = reportedRange[..500];
                pageRange = reportedRange; configChanged = true;
            }
            if (report.TryGetPropertyValue("page_count", out var pcNode) && pcNode is not null && TryInt(pcNode, out var reportedPages) && reportedPages > 0)
            { pageCount = reportedPages; pageCountReported = true; configChanged = true; }
        }

        var rescuing = status is "failed" or "timeout" or "canceled" or "abandoned" or "rejected";
        await using (var u = conn.CreateCommand())
        {
            u.Transaction = tx;
            u.CommandText = "UPDATE order_files SET status='sent', locked_at='', reject_reason='' WHERE id=$id";
            u.Parameters.AddWithValue("$id", taskId);
            await u.ExecuteNonQueryAsync(ct);
        }
        await using (var cl = conn.CreateCommand())
        {
            cl.Transaction = tx;
            cl.CommandText = "DELETE FROM order_claims WHERE order_file_id=$id";
            cl.Parameters.AddWithValue("$id", taskId);
            await cl.ExecuteNonQueryAsync(ct);
        }
        if (rescuing)
        {
            await using var m = conn.CreateCommand();
            m.Transaction = tx;
            // 只清人工状态订正痕迹；manual_user_by/manual_user_at 是归属调整证据，必须保留。
            m.CommandText = "UPDATE orders SET manual_status_by='', manual_status_at='' WHERE id=$id";
            m.Parameters.AddWithValue("$id", orderId);
            await m.ExecuteNonQueryAsync(ct);
        }
        if (!string.IsNullOrWhiteSpace(ownerName) || isAdminPrint is not null)
        {
            await using var o = conn.CreateCommand();
            o.Transaction = tx;
            o.CommandText = "UPDATE orders SET owner_name=CASE WHEN $on<>'' THEN $on ELSE owner_name END, is_admin_print=CASE WHEN $ap IS NULL THEN is_admin_print ELSE $ap END WHERE id=$id";
            o.Parameters.AddWithValue("$on", (ownerName ?? "").Trim());
            o.Parameters.AddWithValue("$ap", isAdminPrint is null ? DBNull.Value : isAdminPrint.Value);
            o.Parameters.AddWithValue("$id", orderId);
            await o.ExecuteNonQueryAsync(ct);
        }
        if (configChanged)
        {
            var prices = ReadPrices();
            // 硬规矩 1：实际 1 页（已确认）强制单面 off，防止设备把单页当真双面计费。
            if (pageCount <= 1) duplex = "off";
            var normalizedColor = OrderMath.NormalizeColorMode(colorMode);
            var normalizedNup = OrderMath.NormalizePagesPerSheet(pagesPerSheet);
            var priced = OrderMath.Compute(Math.Max(1, pageCount), Math.Max(1, copies), duplex, pageRange, simplexPages,
                prices.Simplex, prices.Duplex, normalizedColor, prices.ColorSimplex, prices.ColorDuplex, normalizedNup);
            var newTotal = Math.Round(priced.TotalPrice, 2, MidpointRounding.AwayFromZero);
            var filePerPage = normalizedColor == "color"
                ? (duplex == "on" ? prices.ColorDuplex : prices.ColorSimplex)
                : (duplex == "on" ? prices.Duplex : prices.Simplex);
            await using (var uf = conn.CreateCommand())
            {
                uf.Transaction = tx;
                uf.CommandText = """
                    UPDATE order_files SET copies=$copies, page_count=$pc, duplex=$dx, page_range=$pr,
                        page_count_verified=CASE WHEN $pcv=1 THEN 1 ELSE page_count_verified END, price_per_page=$pp, total_price=$tp
                    WHERE id=$id
                    """;
                uf.Parameters.AddWithValue("$copies", Math.Max(1, copies));
                uf.Parameters.AddWithValue("$pc", Math.Max(1, pageCount));
                uf.Parameters.AddWithValue("$dx", duplex);
                uf.Parameters.AddWithValue("$pr", pageRange);
                uf.Parameters.AddWithValue("$pcv", pageCountReported ? 1 : 0);
                uf.Parameters.AddWithValue("$tp", (double)newTotal);
                uf.Parameters.AddWithValue("$pp", (double)filePerPage);
                uf.Parameters.AddWithValue("$id", taskId);
                await uf.ExecuteNonQueryAsync(ct);
            }
            // 父订单总额重算（基础打印费 + 加急 + 封面页费 + 配送费，与 submit_order 同口径）；页数同步同样按 OrderMath 有效页口径。
            decimal subSum = 0, deliveryPercent = 0, urgencyPrice = 0, coverPrice = 0; int deliveryEnabled = 0, coverPage = 0;
            await using (var oq = conn.CreateCommand())
            {
                oq.Transaction = tx;
                oq.CommandText = """
                    SELECT (SELECT COALESCE(SUM(total_price),0) FROM order_files WHERE order_id=$id),
                           COALESCE(delivery_enabled,0), COALESCE(delivery_percentage,0), COALESCE(urgency_price,0),
                           COALESCE(cover_page,0), COALESCE(cover_page_price,0)
                    FROM orders WHERE id=$id
                    """;
                oq.Parameters.AddWithValue("$id", orderId);
                await using var r = await oq.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                {
                    subSum = ToDecimal(r.IsDBNull(0) ? null : r.GetValue(0));
                    deliveryEnabled = r.IsDBNull(1) ? 0 : Convert.ToInt32(r.GetValue(1), CultureInfo.InvariantCulture);
                    deliveryPercent = ToDecimal(r.IsDBNull(2) ? null : r.GetValue(2));
                    urgencyPrice = ToDecimal(r.IsDBNull(3) ? null : r.GetValue(3));
                    coverPage = r.IsDBNull(4) ? 0 : Convert.ToInt32(r.GetValue(4), CultureInfo.InvariantCulture);
                    coverPrice = ToDecimal(r.IsDBNull(5) ? null : r.GetValue(5));
                }
            }
            var deliveryFee = deliveryEnabled != 0 ? Math.Round(subSum * deliveryPercent / 100m, 2, MidpointRounding.AwayFromZero) : 0m;
            var coverFee = coverPage != 0 ? Math.Round(coverPrice * coverPage, 2, MidpointRounding.AwayFromZero) : 0m;
            var parentTotal = Math.Round(subSum + urgencyPrice + coverFee + deliveryFee, 2, MidpointRounding.AwayFromZero);
            // 硬规矩 7：父单页数同步为各子任务有效页数（OrderMath 唯一口径，含 page_range 与单面/双面折算）。
            long effectivePages = 0;
            await using (var pq = conn.CreateCommand())
            {
                pq.Transaction = tx;
                pq.CommandText = """
                    SELECT COALESCE(page_count,1), COALESCE(copies,1), COALESCE(duplex,'on'), COALESCE(page_range,''), COALESCE(simplex_pages,''),
                           COALESCE(color_mode,'grayscale'), COALESCE(pages_per_sheet,1)
                    FROM order_files WHERE order_id=$id
                    """;
                pq.Parameters.AddWithValue("$id", orderId);
                await using var pr = await pq.ExecuteReaderAsync(ct);
                while (await pr.ReadAsync(ct))
                {
                    effectivePages += OrderMath.Compute(pr.GetInt32(0), Math.Max(1, pr.GetInt32(1)), pr.GetString(2), pr.GetString(3), pr.GetString(4),
                        prices.Simplex, prices.Duplex, pr.GetString(5), prices.ColorSimplex, prices.ColorDuplex, pr.GetInt32(6)).TotalPackedPages;
                }
            }
            await using var up = conn.CreateCommand();
            up.Transaction = tx;
            up.CommandText = "UPDATE orders SET total_price=$tp, page_count=$pc WHERE id=$id";
            up.Parameters.AddWithValue("$tp", (double)parentTotal);
            up.Parameters.AddWithValue("$pc", effectivePages);
            up.Parameters.AddWithValue("$id", orderId);
            await up.ExecuteNonQueryAsync(ct);
        }
        if (report?["coverage"] is JsonObject coverage)
            await ApplyReportCoverageAsync(conn, tx, orderId, taskId, fileName, coverage, ct).ConfigureAwait(false);

        var newStatus = await RefreshStatusAsync(conn, tx, orderId, ct) ?? "sent";
        await tx.CommitAsync(ct);
        return (Ok(new JsonObject { ["success"] = true, ["changed"] = true, ["order_id"] = orderId, ["order_file_id"] = taskId, ["previous_status"] = status, ["status"] = newStatus, ["message"] = "设备成功回报已记录" }), orderId, status);
    }

    private static string NodeText(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return node.ToJsonString().Trim('"');
    }

    private static decimal ToDecimal(object? value)
    {
        if (value is null or DBNull) return 0m;
        try { return Convert.ToDecimal(value, CultureInfo.InvariantCulture); }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException) { return 0m; }
    }

    private static int CoverageMilli(JsonNode? node)
    {
        double d = 0;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var dv)) d = dv;
            else if (v.TryGetValue<string>(out var s) && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) d = parsed;
        }
        if (double.IsNaN(d) || double.IsInfinity(d)) return 0;
        return Math.Clamp((int)d, 0, 1000);
    }

    /// <summary>设备回报 coverage 载荷：与 Python _record_coverage 同口径（run_id 幂等、只插不改、刷新聚合）。</summary>
    private async Task ApplyReportCoverageAsync(SqliteConnection conn, SqliteTransaction tx, long orderId, long taskId, string fileName, JsonObject coverage, CancellationToken ct)
    {
        try
        {
            var runId = NodeText(coverage["run_id"]).Trim();
            if (runId.Length == 0 || runId.Length > 128) return;
            if (coverage["pages"] is not JsonArray pagesArr || pagesArr.Count == 0) return;
            var milli = pagesArr.Select(CoverageMilli).ToList();
            var pages = milli.Count;
            var sum = milli.Sum(v => (double)v);
            var avg = Math.Round(sum / pages / 10.0, 2, MidpointRounding.AwayFromZero);
            var equiv = Math.Round(sum / 50.0, 2, MidpointRounding.AwayFromZero);
            var blanks = 0;
            if (coverage["blanks"] is not null && TryInt(coverage["blanks"], out var parsedBlanks)) blanks = Math.Max(0, parsedBlanks);
            var printedAt = NodeText(coverage["printed_at"]).Trim();
            if (printedAt.Length == 0) printedAt = NowText;
            if (printedAt.Length > 64) printedAt = printedAt[..64];
            var now = NowText;
            await using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO print_runs (order_id, order_file_id, file_key, client_run_id, printed_at, pages, blanks, cov_milli, avg_cov, equiv5, estimated_pages, source, measured_at)
                    VALUES ($oid, $ofid, $fk, $rid, $pat, $pg, $bl, $cm, $avg, $eq, 0, 'gdi', $now)
                    ON CONFLICT(order_id, order_file_id, file_key, client_run_id) DO NOTHING
                    """;
                ins.Parameters.AddWithValue("$oid", orderId);
                ins.Parameters.AddWithValue("$ofid", taskId);
                ins.Parameters.AddWithValue("$fk", CoverageKey(fileName));
                ins.Parameters.AddWithValue("$rid", runId);
                ins.Parameters.AddWithValue("$pat", printedAt);
                ins.Parameters.AddWithValue("$pg", pages);
                ins.Parameters.AddWithValue("$bl", blanks);
                ins.Parameters.AddWithValue("$cm", string.Join(',', milli.Select(v => v.ToString(CultureInfo.InvariantCulture))));
                ins.Parameters.AddWithValue("$avg", avg);
                ins.Parameters.AddWithValue("$eq", equiv);
                ins.Parameters.AddWithValue("$now", now);
                await ins.ExecuteNonQueryAsync(ct);
            }
            await RefreshCoverageAsync(conn, tx, orderId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SqliteException or FormatException or InvalidOperationException or OverflowException)
        {
            _logger.LogWarning("print_success coverage skipped type={Type}", ex.GetType().Name);
        }
    }

    // ==================== admin 人工订正（硬规矩 6） ====================

    public async Task<ServiceResult> AdminFixStatusAsync(JsonObject data, CancellationToken ct = default)
    {
        if (!TryParseCanonicalId(data["order_id"], out var orderId)) return Fail(400, "order_id 不合法");
        var newStatus = (data["status"] is JsonValue sv && sv.TryGetValue<string>(out var s) ? s : "").Trim();
        if (!OrderStatusRules.ManualFixSet.Contains(newStatus)) return Fail(400, "不允许改为该状态");
        var by = (data["by"] is JsonValue bv && bv.TryGetValue<string>(out var bs) ? bs : "").Trim();
        if (by.Length > 32) by = by[..32];
        var fixedAt = NowText;
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        var current = await ScalarStatusAsync(conn, tx, orderId, ct);
        if (current is null) return Fail(404, "订单不存在");
        var childStatuses = new List<string>();
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT id, status FROM order_files WHERE order_id=$id ORDER BY id";
            q.Parameters.AddWithValue("$id", orderId);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) childStatuses.Add(r.GetString(1));
        }
        if (!OrderStatusRules.CanManuallyFix(current, childStatuses, out _))
        {
            return Fail(409, "订单尚在活跃态，只有已结束的终态订单才能人工订正", "ORDER_NOT_TERMINAL");
        }
        var filesUpdated = 0;
        await using (var uf = conn.CreateCommand())
        {
            uf.Transaction = tx;
            uf.CommandText = "UPDATE order_files SET status=$s, locked_at='', reject_reason=CASE WHEN $s='sent' THEN '' ELSE reject_reason END WHERE order_id=$id";
            uf.Parameters.AddWithValue("$s", newStatus);
            uf.Parameters.AddWithValue("$id", orderId);
            filesUpdated = await uf.ExecuteNonQueryAsync(ct);
        }
        await using (var uo = conn.CreateCommand())
        {
            uo.Transaction = tx;
            uo.CommandText = "UPDATE orders SET status=$s, manual_status_by=$by, manual_status_at=$at WHERE id=$id";
            uo.Parameters.AddWithValue("$s", newStatus);
            uo.Parameters.AddWithValue("$by", by);
            uo.Parameters.AddWithValue("$at", fixedAt);
            uo.Parameters.AddWithValue("$id", orderId);
            await uo.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Ok(new JsonObject
        {
            ["success"] = true, ["message"] = "订单状态已订正", ["order_id"] = orderId, ["previous_status"] = current,
            ["status"] = newStatus, ["files_updated"] = filesUpdated, ["manual_status_by"] = by, ["manual_status_at"] = fixedAt,
            ["notify_devices"] = OrderStatusRules.NoLongerPrintable.Contains(newStatus),
        });
    }

    public async Task<ServiceResult> AdminFixOrderTypeAsync(JsonObject data, CancellationToken ct = default)
    {
        if (!TryParseCanonicalId(data["order_id"], out var orderId)) return Fail(400, "order_id 不合法");
        var rawType = data["order_type"] is JsonValue tv && tv.TryGetValue<string>(out var ts) ? ts.Trim().ToLowerInvariant()
            : data["type"] is JsonValue t2 && t2.TryGetValue<string>(out var t2s) ? t2s.Trim().ToLowerInvariant() : "";
        if (rawType.Length == 0 && TryBool(data["is_admin_print"], out var bit)) rawType = bit ? "admin" : "normal";
        if (rawType.Length == 0 && data["is_admin_print"] is not null) rawType = "normal";
        if (rawType is not ("normal" or "admin"))
            return Fail(400, "订单类型不合法（只支持 normal / admin）");
        var isAdmin = rawType == "admin" ? 1 : 0;
        var by = (data["by"] is JsonValue bv && bv.TryGetValue<string>(out var bs) ? bs : "").Trim();
        if (by.Length > 32) by = by[..32];
        var fixedAt = NowText;
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT COALESCE(is_admin_print,0) FROM orders WHERE id=$id";
            q.Parameters.AddWithValue("$id", orderId);
            var val = await q.ExecuteScalarAsync(ct);
            if (val is null) return Fail(404, "订单不存在");
            var old = Convert.ToInt32(val, CultureInfo.InvariantCulture) != 0 ? "admin" : "normal";
            if (old == rawType)
            {
                await tx.CommitAsync(ct);
                return Ok(new JsonObject { ["success"] = true, ["changed"] = false, ["order_id"] = orderId, ["order_type"] = rawType, ["previous_type"] = old, ["message"] = "订单类型未变化" });
            }
        }
        await using var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE orders SET is_admin_print=$a, manual_status_by=CASE WHEN manual_status_by<>'' THEN manual_status_by ELSE $by END WHERE id=$id";
        upd.Parameters.AddWithValue("$a", isAdmin);
        upd.Parameters.AddWithValue("$by", by);
        upd.Parameters.AddWithValue("$id", orderId);
        await upd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Ok(new JsonObject
        {
            ["success"] = true, ["changed"] = true, ["message"] = isAdmin == 1 ? "订单已改为管理员自打" : "订单已改为普通打印",
            ["order_id"] = orderId, ["is_admin_print"] = isAdmin == 1, ["order_type"] = rawType,
            ["manual_status_by"] = by, ["manual_status_at"] = fixedAt,
        });
    }

    public async Task<ServiceResult> AdminFixOrderUserAsync(JsonObject data, CancellationToken ct = default)
    {
        if (!TryParseCanonicalId(data["order_id"], out var orderId)) return Fail(400, "order_id 不合法");
        var newOpenid = (data["openid"] is JsonValue ov && ov.TryGetValue<string>(out var os) ? os : "").Trim();
        if (newOpenid.Length is 0 or > 128) return Fail(400, "openid 不合法");
        var by = (data["by"] is JsonValue bv && bv.TryGetValue<string>(out var bs) ? bs : "").Trim();
        if (by.Length > 32) by = by[..32];
        var fixedAt = NowText;
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        string prev;
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT COALESCE(openid,'') FROM orders WHERE id=$id";
            q.Parameters.AddWithValue("$id", orderId);
            var val = await q.ExecuteScalarAsync(ct);
            if (val is null) return Fail(404, "订单不存在");
            prev = Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";
        }
        string nickname = "";
        await using (var uq = conn.CreateCommand())
        {
            uq.Transaction = tx;
            uq.CommandText = "SELECT COALESCE(nickname,'') FROM users WHERE openid=$o";
            uq.Parameters.AddWithValue("$o", newOpenid);
            nickname = Convert.ToString(await uq.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) ?? "";
        }
        await using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = "UPDATE orders SET openid=$o, manual_user_by=$by, manual_user_at=$at WHERE id=$id";
            upd.Parameters.AddWithValue("$o", newOpenid);
            upd.Parameters.AddWithValue("$by", by);
            upd.Parameters.AddWithValue("$at", fixedAt);
            upd.Parameters.AddWithValue("$id", orderId);
            await upd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Ok(new JsonObject
        {
            ["success"] = true, ["message"] = "订单所属用户已调整", ["order_id"] = orderId,
            ["openid"] = newOpenid, ["nickname"] = nickname, ["previous_openid"] = prev,
            ["manual_user_by"] = by, ["manual_user_at"] = fixedAt,
        });
    }

    // ==================== local orders / status / stage / metrics ====================

    private static Dictionary<string, JsonNode?> FileObject(JsonObject f) => f.ToDictionary(kv => kv.Key, kv => kv.Value?.DeepClone());

    public async Task<ServiceResult> LocalOrdersAsync(JsonObject data, string? headerClientId, CancellationToken ct = default)
    {
        var orderNumber = Text(data, "order_number").Trim();
        if (orderNumber.Length == 0 || orderNumber.Length > 64) return Fail(400, "缺少 order_number 或 files");
        if (data["files"] is not JsonArray files || files.Count == 0) return Fail(400, "缺少 order_number 或 files");
        if (files.Count > 200) return Fail(400, "files 数量过多");
        if (files.Any(f => f is not JsonObject)) return Fail(400, "files 元素必须是对象");
        var status = Text(data, "status", "sent").Trim();
        if (status is not ("sent" or "reserved")) status = "sent";
        var createdIn = Text(data, "created_at").Trim();
        var reportClient = Text(data, "client_id").Trim();
        if (reportClient.Length == 0) reportClient = (headerClientId ?? "").Trim();
        if (reportClient.Length > 64) reportClient = reportClient[..64];
        decimal totalPrice = 0;
        if (data.TryGetPropertyValue("total_price", out var tpn) && tpn is not null)
        {
            if (data["total_price"] is JsonValue tv && tv.TryGetValue<bool>(out _)) return Fail(400, "total_price 不合法");
            if (!decimal.TryParse(tpn is JsonValue ? tpn.ToString() : "", NumberStyles.Float, CultureInfo.InvariantCulture, out totalPrice) || totalPrice < 0)
                return Fail(400, "total_price 不合法");
        }
        var owner = Text(data, "owner_name").Trim();
        if (owner.Length > 100) owner = owner[..100];
        int isAdmin = 1;
        if (data.TryGetPropertyValue("is_admin_print", out var ian) && ian is not null) isAdmin = TryBool(ian, out var iab) && iab ? 1 : 0;
        var remark = Text(data, "remark").Trim();
        if (remark.Length > 100) remark = remark[..100];
        var prices = ReadPrices();

        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        var existing = await ReadOrderBasicAsync(conn, tx, orderNumber, ct);
        long orderId;
        var createdAt = createdIn.Length > 0 && createdIn.Length <= 32 ? createdIn : NowText;
        var now = NowText;
        if (existing is not null)
        {
            orderId = existing["id"]!.GetValue<long>();
            var oldStatus = existing["status"]!.GetValue<string>();
            var openid = existing["openid"]!.GetValue<string>();
            var source = existing["source"]!.GetValue<string>();
            if (oldStatus is "sent" or "accepted")
            {
                await tx.CommitAsync(ct);
                return Ok(new JsonObject { ["success"] = true, ["message"] = "订单已存在，跳过同步", ["order_id"] = orderId });
            }
            if (!IsLocalOrder(openid, source))
            {
                await tx.RollbackAsync(ct);
                _logger.LogWarning("local_orders rejected source mutation order_number={OrderNumber} source={Source}", orderNumber, source);
                return Ok(new JsonObject
                {
                    ["success"] = true, ["message"] = "该订单号属于云端订单，已忽略本地来源改写",
                    ["order_id"] = orderId, ["ignored"] = true, ["source"] = source,
                });
            }
            // 来源列永不在此更新（硬规矩 5）：只更新状态/价格/归属/备注等本地单字段。
            await using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE orders SET status=$st, total_price=$tp, owner_name=CASE WHEN $o='' THEN COALESCE(NULLIF(owner_name,''),'门店管理员') ELSE $o END,
                        is_admin_print=$a, remark=$rm, print_started_at=CASE WHEN $st='sent' THEN COALESCE(NULLIF(print_started_at,''),$now) ELSE print_started_at END,
                        received_client=CASE WHEN $rc<>'' THEN COALESCE(NULLIF(received_client,''),$rc) ELSE received_client END
                    WHERE id=$id AND openid='local' AND source IN ('','local')
                    """;
                upd.Parameters.AddWithValue("$st", status);
                upd.Parameters.AddWithValue("$tp", (double)totalPrice);
                upd.Parameters.AddWithValue("$o", owner);
                upd.Parameters.AddWithValue("$a", isAdmin);
                upd.Parameters.AddWithValue("$rm", remark);
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$rc", reportClient);
                upd.Parameters.AddWithValue("$id", orderId);
                var changed = await upd.ExecuteNonQueryAsync(ct);
                if (changed == 0)
                {
                    await tx.RollbackAsync(ct);
                    _logger.LogWarning("local_orders source guard refused update order_number={OrderNumber}", orderNumber);
                    return Fail(409, "该订单来源不可由本地工具改写", "SOURCE_LOCKED");
                }
            }
            await using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM order_files WHERE order_id=$id";
                del.Parameters.AddWithValue("$id", orderId);
                await del.ExecuteNonQueryAsync(ct);
            }
        }
        else
        {
            await using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO orders (file, copies, status, created_at, openid, order_number, total_price, source, owner_name, is_admin_print, remark,
                                    print_started_at, received_client, page_count)
                VALUES ($f, 1, $st, $created, 'local', $n, $tp, 'local', $o, $a, $rm, $pst, $rc, 0)
                """;
            ins.Parameters.AddWithValue("$f", $"本地打印 {files.Count} 个文件");
            ins.Parameters.AddWithValue("$st", status);
            ins.Parameters.AddWithValue("$created", createdAt);
            ins.Parameters.AddWithValue("$n", orderNumber);
            ins.Parameters.AddWithValue("$tp", (double)totalPrice);
            ins.Parameters.AddWithValue("$o", owner.Length > 0 ? owner : "门店管理员");
            ins.Parameters.AddWithValue("$a", isAdmin);
            ins.Parameters.AddWithValue("$rm", remark);
            ins.Parameters.AddWithValue("$pst", status == "sent" ? now : "");
            ins.Parameters.AddWithValue("$rc", reportClient);
            await ins.ExecuteNonQueryAsync(ct);
            await using var idq = conn.CreateCommand();
            idq.Transaction = tx;
            idq.CommandText = "SELECT last_insert_rowid()";
            orderId = (long)(await idq.ExecuteScalarAsync(ct))!;
        }

        var localStatus = status == "reserved" ? "reserved" : "sent";
        long totalPages = 0;
        long totalSheets = 0;
        var index = 0;
        foreach (var node in files)
        {
            var f = (JsonObject)node!;
            var fileName = Text(f, "file_name").Trim();
            if (fileName.Length == 0) fileName = Text(f, "file").Trim();
            var copies = Math.Max(1, JsonRead.Int(f, "copies", 1));
            var pageCount = Math.Max(0, JsonRead.Int(f, "page_count", 0));
            var duplex = Text(f, "duplex", "on").Trim().ToLowerInvariant() == "on" ? "on" : "off";
            if (pageCount <= 1 && JsonRead.Int(f, "page_count_verified", 1) != 0) duplex = "off";
            var range = Text(f, "page_range").Trim();
            var simplex = Text(f, "simplex_pages").Trim();
            var price = f["cost"] is not null ? JsonRead.Double(f, "cost", 0) : JsonRead.Double(f, "total_price", 0);
            var si = JsonRead.Int(f, "sort_index", index);
            var bid = Text(f, "bundle_id").Trim(); if (bid.Length > 64) bid = bid[..64];
            var bl = Text(f, "bundle_label").Trim(); if (bl.Length > 64) bl = bl[..64];
            var colorMode = OrderMath.NormalizeColorMode(f["color_mode"]);
            var pagesPerSheet = OrderMath.NormalizePagesPerSheet(f["pages_per_sheet"]);
            var collate = OrderMath.NormalizeCollate(f["collate"]);
            var pptOptions = OrderMath.NormalizePptOptions(f["ppt_options"]);
            var snap = OrderMath.Compute(pageCount, copies, duplex, range, simplex, prices.Simplex, prices.Duplex,
                colorMode, prices.ColorSimplex, prices.ColorDuplex, pagesPerSheet);
            totalPages += snap.TotalPackedPages;
            totalSheets += snap.TotalSheets;
            await using var of = conn.CreateCommand();
            of.Transaction = tx;
            of.CommandText = """
                INSERT INTO order_files (order_id, file_name, copies, page_count, total_price, status, created_at, page_range, duplex,
                    sort_index, bundle_id, bundle_label, simplex_pages, blank_tail_exclude, page_count_verified, reject_reason, locked_at, last_operator_client,
                    color_mode, pages_per_sheet, "collate", ppt_options)
                VALUES ($id, $fn, $copies, $pc, $tp, $st, $created, $pr, $dx, $si, $bi, $bl, $sp, 0, 1, '', '', '',
                    $cm, $nup, $col, $ppt)
                """;
            of.Parameters.AddWithValue("$id", orderId);
            of.Parameters.AddWithValue("$fn", fileName);
            of.Parameters.AddWithValue("$copies", copies);
            of.Parameters.AddWithValue("$pc", pageCount);
            of.Parameters.AddWithValue("$tp", price);
            of.Parameters.AddWithValue("$st", localStatus);
            of.Parameters.AddWithValue("$created", createdAt);
            of.Parameters.AddWithValue("$pr", range);
            of.Parameters.AddWithValue("$dx", duplex);
            of.Parameters.AddWithValue("$si", si);
            of.Parameters.AddWithValue("$bi", bid);
            of.Parameters.AddWithValue("$bl", bl);
            of.Parameters.AddWithValue("$sp", simplex);
            of.Parameters.AddWithValue("$cm", colorMode);
            of.Parameters.AddWithValue("$nup", pagesPerSheet);
            of.Parameters.AddWithValue("$col", collate ? 1 : 0);
            of.Parameters.AddWithValue("$ppt", pptOptions);
            await of.ExecuteNonQueryAsync(ct);
            index++;
        }
        await using (var pu = conn.CreateCommand())
        {
            pu.Transaction = tx;
            pu.CommandText = "UPDATE orders SET page_count=$pc WHERE id=$id";
            pu.Parameters.AddWithValue("$pc", totalPages);
            pu.Parameters.AddWithValue("$id", orderId);
            await pu.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Ok(new JsonObject
        {
            ["success"] = true, ["order_id"] = orderId, ["order_number"] = orderNumber, ["status"] = localStatus,
            ["source"] = "local", ["total_price"] = (double)totalPrice, ["page_count"] = totalPages, ["total_pages"] = totalPages,
            ["total_page_count"] = totalPages, ["total_sheets"] = totalSheets, ["total_sheet_count"] = totalSheets,
            ["message"] = "本地订单已同步",
        });
    }

    public async Task<ServiceResult> LocalOrderStatusAsync(JsonObject data, CancellationToken ct = default)
    {
        var orderNumber = (data["order_number"] is JsonValue nv && nv.TryGetValue<string>(out var ns) ? ns : "").Trim();
        if (orderNumber.Length is 0 or > 64) return Fail(400, "缺少 order_number");
        var statusRaw = (data["status"] is JsonValue sv && sv.TryGetValue<string>(out var ss) ? ss : "failed").Trim().ToLowerInvariant();
        if (statusRaw != "failed") return Fail(400, "只支持 status=failed");
        var reason = (data["reason"] is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs : "").Trim();
        if (reason.Length > 200) reason = reason[..200];
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        var row = await ReadOrderBasicAsync(conn, tx, orderNumber, ct);
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            return Ok(new JsonObject { ["success"] = true, ["changed"] = false, ["message"] = "订单不存在（可能还没上报成功）" });
        }
        var orderId = row["id"]!.GetValue<long>();
        var oldStatus = row["status"]!.GetValue<string>();
        var openid = row["openid"]!.GetValue<string>();
        var source = row["source"]!.GetValue<string>();
        if (!IsLocalOrder(openid, source))
        {
            await tx.RollbackAsync(ct);
            _logger.LogWarning("local_order_status ignored cloud order_number={OrderNumber}", orderNumber);
            return Ok(new JsonObject { ["success"] = true, ["changed"] = false, ["ignored"] = true, ["message"] = "该订单属于云端订单，已忽略（终态由 task 回报决定）" });
        }
        if (oldStatus is "canceled" or "abandoned" or "rejected" or "timeout")
        {
            await tx.RollbackAsync(ct);
            return Ok(new JsonObject { ["success"] = true, ["changed"] = false, ["order_id"] = orderId, ["message"] = $"订单已是终态 {oldStatus}，不覆盖" });
        }
        if (oldStatus == "failed")
        {
            await tx.RollbackAsync(ct);
            return Ok(new JsonObject { ["success"] = true, ["changed"] = false, ["order_id"] = orderId, ["message"] = "订单已是失败态" });
        }
        await using (var u = conn.CreateCommand())
        {
            u.Transaction = tx;
            u.CommandText = "UPDATE order_files SET status='failed', locked_at='', reject_reason=$r WHERE order_id=$id";
            u.Parameters.AddWithValue("$r", reason);
            u.Parameters.AddWithValue("$id", orderId);
            await u.ExecuteNonQueryAsync(ct);
        }
        await using (var p = conn.CreateCommand())
        {
            p.Transaction = tx;
            p.CommandText = "UPDATE orders SET status='failed' WHERE id=$id";
            p.Parameters.AddWithValue("$id", orderId);
            await p.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Ok(new JsonObject { ["success"] = true, ["changed"] = true, ["order_id"] = orderId, ["previous_status"] = oldStatus, ["status"] = "failed" });
    }

    public static string CoverageKey(string? name)
        => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes((name ?? "").Trim().ToLowerInvariant()))).ToLowerInvariant();

    private static List<int>? ParseMilli(JsonNode? raw)
    {
        var outList = new List<int>();
        IEnumerable<JsonNode?> parts;
        if (raw is JsonArray arr) parts = arr;
        else if (raw is JsonValue vv && vv.TryGetValue<string>(out var s)) parts = s.Split(',').Where(p => p.Trim().Length > 0).Select(p => JsonValue.Create(p.Trim()));
        else return null;
        foreach (var p in parts)
        {
            if (p is null) return null;
            if (p is JsonValue pv && pv.TryGetValue<bool>(out _)) return null;
            var text = p is JsonValue v2 && v2.TryGetValue<string>(out var ps) ? ps : p.ToJsonString();
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || double.IsNaN(d) || double.IsInfinity(d)) return null;
            outList.Add(Math.Max(0, Math.Min(1000, (int)d)));
        }
        return outList.Count == 0 ? null : outList;
    }

    public async Task<ServiceResult> LocalOrderMetricsAsync(JsonObject data, CancellationToken ct = default)
    {
        if (data["order_number"] is not JsonValue onv || !onv.TryGetValue<string>(out var orderNumberRaw)) return Fail(400, "缺少 order_number");
        var orderNumber = orderNumberRaw.Trim();
        if (orderNumber.Length is 0 or > 64) return Fail(400, "order_number 不合法");
        if (data["files"] is not JsonArray files || files.Count is 0 or > 200) return Fail(400, "files 不合法");
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        var row = await ReadOrderBasicAsync(conn, tx, orderNumber, ct);
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            return Ok(new JsonObject { ["success"] = true, ["changed"] = false, ["inserted"] = 0, ["message"] = "订单不存在（可能还没上报成功）" });
        }
        var orderId = row["id"]!.GetValue<long>();
        if (!IsLocalOrder(row["openid"]!.GetValue<string>(), row["source"]!.GetValue<string>()))
        {
            await tx.RollbackAsync(ct);
            _logger.LogWarning("local_order_metrics ignored cloud order_number={OrderNumber}", orderNumber);
            return Ok(new JsonObject { ["success"] = true, ["changed"] = false, ["inserted"] = 0, ["ignored"] = true, ["message"] = "该订单属于云端订单，已忽略" });
        }
        var fileRows = new Dictionary<string, (long Id, string Name, int PageCount, int Copies)>(StringComparer.Ordinal);
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT id, file_name, COALESCE(page_count,0), COALESCE(copies,1) FROM order_files WHERE order_id=$id ORDER BY id";
            q.Parameters.AddWithValue("$id", orderId);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var name = r.GetString(1);
                fileRows[CoverageKey(name)] = (r.GetInt64(0), name, r.GetInt32(2), r.GetInt32(3));
            }
        }
        var inserted = 0;
        foreach (var itemNode in files)
        {
            if (itemNode is not JsonObject item) continue;
            var fname = item["file_name"] is JsonValue fv && fv.TryGetValue<string>(out var fns) ? fns.Trim() : "";
            if (fname.Length is 0 or > 255 || !fileRows.TryGetValue(CoverageKey(fname), out var fr)) continue;
            var runId = (item["run_id"] is JsonValue rv && rv.TryGetValue<string>(out var rvs) ? rvs : "").Trim();
            if (runId.Length is 0 or > 128) continue;
            var milli = ParseMilli(item["cov_milli"]);
            if (milli is null) return Fail(400, "files 不合法");
            var maxPages = Math.Max(0, fr.PageCount) * Math.Max(1, fr.Copies);
            if (maxPages > 0 && milli.Count > maxPages) milli = milli.Take(maxPages).ToList();
            if (milli.Count == 0) continue;
            var pages = milli.Count;
            var sum = milli.Sum(v => (double)v);
            var avg = Math.Round(sum / pages / 10.0, 2, MidpointRounding.AwayFromZero);
            var equiv = Math.Round(sum / 50.0, 2, MidpointRounding.AwayFromZero);
            int blanks = 0;
            if (item["blanks"] is not null && !TryInt(item["blanks"], out blanks)) blanks = 0;
            blanks = Math.Max(0, blanks);
            var source = item["source"] is JsonValue sv && sv.TryGetValue<string>(out var ss) && ss.Trim().Length > 0 ? "gdi" : "gdi";
            var printedAt = item["printed_at"] is JsonValue pv && pv.TryGetValue<string>(out var pvs) && pvs.Trim().Length > 0 ? pvs.Trim() : NowText;
            var now = NowText;
            await using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO print_runs (order_id, order_file_id, file_key, client_run_id, printed_at, pages, blanks, cov_milli, avg_cov, equiv5, estimated_pages, source, measured_at)
                VALUES ($oid, $ofid, $fk, $rid, $pat, $pg, $bl, $cm, $avg, $eq, 0, $src, $now)
                ON CONFLICT(order_id, order_file_id, file_key, client_run_id) DO NOTHING
                """;
            ins.Parameters.AddWithValue("$oid", orderId);
            ins.Parameters.AddWithValue("$ofid", fr.Id);
            ins.Parameters.AddWithValue("$fk", CoverageKey(fr.Name));
            ins.Parameters.AddWithValue("$rid", runId);
            ins.Parameters.AddWithValue("$pat", printedAt);
            ins.Parameters.AddWithValue("$pg", pages);
            ins.Parameters.AddWithValue("$bl", blanks);
            ins.Parameters.AddWithValue("$cm", string.Join(',', milli.Select(v => v.ToString(CultureInfo.InvariantCulture))));
            ins.Parameters.AddWithValue("$avg", avg);
            ins.Parameters.AddWithValue("$eq", equiv);
            ins.Parameters.AddWithValue("$src", source);
            ins.Parameters.AddWithValue("$now", now);
            inserted += await ins.ExecuteNonQueryAsync(ct);
        }
        var cov = await RefreshCoverageAsync(conn, tx, orderId, ct);
        await tx.CommitAsync(ct);
        return Ok(new JsonObject
        {
            ["success"] = true, ["changed"] = inserted > 0, ["inserted"] = inserted, ["order_id"] = orderId,
            ["coverage_pages"] = cov.Pages, ["coverage_avg"] = cov.Avg, ["coverage_equiv"] = cov.Equiv,
        });
    }

    private static async Task<(int Pages, double Avg, double Equiv)> RefreshCoverageAsync(SqliteConnection conn, SqliteTransaction? tx, long orderId, CancellationToken ct)
    {
        var rows = new List<(int Pages, double Avg, double Equiv)>();
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT pages, avg_cov, equiv5 FROM print_runs WHERE order_id=$id";
            q.Parameters.AddWithValue("$id", orderId);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add((r.GetInt32(0), r.GetDouble(1), r.GetDouble(2)));
        }
        var total = rows.Sum(r => r.Pages);
        double avg = 0, equiv = 0;
        if (total > 0) { avg = Math.Round(rows.Sum(r => r.Avg * r.Pages) / total, 2, MidpointRounding.AwayFromZero); equiv = Math.Round(rows.Sum(r => r.Equiv), 2, MidpointRounding.AwayFromZero); }
        await using var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE orders SET coverage_avg=$a, coverage_equiv=$e, coverage_pages=$p, coverage_source=$s WHERE id=$id";
        upd.Parameters.AddWithValue("$a", avg);
        upd.Parameters.AddWithValue("$e", equiv);
        upd.Parameters.AddWithValue("$p", total);
        upd.Parameters.AddWithValue("$s", total > 0 ? "gdi" : "");
        upd.Parameters.AddWithValue("$id", orderId);
        await upd.ExecuteNonQueryAsync(ct);
        return (total, avg, equiv);
    }

    public async Task<ServiceResult> GetFileCoverageAsync(long fileId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        string fileName; long orderId;
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT order_id, file_name FROM order_files WHERE id=$id";
            q.Parameters.AddWithValue("$id", fileId);
            await using var r = await q.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return Fail(404, "文件不存在");
            orderId = r.GetInt64(0); fileName = r.GetString(1);
        }
        var runs = new JsonArray();
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT client_run_id, printed_at, pages, blanks, cov_milli, avg_cov, equiv5, source FROM print_runs WHERE order_id=$oid AND (order_file_id=$fid OR file_key=$fk) ORDER BY id";
            q.Parameters.AddWithValue("$oid", orderId);
            q.Parameters.AddWithValue("$fid", fileId);
            q.Parameters.AddWithValue("$fk", CoverageKey(fileName));
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var arr = new JsonArray();
                foreach (var p in r.GetString(4).Split(',', StringSplitOptions.RemoveEmptyEntries))
                    if (int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) arr.Add(v);
                runs.Add(new JsonObject
                {
                    ["run_id"] = r.GetString(0), ["printed_at"] = r.GetString(1), ["pages"] = r.GetInt32(2),
                    ["blanks"] = r.GetInt32(3), ["cov_milli"] = arr, ["avg_cov"] = r.GetDouble(5),
                    ["equiv5"] = r.GetDouble(6), ["source"] = r.GetString(7),
                });
            }
        }
        return Ok(new JsonObject { ["success"] = true, ["file_id"] = fileId, ["file_name"] = fileName, ["runs"] = runs });
    }

    public async Task<ServiceResult> LocalOrderStageAsync(JsonObject data, CancellationToken ct = default)
    {
        if (data["order_number"] is not JsonValue onv || !onv.TryGetValue<string>(out var rawNo)) return Fail(400, "缺少 order_number");
        var orderNumber = rawNo.Trim();
        if (orderNumber.Length is 0 or > 64) return Fail(400, "order_number 不合法");
        var stage = (data["stage"] is JsonValue sv && sv.TryGetValue<string>(out var ss) ? ss.Trim().ToLowerInvariant() : "");
        var validStages = new HashSet<string>(StringComparer.Ordinal) { "", "pass1", "pass2_wait", "pass2", "pass2_skipped", "pass1_skipped", "pass2_failed" };
        if (!validStages.Contains(stage)) return Fail(400, "stage 不合法（只支持 pass1 / pass2_wait / pass2 / pass2_skipped / pass1_skipped / pass2_failed / 空）");
        var note = (data["reason"] is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs
            : data["note"] is JsonValue nv && nv.TryGetValue<string>(out var ns) ? ns : "").Trim();
        if (note.Length > 200) note = note[..200];
        var restore = data.TryGetPropertyValue("restore", out var rn) && rn is not null && TryBool(rn, out var rb) && rb;
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        var row = await ReadOrderBasicAsync(conn, tx, orderNumber, ct);
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            return Ok(new JsonObject { ["success"] = true, ["changed"] = false, ["message"] = "订单不存在（可能还没上报成功）" });
        }
        var orderId = row["id"]!.GetValue<long>();
        var oldStatus = row["status"]!.GetValue<string>();
        if (!IsLocalOrder(row["openid"]!.GetValue<string>(), row["source"]!.GetValue<string>()))
        {
            await tx.RollbackAsync(ct);
            _logger.LogWarning("local_order_stage ignored cloud order_number={OrderNumber}", orderNumber);
            return Ok(new JsonObject { ["success"] = true, ["changed"] = false, ["ignored"] = true, ["message"] = "该订单属于云端订单，已忽略（双面由设备端自己管）" });
        }
        if (oldStatus is "canceled" or "abandoned" or "rejected")
        {
            await tx.RollbackAsync(ct);
            return Ok(new JsonObject { ["success"] = true, ["changed"] = false, ["order_id"] = orderId, ["message"] = $"订单已是终态 {oldStatus}，不覆盖" });
        }
        string oldStage;
        await using (var sq = conn.CreateCommand())
        {
            sq.Transaction = tx;
            sq.CommandText = "SELECT COALESCE(duplex_stage,'') FROM orders WHERE id=$id";
            sq.Parameters.AddWithValue("$id", orderId);
            oldStage = Convert.ToString(await sq.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) ?? "";
        }
        var newStatus = oldStatus;
        if (restore && stage == "" && oldStatus == "failed")
        {
            await using var uf = conn.CreateCommand();
            uf.Transaction = tx;
            uf.CommandText = "UPDATE order_files SET status='sent', reject_reason='' WHERE order_id=$id AND status='failed'";
            uf.Parameters.AddWithValue("$id", orderId);
            await uf.ExecuteNonQueryAsync(ct);
            newStatus = await RefreshStatusAsync(conn, tx, orderId, ct) ?? "sent";
        }
        await using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = "UPDATE orders SET duplex_stage=$st, duplex_note=$note WHERE id=$id";
            upd.Parameters.AddWithValue("$st", stage);
            upd.Parameters.AddWithValue("$note", note);
            upd.Parameters.AddWithValue("$id", orderId);
            await upd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Ok(new JsonObject
        {
            ["success"] = true, ["changed"] = true, ["order_id"] = orderId, ["duplex_stage"] = stage,
            ["previous_stage"] = oldStage, ["previous_status"] = oldStatus, ["status"] = newStatus,
        });
    }

    // ==================== page_count_result 回填重算 ====================

    /// <summary>
    /// 页数回报（对齐 Python realtime.on_page_count_result + pricing._recalc_prices_for_file）：
    /// 校验并更新 files 页数/已确认；1 页强制活跃子任务单面；重算非终结子任务价格；
    /// 按父单口径（子任务合计 + 派送/加急/首页）重算父单总价与页数并刷新聚合状态。
    /// 所有写与状态刷新在同一事务内提交，失败整体回滚。
    /// </summary>
    public async Task<ServiceResult> ApplyPageCountResultAsync(string fileId, int pageCount, CancellationToken ct = default)
    {
        fileId = (fileId ?? "").Trim();
        if (fileId.Length == 0) return Fail(400, "file_id 不合法");
        if (pageCount < 1 || pageCount > 1_000_000) return Fail(400, "page_count 必须在 1-1000000 之间");
        var prices = ReadPrices();
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        try
        {
            await using (var fu = conn.CreateCommand())
            {
                fu.Transaction = tx;
                fu.CommandText = "UPDATE files SET page_count=$p, page_count_verified=1 WHERE id=$id";
                fu.Parameters.AddWithValue("$p", pageCount);
                fu.Parameters.AddWithValue("$id", fileId);
                if (await fu.ExecuteNonQueryAsync(ct) == 0)
                {
                    await tx.RollbackAsync(ct);
                    return Fail(404, "文件不存在");
                }
            }
            if (pageCount == 1)
            {
                await using var off = conn.CreateCommand();
                off.Transaction = tx;
                off.CommandText = "UPDATE order_files SET duplex='off' WHERE file_id=$id AND status IN ('queued','printing','accepted','waiting','downloading')";
                off.Parameters.AddWithValue("$id", fileId);
                await off.ExecuteNonQueryAsync(ct);
            }
            var rows = new List<(long Id, long OrderId, int Copies, string Duplex, string PageRange, string SimplexPages, string ColorMode, int PagesPerSheet)>();
            await using (var q = conn.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = """
                    SELECT id, order_id, COALESCE(copies,1), COALESCE(duplex,'on'), COALESCE(page_range,''), COALESCE(simplex_pages,''),
                           COALESCE(color_mode,'grayscale'), COALESCE(pages_per_sheet,1)
                    FROM order_files
                    WHERE file_id=$id AND status NOT IN ('sent','failed','timeout','canceled','rejected','abandoned')
                    ORDER BY id
                    """;
                q.Parameters.AddWithValue("$id", fileId);
                await using var r = await q.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    rows.Add((r.GetInt64(0), r.GetInt64(1), r.GetInt32(2), r.GetString(3), r.GetString(4), r.GetString(5),
                        r.IsDBNull(6) ? "grayscale" : r.GetString(6), r.IsDBNull(7) ? 1 : r.GetInt32(7)));
                }
            }
            var updatedTasks = 0;
            var orderIds = new HashSet<long>();
            foreach (var row in rows)
            {
                var cm = OrderMath.NormalizeColorMode(row.ColorMode);
                var nup = OrderMath.NormalizePagesPerSheet(row.PagesPerSheet);
                var snap = OrderMath.Compute(pageCount, Math.Max(1, row.Copies), row.Duplex, row.PageRange, row.SimplexPages,
                    prices.Simplex, prices.Duplex, cm, prices.ColorSimplex, prices.ColorDuplex, nup);
                await using var tu = conn.CreateCommand();
                tu.Transaction = tx;
                tu.CommandText = "UPDATE order_files SET page_count=$p, total_price=$tp, page_count_verified=1 WHERE id=$id";
                tu.Parameters.AddWithValue("$p", pageCount);
                tu.Parameters.AddWithValue("$tp", snap.TotalPrice);
                tu.Parameters.AddWithValue("$id", row.Id);
                updatedTasks += await tu.ExecuteNonQueryAsync(ct);
                orderIds.Add(row.OrderId);
            }
            var updatedOrders = 0;
            foreach (var oid in orderIds)
            {
                double subSum;
                await using (var sq = conn.CreateCommand())
                {
                    sq.Transaction = tx;
                    sq.CommandText = "SELECT COALESCE(SUM(total_price),0) FROM order_files WHERE order_id=$id";
                    sq.Parameters.AddWithValue("$id", oid);
                    subSum = Convert.ToDouble(await sq.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                }
                var found = false;
                long deliveryEnabled = 0, coverPage = 0;
                double deliveryPct = 0, urgencyPrice = 0, coverPagePrice = 0;
                await using (var oq = conn.CreateCommand())
                {
                    oq.Transaction = tx;
                    oq.CommandText = "SELECT COALESCE(delivery_enabled,0), COALESCE(delivery_percentage,0), COALESCE(urgency_price,0), COALESCE(cover_page,0), COALESCE(cover_page_price,0) FROM orders WHERE id=$id";
                    oq.Parameters.AddWithValue("$id", oid);
                    await using var r = await oq.ExecuteReaderAsync(ct);
                    if (await r.ReadAsync(ct))
                    {
                        found = true;
                        deliveryEnabled = r.GetInt64(0); deliveryPct = r.GetDouble(1); urgencyPrice = r.GetDouble(2);
                        coverPage = r.GetInt64(3); coverPagePrice = r.GetDouble(4);
                    }
                }
                if (!found) continue;
                var deliveryFee = deliveryEnabled != 0 ? Math.Round(subSum * deliveryPct / 100.0, 2, MidpointRounding.AwayFromZero) : 0.0;
                var coverFee = coverPage > 0 ? Math.Round(coverPagePrice * coverPage, 2, MidpointRounding.AwayFromZero) : 0.0;
                var parentTotal = Math.Round(subSum + urgencyPrice + coverFee + deliveryFee, 2, MidpointRounding.AwayFromZero);
                long parentPages = 0;
                await using (var pq = conn.CreateCommand())
                {
                    pq.Transaction = tx;
                    pq.CommandText = """
                        SELECT COALESCE(page_count,1), COALESCE(copies,1), COALESCE(duplex,'on'), COALESCE(page_range,''), COALESCE(simplex_pages,''),
                               COALESCE(color_mode,'grayscale'), COALESCE(pages_per_sheet,1)
                        FROM order_files WHERE order_id=$id
                        """;
                    pq.Parameters.AddWithValue("$id", oid);
                    await using var pr = await pq.ExecuteReaderAsync(ct);
                    while (await pr.ReadAsync(ct))
                    {
                        parentPages += OrderMath.Compute(pr.GetInt32(0), Math.Max(1, pr.GetInt32(1)), pr.GetString(2), pr.GetString(3), pr.GetString(4),
                            prices.Simplex, prices.Duplex, pr.GetString(5), prices.ColorSimplex, prices.ColorDuplex, pr.GetInt32(6)).TotalPackedPages;
                    }
                }
                await using (var ou = conn.CreateCommand())
                {
                    ou.Transaction = tx;
                    ou.CommandText = "UPDATE orders SET total_price=$tp, page_count=$pc WHERE id=$id";
                    ou.Parameters.AddWithValue("$tp", parentTotal);
                    ou.Parameters.AddWithValue("$pc", parentPages);
                    ou.Parameters.AddWithValue("$id", oid);
                    await ou.ExecuteNonQueryAsync(ct);
                }
                await RefreshStatusAsync(conn, tx, oid, ct);
                updatedOrders++;
            }
            await tx.CommitAsync(ct);
            return Ok(new JsonObject
            {
                ["success"] = true, ["file_id"] = fileId, ["page_count"] = pageCount,
                ["updated_tasks"] = updatedTasks, ["updated_orders"] = updatedOrders,
            });
        }
        catch (SqliteException ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogWarning("page_count_result failed type={Type} code={Code}", ex.GetType().Name, ex.SqliteErrorCode);
            return Fail(500, "服务器内部错误");
        }
    }

    // ==================== read endpoints ====================

    private async Task<JsonArray> LoadChildFilesAsync(SqliteConnection conn, SqliteTransaction? tx, long orderId, CancellationToken ct)
    {
        var files = new JsonArray();
        var prices = ReadPrices();
        await using var q = conn.CreateCommand();
        q.Transaction = tx;
        q.CommandText = """
            SELECT id, COALESCE(file_id,''), file_name, COALESCE(copies,1), COALESCE(page_count,0), COALESCE(duplex,'on'), COALESCE(page_range,''),
                   COALESCE(simplex_pages,''), COALESCE(status,''), COALESCE(total_price,0), COALESCE(reject_reason,''), COALESCE(image_orientation,'auto'),
                   COALESCE(is_free,0), COALESCE(blank_tail_exclude,0), COALESCE(page_count_verified,1),
                   COALESCE(color_mode,'grayscale'), COALESCE(pages_per_sheet,1), COALESCE("collate",1), COALESCE(ppt_options,'{}')
            FROM order_files WHERE order_id=$id ORDER BY id
            """;
        q.Parameters.AddWithValue("$id", orderId);
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var fileName = r.GetString(2);
            var pc = r.GetInt32(4);
            var copies = r.GetInt32(3);
            var dx = r.GetString(5);
            var pr = r.GetString(6);
            var sp = r.GetString(7);
            var isFree = r.GetInt32(12) != 0;
            var verified = r.GetInt32(14) != 0;
            var colorMode = OrderMath.NormalizeColorMode(r.IsDBNull(15) ? "" : r.GetString(15));
            var pagesPerSheet = OrderMath.NormalizePagesPerSheet(r.IsDBNull(16) ? 1 : r.GetInt32(16));
            var collate = OrderMath.NormalizeCollate(r.IsDBNull(17) ? 1 : r.GetInt32(17));
            var pptJson = r.IsDBNull(18) ? "{}" : r.GetString(18);
            var snap = OrderMath.Compute(pc, copies, dx, pr, sp, prices.Simplex, prices.Duplex,
                colorMode, prices.ColorSimplex, prices.ColorDuplex, pagesPerSheet);
            var hasColor = colorMode == "color";
            files.Add(new JsonObject
            {
                ["id"] = r.GetInt64(0), ["file_id"] = r.GetString(1), ["file_name"] = fileName,
                ["copies"] = copies, ["page_count"] = pc, ["raw_page_count"] = pc, ["duplex"] = dx, ["page_range"] = pr,
                ["simplex_pages"] = sp, ["status"] = r.GetString(8), ["total_price"] = Math.Round(r.GetDouble(9), 2),
                ["reject_reason"] = r.GetString(10), ["image_orientation"] = r.GetString(11),
                ["is_free"] = isFree, ["blank_tail_exclude"] = r.GetInt32(13) != 0,
                ["page_count_verified"] = verified,
                ["color_mode"] = colorMode, ["collate"] = collate, ["is_collated"] = collate, ["pages_per_sheet"] = pagesPerSheet,
                ["ppt_options"] = OrderMath.ParsePptOptions(pptJson), ["ppt_options_json"] = pptJson,
                ["has_color"] = hasColor, ["price_pending"] = OrderMath.IsPricePending(fileName, pc, verified ? 1 : 0, isFree),
                ["effective_pages"] = snap.EffectivePagesPerCopy, ["sheets"] = snap.SheetsPerCopy,
                ["total_pages"] = snap.TotalPackedPages, ["total_sheets"] = snap.TotalSheets,
                ["calc_dup_sheets"] = snap.CalcDupSheets, ["calc_single_sheets"] = snap.CalcSingleSheets,
                ["calc_price"] = snap.TotalPrice,
                ["color_pages"] = snap.ColorPages, ["color_sheets"] = snap.ColorSheets,
                ["bw_pages"] = snap.BwPages, ["bw_sheets"] = snap.BwSheets,
            });
        }
        return files;
    }

    private async Task<JsonObject?> ReadOrderByIdAsync(SqliteConnection conn, SqliteTransaction? tx, long orderId, AuthenticatedUser viewer, CancellationToken ct)
    {
        long id; string file; string fileId; int copies; string status; string createdAt; string openid; string duplex;
        int pageCount; double totalPrice; bool isFree; string orderNumber; string remark; string source; string owner;
        bool adminPrint; string printStartedAt; string receivedClient; string targetClient; string companyDelivery; string location; double deliveryPct;
        string urgency; double urgencyPrice; int coverPage; double coverPrice; string pickup; string createdBySchedule; string scheduleMode; string scheduledAt;
        double covAvg; double covEquiv; int covPages; string manualStatusBy; string manualStatusAt; bool scheduleFrozen; string scheduleFrozenAt;
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = """
                SELECT id, file, COALESCE(file_id,''), COALESCE(copies,0), status, created_at, COALESCE(openid,''), COALESCE(duplex,'on'),
                       COALESCE(page_count,0), COALESCE(total_price,0), COALESCE(is_free,0), COALESCE(order_number,''), COALESCE(remark,''),
                       COALESCE(source,''), COALESCE(owner_name,''), COALESCE(is_admin_print,0), COALESCE(print_started_at,''),
                       COALESCE(received_client,''), COALESCE(target_client,''), COALESCE(delivery_enabled,0), COALESCE(delivery_location,''),
                       COALESCE(delivery_percentage,0), COALESCE(urgency,'低'), COALESCE(urgency_price,0), COALESCE(cover_page,0),
                       COALESCE(cover_page_price,0), COALESCE(pickup_address,''), COALESCE(auto_print,0), COALESCE(schedule_mode,'now'),
                       COALESCE(scheduled_at,''), COALESCE(coverage_avg,0), COALESCE(coverage_equiv,0), COALESCE(coverage_pages,0),
                       COALESCE(manual_status_by,''), COALESCE(manual_status_at,''),
                       COALESCE(schedule_frozen,0), COALESCE(schedule_frozen_at,'')
                FROM orders WHERE id=$id
                """;
            q.Parameters.AddWithValue("$id", orderId);
            if (!viewer.IsAdmin)
            {
                q.CommandText = q.CommandText.Replace("WHERE id=$id", "WHERE id=$id AND openid=$o");
                q.Parameters.AddWithValue("$o", viewer.OpenId);
            }
            await using var r = await q.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            id = r.GetInt64(0); file = r.GetString(1); fileId = r.GetString(2); copies = r.GetInt32(3); status = r.GetString(4);
            createdAt = r.GetString(5); openid = r.GetString(6); duplex = r.GetString(7); pageCount = r.GetInt32(8);
            totalPrice = r.GetDouble(9); isFree = r.GetInt32(10) != 0; orderNumber = r.GetString(11); remark = r.GetString(12);
            source = r.GetString(13); owner = r.GetString(14); adminPrint = r.GetInt32(15) != 0; printStartedAt = r.GetString(16);
            receivedClient = r.GetString(17); targetClient = r.GetString(18); companyDelivery = r.GetInt32(19) != 0 ? "1" : "0"; location = r.GetString(20);
            deliveryPct = r.GetDouble(21); urgency = r.GetString(22); urgencyPrice = r.GetDouble(23); coverPage = r.GetInt32(24);
            coverPrice = r.GetDouble(25); pickup = r.GetString(26); createdBySchedule = r.GetInt32(27) != 0 ? "1" : "0"; scheduleMode = r.GetString(28);
            scheduledAt = r.GetString(29); covAvg = r.GetDouble(30); covEquiv = r.GetDouble(31); covPages = r.GetInt32(32);
            manualStatusBy = r.GetString(33); manualStatusAt = r.GetString(34);
            scheduleFrozen = r.GetInt32(35) != 0; scheduleFrozenAt = r.GetString(36);
        }
        var files = await LoadChildFilesAsync(conn, tx, orderId, ct);
        long totalPageCount = 0, totalSheetCount = 0;
        bool hasColor = false, pricePending = false;
        foreach (var fn in files)
        {
            if (fn is not JsonObject fo) continue;
            totalPageCount += fo["total_pages"]?.GetValue<int>() ?? 0;
            totalSheetCount += fo["total_sheets"]?.GetValue<int>() ?? 0;
            if (fo["has_color"]?.GetValue<bool>() == true) hasColor = true;
            if (fo["price_pending"]?.GetValue<bool>() == true) pricePending = true;
        }
        double? waitSeconds = null;
        if (DateTime.TryParseExact(createdAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var createdDt))
        {
            var endDt = DateTime.TryParseExact(printStartedAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var pdt) ? pdt : NowLocal;
            waitSeconds = Math.Max(0, Math.Round((endDt - createdDt).TotalSeconds, 1));
        }
        var statusReason = "";
        string? rowReason = null;
        await using (var rq = conn.CreateCommand())
        {
            rq.Transaction = tx;
            rq.CommandText = "SELECT reject_reason FROM order_files WHERE order_id=$id AND COALESCE(reject_reason,'')<>'' ORDER BY id LIMIT 1";
            rq.Parameters.AddWithValue("$id", orderId);
            rowReason = await rq.ExecuteScalarAsync(ct) as string;
        }
        if (!string.IsNullOrEmpty(rowReason)) statusReason = rowReason;
        else if (status == "canceled") statusReason = "用户取消了该订单";
        else if (status == "timeout") statusReason = "设备超时未回报";
        else if (status == "abandoned") statusReason = "打印机放弃打印";
        return new JsonObject
        {
            ["success"] = true,
            ["order"] = new JsonObject
            {
                ["id"] = id, ["order_id"] = id, ["order_number"] = orderNumber, ["file_id"] = fileId, ["file"] = file,
                ["copies"] = copies, ["status"] = status, ["created_at"] = createdAt, ["openid"] = openid,
                ["duplex"] = duplex, ["page_count"] = pageCount, ["is_free"] = isFree, ["total_price"] = Math.Round(totalPrice, 2),
                ["source"] = source, ["owner_name"] = owner, ["is_admin_print"] = adminPrint,
                ["remark"] = remark, ["delivery_enabled"] = companyDelivery == "1", ["delivery_location"] = location,
                ["delivery_percentage"] = deliveryPct, ["urgency"] = urgency, ["urgency_price"] = urgencyPrice,
                ["cover_page"] = coverPage, ["cover_page_price"] = coverPrice, ["pickup_address"] = pickup,
                ["auto_print"] = createdBySchedule == "1", ["schedule_mode"] = scheduleMode, ["scheduled_at"] = scheduledAt,
                ["schedule_frozen"] = scheduleFrozen, ["schedule_frozen_at"] = scheduleFrozenAt,
                ["print_started_at"] = printStartedAt, ["received_client"] = receivedClient, ["target_client"] = targetClient,
                ["wait_seconds"] = waitSeconds is null ? null : waitSeconds.Value,
                ["status_reason"] = statusReason, ["manual_status_by"] = manualStatusBy, ["manual_status_at"] = manualStatusAt,
                ["coverage_avg"] = covAvg, ["coverage_equiv"] = covEquiv, ["coverage_pages"] = covPages,
                ["coverage_source"] = covPages > 0 ? "gdi" : "",
                ["total_page_count"] = totalPageCount, ["total_sheet_count"] = totalSheetCount,
                ["total_pages"] = totalPageCount, ["total_sheets"] = totalSheetCount,
                ["has_color"] = hasColor, ["price_pending"] = pricePending,
                ["files"] = files,
            },
            ["order_id"] = id, ["order_number"] = orderNumber, ["status"] = status, ["total_price"] = Math.Round(totalPrice, 2),
            ["total_page_count"] = totalPageCount, ["total_sheet_count"] = totalSheetCount,
            ["total_pages"] = totalPageCount, ["total_sheets"] = totalSheetCount,
            ["has_color"] = hasColor, ["price_pending"] = pricePending,
            ["source"] = source, ["owner_name"] = owner, ["is_admin_print"] = adminPrint,
            ["files"] = files.DeepClone(),
        };
    }

    public async Task<ServiceResult> GetOrderDetailAsync(long orderId, AuthenticatedUser user, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var res = await ReadOrderByIdAsync(conn, null, orderId, user, ct);
        return res is null ? Fail(404, "任务不存在或无权访问") : Ok(res);
    }

    public async Task<ServiceResult> GetOrderPriceAsync(long orderId, AuthenticatedUser user, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        double totalPrice; bool isFree;
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT COALESCE(total_price,0), COALESCE(is_free,0) FROM orders WHERE id=$id" + (user.IsAdmin ? "" : " AND openid=$o");
            q.Parameters.AddWithValue("$id", orderId);
            if (!user.IsAdmin) q.Parameters.AddWithValue("$o", user.OpenId);
            await using var r = await q.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return Fail(404, "任务不存在或无权访问");
            totalPrice = r.GetDouble(0); isFree = r.GetInt32(1) != 0;
        }
        var prices = ReadPrices();
        var files = new JsonArray();
        var allFree = true;
        long totalPageCount = 0, totalSheetCount = 0;
        bool hasColor = false, pricePending = false;
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = """
                SELECT id, file_name, COALESCE(copies,1), COALESCE(page_count,0), COALESCE(duplex,'on'), COALESCE(page_range,''),
                       COALESCE(total_price,0), COALESCE(is_free,0), COALESCE(status,''), COALESCE(simplex_pages,''),
                       COALESCE(blank_tail_exclude,0), COALESCE(color_mode,'grayscale'), COALESCE("collate",1), COALESCE(pages_per_sheet,1),
                       COALESCE(ppt_options,'{}'), COALESCE(page_count_verified,1), COALESCE(file_id,'')
                FROM order_files WHERE order_id=$id ORDER BY id
                """;
            q.Parameters.AddWithValue("$id", orderId);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var fileName = r.GetString(1);
                var pc = r.GetInt32(3); var copies = r.GetInt32(2); var dx = r.GetString(4); var pr = r.GetString(5); var sim = r.GetString(9);
                var cm = OrderMath.NormalizeColorMode(r.GetString(11));
                var collate = OrderMath.NormalizeCollate(r.GetInt32(12));
                var nup = OrderMath.NormalizePagesPerSheet(r.GetInt32(13));
                var pptJson = r.GetString(14);
                var verified = r.GetInt32(15) != 0;
                var snap = OrderMath.Compute(pc, copies, dx, pr, sim, prices.Simplex, prices.Duplex,
                    cm, prices.ColorSimplex, prices.ColorDuplex, nup);
                var perCopy = OrderMath.Compute(pc, 1, dx, pr, sim, prices.Simplex, prices.Duplex,
                    cm, prices.ColorSimplex, prices.ColorDuplex, nup).TotalPrice;
                var free = r.GetInt32(7) != 0;
                if (!free) allFree = false;
                var pending = OrderMath.IsPricePending(fileName, pc, verified ? 1 : 0, free);
                totalPageCount += snap.TotalPackedPages;
                totalSheetCount += snap.TotalSheets;
                if (cm == "color") hasColor = true;
                if (pending) pricePending = true;
                files.Add(new JsonObject
                {
                    ["id"] = r.GetInt64(0), ["file_id"] = r.GetString(16), ["file_name"] = fileName, ["copies"] = copies,
                    ["page_count"] = pc, ["raw_page_count"] = pc,
                    ["duplex"] = dx, ["page_range"] = pr, ["total_price"] = Math.Round(r.GetDouble(6), 2),
                    ["is_free"] = free, ["status"] = r.GetString(8), ["simplex_pages"] = sim, ["blank_tail_exclude"] = r.GetInt32(10) != 0,
                    ["color_mode"] = cm, ["collate"] = collate, ["is_collated"] = collate, ["pages_per_sheet"] = nup,
                    ["ppt_options"] = OrderMath.ParsePptOptions(pptJson), ["ppt_options_json"] = pptJson,
                    ["has_color"] = cm == "color", ["price_pending"] = pending,
                    ["page_count_verified"] = verified,
                    ["per_copy_price"] = perCopy, ["effective_pages"] = snap.EffectivePagesPerCopy, ["sheets"] = snap.SheetsPerCopy,
                    ["total_pages"] = snap.TotalPackedPages, ["total_sheets"] = snap.TotalSheets,
                    ["calc_dup_sheets"] = snap.CalcDupSheets, ["calc_single_sheets"] = snap.CalcSingleSheets,
                    ["calc_price"] = snap.TotalPrice, ["unit"] = dx == "on" ? "元/张" : "元/页",
                    ["color_pages"] = snap.ColorPages, ["color_sheets"] = snap.ColorSheets,
                    ["bw_pages"] = snap.BwPages, ["bw_sheets"] = snap.BwSheets,
                });
            }
        }
        return Ok(new JsonObject
        {
            ["success"] = true, ["order_id"] = orderId, ["is_free"] = allFree || isFree, ["files"] = files,
            ["total_price"] = Math.Round(totalPrice, 2),
            ["total_page_count"] = totalPageCount, ["total_sheet_count"] = totalSheetCount,
            ["has_color"] = hasColor, ["price_pending"] = pricePending,
        });
    }

    public async Task<ServiceResult> ListOrdersAsync(AuthenticatedUser user, int page, int perPage, string? view, string? source, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        perPage = Math.Clamp(perPage <= 0 ? 20 : perPage, 1, 100);
        var allSite = user.IsSuperAdmin || (user.IsAdmin && string.Equals(view, "all", StringComparison.OrdinalIgnoreCase));
        var where = new List<string>();
        var parameters = new List<(string, object)>();
        if (!allSite) { where.Add("o.openid=$own"); parameters.Add(("$own", user.OpenId)); }
        var src = (source ?? "").Trim().ToLowerInvariant();
        if (src.Length > 0)
        {
            if (src == "local") where.Add("o.source='local'");
            else if (src is "wechat" or "app") { where.Add("o.source=$src"); parameters.Add(("$src", src)); }
            else if (src is "cloud") where.Add("o.source IN ('wechat','app')");
            else return Fail(400, "source 不合法");
        }
        var whereSql = where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "";
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        long total;
        await using (var count = conn.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM orders o" + whereSql;
            foreach (var (k, v) in parameters) count.Parameters.AddWithValue(k, v);
            total = Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }
        var ids = new List<long>();
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT o.id FROM orders o" + whereSql + " ORDER BY o.id DESC LIMIT $lim OFFSET $off";
            foreach (var (k, v) in parameters) q.Parameters.AddWithValue(k, v);
            q.Parameters.AddWithValue("$lim", perPage);
            q.Parameters.AddWithValue("$off", (page - 1) * perPage);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) ids.Add(r.GetInt64(0));
        }
        var orders = new JsonArray();
        foreach (var id in ids)
        {
            var detail = await ReadOrderByIdAsync(conn, null, id, allSite ? user with { OpenId = await OwnerOfAsync(conn, id, ct) } : user, ct);
            var o = detail?["order"]?.DeepClone();
            if (o is JsonObject obj)
            {
                // 列表摘要附带有效页/张数合计与文件数。
                long pages = 0, sheets = 0;
                int filesCount = 0;
                bool hasColor = false, pricePending = false;
                if (obj["files"] is JsonArray fs)
                {
                    filesCount = fs.Count;
                    foreach (var fn in fs) if (fn is JsonObject fo)
                    {
                        pages += fo["total_pages"]?.GetValue<int>() ?? 0;
                        sheets += fo["total_sheets"]?.GetValue<int>() ?? 0;
                        if (fo["has_color"]?.GetValue<bool>() == true) hasColor = true;
                        if (fo["price_pending"]?.GetValue<bool>() == true) pricePending = true;
                    }
                }
                obj["file_count"] = filesCount;
                obj["total_pages"] = pages;
                obj["total_sheets"] = sheets;
                obj["total_page_count"] = pages;
                obj["total_sheet_count"] = sheets;
                obj["effective_pages"] = pages;
                obj["has_color"] = hasColor;
                obj["price_pending"] = pricePending;
                obj["received_label"] = obj["received_client"] is JsonValue rv && rv.TryGetValue<string>(out var rc) && rc.Length > 0 ? $"设备（{rc}）" : "—";
                orders.Add(obj);
            }
        }
        return Ok(new JsonObject
        {
            ["success"] = true, ["orders"] = orders, ["count"] = orders.Count, ["total"] = total,
            ["page"] = page, ["per_page"] = perPage, ["has_more"] = (long)page * perPage < total,
        });
    }

    private static async Task<string> OwnerOfAsync(SqliteConnection conn, long orderId, CancellationToken ct)
    {
        await using var q = conn.CreateCommand();
        q.CommandText = "SELECT COALESCE(openid,'') FROM orders WHERE id=$id";
        q.Parameters.AddWithValue("$id", orderId);
        return await q.ExecuteScalarAsync(ct) as string ?? "";
    }
}
