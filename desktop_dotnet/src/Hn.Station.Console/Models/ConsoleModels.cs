using System.Globalization;
using System.Text.Json.Nodes;

namespace Hn.Station.Console;

/// <summary>云端待打队列一行（对齐 Python status_ui 的 queue_preview 映射）。</summary>
public sealed class QueueRow
{
    public long TaskId { get; init; }
    public long OrderId { get; init; }
    public string OrderNumber { get; init; } = "";
    public string FileName { get; init; } = "";
    public string CopiesText { get; init; } = "1";
    public string DuplexText { get; init; } = "单面";
    public string StartText { get; init; } = "自动";
    public string StartTone { get; init; } = "info";
    public bool IsPlaceholder { get; init; }

    public string SelectionKey => $"{TaskId}|{OrderId}|{OrderNumber}";

    public static QueueRow Placeholder { get; } = new()
    {
        IsPlaceholder = true,
        OrderNumber = "—",
        FileName = "当前无排队任务",
        CopiesText = "",
        DuplexText = "",
        StartText = "",
        StartTone = "muted",
    };

    public static QueueRow FromJson(JsonObject item, bool? stationAutoStart = null)
    {
        var taskId = ConsoleJson.Long(item["task_id"]);
        var orderId = ConsoleJson.Long(item["order_id"]);
        var orderNumber = ConsoleJson.Text(item["order_number"]);
        if (orderNumber.Length == 0) orderNumber = orderId > 0 ? "#" + orderId.ToString(CultureInfo.InvariantCulture) : "—";
        var fileName = ConsoleJson.Text(item["file_name"]);
        if (fileName.Length == 0) fileName = "—";
        var copies = ConsoleJson.Long(item["copies"], 1);
        if (copies <= 0) copies = 1;

        bool simplex;
        if (item.TryGetPropertyValue("simplex", out var simplexNode) && simplexNode is JsonValue simplexValue &&
            simplexValue.TryGetValue<bool>(out var simplexBool))
        {
            simplex = simplexBool;
        }
        else
        {
            var rawDuplex = ConsoleJson.Text(item["duplex"]).Trim().ToLowerInvariant();
            simplex = rawDuplex is not ("on" or "true" or "1" or "auto" or "manual" or "long-edge" or "short-edge"
                or "long_edge" or "short_edge" or "duplex");
        }

        var waitingStart = ConsoleJson.Bool(item["waiting_start"]);
        var autoPrint = true;
        if (item.TryGetPropertyValue("auto_print", out var autoNode) && autoNode is not null)
        {
            autoPrint = ConsoleJson.Bool(autoNode, defaultValue: true);
        }

        var startText = stationAutoStart == false
            ? "人工"
            : (waitingStart ? "待开始" : !autoPrint ? "人工起打" : "自动");
        var startTone = stationAutoStart == false || waitingStart || !autoPrint ? "warn" : "info";
        return new QueueRow
        {
            TaskId = taskId,
            OrderId = orderId,
            OrderNumber = orderNumber,
            FileName = fileName,
            CopiesText = copies.ToString(CultureInfo.InvariantCulture),
            DuplexText = simplex ? "单面" : "双面",
            StartText = startText,
            StartTone = startTone,
        };
    }
}

/// <summary>最近批次一行（中文状态文案 + 语义色）。</summary>
public sealed class BatchRow
{
    public string Time { get; init; } = "—";
    public string StatusText { get; init; } = "—";
    public string PagesText { get; init; } = "—";
    public string SheetsText { get; init; } = "—";
    public string BatchText { get; init; } = "—";
    public string Stage { get; init; } = "";
    public string StatusTone { get; init; } = "muted";
    public bool IsPlaceholder { get; init; }

    public static BatchRow Placeholder { get; } = new()
    {
        IsPlaceholder = true,
        Time = "—",
        StatusText = "暂无记录",
        StatusTone = "muted",
    };

    public static BatchRow FromSnapshot(StationBatchSnapshot batch)
    {
        var stage = (batch.Stage ?? "").Trim().ToLowerInvariant();
        var status = batch.IsRemedySkip
            ? (string.IsNullOrWhiteSpace(batch.StageLabel) ? "已跳过（补救）" : batch.StageLabel)
            : ConsoleStatusText.StageChinese(stage, batch.StageLabel);
        var tone = stage switch
        {
            StationBatchStages.Aborted when batch.IsRemedySkip => "warn",
            StationBatchStages.Done => "ok",
            StationBatchStages.Aborted => "error",
            StationBatchStages.PrintingPass1 or StationBatchStages.PrintingPass2 => "info",
            "" => "muted",
            _ => "warn",
        };
        var pages = batch.PageCount > 0 ? batch.PageCount.ToString(CultureInfo.InvariantCulture) : "—";
        var sheetsValue = stage == StationBatchStages.Done ? batch.CountedSheets : batch.ExpectedSheets;
        var sheets = sheetsValue > 0 ? sheetsValue.ToString(CultureInfo.InvariantCulture) : "—";
        var id = batch.BatchId ?? "";
        var batchText = id.Length == 0 ? "—" : (id.Length > 16 ? id[..16] + "…" : id + "…");
        var time = string.IsNullOrWhiteSpace(batch.Time) ? "—" : batch.Time;
        return new BatchRow
        {
            Time = time,
            StatusText = status,
            PagesText = pages,
            SheetsText = sheets,
            BatchText = batchText,
            Stage = stage,
            StatusTone = tone,
        };
    }
}

public static class ConsoleStatusText
{
    public static string StageChinese(string? stage, string? stageLabel = null)
    {
        var raw = (stage ?? "").Trim().ToLowerInvariant();
        var mapped = raw switch
        {
            "" => "",
            StationBatchStages.Planned => "待打印",
            StationBatchStages.PrintingPass1 => "打印第1趟",
            StationBatchStages.AwaitingFlip => "待人工翻纸",
            StationBatchStages.PrintingPass2 => "打印第2趟",
            StationBatchStages.Done => "已完成",
            StationBatchStages.Aborted => "失败",
            _ => "",
        };
        if (mapped.Length > 0) return mapped;
        var label = (stageLabel ?? "").Trim();
        if (label.Length > 0 && !string.Equals(label, raw, StringComparison.OrdinalIgnoreCase) && ContainsCjk(label))
        {
            return label;
        }
        return raw.Length == 0 ? "—" : "未知";
    }

    public static string DuplexLabel(string? duplex)
    {
        var raw = (duplex ?? "").Trim().ToLowerInvariant();
        return raw switch
        {
            "auto" => "自动双面",
            "manual" => "手动双面",
            _ => "仅单面",
        };
    }

    private static bool ContainsCjk(string text)
    {
        foreach (var ch in text)
        {
            if (ch >= '\u4E00' && ch <= '\u9FFF') return true;
        }
        return false;
    }
}

/// <summary>站点设置保存草稿（本地配置 + 云端能力申报）。</summary>
public sealed record StationSettingsDraft(
    bool DryRun,
    string PrinterName,
    string Paper,
    string DuplexMode,
    bool AutoStart,
    string StationName,
    string Location,
    string OwnerName,
    int MaxQueue);

internal static class ConsoleJson
{
    public static string Text(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text)) return text ?? "";
            if (value.TryGetValue<long>(out var l)) return l.ToString(CultureInfo.InvariantCulture);
            if (value.TryGetValue<int>(out var i)) return i.ToString(CultureInfo.InvariantCulture);
            if (value.TryGetValue<double>(out var d)) return d.ToString(CultureInfo.InvariantCulture);
            if (value.TryGetValue<bool>(out var b)) return b ? "true" : "false";
        }
        return node.ToJsonString().Trim('"');
    }

    public static long Long(JsonNode? node, long defaultValue = 0)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<int>(out var i)) return i;
            if (value.TryGetValue<double>(out var d)) return (long)d;
            if (value.TryGetValue<bool>(out var b)) return b ? 1 : 0;
            if (value.TryGetValue<string>(out var s) &&
                long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }
        return defaultValue;
    }

    public static int Int(JsonNode? node, int defaultValue = 0)
    {
        var value = Long(node, defaultValue);
        return value is > int.MaxValue or < int.MinValue ? defaultValue : (int)value;
    }

    public static bool Bool(JsonNode? node, bool defaultValue = false)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var b)) return b;
            if (value.TryGetValue<long>(out var l)) return l != 0;
            if (value.TryGetValue<int>(out var i)) return i != 0;
            if (value.TryGetValue<string>(out var s))
            {
                var text = s.Trim().ToLowerInvariant();
                if (text is "true" or "1" or "yes" or "on") return true;
                if (text is "false" or "0" or "no" or "off" or "") return false;
            }
        }
        return defaultValue;
    }
}
