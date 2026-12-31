using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

public sealed record CloudPricingCacheEntry(JsonObject Pricing, string Source, string FetchedAt);

/// <summary>
/// 云端定价本地兜底缓存（对齐 Python local_print_tool/pricing_cache.py）：
///   · 文件 `<dataDir>/pricing_cache.json`，内容 {pricing, source, fetched_at}；
///   · Normalize 只收计价字段：simplex_price/duplex_price/color_simplex_price/color_duplex_price（必须 > 0）、cover_page_price（允许 0）、
///     delivery_percentages / urgency_prices（键→数字映射，只收数字且非空）；拒绝字符串/布尔/负价等；
///   · Save 对无有效字段的输入不覆盖旧缓存；原子写（同目录临时文件 + 覆盖移动）；
///   · Load/LoadWithMeta 对缺失/损坏/非对象/无有效字段返回 null；
///   · 配套 CloudHttpClient 拉取 `/api/pricing`（public GET）后调用 Save，断网时以本缓存兜底。
/// </summary>
public static class CloudPricing
{
    private static readonly string[] ScalarFields = { "simplex_price", "duplex_price", "cover_page_price", "color_simplex_price", "color_duplex_price" };
    private static readonly string[] MapFields = { "delivery_percentages", "urgency_prices" };

    public static JsonObject Normalize(JsonNode? pricing)
    {
        var result = new JsonObject();
        if (pricing is not JsonObject source)
        {
            return result;
        }

        foreach (var field in ScalarFields)
        {
            if (!TryNumber(source[field], out var number))
            {
                continue;
            }

            if (number < 0 || (number == 0 && field != "cover_page_price"))
            {
                continue;
            }

            result[field] = number;
        }

        foreach (var field in MapFields)
        {
            if (source[field] is not JsonObject map)
            {
                continue;
            }

            var clean = new JsonObject();
            foreach (var pair in map)
            {
                if (TryNumber(pair.Value, out var number))
                {
                    clean[pair.Key] = number;
                }
            }

            if (clean.Count > 0)
            {
                result[field] = clean;
            }
        }

        return result;
    }

    private static bool TryNumber(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue json)
        {
            return false;
        }

        if (json.TryGetValue<bool>(out _))
        {
            return false;
        }

        if (json.TryGetValue<double>(out var d)) { value = d; return double.IsFinite(d); }
        if (json.TryGetValue<int>(out var i)) { value = i; return true; }
        if (json.TryGetValue<long>(out var l)) { value = l; return true; }
        if (json.TryGetValue<float>(out var f)) { value = f; return double.IsFinite(f); }
        return false;
    }
}

public sealed class CloudPricingCache
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _directory;

    public CloudPricingCache(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _directory = System.IO.Path.GetFullPath(dataDirectory);
    }

    public string FilePath => System.IO.Path.Combine(_directory, "pricing_cache.json");

    public JsonObject? Load() => LoadWithMeta()?.Pricing;

    public CloudPricingCacheEntry? LoadWithMeta()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            var text = File.ReadAllText(FilePath, Encoding.UTF8);
            if (JsonNode.Parse(text) is not JsonObject root
                || CloudPricing.Normalize(root["pricing"]) is not { Count: > 0 } pricing)
            {
                return null;
            }

            var source = root["source"] is JsonValue sv && sv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : "cloud";
            var fetchedAt = root["fetched_at"] is JsonValue fv && fv.TryGetValue<string>(out var f) ? f : "";
            return new CloudPricingCacheEntry(pricing, source, fetchedAt);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>保存一次成功拉取的云端定价；无有效字段返回 null 且不覆盖旧缓存；写盘失败返回 null（不抛）。</summary>
    public JsonObject? Save(JsonNode? pricing, string source = "cloud", DateTimeOffset? now = null)
    {
        var clean = CloudPricing.Normalize(pricing);
        if (clean.Count == 0)
        {
            return null;
        }

        var payload = new JsonObject
        {
            ["pricing"] = clean.DeepClone(),
            ["source"] = string.IsNullOrWhiteSpace(source) ? "cloud" : source,
            ["fetched_at"] = (now ?? DateTimeOffset.Now).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        };
        var tmp = System.IO.Path.Combine(_directory, ".pricing_cache_" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            Directory.CreateDirectory(_directory);
            File.WriteAllText(tmp, payload.ToJsonString(WriteOptions), new UTF8Encoding(false));
            File.Move(tmp, FilePath, overwrite: true);
            return clean;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
    }
}
