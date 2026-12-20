using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

/// <summary>离线状态同步条目（status_queue.json 的一项；字段名/取值对齐 Python CloudClient._queue_status_sync）。</summary>
public sealed record CloudStatusItem(
    string Qid,
    int OrderId,
    string Status,
    string QueuedAt,
    int? TaskId,
    JsonObject? Payload,
    JsonObject Raw);

public enum CloudStatusSendOutcome
{
    /// <summary>云端已确认/可移除。</summary>
    Delivered,
    /// <summary>业务拒绝（4xx 等）——再重放也无意义，丢弃该条。</summary>
    Rejected,
    /// <summary>离线/5xx/异常——保留条目等下次重放。</summary>
    Retry,
}

public sealed record CloudStatusReplaySummary(int Attempted, int Delivered, int Rejected, int Retried);

/// <summary>
/// 云端离线状态出站队列（status_queue.json；与 Python CloudClient 的队列文件同格式/同路径规则）：
///   · 条目：order_id/status(sent|failed|accepted|abandoned)/queued_at/task_id?/payload?/qid?；未知字段保留；
///   · sent/failed **必须保存原始 payload**（copies/duplex/page_range/page_count/owner_name/is_admin_print/coverage 等），
///     重放时原样发出，绝不只发 task_id（否则账单与实际出纸不符，2026-11-10 B8）；
///   · 原子写；空队列删除文件；超过 MaxItems 丢最旧并报告 dropped；损坏 JSON/非数组改名保留为 .corrupt-<时间> 不静默清空；
///   · ReplayAsync 按条目身份（qid，历史条目退化为四元组）只移除已确认/业务拒绝的条目，保留 Retry；并发入队不被覆盖。
/// </summary>
public sealed class CloudStatusOutbox
{
    public const int DefaultMaxItems = 5000;
    private static readonly HashSet<string> KnownStatuses = new(StringComparer.Ordinal) { "accepted", "abandoned", "sent", "failed" };
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _path;
    private readonly object _gate = new();
    private readonly int _maxItems;
    private readonly Func<DateTime> _clock;

    public CloudStatusOutbox(string path, int maxItems = DefaultMaxItems, Func<DateTime>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (maxItems <= 0) throw new ArgumentOutOfRangeException(nameof(maxItems));
        _path = System.IO.Path.GetFullPath(path);
        _maxItems = maxItems;
        _clock = clock ?? (() => DateTime.Now);
    }

    public string Path => _path;
    public int MaxItems => _maxItems;

    /// <summary>Python paths.pdf_cache_dir()/status_queue.json 的 C# 路径推导（显式 dataDirectory，不碰真实 %APPDATA%）。</summary>
    public static string PathForDataDirectory(string dataDirectory) =>
        System.IO.Path.Combine(System.IO.Path.GetFullPath(dataDirectory), "pdf_cache", "status_queue.json");

    /// <summary>入队一条状态；返回新条目与本次因超上限被丢弃的最旧条数（成功时 dropped=0）。</summary>
    public (CloudStatusItem Item, int Dropped) Enqueue(int orderId, string status, int taskId = 0, JsonObject? payload = null)
    {
        if (!KnownStatuses.Contains(status))
        {
            throw new ArgumentException("未知离线状态：" + status, nameof(status));
        }

        var now = _clock();
        var qid = Guid.NewGuid().ToString("N");
        var raw = new JsonObject
        {
            ["order_id"] = orderId,
            ["status"] = status,
            ["queued_at"] = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            ["qid"] = qid,
        };
        if (taskId != 0)
        {
            raw["task_id"] = taskId;
        }

        if (payload is not null && payload.Count > 0)
        {
            raw["payload"] = payload.DeepClone();
        }

        lock (_gate)
        {
            var queue = ReadRawLocked();
            queue.Add(raw);
            var dropped = 0;
            if (queue.Count > _maxItems)
            {
                dropped = queue.Count - _maxItems;
                queue.RemoveRange(0, dropped);
            }

            WriteRawLocked(queue);
            return (ParseItem(raw)!, dropped);
        }
    }

    public IReadOnlyList<CloudStatusItem> ReadAll()
    {
        lock (_gate)
        {
            return ReadRawLocked().Select(ParseItem).Where(i => i is not null).Select(i => i!).ToList();
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return ReadRawLocked().Count;
            }
        }
    }

    /// <summary>按条目身份移除（qid；历史无 qid 条目用 order_id/status/task_id/queued_at 四元组）。返回是否移除。</summary>
    public bool Remove(CloudStatusItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_gate)
        {
            var queue = ReadRawLocked();
            var index = queue.FindIndex(raw => ItemKey(raw) == ItemKey(item.Raw));
            if (index < 0)
            {
                return false;
            }

            queue.RemoveAt(index);
            WriteRawLocked(queue);
            return true;
        }
    }

    /// <summary>
    /// 重放：对当前快照逐条调用 <paramref name="send"/>；Delivered/Rejected 移除，Retry 保留。
    /// 每移除一条都重新读盘写回，避免重放期间新入队的条目被旧快照覆盖；回调抛非取消异常按 Retry 处理。
    /// </summary>
    public async Task<CloudStatusReplaySummary> ReplayAsync(
        Func<CloudStatusItem, CancellationToken, Task<CloudStatusSendOutcome>> send,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(send);
        var snapshot = ReadAll();
        var delivered = 0;
        var rejected = 0;
        var retried = 0;
        foreach (var item in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CloudStatusSendOutcome outcome;
            try
            {
                outcome = await send(item, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                outcome = CloudStatusSendOutcome.Retry;
            }

            if (outcome == CloudStatusSendOutcome.Retry)
            {
                retried++;
                continue;
            }

            if (Remove(item))
            {
                if (outcome == CloudStatusSendOutcome.Delivered) delivered++;
                else rejected++;
            }
            else
            {
                retried++;
            }
        }

        return new CloudStatusReplaySummary(snapshot.Count, delivered, rejected, retried);
    }

    /// <summary>删除已同步完的空队列文件（写空队列时调用）；不存在/删除失败忽略。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            WriteRawLocked(new List<JsonObject>());
        }
    }

    public static string? ItemKey(JsonObject raw)
    {
        var qid = raw["qid"] is JsonValue qv && qv.TryGetValue<string>(out var q) && !string.IsNullOrWhiteSpace(q) ? q : null;
        if (qid is not null) return qid;
        var order = raw["order_id"]?.ToJsonString() ?? "null";
        var status = raw["status"]?.ToJsonString() ?? "null";
        var task = raw["task_id"]?.ToJsonString() ?? "null";
        var queued = raw["queued_at"]?.ToJsonString() ?? "null";
        return string.Join("|", order, status, task, queued);
    }

    private List<JsonObject> ReadRawLocked()
    {
        if (!File.Exists(_path))
        {
            return new List<JsonObject>();
        }

        string text;
        try
        {
            text = File.ReadAllText(_path, Encoding.UTF8);
        }
        catch (IOException)
        {
            return new List<JsonObject>();
        }

        try
        {
            if (JsonNode.Parse(text) is not JsonArray array)
            {
                throw new JsonException("status_queue 根不是数组");
            }

            var list = new List<JsonObject>();
            foreach (var node in array)
            {
                if (node is JsonObject obj)
                {
                    list.Add((JsonObject)obj.DeepClone());
                }
            }

            return list;
        }
        catch (JsonException)
        {
            QuarantineCorruptLocked();
            return new List<JsonObject>();
        }
    }

    private void QuarantineCorruptLocked()
    {
        try
        {
            var corrupt = _path + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            if (File.Exists(corrupt))
            {
                corrupt += "-" + Guid.NewGuid().ToString("N")[..6];
            }

            File.Move(_path, corrupt, overwrite: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 改名失败保留原文件；调用方本次从空队列继续（与 Python 同口径）。
        }
    }

    private void WriteRawLocked(List<JsonObject> queue)
    {
        if (queue.Count == 0)
        {
            try
            {
                if (File.Exists(_path)) File.Delete(_path);
            }
            catch (IOException)
            {
            }

            return;
        }

        var directory = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var array = new JsonArray();
        foreach (var item in queue)
        {
            array.Add(item.DeepClone());
        }

        var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, array.ToJsonString(WriteOptions), new UTF8Encoding(false));
            File.Move(tmp, _path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch (IOException)
            {
            }
        }
    }

    private static CloudStatusItem? ParseItem(JsonObject raw)
    {
        var status = raw["status"] is JsonValue sv && sv.TryGetValue<string>(out var s) ? s : "";
        if (string.IsNullOrEmpty(status))
        {
            return null;
        }

        var orderId = ReadInt(raw["order_id"]);
        int? taskId = raw.TryGetPropertyValue("task_id", out var tn) ? ReadInt(tn) : null;
        var queuedAt = raw["queued_at"] is JsonValue qv && qv.TryGetValue<string>(out var q) ? q : "";
        var qid = raw["qid"] is JsonValue qidv && qidv.TryGetValue<string>(out var qidText) && !string.IsNullOrWhiteSpace(qidText)
            ? qidText
            : ItemKey(raw) ?? "";
        var payload = raw["payload"] is JsonObject po ? (JsonObject)po.DeepClone() : null;
        return new CloudStatusItem(qid, orderId, status, queuedAt, taskId, payload, (JsonObject)raw.DeepClone());
    }

    private static int ReadInt(JsonNode? node)
    {
        if (node is not JsonValue value) return 0;
        if (value.TryGetValue<int>(out var i)) return i;
        if (value.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
        if (value.TryGetValue<double>(out var d) && !double.IsNaN(d) && !double.IsInfinity(d)) return (int)d;
        if (value.TryGetValue<string>(out var text) && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return 0;
    }
}
