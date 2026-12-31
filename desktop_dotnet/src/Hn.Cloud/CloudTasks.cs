using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Core.Presentation;

namespace Hn.Cloud;

/// <summary>
/// 云端打印任务（字段对齐 Python CloudTask；backend print_task 的 options 嵌套与顶层旧字段都兼容）。
/// <see cref="Source"/> 原样保留后端下发的订单来源（wechat/app/local 等），缺失即空串，绝不猜测/改写（硬规矩 5）。
/// Raw 保存原始载荷（含未知字段）供后续兼容扩展。
/// </summary>
public sealed record CloudPrintTask(
    int TaskId,
    int? OrderId,
    string OrderNumber,
    string FileName,
    string FileId,
    int Copies,
    string Duplex,
    string PageRange,
    string DownloadUrl,
    string CreatedAt,
    string Source,
    string SourceMd5,
    string ImageOrientation,
    string SimplexPages,
    bool BlankTailExclude,
    long ServerTs,
    int RetentionHours,
    bool AutoPrint,
    string ScheduleMode,
    string ScheduledAt,
    long ScheduledTs,
    bool ScheduleFrozen,
    string Remark,
    string OwnerName,
    bool IsAdminPrint,
    bool UploaderIsAdmin,
    string BoundOwnerName,
    string DeliveryLocation,
    bool DeliveryEnabled,
    string Urgency,
    bool CoverPage,
    double CoverPagePrice,
    JsonObject Raw,
    string MdEngine = "",
    string ColorMode = "grayscale",
    bool Collate = true,
    int PagesPerSheet = 1,
    string PptOptionsJson = "{}");

/// <summary>print_task 载荷解析（容错：字段缺失用 Python CloudTask 同口径默认；缺 task_id/非正数视为无法识别的任务）。</summary>
public static class CloudPrintTaskParser
{
    public static bool TryParse(JsonNode? payload, out CloudPrintTask? task)
    {
        task = null;
        if (payload is not JsonObject root)
        {
            return false;
        }

        var taskId = ReadInt(root, "task_id") ?? ReadInt(root, "id") ?? 0;
        if (taskId <= 0)
        {
            return false;
        }

        var options = root["options"] as JsonObject;
        string? Opt(string name) => options?.TryGetPropertyValue(name, out var n) == true ? StringValue(n) : null;
        string? Top(string name) => root.TryGetPropertyValue(name, out var n) ? StringValue(n) : null;
        string? OptOrTop(string name) => Opt(name) ?? Top(name);
        JsonNode? OptOrTopNode(string name)
        {
            if (options?.TryGetPropertyValue(name, out var n) == true && n is not null) return n;
            return root.TryGetPropertyValue(name, out var t) && t is not null ? t : null;
        }

        var copies = 1;
        if (options?.TryGetPropertyValue("copies", out var oc) == true && oc is not null)
        {
            copies = IntValue(oc) ?? 0;
        }
        else if (root.TryGetPropertyValue("copies", out var tc) == true)
        {
            copies = IntValue(tc) ?? 0;
        }

        var fileUrl = Top("download_url");
        if (string.IsNullOrEmpty(fileUrl))
        {
            fileUrl = Top("file_url");
        }

        var coverPagePrice = ReadDouble(root, "cover_page_price") ?? 0.10;
        if (coverPagePrice == 0.0)
        {
            // Python: float(data.get("cover_page_price", 0.10) or 0.10)
            coverPagePrice = 0.10;
        }

        var colorNode = OptOrTopNode("color_mode");
        var colorMode = NormalizeColorMode(colorNode is null ? null : StringValue(colorNode));
        var collateNode = OptOrTopNode("collate");
        var collate = collateNode is null ? true : BoolLoose(collateNode);
        var pagesPerSheet = NormalizePagesPerSheet(OptOrTopNode("pages_per_sheet"));
        var pptOptionsJson = NormalizePptOptionsJson(OptOrTopNode("ppt_options"));

        task = new CloudPrintTask(
            TaskId: taskId,
            OrderId: ReadInt(root, "order_id"),
            OrderNumber: Top("order_number") ?? string.Empty,
            FileName: Top("file_name") ?? Top("file") ?? string.Empty,
            FileId: Top("file_id") ?? string.Empty,
            Copies: copies,
            Duplex: OptOrTop("duplex") is { Length: > 0 } duplex ? duplex : "on",
            PageRange: OptOrTop("page_range") ?? string.Empty,
            DownloadUrl: fileUrl ?? string.Empty,
            CreatedAt: Top("created_at") ?? string.Empty,
            Source: Top("source") ?? string.Empty,
            SourceMd5: Top("source_md5") ?? string.Empty,
            ImageOrientation: OptOrTop("image_orientation") is { Length: > 0 } orientation ? orientation : "auto",
            SimplexPages: (OptOrTop("simplex_pages") ?? string.Empty).Trim(),
            BlankTailExclude: BoolLoose(options?.TryGetPropertyValue("blank_tail_exclude", out var b1) == true ? b1 : root["blank_tail_exclude"]),
            ServerTs: ReadLong(root, "server_ts") ?? 0,
            RetentionHours: ReadInt(root, "retention_hours") ?? 0,
            AutoPrint: BoolLoose(root["auto_print"]),
            ScheduleMode: Top("schedule_mode") is { Length: > 0 } mode ? mode : "now",
            ScheduledAt: Top("scheduled_at") ?? string.Empty,
            ScheduledTs: ReadLong(root, "scheduled_ts") ?? 0,
            ScheduleFrozen: BoolLoose(root["schedule_frozen"]),
            Remark: Top("remark") ?? string.Empty,
            OwnerName: Top("owner_name") ?? string.Empty,
            IsAdminPrint: BoolLoose(root["is_admin_print"]),
            UploaderIsAdmin: BoolLoose(root["uploader_is_admin"]),
            BoundOwnerName: Top("bound_owner_name") ?? string.Empty,
            DeliveryLocation: Top("delivery_location") ?? string.Empty,
            DeliveryEnabled: BoolLoose(root["delivery_enabled"]),
            Urgency: Top("urgency") is { Length: > 0 } urgency ? urgency : "低",
            CoverPage: BoolLoose(root["cover_page"]),
            CoverPagePrice: coverPagePrice,
            Raw: (JsonObject)root.DeepClone(),
            MdEngine: (OptOrTop("md_engine") ?? "").Trim().ToLowerInvariant() is var md && md is "auto" or "wkhtmltopdf" or "browser" or "pandoc" ? md : "",
            ColorMode: colorMode,
            Collate: collate,
            PagesPerSheet: pagesPerSheet,
            PptOptionsJson: pptOptionsJson);

        return true;
    }

    private static string? StringValue(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<string>(out var text))
        {
            return text;
        }

        if (value.TryGetValue<bool>(out var flag))
        {
            return flag ? "True" : "False";
        }

        return value.ToJsonString().Trim('"');
    }

    private static int? IntValue(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<int>(out var i))
        {
            return i;
        }

        if (value.TryGetValue<long>(out var l))
        {
            return l is >= int.MinValue and <= int.MaxValue ? (int)l : null;
        }

        if (value.TryGetValue<double>(out var d) && !double.IsNaN(d) && !double.IsInfinity(d))
        {
            return (int)d;
        }

        if (value.TryGetValue<bool>(out var b))
        {
            return b ? 1 : 0;
        }

        if (value.TryGetValue<string>(out var text)
            && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static int? ReadInt(JsonObject root, string name) => IntValue(root[name]);

    private static long? ReadLong(JsonObject root, string name)
    {
        if (root[name] is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<long>(out var l)) return l;
        if (value.TryGetValue<int>(out var i)) return i;
        if (value.TryGetValue<double>(out var d) && !double.IsNaN(d) && !double.IsInfinity(d)) return (long)d;
        if (value.TryGetValue<string>(out var text) && long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static double? ReadDouble(JsonObject root, string name)
    {
        if (root[name] is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<double>(out var d)) return d;
        if (value.TryGetValue<int>(out var i)) return i;
        if (value.TryGetValue<long>(out var l)) return l;
        if (value.TryGetValue<string>(out var text) && double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static bool BoolLoose(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return false;
        }

        if (value.TryGetValue<bool>(out var flag)) return flag;
        if (value.TryGetValue<int>(out var i)) return i != 0;
        if (value.TryGetValue<long>(out var l)) return l != 0;
        if (value.TryGetValue<double>(out var d)) return d != 0;
        if (value.TryGetValue<string>(out var text))
        {
            return text.Length > 0 && text is not ("0" or "false" or "False" or "");
        }

        return false;
    }

    private static string NormalizeColorMode(string? value)
    {
        var raw = (value ?? string.Empty).Trim().ToLowerInvariant();
        return raw is "grayscale" or "bw" or "color" ? raw : "grayscale";
    }

    private static int NormalizePagesPerSheet(JsonNode? node)
    {
        var parsed = IntValue(node);
        return parsed is 1 or 2 or 4 or 6 or 8 or 16 ? parsed.Value : 1;
    }

    private static string NormalizePptOptionsJson(JsonNode? node)
    {
        JsonObject? raw = node switch
        {
            JsonObject obj => obj,
            JsonValue value when value.TryGetValue<string>(out var text) => ParsePptOptionsText(text),
            _ => null,
        };
        if (raw is null || raw.Count == 0)
        {
            return "{}";
        }

        var normalized = PptOptions.FromJson(raw);
        return normalized is null ? "{}" : PptOptions.ToJson(normalized).ToJsonString();
    }

    private static JsonObject? ParsePptOptionsText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>print_success 上报数据（实际打印配置；backend 会同步 order_files 的实际份数/单双面/范围/页数/归属/覆盖率）。</summary>
public sealed record CloudTaskSuccessData(
    int Copies,
    string Duplex,
    string PageRange,
    int PageCount,
    string? OwnerName = null,
    bool IsAdminPrint = false,
    JsonNode? Coverage = null,
    string ColorMode = "grayscale",
    bool Collate = true,
    int PagesPerSheet = 1,
    string PptOptionsJson = "{}");

public enum CloudTaskOutcome
{
    Success,
    Failed,
}

public sealed record CloudTaskTerminalRecord(
    int TaskId,
    CloudTaskOutcome Outcome,
    string? Error,
    JsonObject ReportPayload,
    DateTimeOffset At);

/// <summary>
/// print_success / print_fail 载荷构造：不包含/不改写订单 source（硬规矩 5），只带实际打印配置或失败原因。
/// owner_name 为空时省略（对齐 Python）；coverage 存在才附带。
/// </summary>
public static class CloudTaskReportPayloads
{
    public static JsonObject BuildSuccess(int taskId, CloudTaskSuccessData data)
    {
        if (taskId <= 0) throw new ArgumentOutOfRangeException(nameof(taskId));
        ArgumentNullException.ThrowIfNull(data);
        var payload = new JsonObject
        {
            ["task_id"] = taskId,
            ["copies"] = data.Copies,
            ["duplex"] = data.Duplex,
            ["page_range"] = data.PageRange,
            ["page_count"] = data.PageCount,
            ["is_admin_print"] = data.IsAdminPrint,
            ["color_mode"] = NormalizeColorMode(data.ColorMode),
            ["collate"] = data.Collate,
            ["pages_per_sheet"] = NormalizePagesPerSheet(data.PagesPerSheet),
        };
        if (!string.IsNullOrEmpty(data.OwnerName))
        {
            payload["owner_name"] = data.OwnerName;
        }

        if (data.Coverage is not null)
        {
            payload["coverage"] = data.Coverage.DeepClone();
        }

        var pptOptions = NormalizePptOptionsText(data.PptOptionsJson);
        if (pptOptions is not null)
        {
            payload["ppt_options"] = pptOptions;
        }

        return payload;
    }

    private static string NormalizeColorMode(string? value)
    {
        var raw = (value ?? string.Empty).Trim().ToLowerInvariant();
        return raw is "grayscale" or "bw" or "color" ? raw : "grayscale";
    }

    private static int NormalizePagesPerSheet(int value) => value is 1 or 2 or 4 or 6 or 8 or 16 ? value : 1;

    private static JsonObject? NormalizePptOptionsText(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        JsonObject? raw;
        try
        {
            raw = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }

        if (raw is null || raw.Count == 0)
        {
            return null;
        }

        var normalized = PptOptions.FromJson(raw);
        return normalized is null ? null : PptOptions.ToJson(normalized);
    }

    public static JsonObject BuildFailure(int taskId, string error)
    {
        if (taskId <= 0) throw new ArgumentOutOfRangeException(nameof(taskId));
        return new JsonObject
        {
            ["task_id"] = taskId,
            ["error"] = error ?? string.Empty,
        };
    }
}

/// <summary>
/// 云端任务收件箱（单线程安全）：同一 task_id 在 pending / inflight / terminal 任一状态都不再接受第二次，
/// 防止推送与 HTTP 拉取重复下发、断线重连重推造成重复接单/重复打印；终态记录供离线补报/审计。
/// 收件箱只做进程内去重+状态；持久化与离线重放由后续 Outbox/状态库承接。
/// </summary>
public sealed class CloudTaskInbox
{
    private readonly object _gate = new();
    private readonly Dictionary<int, CloudPrintTask> _pending = new();
    private readonly Dictionary<int, CloudPrintTask> _inflight = new();
    private readonly Dictionary<int, CloudTaskTerminalRecord> _terminal = new();

    public event EventHandler<CloudPrintTask>? TaskReceived;

    public int PendingCount { get { lock (_gate) return _pending.Count; } }
    public int InflightCount { get { lock (_gate) return _inflight.Count; } }
    public int TerminalCount { get { lock (_gate) return _terminal.Count; } }

    /// <summary>尝试接收任务；重复（pending/inflight/terminal 任一存在该 task_id）返回 false 且不触发事件。</summary>
    public bool TryAccept(CloudPrintTask task, out string reason)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.TaskId <= 0)
        {
            reason = "invalid-task-id";
            return false;
        }

        lock (_gate)
        {
            if (_pending.ContainsKey(task.TaskId) || _inflight.ContainsKey(task.TaskId) || _terminal.ContainsKey(task.TaskId))
            {
                reason = "duplicate";
                return false;
            }

            _pending[task.TaskId] = task;
            reason = "accepted";
        }

        TaskReceived?.Invoke(this, task);
        return true;
    }

    /// <summary>开始处理：从 pending 移到 inflight。找不到或已在别处处理返回 false。</summary>
    public bool TryBegin(int taskId, out CloudPrintTask? task)
    {
        lock (_gate)
        {
            if (_pending.Remove(taskId, out task))
            {
                _inflight[taskId] = task;
                return true;
            }

            task = null;
            return false;
        }
    }

    /// <summary>查看待处理任务（不移出队列；供下载/界面读取）。</summary>
    public bool TryGetPending(int taskId, out CloudPrintTask? task)
    {
        lock (_gate)
        {
            return _pending.TryGetValue(taskId, out task);
        }
    }

    public IReadOnlyList<CloudPrintTask> SnapshotPending()
    {
        lock (_gate)
        {
            return _pending.Values.ToList();
        }
    }

    /// <summary>从待确认队列移除（例如打回、已取消或暂停退单；不记为 print_success/print_fail 终态）。</summary>
    public bool RemovePending(int taskId)
    {
        lock (_gate)
        {
            return _pending.Remove(taskId);
        }
    }

    /// <summary>按订单号或 order_id 从待确认队列批量移除并返回被移除的 task_id 列表。</summary>
    public IReadOnlyList<int> RemovePendingByOrder(int? orderId, string? orderNumber = null)
    {
        var normNum = (orderNumber ?? "").Trim();
        var removed = new List<int>();
        lock (_gate)
        {
            foreach (var kv in _pending.ToList())
            {
                var t = kv.Value;
                var matchId = orderId is > 0 && t.OrderId == orderId;
                var matchNum = normNum.Length > 0 && string.Equals((t.OrderNumber ?? "").Trim(), normNum, StringComparison.OrdinalIgnoreCase);
                if (matchId || matchNum)
                {
                    _pending.Remove(kv.Key);
                    removed.Add(kv.Key);
                }
            }
        }
        return removed;
    }

    /// <summary>记录成功终态并生成 print_success 载荷；若已终态返回 null（幂等：重复上报不重复生成）。</summary>
    public CloudTaskTerminalRecord? ReportSuccess(int taskId, CloudTaskSuccessData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        lock (_gate)
        {
            if (_terminal.ContainsKey(taskId))
            {
                return null;
            }

            _pending.Remove(taskId);
            _inflight.Remove(taskId);
            var payload = CloudTaskReportPayloads.BuildSuccess(taskId, data);
            var record = new CloudTaskTerminalRecord(taskId, CloudTaskOutcome.Success, null, payload, DateTimeOffset.UtcNow);
            _terminal[taskId] = record;
            return record;
        }
    }

    /// <summary>记录失败终态并生成 print_fail 载荷；若已终态返回 null。</summary>
    public CloudTaskTerminalRecord? ReportFailure(int taskId, string error)
    {
        lock (_gate)
        {
            if (_terminal.ContainsKey(taskId))
            {
                return null;
            }

            _pending.Remove(taskId);
            _inflight.Remove(taskId);
            var payload = CloudTaskReportPayloads.BuildFailure(taskId, error);
            var record = new CloudTaskTerminalRecord(taskId, CloudTaskOutcome.Failed, error, payload, DateTimeOffset.UtcNow);
            _terminal[taskId] = record;
            return record;
        }
    }

    public CloudTaskTerminalRecord? GetTerminal(int taskId)
    {
        lock (_gate)
        {
            return _terminal.TryGetValue(taskId, out var record) ? record : null;
        }
    }

    public IReadOnlyList<CloudTaskTerminalRecord> SnapshotTerminal()
    {
        lock (_gate)
        {
            return _terminal.Values.ToList();
        }
    }
}
