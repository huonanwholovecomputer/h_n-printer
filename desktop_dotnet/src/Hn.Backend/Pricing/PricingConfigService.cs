using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Hn.Backend.Users;
using Hn.Contracts.Json;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Pricing;

/// <summary>
/// pricing.json 权威配置：公开 GET；管理员 POST 严格校验边界后原子落盘（临时文件+fsync+同目录原子替换）。
/// 负价/越界/非数字直接 400 不写盘（比 Python clamp 更严格，满足 P4-B 出口判据）；保留未知顶层字段与空表语义。
/// </summary>
public sealed class PricingConfigService
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<PricingConfigService> _logger;

    public PricingConfigService(BackendOptions options, ILogger<PricingConfigService> logger)
    {
        _path = options.PricingPath;
        _logger = logger;
    }

    public string PricingPath => _path;

    public static JsonObject CreateDefault() => new()
    {
        ["simplex_price"] = 0.2,
        ["duplex_price"] = 0.3,
        ["color_simplex_price"] = 0.4,
        ["color_duplex_price"] = 0.6,
        ["cover_page_price"] = 0.1,
        ["delivery_locations"] = new JsonArray(),
        ["delivery_percentages"] = new JsonObject(),
        ["urgency_levels"] = new JsonArray("低", "中", "高"),
        ["urgency_prices"] = new JsonObject { ["低"] = 0.0, ["中"] = 0.0, ["高"] = 0.0 },
        ["pickup_address"] = "",
    };

    public async Task EnsureDefaultsAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path)) await WriteAtomicAsync(_path, CreateDefault(), cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<ServiceResult> GetAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
                return ServiceResult.Fail(500, "定价配置不可用");
            var node = JsonNode.Parse(await File.ReadAllTextAsync(_path, Encoding.UTF8, cancellationToken).ConfigureAwait(false));
            if (node is not JsonObject obj) return ServiceResult.Fail(500, "定价配置不可用");
            var pricing = (JsonObject)obj.DeepClone();
            // 旧 pricing.json 缺彩价/黑白价时 GET 响应补默认，不因缺键失败；四价始终可见。
            FillMissing(pricing, "simplex_price", 0.2);
            FillMissing(pricing, "duplex_price", 0.3);
            FillMissing(pricing, "color_simplex_price", 0.4);
            FillMissing(pricing, "color_duplex_price", 0.6);
            return ServiceResult.Ok(new JsonObject { ["success"] = true, ["pricing"] = pricing });
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("pricing read failed type={Type}", exception.GetType().Name);
            return ServiceResult.Fail(500, "定价配置不可用");
        }
        finally { _gate.Release(); }
    }

    public async Task<ServiceResult> SaveAsync(JsonObject? request, CancellationToken cancellationToken = default)
    {
        if (request is null) return ServiceResult.Fail(400, "请提供 JSON 数据");
        var payloadNode = request.TryGetPropertyValue("pricing", out var nested) ? nested : request;
        if (payloadNode is not JsonObject payload) return ServiceResult.Fail(400, "缺少 pricing");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            JsonObject current;
            try
            {
                current = File.Exists(_path) && JsonNode.Parse(await File.ReadAllTextAsync(_path, Encoding.UTF8, cancellationToken).ConfigureAwait(false)) is JsonObject existing
                    ? (JsonObject)existing.DeepClone() : CreateDefault();
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
            {
                current = CreateDefault();
            }
            var merged = (JsonObject)current.DeepClone();
            // 未知字段：payload 中非受控键按 Python 口径不合并（定价结构只允许受控 Schema），现有文件未知根字段保留。
            bool hasSimplex = TryGetPresent(payload, "simplex_price", out var simplexNode) || TryGetPresent(merged, "simplex_price", out simplexNode);
            bool hasDuplex = TryGetPresent(payload, "duplex_price", out var duplexNode) || TryGetPresent(merged, "duplex_price", out duplexNode);
            bool hasCover = TryGetPresent(payload, "cover_page_price", out var coverNode) || TryGetPresent(merged, "cover_page_price", out coverNode);
            bool hasColorSimplex = TryGetPresent(payload, "color_simplex_price", out var colorSimplexNode) || TryGetPresent(merged, "color_simplex_price", out colorSimplexNode);
            bool hasColorDuplex = TryGetPresent(payload, "color_duplex_price", out var colorDuplexNode) || TryGetPresent(merged, "color_duplex_price", out colorDuplexNode);
            if (TryGetPresent(payload, "simplex_price", out var pSimplex)) simplexNode = pSimplex;
            if (TryGetPresent(payload, "duplex_price", out var pDuplex)) duplexNode = pDuplex;
            if (TryGetPresent(payload, "cover_page_price", out var pCover)) coverNode = pCover;
            if (TryGetPresent(payload, "color_simplex_price", out var pColorSimplex)) colorSimplexNode = pColorSimplex;
            if (TryGetPresent(payload, "color_duplex_price", out var pColorDuplex)) colorDuplexNode = pColorDuplex;
            if (!hasColorSimplex) { colorSimplexNode = JsonValue.Create(0.4); hasColorSimplex = true; }
            if (!hasColorDuplex) { colorDuplexNode = JsonValue.Create(0.6); hasColorDuplex = true; }
            if (!TryRange(simplexNode, 0.01, 99.99, out var simplex) || !hasSimplex) return ServiceResult.Fail(400, "simplex_price 必须是 0.01-99.99 的数字");
            if (!TryRange(duplexNode, 0.01, 99.99, out var duplex) || !hasDuplex) return ServiceResult.Fail(400, "duplex_price 必须是 0.01-99.99 的数字");
            if (!TryRange(coverNode, 0.0, 99.99, out var cover) || !hasCover) return ServiceResult.Fail(400, "cover_page_price 必须是 0-99.99 的数字");
            if (!TryRange(colorSimplexNode, 0.01, 99.99, out var colorSimplex) || !hasColorSimplex) return ServiceResult.Fail(400, "color_simplex_price 必须是 0.01-99.99 的数字");
            if (!TryRange(colorDuplexNode, 0.01, 99.99, out var colorDuplex) || !hasColorDuplex) return ServiceResult.Fail(400, "color_duplex_price 必须是 0.01-99.99 的数字");
            merged["simplex_price"] = simplex;
            merged["duplex_price"] = duplex;
            merged["color_simplex_price"] = colorSimplex;
            merged["color_duplex_price"] = colorDuplex;
            merged["cover_page_price"] = cover;

            if (payload.TryGetPropertyValue("pickup_address", out var pickupNode))
            {
                if (pickupNode is not null)
                {
                    if (pickupNode is not JsonValue pv || !pv.TryGetValue<string>(out var pickupText))
                        return ServiceResult.Fail(400, "pickup_address 必须是字符串");
                    merged["pickup_address"] = pickupText.Length > 100 ? pickupText[..100] : pickupText;
                }
                else merged["pickup_address"] = "";
            }
            else if (merged["pickup_address"] is not JsonValue || !merged["pickup_address"]!.AsValue().TryGetValue<string>(out _))
                merged["pickup_address"] = "";

            if (payload.TryGetPropertyValue("delivery_percentages", out var dpNode))
            {
                if (dpNode is not JsonObject dpObj) return ServiceResult.Fail(400, "delivery_percentages 格式不正确");
                if (dpObj.Count > 0)
                {
                    var next = new JsonObject();
                    foreach (var pair in dpObj)
                    {
                        if (!TryRange(pair.Value, 0.0, 100.0, out var percent))
                            return ServiceResult.Fail(400, $"delivery_percentages[{pair.Key}] 必须是 0-100 的数字");
                        next[pair.Key] = percent;
                    }
                    merged["delivery_percentages"] = next;
                }
            }
            else if (merged["delivery_percentages"] is not JsonObject)
                merged["delivery_percentages"] = new JsonObject();
            var delivery = (JsonObject)merged["delivery_percentages"]!;
            var deliveryLocations = new JsonArray();
            foreach (var pair in delivery) deliveryLocations.Add(pair.Key);
            merged["delivery_locations"] = deliveryLocations;

            if (payload.TryGetPropertyValue("urgency_prices", out var upNode))
            {
                if (upNode is not JsonObject upObj) return ServiceResult.Fail(400, "urgency_prices 格式不正确");
                if (upObj.Count > 0)
                {
                    var ordered = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach (var pair in upObj)
                    {
                        if (!TryRange(pair.Value, 0.0, 99.99, out var price))
                            return ServiceResult.Fail(400, $"urgency_prices[{pair.Key}] 必须是 0-99.99 的数字");
                        ordered[pair.Key] = price;
                    }
                    var next = new JsonObject();
                    foreach (var level in new[] { "低", "中", "高" })
                        if (ordered.TryGetValue(level, out var val)) next[level] = val;
                    foreach (var pair in ordered)
                        if (!next.ContainsKey(pair.Key)) next[pair.Key] = pair.Value;
                    merged["urgency_prices"] = next;
                }
            }
            else if (merged["urgency_prices"] is not JsonObject)
                merged["urgency_prices"] = new JsonObject();
            var urgency = (JsonObject)merged["urgency_prices"]!;
            var urgencyLevels = new JsonArray();
            foreach (var pair in urgency) urgencyLevels.Add(pair.Key);
            merged["urgency_levels"] = urgencyLevels;

            await WriteAtomicAsync(_path, merged, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("pricing updated simplex={Simplex} duplex={Duplex} color_simplex={ColorSimplex} color_duplex={ColorDuplex} delivery_locations={Locations}", simplex, duplex, colorSimplex, colorDuplex, deliveryLocations.Count);
            return ServiceResult.Ok(new JsonObject { ["success"] = true, ["message"] = "定价配置已更新", ["pricing"] = merged.DeepClone() });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            _logger.LogWarning("pricing save failed type={Type}", exception.GetType().Name);
            return ServiceResult.Fail(500, "定价配置写入失败");
        }
        finally { _gate.Release(); }
    }

    private static bool TryGetPresent(JsonObject obj, string key, out JsonNode? node)
    {
        if (obj.TryGetPropertyValue(key, out node)) return true;
        node = null;
        return false;
    }

    private static void FillMissing(JsonObject obj, string key, double fallback)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null) obj[key] = fallback;
    }

    private static bool TryRange(JsonNode? node, double min, double max, out double value)
    {
        value = 0;
        if (node is not JsonValue jv) return false;
        if (jv.TryGetValue<bool>(out _)) return false;
        if (jv.TryGetValue<double>(out var d)) value = d;
        else if (jv.TryGetValue<decimal>(out var dec)) value = (double)dec;
        else if (jv.TryGetValue<long>(out var l)) value = l;
        else if (jv.TryGetValue<string>(out var s) && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) value = parsed;
        else return false;
        if (!double.IsFinite(value)) return false;
        return value >= min && value <= max;
    }

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static async Task WriteAtomicAsync(string path, JsonObject body, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var bytes = Encoding.UTF8.GetBytes(body.ToJsonString(WriteOptions));
            await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await fs.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }
}

public sealed class PublicConfigService
{
    public const int MaxRetentionHours = 168;
    public const int ImmediateDeleteHours = -1;
    public const int DefaultFileRetentionHours = 0;
    private readonly string _retentionPath;
    private readonly SqliteConnectionFactory? _factory;
    public PublicConfigService(BackendOptions options, SqliteConnectionFactory? factory = null)
    { _retentionPath = options.RetentionConfigPath; _factory = factory; }

    public JsonObject GetRetentionConfig()
    {
        var days = 7; var hours = 0;
        int? dbDays = null, dbHours = null;
        if (_factory is not null)
        {
            try
            {
                using var conn = _factory.Open(readOnly: true);
                using var q = conn.CreateCommand();
                q.CommandText = "SELECT key, value FROM app_flags WHERE key IN ('storage_retention_days','storage_retention_hours')";
                using var r = q.ExecuteReader();
                while (r.Read())
                {
                    var k = r.IsDBNull(0) ? "" : r.GetString(0);
                    var v = r.IsDBNull(1) ? "" : r.GetString(1);
                    if (k == "storage_retention_days" && int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var d)) dbDays = Math.Max(0, d);
                    else if (k == "storage_retention_hours" && int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)) dbHours = Math.Max(0, h);
                }
            }
            catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException) { }
        }
        if (dbDays is not null || dbHours is not null)
        {
            // 与 /api/admin/storage 单一真相源：管理员改保留期后公开配置即时一致。
            days = dbDays ?? 0;
            hours = dbHours ?? 0;
        }
        else
        {
            try
            {
                if (File.Exists(_retentionPath) && JsonNode.Parse(File.ReadAllText(_retentionPath, Encoding.UTF8)) is JsonObject cfg)
                {
                    days = Math.Max(0, JsonRead.Int(cfg, "days", 7));
                    hours = Math.Max(0, JsonRead.Int(cfg, "hours", 0));
                }
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { }
        }
        return new JsonObject
        {
            ["success"] = true,
            ["max_retention_hours"] = MaxRetentionHours,
            ["default_retention_hours"] = DefaultFileRetentionHours,
            ["choices_hours"] = new JsonArray(ImmediateDeleteHours, DefaultFileRetentionHours),
            ["immediate_delete_hours"] = ImmediateDeleteHours,
            ["server_retention_hours"] = days * 24 + hours,
        };
    }
}
