using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Core.Duplex;
using Hn.Core.Printing;

namespace Hn.Station;

/// <summary>
/// 云端下发的单条任务（与 <c>local_print_tool/station/job_runner.py</c> 的 IncomingTask 对齐，
/// 并吸收 M2/M3 的 color_mode / pages_per_sheet / collate / ppt_options / simplex_pages / source_sha256）。
/// </summary>
public sealed class IncomingTask
{
    public static readonly IReadOnlySet<string> DuplexUnsupported = new HashSet<string>(StringComparer.Ordinal)
    {
        "on", "true", "1", "auto", "manual", "long-edge", "short-edge",
        "long_edge", "short_edge", "duplex",
    };

    public string BatchId { get; init; } = "";
    public string TaskId { get; init; } = "";
    public string OrderId { get; init; } = "";
    public int Pages { get; init; } = 1;
    public int Copies { get; init; } = 1;
    public string Duplex { get; init; } = "off";
    public string FileName { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
    public string Fingerprint { get; init; } = "";
    public string SourceMd5 { get; init; } = "";
    public string SourceSha256 { get; init; } = "";
    public string PageRange { get; init; } = "";
    public string ImageOrientation { get; init; } = "auto";
    public bool UploaderIsAdmin { get; init; }
    public bool AutoPrint { get; init; } = true;
    public string Source { get; init; } = "wechat";
    public string DuplexMode { get; init; } = "long-edge";
    public JsonObject Raw { get; init; } = new();
    public string ColorMode { get; init; } = "grayscale";
    public int PagesPerSheet { get; init; } = 1;
    public bool Collate { get; init; } = true;
    public string PptOptionsJson { get; init; } = "{}";
    public string SimplexPages { get; init; } = "";

    public int ExpectedSheets => Math.Max(1, Pages) * Math.Max(1, Copies);

    public bool SupportsSimplex => !DuplexUnsupported.Contains((Duplex ?? "").Trim().ToLowerInvariant());

    public bool WantsDuplex => !SupportsSimplex;

    /// <summary>无服务端 batch_id 时的稳定派生（与 Python <c>derive_batch_id</c> 同一 UUIDv5 向量）。</summary>
    public static string DeriveBatchId(string stationId, string orderId, string taskId, string fingerprint = "")
        => StationIds.DeriveBatchId(stationId, orderId, taskId, fingerprint);

    public static IncomingTask FromOrder(JsonObject order, string stationId)
    {
        ArgumentNullException.ThrowIfNull(order);
        StationIds.ValidateStationId(stationId);

        var options = StationJson.Prop(order, "options") as JsonObject ?? new JsonObject();

        // task_id = first of task_id -> id -> order_id that is neither null nor "" (0 is kept).
        var taskId = "";
        foreach (var key in new[] { "task_id", "id", "order_id" })
        {
            if (!order.TryGetPropertyValue(key, out var node) || node is null)
            {
                continue;
            }
            if (node is JsonValue nv && nv.GetValueKind() == JsonValueKind.String &&
                string.IsNullOrEmpty(nv.GetValue<string>()))
            {
                continue;
            }
            taskId = StationJson.Str(node);
            break;
        }

        // order_id = order_id or order_number or id or task_id or "" (Python truthiness).
        var orderId = StationJson.FirstTruthyStr(order, "order_id", "order_number", "id");
        if (orderId.Length == 0)
        {
            orderId = taskId;
        }

        var fingerprint = StationJson.FirstTruthyStr(
            order, "source_md5", "file_id", "download_url", "file");

        string batchId;
        if (order.TryGetPropertyValue("batch_id", out var batchNode) &&
            StationJson.TryGetString(batchNode, out var provided) &&
            StationIds.IsValidBatchId(provided))
        {
            batchId = provided;
        }
        else
        {
            batchId = StationIds.DeriveBatchId(stationId, orderId, taskId, fingerprint);
        }

        var pages = Math.Max(1, StationJson.AsInt(
            StationJson.FirstTruthy(order, "page_count", "pages", "total_pages"), 0));

        var copiesNode = StationJson.FirstTruthy(order, "copies")
                         ?? StationJson.FirstTruthy(options, "copies");
        var copies = StationJson.AsInt(copiesNode, 1);
        if (copies <= 0) copies = 1;
        if (copies > 100) copies = 100;

        var duplexNode = StationJson.FirstTruthy(order, "duplex")
                         ?? StationJson.FirstTruthy(options, "duplex");
        var duplex = (duplexNode is null ? "off" : StationJson.Str(duplexNode)).Trim().ToLowerInvariant();

        var fileName = StationJson.FirstTruthyStr(order, "file_name", "file");
        var downloadUrl = StationJson.FirstTruthyStr(order, "download_url");
        var pageRangeNode = StationJson.FirstTruthy(order, "page_range")
                            ?? StationJson.FirstTruthy(options, "page_range");
        var pageRange = pageRangeNode is null ? "" : StationJson.Str(pageRangeNode);

        var orientationNode = StationJson.FirstTruthy(order, "image_orientation")
                              ?? StationJson.FirstTruthy(options, "image_orientation");
        var imageOrientation = (orientationNode is null ? "auto" : StationJson.Str(orientationNode))
            .Trim().ToLowerInvariant();
        if (imageOrientation is not ("auto" or "portrait" or "landscape"))
        {
            imageOrientation = "auto";
        }

        var rawAutoPrint = StationJson.Prop(order, "auto_print");
        if (rawAutoPrint is null)
        {
            rawAutoPrint = StationJson.Prop(options, "auto_print");
        }
        var autoPrint = rawAutoPrint is null ? true : ParseLooseBool(rawAutoPrint, true);

        var duplexModeNode = StationJson.FirstTruthy(order, "duplex_mode")
                             ?? StationJson.FirstTruthy(options, "duplex_mode");
        var rawDuplexMode = duplexModeNode is not null
            ? StationJson.Str(duplexModeNode).Trim().ToLowerInvariant()
            : duplex;
        if (rawDuplexMode.Length == 0)
        {
            rawDuplexMode = "long-edge";
        }
        var duplexMode = rawDuplexMode is "short-edge" or "short_edge" ? "short-edge" : "long-edge";

        var sourceNode = StationJson.FirstTruthy(order, "source");
        var source = (sourceNode is null ? "wechat" : StationJson.Str(sourceNode)).Trim().ToLowerInvariant();
        if (source.Length == 0)
        {
            source = "wechat";
        }

        var sourceMd5 = StationJson.Str(StationJson.FirstTruthy(order, "source_md5")).Trim();

        var uploaderIsAdmin = order.TryGetPropertyValue("uploader_is_admin", out var adminNode) &&
                              StationJson.IsStrictTrue(adminNode);

        // M2/M3 fields (top-level first, then options).
        var colorNode = StationJson.FirstTruthy(order, "color_mode")
                        ?? StationJson.FirstTruthy(options, "color_mode");
        var colorMode = ColorModes.Normalize(colorNode is null ? null : StationJson.Str(colorNode));

        var nupNode = StationJson.FirstTruthy(order, "pages_per_sheet")
                      ?? StationJson.FirstTruthy(options, "pages_per_sheet");
        var pagesPerSheet = NupLayout.NormalizePagesPerSheet(StationJson.ToClrValue(nupNode));

        var rawCollate = StationJson.Prop(order, "collate");
        if (rawCollate is null)
        {
            rawCollate = StationJson.Prop(options, "collate");
        }
        var collate = rawCollate is null ? true : ParseLooseBool(rawCollate, true);

        var pptOptionsJson = ResolvePptOptionsJson(order, options);

        var simplexNode = StationJson.FirstTruthy(order, "simplex_pages")
                          ?? StationJson.FirstTruthy(options, "simplex_pages");
        var simplexPages = simplexNode is null ? "" : StationJson.Str(simplexNode);

        var shaNode = StationJson.FirstTruthy(order, "source_sha256")
                      ?? StationJson.FirstTruthy(order, "file_sha256")
                      ?? StationJson.FirstTruthy(options, "source_sha256")
                      ?? StationJson.FirstTruthy(options, "file_sha256");
        var sourceSha256 = StationJson.Str(shaNode).Trim().ToLowerInvariant();

        return new IncomingTask
        {
            BatchId = batchId,
            TaskId = taskId,
            OrderId = orderId,
            Pages = pages,
            Copies = copies,
            Duplex = duplex,
            FileName = fileName,
            DownloadUrl = downloadUrl,
            Fingerprint = fingerprint,
            SourceMd5 = sourceMd5,
            SourceSha256 = sourceSha256,
            PageRange = pageRange,
            ImageOrientation = imageOrientation,
            UploaderIsAdmin = uploaderIsAdmin,
            AutoPrint = autoPrint,
            Source = source,
            DuplexMode = duplexMode,
            Raw = (JsonObject)order.DeepClone(),
            ColorMode = colorMode,
            PagesPerSheet = pagesPerSheet,
            Collate = collate,
            PptOptionsJson = pptOptionsJson,
            SimplexPages = simplexPages,
        };
    }

    private static bool ParseLooseBool(JsonNode node, bool defaultValue)
    {
        if (node is JsonValue value)
        {
            switch (value.GetValueKind())
            {
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.Null:
                    return defaultValue;
                case JsonValueKind.Number:
                    return StationJson.ToPythonInt(node, 0) != 0;
            }
        }

        var text = StationJson.Str(node).Trim().ToLowerInvariant();
        return text is not ("0" or "false" or "off" or "no");
    }

    private static string ResolvePptOptionsJson(JsonObject order, JsonObject options)
    {
        if (order.TryGetPropertyValue("ppt_options_json", out var primary) &&
            StationJson.TryGetString(primary, out var primaryText) &&
            !string.IsNullOrWhiteSpace(primaryText))
        {
            return NormalizePptOptionsText(primaryText);
        }

        JsonNode? chosen = null;
        foreach (var candidate in new[]
                 {
                     StationJson.Prop(order, "ppt_options"),
                     StationJson.Prop(options, "ppt_options"),
                     StationJson.Prop(options, "ppt_options_json"),
                 })
        {
            if (StationJson.IsTruthy(candidate))
            {
                chosen = candidate;
                break;
            }
        }

        if (chosen is null)
        {
            return "{}";
        }
        if (chosen is JsonObject pptObject)
        {
            try
            {
                return StationProtocolCodec.Dumps(pptObject);
            }
            catch
            {
                return "{}";
            }
        }
        if (StationJson.TryGetString(chosen, out var text))
        {
            return NormalizePptOptionsText(text);
        }
        return "{}";
    }

    private static string NormalizePptOptionsText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "{}";
        }
        try
        {
            var parsed = JsonNode.Parse(text);
            return parsed is JsonObject ? text : "{}";
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return "{}";
        }
    }
}

public sealed record OrderOutcome(string BatchId, string Action, string Detail = "", bool Reported = false);

public sealed class RunSummary
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    public int Polled { get; set; }
    public int Printed { get; set; }
    public int Skipped { get; set; }
    public int Repaired { get; set; }
    public int Failed { get; set; }
    public int ReportsSent { get; set; }
    public int ReportsPending { get; set; }
    public string PullError { get; set; } = "";
    public List<OrderOutcome> Outcomes { get; } = new();

    public JsonObject ToJsonObject()
    {
        var outcomes = new JsonArray();
        foreach (var outcome in Outcomes)
        {
            outcomes.Add(new JsonObject
            {
                ["batch_id"] = outcome.BatchId,
                ["action"] = outcome.Action,
                ["detail"] = outcome.Detail,
                ["reported"] = outcome.Reported,
            });
        }

        return new JsonObject
        {
            ["polled"] = Polled,
            ["printed"] = Printed,
            ["skipped"] = Skipped,
            ["repaired"] = Repaired,
            ["failed"] = Failed,
            ["reports_sent"] = ReportsSent,
            ["reports_pending"] = ReportsPending,
            ["pull_error"] = PullError,
            ["outcomes"] = outcomes,
        };
    }

    public string ToJsonString() => ToJsonObject().ToJsonString(PrettyJson);
}

public sealed record AwaitingFlipInfo(
    string BatchId,
    string TaskId,
    string OrderId,
    string FileName,
    int Sheets,
    int TotalPages,
    int EffectivePages,
    bool DryRun,
    double EnteredAt);

/// <summary>Runner 内部共用的 JSON 取值辅助（贴近 Python job_runner 的 _as_int / str / bool 口径）。</summary>
internal static class StationJson
{
    public static JsonNode? Prop(JsonObject? obj, string key)
        => obj is not null && obj.TryGetPropertyValue(key, out var node) ? node : null;

    public static bool TryGetString(JsonNode? node, out string value)
    {
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String &&
            v.TryGetValue<string>(out var text))
        {
            value = text;
            return true;
        }
        value = "";
        return false;
    }

    public static bool IsStrictTrue(JsonNode? node)
        => node is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    /// <summary>近似 Python <c>bool()</c>（false/null/0/空串/空数组/空对象为假）。</summary>
    public static bool IsTruthy(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return false;
            case JsonObject obj:
                return obj.Count > 0;
            case JsonArray array:
                return array.Count > 0;
            case JsonValue value:
                switch (value.GetValueKind())
                {
                    case JsonValueKind.True:
                        return true;
                    case JsonValueKind.False:
                    case JsonValueKind.Null:
                        return false;
                    case JsonValueKind.String:
                        return value.TryGetValue<string>(out var text) && text.Length > 0;
                    case JsonValueKind.Number:
                        if (value.TryGetValue<double>(out var d)) return d != 0 && !double.IsNaN(d);
                        if (value.TryGetValue<long>(out var l)) return l != 0;
                        if (value.TryGetValue<int>(out var i)) return i != 0;
                        if (value.TryGetValue<decimal>(out var m)) return m != 0;
                        if (value.TryGetValue<JsonElement>(out var el) &&
                            el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var rawDouble))
                        {
                            return rawDouble != 0 && !double.IsNaN(rawDouble);
                        }
                        return true;
                    default:
                        return true;
                }
            default:
                return true;
        }
    }

    /// <summary>近似 Python <c>str()</c>（None 这里按 "" 处理，用于已做 or 兜底的字段）。</summary>
    public static string Str(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return "";
            case JsonValue value:
                switch (value.GetValueKind())
                {
                    case JsonValueKind.String:
                        return value.TryGetValue<string>(out var text) ? text : "";
                    case JsonValueKind.Null:
                        return "";
                    case JsonValueKind.True:
                        return "True";
                    case JsonValueKind.False:
                        return "False";
                    case JsonValueKind.Number:
                        if (value.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
                        {
                            return el.GetRawText();
                        }
                        return value.ToJsonString();
                    default:
                        return value.ToJsonString();
                }
            default:
                return node.ToJsonString();
        }
    }

    public static JsonNode? FirstTruthy(JsonObject? obj, params string[] keys)
    {
        if (obj is null)
        {
            return null;
        }
        foreach (var key in keys)
        {
            if (obj.TryGetPropertyValue(key, out var node) && IsTruthy(node))
            {
                return node;
            }
        }
        return null;
    }

    public static string FirstTruthyStr(JsonObject? obj, params string[] keys)
    {
        var node = FirstTruthy(obj, keys);
        return node is null ? "" : Str(node);
    }

    /// <summary>Python <c>_as_int(value, default)</c>：bool 不算数字；float 只有整数才接受；字符串可带正负号。</summary>
    public static int AsInt(JsonNode? node, int defaultValue = 0)
    {
        if (node is not JsonValue value)
        {
            return defaultValue;
        }
        switch (value.GetValueKind())
        {
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                return defaultValue;
            case JsonValueKind.Number:
                if (value.TryGetValue<int>(out var i)) return i;
                if (value.TryGetValue<long>(out var l))
                {
                    return l > int.MaxValue ? int.MaxValue : l < int.MinValue ? int.MinValue : (int)l;
                }
                if (value.TryGetValue<double>(out var d))
                {
                    if (double.IsNaN(d) || double.IsInfinity(d) || Math.Truncate(d) != d) return defaultValue;
                    if (d > int.MaxValue) return int.MaxValue;
                    if (d < int.MinValue) return int.MinValue;
                    return (int)d;
                }
                if (value.TryGetValue<decimal>(out var m))
                {
                    if (decimal.Truncate(m) != m) return defaultValue;
                    if (m > int.MaxValue) return int.MaxValue;
                    if (m < int.MinValue) return int.MinValue;
                    return (int)m;
                }
                if (value.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
                {
                    if (el.TryGetInt32(out var ei)) return ei;
                    if (el.TryGetInt64(out var el64))
                    {
                        return el64 > int.MaxValue ? int.MaxValue : el64 < int.MinValue ? int.MinValue : (int)el64;
                    }
                    if (el.TryGetDouble(out var ed) && Math.Truncate(ed) == ed && !double.IsInfinity(ed))
                    {
                        if (ed > int.MaxValue) return int.MaxValue;
                        if (ed < int.MinValue) return int.MinValue;
                        return (int)ed;
                    }
                }
                return defaultValue;
            case JsonValueKind.String:
                var raw = value.GetValue<string>().Trim();
                var digits = raw.TrimStart('+', '-');
                if (digits.Length == 0) return defaultValue;
                foreach (var ch in digits)
                {
                    if (ch < '0' || ch > '9') return defaultValue;
                }
                if (long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed > int.MaxValue ? int.MaxValue : parsed < int.MinValue ? int.MinValue : (int)parsed;
                }
                return defaultValue;
            default:
                return defaultValue;
        }
    }

    /// <summary>Python <c>int(value)</c>（数值截断；字符串按十进制解析，失败给默认值）。</summary>
    public static long ToPythonInt(JsonNode? node, long defaultValue = 0)
    {
        if (node is not JsonValue value)
        {
            return defaultValue;
        }
        switch (value.GetValueKind())
        {
            case JsonValueKind.Number:
                if (value.TryGetValue<int>(out var i)) return i;
                if (value.TryGetValue<long>(out var l)) return l;
                if (value.TryGetValue<double>(out var d))
                {
                    if (double.IsNaN(d) || double.IsInfinity(d)) return defaultValue;
                    if (d >= long.MaxValue) return long.MaxValue;
                    if (d <= long.MinValue) return long.MinValue;
                    return (long)Math.Truncate(d);
                }
                if (value.TryGetValue<decimal>(out var m))
                {
                    if (m >= long.MaxValue) return long.MaxValue;
                    if (m <= long.MinValue) return long.MinValue;
                    return (long)decimal.Truncate(m);
                }
                if (value.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
                {
                    if (el.TryGetInt64(out var elLong)) return elLong;
                    if (el.TryGetDouble(out var elDouble))
                    {
                        if (double.IsNaN(elDouble) || double.IsInfinity(elDouble)) return defaultValue;
                        return (long)Math.Truncate(elDouble);
                    }
                }
                return defaultValue;
            case JsonValueKind.True:
                return 1;
            case JsonValueKind.False:
                return 0;
            case JsonValueKind.String:
                var text = value.GetValue<string>().Trim();
                return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : defaultValue;
            default:
                return defaultValue;
        }
    }

    public static double AsDouble(JsonNode? node, double defaultValue = 0)
    {
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.Number)
        {
            return defaultValue;
        }
        if (value.TryGetValue<double>(out var d)) return d;
        if (value.TryGetValue<long>(out var l)) return l;
        if (value.TryGetValue<int>(out var i)) return i;
        if (value.TryGetValue<decimal>(out var m)) return (double)m;
        if (value.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number &&
            el.TryGetDouble(out var raw))
        {
            return raw;
        }
        return defaultValue;
    }

    public static object? ToClrValue(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }
        switch (value.GetValueKind())
        {
            case JsonValueKind.String:
                return value.TryGetValue<string>(out var text) ? text : "";
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Number:
                if (value.TryGetValue<int>(out var i)) return i;
                if (value.TryGetValue<long>(out var l)) return l;
                if (value.TryGetValue<double>(out var d)) return d;
                if (value.TryGetValue<decimal>(out var m)) return m;
                if (value.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
                {
                    if (el.TryGetInt32(out var ei)) return ei;
                    if (el.TryGetDouble(out var ed)) return ed;
                }
                return null;
            default:
                return null;
        }
    }

    /// <summary>Python 风格的字符串按 code point 截断。</summary>
    public static string TruncateRunes(string? value, int maxRunes)
    {
        if (string.IsNullOrEmpty(value) || maxRunes <= 0)
        {
            return "";
        }
        if (value.Length <= maxRunes)
        {
            return value;
        }
        var builder = new StringBuilder(maxRunes);
        var count = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (count >= maxRunes)
            {
                break;
            }
            builder.Append(rune.ToString());
            count++;
        }
        return builder.ToString();
    }

    /// <summary>Python <c>_task_id_for_report</c>：纯数字（可带正负号）转 int，否则原字符串。</summary>
    public static JsonNode TaskIdForReport(string? taskId)
    {
        var text = taskId ?? "";
        var digits = text.TrimStart('+', '-');
        if (digits.Length > 0)
        {
            var allDigits = true;
            foreach (var ch in digits)
            {
                if (ch < '0' || ch > '9')
                {
                    allDigits = false;
                    break;
                }
            }
            if (allDigits)
            {
                if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
                {
                    if (number >= int.MinValue && number <= int.MaxValue)
                    {
                        return JsonValue.Create((int)number);
                    }
                    return JsonValue.Create(number);
                }
            }
        }
        return JsonValue.Create(text);
    }
}
