using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Files;
using Hn.Backend.Orders;
using Hn.Backend.Users;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Devices;

/// <summary>
/// 打印设备注册表/同步/接单/能力（P4-E）。能力按打印队列名为键并遵守来源优先级 manual &gt; probe &gt; unknown
/// （硬规矩 20：manual 为权威；probe 永不覆盖/翻案 manual）。
/// </summary>
public sealed class DeviceRegistryService
{
    public const string PinOrderFlag = "device_pin_order";
    private const string DlAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private readonly SqliteConnectionFactory _factory;
    private readonly BackendOptions _options;
    private readonly SignedDownloadService _signed;
    private readonly TimeProvider _clock;

    public DeviceRegistryService(SqliteConnectionFactory factory, BackendOptions options, SignedDownloadService signed, TimeProvider? clock = null)
    { _factory = factory; _options = options; _signed = signed; _clock = clock ?? TimeProvider.System; }

    private DateTimeOffset Now => _clock.GetUtcNow().ToOffset(Beijing);
    private string NowText() => Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private string OnlineCutoff() => Now.AddSeconds(-Math.Max(1, _options.DeviceOnlineTimeoutSeconds)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    public static string QueueKey(string? raw) => (raw ?? "").Trim().ToLowerInvariant();
    public static bool IsTestDeviceId(string clientId) => clientId.StartsWith("TEST-", StringComparison.OrdinalIgnoreCase) || clientId.StartsWith("test-", StringComparison.OrdinalIgnoreCase);
    private static ServiceResult Fail(int status, string message, string? code = null)
    {
        var body = new JsonObject { ["success"] = false, ["message"] = message };
        if (code is not null) body["code"] = code;
        return new ServiceResult(status, body);
    }
    private static ServiceResult Ok(JsonObject body) => new(200, body);
    private static string Col(SqliteDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetString(i);
    private static long Long(SqliteDataReader r, int i) => r.IsDBNull(i) ? 0 : r.GetInt64(i);
    private static string MaskPersonName(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) return "";
        if (n.Length == 1) return n + "*";
        if (n.Length == 2) return n[..1] + "*";
        return n[..1] + new string('*', n.Length - 2) + n[^1..];
    }

    private async Task EnsureDeviceAsync(SqliteConnection conn, SqliteTransaction? tx, string clientId, string? deviceName = null, int? schedProto = null, bool touch = false, CancellationToken ct = default)
    {
        var now = NowText();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO devices(client_id, device_name, first_seen, last_seen, sched_proto)
            VALUES($c, $n, $now, $now, $sp)
            ON CONFLICT(client_id) DO UPDATE SET
                device_name = CASE WHEN $n <> '' THEN $n ELSE devices.device_name END,
                last_seen = CASE WHEN $touch = 1 THEN excluded.last_seen ELSE devices.last_seen END,
                sched_proto = CASE WHEN $spSet = 1 THEN excluded.sched_proto ELSE devices.sched_proto END
            """;
        cmd.Parameters.AddWithValue("$c", clientId);
        cmd.Parameters.AddWithValue("$n", (deviceName ?? "").Trim().Length > 64 ? deviceName!.Trim()[..64] : (deviceName ?? "").Trim());
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$sp", schedProto ?? 0);
        cmd.Parameters.AddWithValue("$touch", touch ? 1 : 0);
        cmd.Parameters.AddWithValue("$spSet", schedProto.HasValue ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task TouchDeviceAsync(string clientId, string? deviceName = null, int? schedProto = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return;
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await EnsureDeviceAsync(conn, null, clientId.Trim(), deviceName, schedProto, touch: true, ct).ConfigureAwait(false);
    }

    private async Task<List<string>> OnlineClientsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var list = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT client_id FROM devices WHERE deleted_at='' AND last_seen>=$cut ORDER BY client_id";
        cmd.Parameters.AddWithValue("$cut", OnlineCutoff());
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) list.Add(r.GetString(0));
        return list;
    }

    private async Task<List<string>> ClaimingClientsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var list = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT client_id FROM devices WHERE deleted_at='' AND claiming=1 ORDER BY client_id";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) list.Add(r.GetString(0));
        return list;
    }

    public async Task<ServiceResult> PrinterStatusAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var online = await OnlineClientsAsync(conn, ct).ConfigureAwait(false);
        var claiming = await ClaimingClientsAsync(conn, ct).ConfigureAwait(false);
        var onlineClaiming = claiming.Where(online.Contains).ToList();
        var activeCid = onlineClaiming.FirstOrDefault() ?? "";
        var owner = "";
        if (activeCid.Length > 0)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(owner_name,'') FROM devices WHERE client_id=$c";
            cmd.Parameters.AddWithValue("$c", activeCid);
            owner = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string ?? "";
        }
        return Ok(new JsonObject
        {
            ["success"] = true, ["online"] = online.Count > 0, ["active"] = online.Count > 0, ["count"] = online.Count,
            ["client_count"] = online.Count, ["take_orders_online"] = onlineClaiming.Count > 0, ["claiming_count"] = claiming.Count,
            ["active_client_id"] = activeCid, ["active_owner_name"] = MaskPersonName(owner),
        });
    }

    public async Task<ServiceResult> PullQueuedOrdersAsync(string? clientIdRaw, string? deviceName, string? schedProtoRaw, string? principalClientId, CancellationToken ct = default)
    {
        var cid = (clientIdRaw ?? "").Trim();
        if (cid.Length == 0) cid = (principalClientId ?? "").Trim();
        if (cid.Length == 0) cid = Environment.MachineName;
        if (cid.Length > 64) cid = cid[..64];
        int? sp = int.TryParse((schedProtoRaw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? Math.Max(0, parsed) : null;
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await EnsureDeviceAsync(conn, null, cid, deviceName, sp, touch: true, ct).ConfigureAwait(false);
        int claiming;
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT claiming FROM devices WHERE client_id=$c"; q.Parameters.AddWithValue("$c", cid);
            claiming = Convert.ToInt32(await q.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0, CultureInfo.InvariantCulture);
        }
        var online = await OnlineClientsAsync(conn, ct).ConfigureAwait(false);
        var allClaiming = await ClaimingClientsAsync(conn, ct).ConfigureAwait(false);
        var activeCid = allClaiming.FirstOrDefault(online.Contains) ?? "";
        // 已注册站点的能力声明（供 CloudLink / Hn.Station 云能力镜像优先于本地配置）。
        JsonObject? stationCaps = null;
        await using (var capsQ = conn.CreateCommand())
        {
            capsQ.CommandText = "SELECT capabilities_json, duplex, auto_start FROM stations WHERE id=$c";
            capsQ.Parameters.AddWithValue("$c", cid);
            await using var cr = await capsQ.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await cr.ReadAsync(ct).ConfigureAwait(false))
            {
                try { stationCaps = JsonNode.Parse(Col(cr, 0)) as JsonObject; } catch (JsonException) { stationCaps = null; }
                stationCaps ??= new JsonObject();
                if (!stationCaps.ContainsKey("duplex")) stationCaps["duplex"] = Col(cr, 1);
                if (!stationCaps.ContainsKey("auto_start")) stationCaps["auto_start"] = Convert.ToInt64(cr.GetValue(2).ToString() ?? "0", CultureInfo.InvariantCulture) != 0;
            }
        }
        if (claiming != 1)
            return Ok(new JsonObject { ["success"] = true, ["orders"] = new JsonArray(), ["count"] = 0, ["take_orders"] = false, ["active_client_id"] = activeCid, ["station_capabilities"] = stationCaps?.DeepClone() });

        var now = NowText();
        await using var tx = conn.BeginTransaction(deferred: false);
        long taskId = 0; long orderId = 0; string fileId = "", fileName = "", copies = "1", pageRange = "", status = "", createdAt = "", duplex = "on", orientation = "auto";
        string orderNumber = "", openid = "", ownerName = "", source = "", remark = "", deliveryLocation = "", urgency = "低", scheduleMode = "now", scheduledAt = "";
        long deliveryEnabled = 0, coverPage = 0, autoPrint = 0, scheduleFrozen = 0, isAdminPrint = 0, retentionHours = 0, pageCount = 1;
        decimal coverPagePrice = 0;
        string sourceMd5 = "", fileOpenid = "", publisherClient = "", deviceOwner = "";
        bool uploaderIsAdmin = false;
        string boundOwnerName = "";
        string colorMode = "grayscale", pptOptionsJson = "{}";
        long pagesPerSheet = 1, collate = 1;
        long scheduledTs = 0;
        await using (var pick = conn.CreateCommand())
        {
            pick.Transaction = tx;
            pick.CommandText = """
                SELECT of.id, of.order_id, COALESCE(of.file_id,''), of.file_name, COALESCE(of.copies,1), COALESCE(of.page_range,''),
                       COALESCE(of.status,''), COALESCE(of.created_at,''), COALESCE(of.duplex,'on'), COALESCE(of.image_orientation,'auto'),
                       COALESCE(o.order_number,''), COALESCE(o.openid,''), COALESCE(o.owner_name,''), COALESCE(o.source,''), COALESCE(o.remark,''),
                       COALESCE(o.delivery_enabled,0), COALESCE(o.delivery_location,''), COALESCE(o.urgency,'低'), COALESCE(o.cover_page,0),
                       COALESCE(o.auto_print,0), COALESCE(o.schedule_mode,'now'), COALESCE(o.scheduled_at,''), COALESCE(o.schedule_frozen,0),
                       COALESCE(o.is_admin_print,0), COALESCE(f.retention_hours,0), COALESCE(of.page_count,1), COALESCE(o.cover_page_price,0), COALESCE(f.md5,''),
                       COALESCE(f.openid,''), COALESCE(f.publisher_client,''), COALESCE(d.owner_name,''),
                       COALESCE(of.color_mode,'grayscale'), COALESCE(of."collate",1), COALESCE(of.pages_per_sheet,1), COALESCE(of.ppt_options,'{}')
                FROM order_files of JOIN orders o ON o.id = of.order_id
                LEFT JOIN files f ON f.id = of.file_id
                LEFT JOIN devices d ON d.client_id = $cid
                WHERE of.status IN ('queued','scheduled') AND COALESCE(of.locked_at,'')=''
                  AND o.status IN ('queued','scheduled','printing')
                  AND (COALESCE(o.target_client,'')='' OR o.target_client=$cid)
                  AND (COALESCE(o.schedule_mode,'now')='now' OR COALESCE(o.scheduled_at,'') <= $now)
                  AND NOT EXISTS (SELECT 1 FROM order_claims c WHERE c.order_file_id = of.id)
                ORDER BY CASE WHEN COALESCE(o.target_client,'')=$cid THEN 0 ELSE 1 END, of.id LIMIT 1
                """;
            pick.Parameters.AddWithValue("$cid", cid); pick.Parameters.AddWithValue("$now", now);
            await using var r = await pick.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                taskId = r.GetInt64(0); orderId = r.GetInt64(1); fileId = Col(r, 2); fileName = Col(r, 3); copies = Col(r, 4); pageRange = Col(r, 5);
                status = Col(r, 6); createdAt = Col(r, 7); duplex = Col(r, 8); orientation = Col(r, 9); orderNumber = Col(r, 10); openid = Col(r, 11);
                ownerName = Col(r, 12); source = Col(r, 13); remark = Col(r, 14); deliveryEnabled = Long(r, 15); deliveryLocation = Col(r, 16);
                urgency = Col(r, 17); coverPage = Long(r, 18); autoPrint = Long(r, 19); scheduleMode = Col(r, 20); scheduledAt = Col(r, 21);
                scheduleFrozen = Long(r, 22); isAdminPrint = Long(r, 23); retentionHours = Long(r, 24); pageCount = Long(r, 25); coverPagePrice = r.IsDBNull(26) ? 0 : r.GetDecimal(26); sourceMd5 = Col(r, 27);
                fileOpenid = Col(r, 28); publisherClient = Col(r, 29); deviceOwner = Col(r, 30);
                colorMode = Col(r, 31); collate = Long(r, 32); pagesPerSheet = Long(r, 33); pptOptionsJson = Col(r, 34);
            }
        }
        if (taskId == 0)
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return Ok(new JsonObject { ["success"] = true, ["orders"] = new JsonArray(), ["count"] = 0, ["take_orders"] = true, ["station_capabilities"] = stationCaps?.DeepClone() });
        }
        await using (var claim = conn.CreateCommand())
        {
            claim.Transaction = tx;
            claim.CommandText = "INSERT INTO order_claims(order_file_id, client_id, claimed_at) VALUES($t,$c,$n); UPDATE order_files SET status='printing', operator_client=$c, last_operator_client=$c, locked_at=$n WHERE id=$t; UPDATE orders SET status='printing', print_started_at=CASE WHEN COALESCE(print_started_at,'')='' THEN $n ELSE print_started_at END, received_client=$c WHERE id=$oid AND status IN ('queued','scheduled','printing');";
            claim.Parameters.AddWithValue("$t", taskId); claim.Parameters.AddWithValue("$c", cid); claim.Parameters.AddWithValue("$n", now); claim.Parameters.AddWithValue("$oid", orderId);
            await claim.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);

        // COM 来源判定（86f498b / verify_cloud_word_implicit）：看文件上传者，不看可变的 is_admin_print。
        uploaderIsAdmin = await IsAdminUploaderAsync(conn, fileOpenid, publisherClient, ct).ConfigureAwait(false);
        // 归属成员口径对齐 Python _get_bound_owner_name（finance_config 成员绑定）；无绑定时回退设备绑定 owner_name。
        boundOwnerName = await BoundOwnerNameAsync(conn, openid, ct).ConfigureAwait(false);
        if (boundOwnerName.Length == 0) boundOwnerName = deviceOwner.Trim();
        if (boundOwnerName.Length > 100) boundOwnerName = boundOwnerName[..100];
        // 预约时间（北京时间字符串 → epoch 秒）；非法/空为 0。
        scheduledTs = ParseBeijingTimestamp(scheduledAt);
        // 封面页费：订单快照优先，其次 pricing.json 配置，缺失/非正回退 0.10（绝不再读 of.price_per_page）。
        if (coverPagePrice <= 0) coverPagePrice = ReadCoverPageDefault();
        if (coverPagePrice <= 0) coverPagePrice = 0.10m;
        coverPagePrice = Math.Round(coverPagePrice, 2, MidpointRounding.AwayFromZero);

        var normColor = OrderMath.NormalizeColorMode(colorMode);
        var normCollate = OrderMath.NormalizeCollate(collate);
        var normNup = OrderMath.NormalizePagesPerSheet(pagesPerSheet);
        var pptObject = OrderMath.ParsePptOptions(pptOptionsJson);
        var item = new JsonObject
        {
            ["id"] = taskId, ["task_id"] = taskId, ["order_id"] = orderId, ["order_number"] = orderNumber, ["file_id"] = fileId,
            ["file"] = fileName, ["file_name"] = fileName, ["source_md5"] = sourceMd5, ["copies"] = int.TryParse(copies, out var cp) ? cp : 1,
            ["page_range"] = pageRange, ["page_count"] = pageCount, ["status"] = status, ["created_at"] = createdAt, ["duplex"] = duplex,
            ["image_orientation"] = orientation,
            ["color_mode"] = normColor, ["collate"] = normCollate, ["is_collated"] = normCollate, ["pages_per_sheet"] = normNup,
            ["ppt_options"] = pptObject.DeepClone(), ["ppt_options_json"] = pptOptionsJson,
            ["options"] = new JsonObject
            {
                ["copies"] = int.TryParse(copies, out var cp2) ? cp2 : 1, ["duplex"] = duplex, ["page_range"] = pageRange,
                ["image_orientation"] = orientation, ["color_mode"] = normColor, ["collate"] = normCollate,
                ["is_collated"] = normCollate, ["pages_per_sheet"] = normNup,
                ["ppt_options"] = pptObject.DeepClone(), ["ppt_options_json"] = pptOptionsJson,
            },
            ["delivery_enabled"] = deliveryEnabled != 0, ["delivery_location"] = deliveryLocation, ["urgency"] = urgency,
            ["cover_page"] = coverPage != 0, ["cover_page_price"] = (double)coverPagePrice, ["remark"] = remark,
            ["auto_print"] = autoPrint != 0, ["owner_name"] = ownerName, ["is_admin_print"] = isAdminPrint != 0,
            ["uploader_is_admin"] = uploaderIsAdmin, ["bound_owner_name"] = boundOwnerName, ["source"] = source.Length > 0 ? source : "wechat",
            ["schedule_mode"] = scheduleMode, ["scheduled_at"] = scheduledAt, ["scheduled_ts"] = scheduledTs, ["schedule_frozen"] = scheduleFrozen,
            ["server_ts"] = Now.ToUnixTimeSeconds(), ["retention_hours"] = retentionHours,
        };
        if (fileId.Length > 0)
        {
            var token = _signed.Sign(fileId, openid, taskId);
            var baseUrl = (_options.PublicBaseUrl ?? "").TrimEnd('/');
            item["download_url"] = $"{baseUrl}/api/download/{fileId}?t={Uri.EscapeDataString(token)}";
        }
        if (stationCaps is not null) item["station_capabilities"] = stationCaps.DeepClone();
        return Ok(new JsonObject { ["success"] = true, ["orders"] = new JsonArray(item), ["count"] = 1, ["take_orders"] = true, ["active_client_id"] = cid, ["station_capabilities"] = stationCaps?.DeepClone() });
    }

    private async Task<bool> IsAdminUploaderAsync(SqliteConnection conn, string fileOpenid, string publisherClient, CancellationToken ct)
    {
        // publisher 上传（files.publisher_client 非空）内部文件按管理员内容处理；files.openid='local' 不算管理员。
        if (!string.IsNullOrWhiteSpace(publisherClient)) return true;
        var openid = (fileOpenid ?? "").Trim();
        if (openid.Length == 0) return false;
        if (string.Equals(openid, _options.SuperAdminOpenId, StringComparison.Ordinal)) return true;
        if (_options.AdminOpenIds.Contains(openid, StringComparer.Ordinal)) return true;
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(role,'') FROM users WHERE openid=$o";
        cmd.Parameters.AddWithValue("$o", openid);
        var role = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string ?? "";
        return string.Equals(role.Trim(), "admin", StringComparison.Ordinal);
    }

    private async Task<string> BoundOwnerNameAsync(SqliteConnection conn, string orderOpenid, CancellationToken ct)
    {
        var openid = (orderOpenid ?? "").Trim();
        if (openid.Length == 0) return "";
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT data FROM finance_config WHERE id=1";
            var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            if (string.IsNullOrWhiteSpace(raw)) return "";
            if (JsonNode.Parse(raw) is not JsonObject root || root["config"] is not JsonObject cfg) return "";
            var members = new Dictionary<string, string>(StringComparer.Ordinal);
            if (cfg["members"] is JsonArray marr)
                foreach (var m in marr.OfType<JsonObject>())
                {
                    var id = m["id"]?.ToString()?.Trim() ?? "";
                    if (id.Length == 0) continue;
                    members[id] = (m["name"]?.ToString() ?? "").Trim();
                }
            if (cfg["memberBindings"] is JsonArray barr)
                foreach (var b in barr.OfType<JsonObject>())
                {
                    if (!string.Equals((b["openid"]?.ToString() ?? "").Trim(), openid, StringComparison.Ordinal)) continue;
                    var memberId = (b["memberId"]?.ToString() ?? "").Trim();
                    if (memberId.Length > 0 && members.TryGetValue(memberId, out var name)) return name;
                }
            return "";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return "";
        }
    }

    private decimal ReadCoverPageDefault()
    {
        try
        {
            var path = _options.PricingPath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject cfg)
            {
                var raw = cfg["cover_page_price"]?.ToJsonString().Trim('"') ?? "";
                if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) && value > 0 && value <= 1000) return value;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return 0.10m;
    }

    private (decimal Simplex, decimal Duplex, decimal ColorSimplex, decimal ColorDuplex) ReadPaperPrices()
    {
        decimal sp = 0.2m, dp = 0.3m, csp = 0.4m, cdp = 0.6m;
        try
        {
            var path = _options.PricingPath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject cfg)
            {
                static decimal Read(JsonObject n, string key, decimal fallback)
                    => decimal.TryParse(n[key]?.ToJsonString().Trim('"') ?? "", NumberStyles.Number, CultureInfo.InvariantCulture, out var v) && v > 0 && v <= 1000 ? v : fallback;
                sp = Read(cfg, "simplex_price", 0.2m);
                dp = Read(cfg, "duplex_price", 0.3m);
                csp = Read(cfg, "color_simplex_price", 0.4m);
                cdp = Read(cfg, "color_duplex_price", 0.6m);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return (sp, dp, csp, cdp);
    }

    private static long ParseBeijingTimestamp(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return 0;
        if (DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeSpan.FromHours(8)).ToUnixTimeSeconds();
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return dto.ToUnixTimeSeconds();
        return 0;
    }

    public async Task<ServiceResult> ClaimAsync(JsonObject data, CancellationToken ct = default)
    {
        var cid = (data["client_id"]?.ToString() ?? "").Trim();
        if (cid.Length == 0 || cid.Length > 64) return Fail(400, "client_id 无效");
        var name = (data["device_name"]?.ToString() ?? "").Trim(); if (name.Length > 64) name = name[..64];
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await EnsureDeviceAsync(conn, null, cid, name, null, touch: false, ct).ConfigureAwait(false);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE devices SET claiming=1, claimed_at=$t WHERE client_id=$c";
            cmd.Parameters.AddWithValue("$t", NowText()); cmd.Parameters.AddWithValue("$c", cid);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        var count = (await ClaimingClientsAsync(conn, ct).ConfigureAwait(false)).Count;
        return Ok(new JsonObject { ["success"] = true, ["message"] = "接单已启用", ["active"] = true, ["claiming_count"] = count });
    }

    public async Task<ServiceResult> ReleaseAsync(JsonObject data, CancellationToken ct = default)
    {
        var cid = (data["client_id"]?.ToString() ?? "").Trim();
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        int changed = 0;
        if (cid.Length > 0)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE devices SET claiming=0, claimed_at='' WHERE client_id=$c AND claiming=1";
            cmd.Parameters.AddWithValue("$c", cid);
            changed = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return Ok(new JsonObject { ["success"] = true, ["message"] = changed > 0 ? "接单已关闭" : "当前设备未启用接单" });
    }

    // ==================== 能力：键=队列名，来源优先级 manual > probe > unknown ====================

    public sealed record CapabilityRow(string Queue, string PrinterName, bool? AutoDuplex, string Source, string Driver, string Port, string UpdatedBy, string UpdatedAt);

    private async Task<List<CapabilityRow>> LoadCapabilitiesAsync(SqliteConnection conn, string clientId, CancellationToken ct)
    {
        var list = new List<CapabilityRow>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT queue_name, printer_name, auto_duplex, source, driver, port, updated_by, updated_at FROM device_capabilities WHERE client_id=$c ORDER BY updated_at DESC, queue_name";
        cmd.Parameters.AddWithValue("$c", clientId);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            list.Add(new CapabilityRow(Col(r, 0), Col(r, 1), r.IsDBNull(2) ? null : r.GetInt64(2) != 0, Col(r, 3), Col(r, 4), Col(r, 5), Col(r, 6), Col(r, 7)));
        return list;
    }

    public static CapabilityRow Aggregate(IReadOnlyList<CapabilityRow> rows)
    {
        // manual > probe > unknown：任何 manual 记录优先于 probe；旧 probe 永远不能翻案 manual。
        var pick = rows.FirstOrDefault(r => r.Source == "manual") ?? rows.FirstOrDefault(r => r.Source == "probe");
        return pick ?? new CapabilityRow("", "", null, "unknown", "", "", "", "");
    }

    public static JsonObject CapabilitiesToJson(IReadOnlyList<CapabilityRow> rows)
    {
        var map = new JsonObject();
        foreach (var row in rows)
            map[row.Queue] = new JsonObject
            {
                ["queue"] = row.Queue, ["printer_name"] = row.PrinterName, ["auto_duplex"] = row.AutoDuplex is null ? null : (row.AutoDuplex.Value ? 1 : 0),
                ["source"] = row.Source, ["driver"] = row.Driver, ["port"] = row.Port, ["updated_by"] = row.UpdatedBy, ["updated_at"] = row.UpdatedAt,
            };
        return map;
    }

    public static JsonObject CapabilitySummary(CapabilityRow agg) => new()
    {
        ["auto_duplex"] = agg.AutoDuplex is null ? null : (agg.AutoDuplex.Value ? 1 : 0),
        ["source"] = agg.Source, ["printer_name"] = agg.PrinterName, ["queue"] = agg.Queue,
    };

    private async Task<(bool DeviceExists, List<CapabilityRow> Rows, CapabilityRow Agg)> LoadDeviceCapsAsync(string clientId, CancellationToken ct)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var check = conn.CreateCommand();
        check.CommandText = "SELECT 1 FROM devices WHERE client_id=$c"; check.Parameters.AddWithValue("$c", clientId);
        if (await check.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
            return (false, new List<CapabilityRow>(), new CapabilityRow("", "", null, "unknown", "", "", "", ""));
        var rows = await LoadCapabilitiesAsync(conn, clientId, ct).ConfigureAwait(false);
        return (true, rows, Aggregate(rows));
    }

    private static bool TryStrictDuplex(JsonNode? node, out bool value)
    {
        value = false;
        if (node is null) return false;
        if (node is not JsonValue jv) return false;
        if (jv.TryGetValue<bool>(out var b)) { value = b; return true; }
        if (jv.TryGetValue<int>(out var i)) { if (i is 0 or 1) { value = i == 1; return true; } return false; }
        if (jv.TryGetValue<long>(out var l)) { if (l is 0 or 1) { value = l == 1; return true; } return false; }
        if (jv.TryGetValue<double>(out var d)) { if (d is 0d or 1d) { value = d == 1d; return true; } return false; }
        if (jv.TryGetValue<string>(out var s))
        {
            var raw = s.Trim().ToLowerInvariant();
            if (raw is "1" or "true" or "yes" or "on") { value = true; return true; }
            if (raw is "0" or "false" or "no" or "off") { value = false; return true; }
        }
        return false;
    }

    private static bool? ReadDuplex(JsonNode? node) => TryStrictDuplex(node, out var value) ? value : null;

    private async Task<bool> WriteManualAsync(SqliteConnection conn, SqliteTransaction tx, string cid, string queue, string printerName, bool value, string by, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO device_capabilities(client_id, queue_name, auto_duplex, source, printer_name, updated_by, updated_at)
            VALUES($c,$q,$v,'manual',$pn,$by,$t)
            ON CONFLICT(client_id, queue_name) DO UPDATE SET
                auto_duplex=excluded.auto_duplex, source='manual',
                printer_name=CASE WHEN excluded.printer_name<>'' THEN excluded.printer_name ELSE device_capabilities.printer_name END,
                updated_by=excluded.updated_by, updated_at=excluded.updated_at
            """;
        cmd.Parameters.AddWithValue("$c", cid); cmd.Parameters.AddWithValue("$q", queue); cmd.Parameters.AddWithValue("$v", value ? 1 : 0);
        cmd.Parameters.AddWithValue("$pn", printerName); cmd.Parameters.AddWithValue("$by", by); cmd.Parameters.AddWithValue("$t", NowText());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    private static async Task<bool> WriteProbeAsync(SqliteConnection conn, SqliteTransaction tx, string cid, string queue, string printerName, string driver, string port, bool? autoDuplex, string now, CancellationToken ct)
    {
        // probe 永不覆盖 manual（硬规矩 20）
        await using (var exists = conn.CreateCommand())
        {
            exists.Transaction = tx;
            exists.CommandText = "SELECT source FROM device_capabilities WHERE client_id=$c AND queue_name=$q";
            exists.Parameters.AddWithValue("$c", cid); exists.Parameters.AddWithValue("$q", queue);
            // manual 已是权威：probe 上报被接受为无害 no-op（不覆盖、不翻案、不回错误）
            if (await exists.ExecuteScalarAsync(ct).ConfigureAwait(false) is string existing && existing == "manual") return true;
        }
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO device_capabilities(client_id, queue_name, auto_duplex, source, printer_name, driver, port, updated_by, updated_at)
            VALUES($c,$q,$v,'probe',$pn,$dr,$pt,'probe',$t)
            ON CONFLICT(client_id, queue_name) DO UPDATE SET
                auto_duplex=COALESCE($v, device_capabilities.auto_duplex), source='probe',
                printer_name=CASE WHEN excluded.printer_name<>'' THEN excluded.printer_name ELSE device_capabilities.printer_name END,
                driver=CASE WHEN excluded.driver<>'' THEN excluded.driver ELSE device_capabilities.driver END,
                port=CASE WHEN excluded.port<>'' THEN excluded.port ELSE device_capabilities.port END,
                updated_by='probe', updated_at=excluded.updated_at
            """;
        cmd.Parameters.AddWithValue("$c", cid); cmd.Parameters.AddWithValue("$q", queue);
        cmd.Parameters.AddWithValue("$v", autoDuplex is null ? DBNull.Value : autoDuplex.Value ? 1 : 0);
        cmd.Parameters.AddWithValue("$pn", printerName); cmd.Parameters.AddWithValue("$dr", driver); cmd.Parameters.AddWithValue("$pt", port); cmd.Parameters.AddWithValue("$t", now);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<ServiceResult> SetCapabilityAsync(JsonObject data, CancellationToken ct = default)
    {
        var cid = (data["client_id"]?.ToString() ?? "").Trim(); if (cid.Length > 64) cid = cid[..64];
        if (cid.Length == 0) return Fail(400, "client_id 不能为空");
        var source = (data["source"]?.ToString() ?? "manual").Trim().ToLowerInvariant();
        if (source is not ("manual" or "probe")) return Fail(400, "source 只能是 manual 或 probe");
        int written = 0;
        await using (var checkConn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false))
        await using (var check = checkConn.CreateCommand())
        {
            check.CommandText = "SELECT 1 FROM devices WHERE client_id=$c"; check.Parameters.AddWithValue("$c", cid);
            if (await check.ExecuteScalarAsync(ct).ConfigureAwait(false) is null) return Fail(404, "设备未登记（该设备需先连接过云服务器）");
        }
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        var now = NowText();
        if (data["capabilities"] is JsonArray batch)
        {
            if (batch.Count > 32) { await tx.RollbackAsync(ct).ConfigureAwait(false); return Fail(400, "capabilities 一次最多 32 条"); }
            foreach (var node in batch)
            {
                if (node is not JsonObject item) continue;
                var itemSource = (item["source"]?.ToString() ?? "probe").Trim().ToLowerInvariant();
                var queue = QueueKey(item["printer_name"]?.ToString() is { Length: > 0 } pn && pn.Trim().Length > 0 ? pn : item["queue"]?.ToString());
                if (itemSource == "manual")
                {
                    if (!TryStrictDuplex(item["auto_duplex"], out var value))
                    {
                        await tx.RollbackAsync(ct).ConfigureAwait(false);
                        return Fail(400, "manual 必须提供合法 auto_duplex（true/false）");
                    }
                    if (await WriteManualAsync(conn, tx, cid, queue, (item["printer_name"]?.ToString() ?? "").Trim(), value, (item["by"]?.ToString() ?? "").Trim(), ct).ConfigureAwait(false)) written++;
                }
                else
                {
                    var probeQueue = QueueKey(item["printer_name"]?.ToString() is { Length: > 0 } pn2 && pn2.Trim().Length > 0 ? pn2 : item["queue"]?.ToString());
                    var hasAny = item.ContainsKey("auto_duplex") || probeQueue.Length > 0 || (item["driver"]?.ToString() ?? "").Length > 0 || (item["port"]?.ToString() ?? "").Length > 0;
                    if (!hasAny) continue;
                    if (await WriteProbeAsync(conn, tx, cid, probeQueue, (item["printer_name"]?.ToString() ?? "").Trim(), (item["driver"]?.ToString() ?? "").Trim(), (item["port"]?.ToString() ?? "").Trim(), item.ContainsKey("auto_duplex") ? ReadDuplex(item["auto_duplex"]) : null, now, ct).ConfigureAwait(false)) written++;
                }
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
            if (written == 0) return Fail(400, "没有任何可写入的能力字段");
        }
        else if (source == "probe")
        {
            var queue = QueueKey((data["printer_name"]?.ToString() ?? "").Trim().Length > 0 ? data["printer_name"]!.ToString() : data["queue"]?.ToString());
            var hasAny = data.ContainsKey("auto_duplex") || queue.Length > 0 || (data["driver"]?.ToString() ?? "").Length > 0 || (data["port"]?.ToString() ?? "").Length > 0;
            if (!hasAny) { await tx.RollbackAsync(ct).ConfigureAwait(false); return Fail(400, "没有任何可写入的探测字段"); }
            var ok = await WriteProbeAsync(conn, tx, cid, queue, (data["printer_name"]?.ToString() ?? "").Trim(), (data["driver"]?.ToString() ?? "").Trim(), (data["port"]?.ToString() ?? "").Trim(), data.ContainsKey("auto_duplex") ? ReadDuplex(data["auto_duplex"]) : null, now, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            if (!ok) return Fail(404, "设备不存在或写入失败");
        }
        else
        {
            var queue = QueueKey(data["printer_name"]?.ToString() is { Length: > 0 } p2 ? p2 : data["queue"]?.ToString());
            // 硬规矩 20：manual 是权威盖章，缺字段/非法值必须 400，绝不把 null ?? false 静默写成「不支持自动双面」。
            if (!TryStrictDuplex(data["auto_duplex"], out var manualValue))
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                return Fail(400, "manual 必须提供合法 auto_duplex（true/false）");
            }
            await WriteManualAsync(conn, tx, cid, queue, (data["printer_name"]?.ToString() ?? "").Trim(), manualValue, (data["by"]?.ToString() ?? "").Trim(), ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        var (exists, rows, agg) = await LoadDeviceCapsAsync(cid, ct).ConfigureAwait(false);
        if (!exists) return Fail(404, "设备未登记（该设备需先连接过云服务器）");
        var body = new JsonObject { ["success"] = true, ["capability"] = CapabilitySummary(agg), ["capabilities"] = CapabilitiesToJson(rows) };
        if (data["capabilities"] is JsonArray) body["written"] = written;
        return Ok(body);
    }

    public async Task<ServiceResult> ListDevicesAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var online = new HashSet<string>(await OnlineClientsAsync(conn, ct).ConfigureAwait(false), StringComparer.Ordinal);
        var claiming = new HashSet<string>(await ClaimingClientsAsync(conn, ct).ConfigureAwait(false), StringComparer.Ordinal);
        var rows = new List<(string Cid, string Name, bool Online, string Owner, string First, string Last, bool Claiming, int Sched, bool StackPending, bool? StackDesired, bool StackMode)>();
        int hiddenTest = 0;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT client_id, device_name, first_seen, last_seen, owner_name, sched_proto, stack_mode, stack_pending, stack_desired FROM devices WHERE deleted_at='' ORDER BY client_id";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var cid = Col(r, 0);
                if (IsTestDeviceId(cid)) { hiddenTest++; continue; }
                var onlineFlag = online.Contains(cid);
                rows.Add((cid, Col(r, 1).Length > 0 ? Col(r, 1) : cid, onlineFlag, Col(r, 4), Col(r, 2), Col(r, 3), claiming.Contains(cid), (int)Long(r, 5), Long(r, 7) != 0, r.IsDBNull(8) ? null : Long(r, 8) != 0, Long(r, 6) != 0));
            }
        }
        var devices = new JsonArray();
        foreach (var row in rows.OrderByDescending(x => x.Online).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            var caps = await LoadCapabilitiesAsync(conn, row.Cid, ct).ConfigureAwait(false);
            var agg = Aggregate(caps);
            devices.Add(new JsonObject
            {
                ["client_id"] = row.Cid, ["device_name"] = row.Name, ["online"] = row.Online, ["owner_name"] = row.Owner,
                ["first_seen"] = row.First, ["last_seen"] = row.Last, ["is_active"] = row.Claiming, ["sched_proto"] = row.Sched,
                ["stack_pending"] = row.StackPending, ["stack_desired"] = row.StackDesired is null ? null : (row.StackDesired.Value ? 1 : 0),
                ["stack_mode"] = row.StackMode ? 1 : 0, ["capabilities"] = CapabilitiesToJson(caps),
                ["auto_duplex"] = agg.AutoDuplex is null ? null : (agg.AutoDuplex.Value ? 1 : 0), ["capability_source"] = agg.Source, ["printer_name"] = agg.PrinterName,
            });
        }
        return Ok(new JsonObject { ["success"] = true, ["devices"] = devices, ["claiming_count"] = claiming.Count, ["hidden_test_devices"] = hiddenTest });
    }

    private static bool? BoolOrNull(JsonNode? node)
    {
        if (node is null) return null;
        var text = (node.ToJsonString() ?? "").Trim().Trim('"').ToLowerInvariant();
        return text switch { "true" or "1" or "yes" or "on" => true, "false" or "0" or "no" or "off" => false, _ => null };
    }

    public async Task<ServiceResult> StackModeAsync(AuthenticatedUser user, JsonObject data, CancellationToken ct = default)
    {
        if (!user.IsAdmin) return Ok(new JsonObject { ["success"] = false, ["message"] = "仅管理员可以切换攒批模式" });
        var cid = (data["client_id"]?.ToString() ?? "").Trim(); if (cid.Length > 64) cid = cid[..64];
        var enable = BoolOrNull(data["enable"]);
        if (cid.Length == 0 || enable is null) return Ok(new JsonObject { ["success"] = false, ["message"] = "参数不完整（需要 client_id 与 enable）" });
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var online = new HashSet<string>(await OnlineClientsAsync(conn, ct).ConfigureAwait(false), StringComparer.Ordinal);
        bool? current = null; var exists = false;
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT stack_mode FROM devices WHERE client_id=$c AND deleted_at=''"; q.Parameters.AddWithValue("$c", cid);
            var raw = await q.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (raw is not null) { exists = true; current = Convert.ToInt64(raw, CultureInfo.InvariantCulture) != 0; }
        }
        var stackMode = current ?? false;
        if (!exists || !online.Contains(cid))
        {
            if (current == enable)
            {
                if (exists)
                {
                    await using var upd = conn.CreateCommand();
                    upd.CommandText = "UPDATE devices SET stack_pending=0, stack_desired=NULL WHERE client_id=$c"; upd.Parameters.AddWithValue("$c", cid);
                    await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                return Ok(new JsonObject { ["success"] = true, ["pending"] = false, ["message"] = "设备当前已是该状态，无需应用", ["stack_mode"] = stackMode, ["stack_busy"] = false });
            }
            var now = NowText();
            await using (var upd2 = conn.CreateCommand())
            {
                // 从未连接过的设备：last_seen 留空（离线），只记离线期望，绝不让它看起来在线。
                upd2.CommandText = exists
                    ? "UPDATE devices SET stack_pending=1, stack_desired=$d WHERE client_id=$c"
                    : "INSERT INTO devices(client_id, first_seen, last_seen, stack_pending, stack_desired) VALUES($c,$now,'',1,$d) ON CONFLICT(client_id) DO UPDATE SET stack_pending=1, stack_desired=excluded.stack_desired";
                upd2.Parameters.AddWithValue("$d", enable.Value ? 1 : 0); upd2.Parameters.AddWithValue("$c", cid); upd2.Parameters.AddWithValue("$now", now);
                await upd2.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            return Ok(new JsonObject { ["success"] = true, ["pending"] = true, ["message"] = "设备离线，已记录：上线后自动应用", ["stack_mode"] = stackMode, ["stack_busy"] = false });
        }
        await using (var upd = conn.CreateCommand())
        {
            upd.CommandText = "UPDATE devices SET stack_mode=$m, stack_pending=0, stack_desired=NULL WHERE client_id=$c";
            upd.Parameters.AddWithValue("$m", enable.Value ? 1 : 0); upd.Parameters.AddWithValue("$c", cid);
            await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return Ok(new JsonObject { ["success"] = true, ["pending"] = false, ["message"] = enable.Value ? "攒批模式已开启" : "攒批模式已关闭", ["stack_mode"] = enable.Value, ["stack_busy"] = false });
    }

    private async Task<List<string>> EffectivePinOrderAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var q = conn.CreateCommand();
        q.CommandText = "SELECT value FROM app_flags WHERE key=$k"; q.Parameters.AddWithValue("$k", PinOrderFlag);
        var raw = await q.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        try
        {
            if (JsonNode.Parse(raw) is JsonArray arr)
                foreach (var node in arr) if (node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0) list.Add(s);
        }
        catch (JsonException) { }
        return list;
    }

    public async Task<ServiceResult> ClaimingDevicesAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var online = new HashSet<string>(await OnlineClientsAsync(conn, ct).ConfigureAwait(false), StringComparer.Ordinal);
        var pin = await EffectivePinOrderAsync(conn, ct).ConfigureAwait(false);
        var entries = new List<(string Cid, string Name, string Owner, bool Online, int Sched, bool StackMode, bool StackPending, bool? StackDesired, int? PinIndex)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT client_id, device_name, owner_name, sched_proto, stack_mode, stack_pending, stack_desired FROM devices WHERE deleted_at='' AND claiming=1 ORDER BY client_id";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var cid = Col(r, 0);
                var idx = pin.IndexOf(cid);
                entries.Add((cid, Col(r, 1).Length > 0 ? Col(r, 1) : cid, Col(r, 2), online.Contains(cid), (int)Long(r, 3), Long(r, 4) != 0, Long(r, 5) != 0, r.IsDBNull(6) ? null : Long(r, 6) != 0, idx >= 0 ? idx : null));
            }
        }
        var devices = new JsonArray();
        foreach (var e in entries.OrderBy(x => x.PinIndex is null).ThenBy(x => x.PinIndex ?? 0).ThenByDescending(x => x.Online).ThenBy(x => x.Cid, StringComparer.OrdinalIgnoreCase))
        {
            var caps = await LoadCapabilitiesAsync(conn, e.Cid, ct).ConfigureAwait(false);
            var agg = Aggregate(caps);
            var maskedOwner = MaskPersonName(e.Owner);
            var label = e.Name + (maskedOwner.Length > 0 ? "（" + maskedOwner + "）" : "");
            devices.Add(new JsonObject
            {
                ["client_id"] = e.Cid, ["device_name"] = e.Name, ["owner_name"] = maskedOwner, ["online"] = e.Online, ["label"] = label,
                ["sched_proto"] = e.Sched, ["capabilities"] = CapabilitiesToJson(caps),
                ["auto_duplex"] = agg.AutoDuplex is null ? null : (agg.AutoDuplex.Value ? 1 : 0), ["capability_source"] = agg.Source, ["printer_name"] = agg.PrinterName,
                ["stack_mode"] = e.StackMode, ["stack_busy"] = false, ["stack_can_toggle"] = e.Online,
                ["stack_reason"] = e.Online ? "" : "设备离线", ["stack_pending"] = e.StackPending,
                ["stack_desired"] = e.StackDesired is null ? null : (e.StackDesired.Value ? 1 : 0), ["pin"] = e.PinIndex is not null, ["pin_index"] = e.PinIndex is null ? null : e.PinIndex.Value,
            });
        }
        return Ok(new JsonObject { ["success"] = true, ["devices"] = devices, ["pin_order"] = new JsonArray(pin.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()) });
    }

    public async Task<ServiceResult> SetPinOrderAsync(JsonObject data, CancellationToken ct = default)
    {
        if (data["order"] is not JsonArray raw) return Fail(400, "order 必须是数组");
        var input = new List<string>();
        foreach (var node in raw)
        {
            if (node is not JsonValue v || !v.TryGetValue<string>(out var s)) return Fail(400, "order 里每一项都必须是字符串");
            input.Add(s.Trim());
        }
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var valid = new HashSet<string>(StringComparer.Ordinal);
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT client_id FROM devices WHERE deleted_at=''";
            await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) valid.Add(r.GetString(0));
        }
        var order = new List<string>();
        foreach (var cid in input) if (cid.Length > 0 && cid.Length <= 64 && valid.Contains(cid) && !order.Contains(cid)) order.Add(cid);
        if (order.Count > 64) order = order.Take(64).ToList();
        await using (var save = conn.CreateCommand())
        {
            save.CommandText = "INSERT INTO app_flags(key, value, updated_at) VALUES($k,$v,$t) ON CONFLICT(key) DO UPDATE SET value=excluded.value, updated_at=excluded.updated_at";
            save.Parameters.AddWithValue("$k", PinOrderFlag);
            save.Parameters.AddWithValue("$v", new JsonArray(order.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()).ToJsonString());
            save.Parameters.AddWithValue("$t", NowText());
            await save.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return Ok(new JsonObject { ["success"] = true, ["pin_order"] = new JsonArray(order.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) });
    }

    public async Task<ServiceResult> BindOwnerAsync(JsonObject data, CancellationToken ct = default)
    {
        var cid = (data["client_id"]?.ToString() ?? "").Trim();
        if (cid.Length == 0 || cid.Length > 64) return Fail(400, "client_id 无效");
        var owner = (data["owner_name"]?.ToString() ?? "").Trim(); if (owner.Length > 30) owner = owner[..30];
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var now = NowText();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO devices(client_id, first_seen, last_seen, owner_name) VALUES($c,$t,$t,$o) ON CONFLICT(client_id) DO UPDATE SET owner_name=excluded.owner_name";
            cmd.Parameters.AddWithValue("$c", cid); cmd.Parameters.AddWithValue("$t", now); cmd.Parameters.AddWithValue("$o", owner);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return Ok(new JsonObject { ["success"] = true, ["message"] = "所有者已保存" });
    }

    public async Task<ServiceResult> DeleteDeviceAsync(JsonObject data, CancellationToken ct = default)
    {
        var cid = (data["client_id"]?.ToString() ?? "").Trim();
        if (cid.Length == 0 || cid.Length > 64) return Fail(400, "client_id 无效");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        int existed;
        await using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM devices WHERE client_id=$c"; del.Parameters.AddWithValue("$c", cid);
            existed = await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        foreach (var sql in new[] { "DELETE FROM device_capabilities WHERE client_id=$c", "DELETE FROM order_claims WHERE client_id=$c" })
        {
            await using var del = conn.CreateCommand(); del.Transaction = tx; del.CommandText = sql; del.Parameters.AddWithValue("$c", cid);
            await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        if (existed == 0) return Fail(404, "设备不存在");
        return Ok(new JsonObject { ["success"] = true, ["message"] = "设备已删除" });
    }

    public async Task<ServiceResult> CleanupDevicesAsync(JsonObject data, CancellationToken ct = default)
    {
        var dryRun = !data.ContainsKey("dry_run") || (BoolOrNull(data["dry_run"]) ?? false);
        var includeUnbound = BoolOrNull(data["include_offline_unbound"]) ?? false;
        var minDays = 7;
        if (data["min_offline_days"] is not null && int.TryParse(data["min_offline_days"]!.ToJsonString().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var md)) minDays = Math.Max(0, md);
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var online = new HashSet<string>(await OnlineClientsAsync(conn, ct).ConfigureAwait(false), StringComparer.Ordinal);
        var cutoff = Now.AddDays(-minDays).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var targets = new List<string>(); var skipped = new List<string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT client_id, COALESCE(owner_name,''), COALESCE(last_seen,''), COALESCE(claiming,0) FROM devices WHERE deleted_at='' ORDER BY client_id";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var cid = Col(r, 0); var owner = Col(r, 1).Trim(); var lastSeen = Col(r, 2); var claiming = Long(r, 3) != 0;
                if (IsTestDeviceId(cid))
                {
                    if (online.Contains(cid)) skipped.Add(cid); else targets.Add(cid);
                }
                else if (includeUnbound && !online.Contains(cid) && !claiming && owner.Length == 0 && string.CompareOrdinal(lastSeen, cutoff) < 0)
                {
                    targets.Add(cid);
                }
            }
        }
        if (dryRun)
            return Ok(new JsonObject { ["success"] = true, ["dry_run"] = true, ["count"] = targets.Count, ["client_ids"] = new JsonArray(targets.Take(200).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()), ["skipped_online"] = new JsonArray(skipped.Take(50).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()), ["message"] = $"将清理 {targets.Count} 台（在线跳过 {skipped.Count} 台）" });
        await using (var tx = conn.BeginTransaction(deferred: false))
        {
            foreach (var cid in targets)
                foreach (var sql in new[] { "DELETE FROM devices WHERE client_id=$c", "DELETE FROM device_capabilities WHERE client_id=$c", "DELETE FROM order_claims WHERE client_id=$c" })
                {
                    await using var del = conn.CreateCommand(); del.Transaction = tx; del.CommandText = sql; del.Parameters.AddWithValue("$c", cid);
                    await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return Ok(new JsonObject { ["success"] = true, ["dry_run"] = false, ["removed"] = targets.Count, ["client_ids"] = new JsonArray(targets.Take(200).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()), ["skipped_online"] = new JsonArray(skipped.Take(50).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()), ["message"] = $"已清理 {targets.Count} 台测试/无主设备" });
    }

    private static string NormalizeTime(string? raw, bool isUntil)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return "";
        foreach (var fmt in new[] { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd" })
        {
            if (!DateTime.TryParseExact(text, fmt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) continue;
            if (fmt == "yyyy-MM-dd")
                dt = dt.AddHours(isUntil ? 23 : 0).AddMinutes(isUntil ? 59 : 0).AddSeconds(isUntil ? 59 : 0);
            return dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        throw new FormatException(text);
    }

    public async Task<ServiceResult> PrinterOrdersViewAsync(string? sinceRaw, string? untilRaw, string? limitRaw, string? offsetRaw, string? order, string? source, string? owner, string? file, string? status, CancellationToken ct = default)
    {
        string since, until;
        try { since = NormalizeTime(sinceRaw, false); until = NormalizeTime(untilRaw, true); }
        catch (FormatException ex) { return Fail(400, $"时间格式不对：{ex.Message}（用 YYYY-MM-DD 或 YYYY-MM-DD HH:MM:SS）"); }
        var limit = 200;
        if (!string.IsNullOrWhiteSpace(limitRaw) && !int.TryParse(limitRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit)) return Fail(400, "limit 必须是整数");
        limit = Math.Clamp(limit, 1, 1000);
        var offset = 0;
        if (!string.IsNullOrWhiteSpace(offsetRaw) && !int.TryParse(offsetRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out offset)) return Fail(400, "offset 必须是整数");
        offset = Math.Max(0, offset);
        var where = new List<string>(); var args = new List<(string, object)>();
        var orderArg = (order ?? "").Trim();
        if (orderArg.Length > 0)
        {
            if (orderArg.All(char.IsAsciiDigit) && long.TryParse(orderArg, NumberStyles.None, CultureInfo.InvariantCulture, out var oid)) { where.Add("id=$orderId"); args.Add(("$orderId", oid)); }
            else { where.Add("order_number=$orderNum"); args.Add(("$orderNum", orderArg)); }
        }
        var src = (source ?? "").Trim().ToLowerInvariant();
        if (src is "wechat" or "app" or "local") { where.Add("source=$src"); args.Add(("$src", src)); }
        else if (src == "cloud") where.Add("source='wechat'");
        var ownerKw = (owner ?? "").Trim();
        if (ownerKw.Length > 0) { where.Add("owner_name LIKE $owner"); args.Add(("$owner", "%" + ownerKw + "%")); }
        if (since.Length > 0) { where.Add("created_at>=$since"); args.Add(("$since", since)); }
        if (until.Length > 0) { where.Add("created_at<=$until"); args.Add(("$until", until)); }
        var fileKw = (file ?? "").Trim();
        if (fileKw.Length > 0) { where.Add("id IN (SELECT order_id FROM order_files WHERE file_name LIKE $file)"); args.Add(("$file", "%" + fileKw + "%")); }
        var statusFilter = (status ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        var (simplexPrice, duplexPrice, colorSimplexPrice, colorDuplexPrice) = ReadPaperPrices();
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var rows = new List<(long Id, string OrderNumber, string OpenId, string OwnerName, string Source, string CreatedAt, long Copies, long PageCount, string Duplex, double TotalPrice, string Status, long IsAdmin, string ManualStatusBy, string ManualStatusAt, string TargetClient, string ScheduleMode, string ScheduledAt, string Remark)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, COALESCE(order_number,''), COALESCE(openid,''), COALESCE(owner_name,''), COALESCE(source,''), COALESCE(created_at,''), COALESCE(copies,1), COALESCE(page_count,1), COALESCE(duplex,'on'), COALESCE(total_price,0), COALESCE(status,''), COALESCE(is_admin_print,0), COALESCE(manual_status_by,''), COALESCE(manual_status_at,''), COALESCE(target_client,''), COALESCE(schedule_mode,'now'), COALESCE(scheduled_at,''), COALESCE(remark,'') FROM orders" +
                (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") + " ORDER BY created_at DESC, id DESC";
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var rowStatus = Col(r, 10);
                if (statusFilter.Count > 0 && !statusFilter.Contains(rowStatus)) continue;
                rows.Add((r.GetInt64(0), Col(r, 1), Col(r, 2), Col(r, 3), Col(r, 4), Col(r, 5), r.GetInt64(6), r.GetInt64(7), Col(r, 8), r.GetDouble(9), rowStatus, r.GetInt64(11), Col(r, 12), Col(r, 13), Col(r, 14), Col(r, 15), Col(r, 16), Col(r, 17)));
            }
        }
        var nicknames = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var uq = conn.CreateCommand())
        {
            uq.CommandText = "SELECT openid, COALESCE(nickname,'') FROM users";
            await using var r = await uq.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) nicknames[Col(r, 0)] = Col(r, 1);
        }
        var all = new JsonArray(); var byStatus = new JsonObject(); var bySource = new JsonObject(); double amount = 0;
        foreach (var row in rows)
        {
            amount += row.TotalPrice;
            byStatus[row.Status] = (int)(byStatus[row.Status] ?? 0) + 1;
            bySource[row.Source] = (int)(bySource[row.Source] ?? 0) + 1;
            var files = new JsonArray();
            long totalPageCount = 0, totalSheetCount = 0;
            bool hasColor = false, pricePending = false;
            await using var fq = conn.CreateCommand();
            fq.CommandText = """
                SELECT id, order_id, COALESCE(file_id,''), COALESCE(file_name,''), COALESCE(page_count,1), COALESCE(copies,1), COALESCE(duplex,'on'),
                       COALESCE(page_range,''), COALESCE(simplex_pages,''), COALESCE(reject_reason,''), COALESCE(status,''),
                       COALESCE(total_price,0), COALESCE(is_free,0), COALESCE(color_mode,'grayscale'), COALESCE("collate",1),
                       COALESCE(pages_per_sheet,1), COALESCE(ppt_options,'{}'), COALESCE(page_count_verified,1),
                       COALESCE(blank_tail_exclude,0), COALESCE(md_engine,''), COALESCE(image_orientation,'auto')
                FROM order_files WHERE order_id=$o ORDER BY sort_index ASC, id ASC
                """;
            fq.Parameters.AddWithValue("$o", row.Id);
            await using var fr = await fq.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await fr.ReadAsync(ct).ConfigureAwait(false))
            {
                var fileName = Col(fr, 3);
                var pc = (int)fr.GetInt64(4);
                var copies = (int)fr.GetInt64(5);
                var dx = Col(fr, 6);
                var pageRange = Col(fr, 7);
                var simplex = Col(fr, 8);
                var colorMode = OrderMath.NormalizeColorMode(Col(fr, 13));
                var collate = OrderMath.NormalizeCollate(fr.GetInt64(14));
                var nup = OrderMath.NormalizePagesPerSheet(fr.GetInt64(15));
                var pptJson = fr.IsDBNull(16) ? "{}" : fr.GetString(16);
                var verified = fr.GetInt64(17) != 0;
                var isFree = fr.GetInt64(12) != 0;
                var snap = OrderMath.Compute(pc, copies, dx, pageRange, simplex, simplexPrice, duplexPrice,
                    colorMode, colorSimplexPrice, colorDuplexPrice, nup);
                var pending = OrderMath.IsPricePending(fileName, pc, verified ? 1 : 0, isFree);
                totalPageCount += snap.TotalPackedPages;
                totalSheetCount += snap.TotalSheets;
                if (colorMode == "color") hasColor = true;
                if (pending) pricePending = true;
                files.Add(new JsonObject
                {
                    ["id"] = fr.GetInt64(0), ["order_id"] = fr.GetInt64(1), ["file_id"] = Col(fr, 2), ["file_name"] = fileName,
                    ["page_count"] = pc, ["raw_page_count"] = pc, ["copies"] = copies, ["duplex"] = dx, ["duplex_label"] = dx == "on" ? "双面" : "单面",
                    ["page_range"] = pageRange, ["simplex_pages"] = simplex, ["reject_reason"] = Col(fr, 9), ["status"] = Col(fr, 10),
                    ["total_price"] = Math.Round(fr.IsDBNull(11) ? 0 : fr.GetDouble(11), 2),
                    ["is_free"] = isFree, ["color_mode"] = colorMode, ["collate"] = collate, ["is_collated"] = collate,
                    ["pages_per_sheet"] = nup, ["ppt_options"] = OrderMath.ParsePptOptions(pptJson),
                    ["ppt_options_json"] = pptJson, ["has_color"] = colorMode == "color", ["price_pending"] = pending,
                    ["effective_pages"] = snap.EffectivePagesPerCopy, ["sheets"] = snap.SheetsPerCopy,
                    ["total_pages"] = snap.TotalPackedPages, ["total_sheets"] = snap.TotalSheets,
                    ["calc_dup_sheets"] = snap.CalcDupSheets, ["calc_single_sheets"] = snap.CalcSingleSheets,
                    ["page_count_verified"] = verified, ["blank_tail_exclude"] = fr.GetInt64(18) != 0,
                    ["md_engine"] = Col(fr, 19), ["image_orientation"] = Col(fr, 20),
                });
            }
            all.Add(new JsonObject
            {
                ["id"] = row.Id, ["order_number"] = row.OrderNumber, ["openid"] = row.OpenId, ["owner_name"] = row.OwnerName, ["source"] = row.Source,
                ["created_at"] = row.CreatedAt, ["copies"] = row.Copies, ["page_count"] = row.PageCount, ["duplex"] = row.Duplex, ["total_price"] = row.TotalPrice,
                ["status"] = row.Status, ["is_admin_print"] = row.IsAdmin != 0, ["manual_status_by"] = row.ManualStatusBy, ["manual_status_at"] = row.ManualStatusAt,
                ["target_client"] = row.TargetClient, ["schedule_mode"] = row.ScheduleMode, ["scheduled_at"] = row.ScheduledAt, ["remark"] = row.Remark,
                ["nickname"] = nicknames.GetValueOrDefault(row.OpenId, ""), ["files"] = files,
                ["file_count"] = files.Count, ["total_page_count"] = totalPageCount, ["total_sheet_count"] = totalSheetCount,
                ["total_pages"] = totalPageCount, ["total_sheets"] = totalSheetCount,
                ["has_color"] = hasColor, ["price_pending"] = pricePending,
            });
        }
        var paged = new JsonArray();
        for (var i = offset; i < all.Count && i < offset + limit; i++) paged.Add(all[i]!.DeepClone());
        return Ok(new JsonObject
        {
            ["success"] = true, ["total"] = all.Count, ["limit"] = limit, ["offset"] = offset, ["since"] = since, ["until"] = until, ["orders"] = paged,
            ["summary"] = new JsonObject { ["orders"] = all.Count, ["amount"] = Math.Round(amount, 2), ["by_status"] = byStatus, ["by_source"] = bySource, ["first_at"] = rows.Count > 0 ? rows[^1].CreatedAt : "", ["last_at"] = rows.Count > 0 ? rows[0].CreatedAt : "" },
        });
    }

    public async Task<ServiceResult> CurrentInternalCodeAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        string code = "", mode = "periodic", expiresAt = "";
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT code, COALESCE(mode,'periodic'), COALESCE(expires_at,'') FROM download_codes WHERE family='internal' AND status='active' ORDER BY id DESC LIMIT 1";
            await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false)) { code = Col(r, 0); mode = Col(r, 1); expiresAt = Col(r, 2); }
        }
        if (code.Length == 0 || (expiresAt.Length > 0 && string.CompareOrdinal(expiresAt, NowText()) <= 0))
        {
            code = GenerateCode();
            expiresAt = Now.AddDays(30).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            await using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT INTO download_codes(code, family, note, permanent, created_at, expires_at, status, mode) VALUES($c,'internal','内部码',1,$t,$e,'active','periodic')";
            ins.Parameters.AddWithValue("$c", code); ins.Parameters.AddWithValue("$t", NowText()); ins.Parameters.AddWithValue("$e", expiresAt);
            await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        var formatted = code.Length == 8 ? code[..4] + "-" + code[4..] : code;
        return Ok(new JsonObject { ["success"] = true, ["code"] = formatted, ["cdkey"] = code, ["mode"] = mode, ["expires_at"] = expiresAt, ["cos_ready"] = _options.DownloadCosReady, ["github_url"] = _options.DownloadGithubUrl });
    }

    public static string GenerateCode()
    {
        var chars = new char[8];
        for (var i = 0; i < chars.Length; i++) chars[i] = DlAlphabet[RandomNumberGenerator.GetInt32(DlAlphabet.Length)];
        return new string(chars);
    }
}
