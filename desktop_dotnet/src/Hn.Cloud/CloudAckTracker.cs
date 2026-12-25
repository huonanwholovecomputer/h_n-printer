using System.Globalization;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

public sealed record CloudAckTimeout(int TaskId, string Status, JsonObject Payload, DateTimeOffset RegisteredAt);

/// <summary>
/// print_success/print_fail 等云端回执的待确认登记（对齐 Python CloudClient._pending_ack）：
///   · Register(taskId, sent|failed, payload) → 记录时间与截止时间（默认 15s，ACK_TIMEOUT_SEC）；
///   · Acknowledge / TryAcknowledgeFromEvent（print_success_ack / print_fail_ack 事件）→ 清除；
///   · Sweep(now) → 返回已超时条目并按 taskId 移除；由调用方（CloudStatusReporter）转入离线 outbox 原样重放；
///   · 同一 taskId 再次 Register 覆盖并重置截止时间/最新 payload；Sweep 基于当前登记项判断，旧截止点不会误伤新登记；
///   · 线程安全；时间可注入，单测无需真实等待 15s。
/// </summary>
public sealed class CloudAckTracker
{
    private sealed record Pending(string Status, JsonObject Payload, DateTimeOffset RegisteredAt, DateTimeOffset Deadline);
    private readonly object _gate = new();
    private readonly Dictionary<int, Pending> _pending = new();
    private readonly Func<DateTimeOffset> _clock;

    public TimeSpan Timeout { get; }

    public CloudAckTracker(TimeSpan? timeout = null, Func<DateTimeOffset>? clock = null)
    {
        Timeout = timeout ?? TimeSpan.FromSeconds(15);
        if (Timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public bool Register(int taskId, string status, JsonObject? payload)
    {
        if (taskId <= 0) throw new ArgumentOutOfRangeException(nameof(taskId));
        if (status is not ("sent" or "failed")) throw new ArgumentException("待确认回执只支持 sent/failed", nameof(status));
        var now = _clock();
        lock (_gate)
        {
            _pending[taskId] = new Pending(status, (JsonObject)(payload?.DeepClone() ?? new JsonObject()), now, now + Timeout);
        }

        return true;
    }

    public bool Acknowledge(int taskId)
    {
        lock (_gate)
        {
            return _pending.Remove(taskId);
        }
    }

    /// <summary>识别 print_success_ack / print_fail_ack 事件并清除对应 taskId 的待确认登记。返回该事件是否为 ack 类型。</summary>
    public bool TryAcknowledgeFromEvent(RealtimeEvent? realtimeEvent, out int taskId)
    {
        taskId = 0;
        if (realtimeEvent is null)
        {
            return false;
        }

        var isAck = realtimeEvent.Name is "print_success_ack" or "print_fail_ack";
        var ok = true;
        if (!isAck && realtimeEvent.Name == "ack")
        {
            // C# Hn.Backend 原生帧：{type:"ack", event:"print_success"|"print_fail", task_id, ok, ...}
            // （字段在根上；NativeWebSocketChannel 把无 payload 的根对象整体作为 Payload）。
            var payload = realtimeEvent.Payload as JsonObject;
            var ackEvent = payload?["event"] is JsonValue ev && ev.TryGetValue<string>(out var name) ? name : "";
            if (ackEvent is not ("print_success" or "print_fail"))
            {
                return false;
            }

            isAck = true;
            if (payload?["ok"] is JsonValue okValue && okValue.TryGetValue<bool>(out var okFlag))
            {
                ok = okFlag;
            }
        }

        if (!isAck)
        {
            return false;
        }

        taskId = ReadTaskId(realtimeEvent.Payload);
        if (taskId > 0 && ok)
        {
            Acknowledge(taskId);
        }

        return true;
    }

    /// <summary>取出并移除所有已到/超过截止时间的登记（now >= Deadline 即超时）。</summary>
    public IReadOnlyList<CloudAckTimeout> Sweep(DateTimeOffset? now = null)
    {
        var current = now ?? _clock();
        lock (_gate)
        {
            var expired = new List<CloudAckTimeout>();
            foreach (var pair in _pending.ToList())
            {
                if (current >= pair.Value.Deadline)
                {
                    _pending.Remove(pair.Key);
                    expired.Add(new CloudAckTimeout(pair.Key, pair.Value.Status, (JsonObject)pair.Value.Payload.DeepClone(), pair.Value.RegisteredAt));
                }
            }

            return expired;
        }
    }

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count;
            }
        }
    }

    public bool TryGetPending(int taskId, out string? status, out DateTimeOffset? deadline)
    {
        lock (_gate)
        {
            if (_pending.TryGetValue(taskId, out var pending))
            {
                status = pending.Status;
                deadline = pending.Deadline;
                return true;
            }
        }

        status = null;
        deadline = null;
        return false;
    }

    private static int ReadTaskId(JsonNode? payload)
    {
        if (payload is not JsonObject obj || obj["task_id"] is not JsonValue value)
        {
            return 0;
        }

        if (value.TryGetValue<int>(out var i)) return i;
        if (value.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
        if (value.TryGetValue<string>(out var text) && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return 0;
    }
}

public enum CloudReportResult
{
    /// <summary>已通过实时通道发送，等待云端 ack（超时由 Sweep 转离线队列）。</summary>
    SentPendingAck,
    /// <summary>离线/发送失败，已写入离线状态 outbox（payload 完整，重连后重放）。</summary>
    QueuedOffline,
}

public sealed record CloudReportSubmission(CloudReportResult Result, JsonObject Payload, string? Error = null);

/// <summary>
/// 云端打印结果上报协调器（对齐 Python report_success/report_fail + _register_pending_ack + _check_ack_timeout）：
///   · 在线：调用实时发送回调（print_success / print_fail + 完整实际打印配置 payload），发送返回 true → 登记待 ack；
///     发送返回 false 或抛非取消异常 → 立即写 outbox（payload 原样）；
///   · 离线：直接写 outbox（status=sent/failed、order_id=0、task_id、完整 payload）；
///   · HandleEvent：print_success_ack / print_fail_ack → 清除待确认；
///   · Sweep(now)：取出超时登记并转 outbox（payload 原样、task_id保留）；返回本次转入条数；
///   · ack 事件/回调由上层事件循环驱动；本类不做真实 sleep。Payload 不含/不改写订单 source（硬规矩 5）。
/// </summary>
public sealed class CloudStatusReporter
{
    private readonly CloudStatusOutbox _outbox;
    private readonly CloudAckTracker _tracker;
    private readonly Func<string, int, JsonObject, CancellationToken, Task<bool>> _sendEvent;

    public CloudStatusReporter(
        CloudStatusOutbox outbox,
        CloudAckTracker tracker,
        Func<string, int, JsonObject, CancellationToken, Task<bool>> sendEvent)
    {
        _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
        _sendEvent = sendEvent ?? throw new ArgumentNullException(nameof(sendEvent));
    }

    public CloudAckTracker Tracker => _tracker;
    public CloudStatusOutbox Outbox => _outbox;

    public Task<CloudReportSubmission> ReportSuccessAsync(int taskId, CloudTaskSuccessData data, bool connected, CancellationToken cancellationToken = default) =>
        ReportAsync(taskId, "sent", "print_success", CloudTaskReportPayloads.BuildSuccess(taskId, data), connected, cancellationToken);

    public Task<CloudReportSubmission> ReportFailureAsync(int taskId, string error, bool connected, CancellationToken cancellationToken = default) =>
        ReportAsync(taskId, "failed", "print_fail", CloudTaskReportPayloads.BuildFailure(taskId, error), connected, cancellationToken);

    private async Task<CloudReportSubmission> ReportAsync(int taskId, string status, string eventName, JsonObject payload, bool connected, CancellationToken cancellationToken)
    {
        string? sendError = null;
        if (connected)
        {
            bool sent;
            try
            {
                sent = await _sendEvent(eventName, taskId, payload, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                sent = false;
                sendError = exception.Message;
            }

            if (sent)
            {
                _tracker.Register(taskId, status, payload);
                return new CloudReportSubmission(CloudReportResult.SentPendingAck, payload, null);
            }
        }

        _outbox.Enqueue(0, status, taskId, payload);
        return new CloudReportSubmission(CloudReportResult.QueuedOffline, payload, sendError);
    }

    /// <summary>处理实时事件：ack 事件清除待确认登记。返回是否已处理（事件为 ack 类型）。</summary>
    public bool HandleEvent(RealtimeEvent? realtimeEvent) => _tracker.TryAcknowledgeFromEvent(realtimeEvent, out _);

    /// <summary>把超时未回执的登记按原 payload 转入离线 outbox；返回转入条数。</summary>
    public int Sweep(DateTimeOffset? now = null)
    {
        var timeouts = _tracker.Sweep(now);
        foreach (var timeout in timeouts)
        {
            _outbox.Enqueue(0, timeout.Status, timeout.TaskId, timeout.Payload);
        }

        return timeouts.Count;
    }
}
