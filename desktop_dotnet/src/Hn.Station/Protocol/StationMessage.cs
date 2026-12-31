using System.Globalization;
using System.Text.Json.Nodes;

namespace Hn.Station;

/// <summary>
/// 请求 / 响应 / 推送的统一信封（云端 ↔ 站点）。
/// 未知顶层字段收进 <see cref="Extra"/>，重编码时原样带回（前向兼容）。
/// </summary>
public sealed class StationMessage
{
    private static readonly HashSet<string> MessageKeys = new(StringComparer.Ordinal)
    {
        "v", "kind", "t", "id", "ref", "ts", "seq", "batch_id", "station_id", "data",
    };

    private string _type = "";
    private string _kind = StationKinds.Push;
    private int _version = StationProtocol.Version;
    private string _messageId = StationIds.NewMessageId();
    private string _ref = "";
    private double _ts = StationProtocol.NowTs();
    private int? _seq;
    private string _batchId = "";
    private string _stationId = "";
    private JsonObject _data = new();
    private JsonObject _extra = new();

    public StationMessage()
    {
    }

    public StationMessage(
        string type,
        string kind = StationKinds.Push,
        int version = StationProtocol.Version,
        string messageId = "",
        string refId = "",
        double ts = 0,
        int? seq = null,
        string batchId = "",
        string stationId = "",
        JsonObject? data = null,
        JsonObject? extra = null)
    {
        Type = type;
        Kind = kind;
        Version = version;
        MessageId = messageId;
        RefId = refId;
        Ts = ts;
        Seq = seq;
        BatchId = batchId;
        StationId = stationId;
        Data = data ?? new JsonObject();
        Extra = extra ?? new JsonObject();
    }

    public string Type
    {
        get => _type;
        set
        {
            if (string.IsNullOrEmpty(value))
            {
                throw new ProtocolException(StationProtocolCodes.BadMessage, "消息缺少事件名 t");
            }
            _type = value;
        }
    }

    public string Kind
    {
        get => _kind;
        set
        {
            if (value is null || !StationKinds.All.Contains(value))
            {
                throw new ProtocolException(StationProtocolCodes.BadMessage, $"未知消息类别 '{value ?? "null"}'");
            }
            _kind = value;
        }
    }

    public int Version
    {
        get => _version;
        set
        {
            StationProtocol.CheckVersion(value);
            _version = value;
        }
    }

    public string MessageId
    {
        get => _messageId;
        set => _messageId = string.IsNullOrEmpty(value) ? StationIds.NewMessageId() : value;
    }

    public string Ref
    {
        get => _ref;
        set => _ref = value ?? "";
    }

    /// <summary>兼容构造参数名 refId；语义同 <see cref="Ref"/>。</summary>
    public string RefId
    {
        get => _ref;
        set => _ref = value ?? "";
    }

    /// <summary>epoch 秒；写入 0 会替换为当前时间。</summary>
    public double Ts
    {
        get => _ts;
        set => _ts = value == 0 ? StationProtocol.NowTs() : value;
    }

    public int? Seq
    {
        get => _seq;
        set
        {
            if (value is < 0 or > StationProtocol.MaxSeq)
            {
                throw new ProtocolException(StationProtocolCodes.BadMessage, "seq 越界");
            }
            _seq = value;
        }
    }

    public string BatchId
    {
        get => _batchId;
        set => _batchId = value ?? "";
    }

    public string StationId
    {
        get => _stationId;
        set => _stationId = value ?? "";
    }

    public JsonObject Data
    {
        get => _data;
        set => _data = value is null ? new JsonObject() : (JsonObject)value.DeepClone();
    }

    public JsonObject Extra
    {
        get => _extra;
        set => _extra = value is null ? new JsonObject() : (JsonObject)value.DeepClone();
    }

    public bool IsNewerVersion => _version > StationProtocol.Version;

    public bool HasUnknownFields => _extra.Count > 0;

    /// <summary>收到「本端还不认识」的内容：更新版本 / 未知字段 / 未知事件。</summary>
    public bool ForwardCompatible => IsNewerVersion || HasUnknownFields || !StationEvents.IsKnown(_type);

    public string? Direction => StationEvents.DirectionFor(_type);

    public JsonObject ToJsonObject()
    {
        if (string.IsNullOrEmpty(_type))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "消息缺少事件名 t");
        }
        var obj = new JsonObject
        {
            ["v"] = _version,
            ["kind"] = _kind,
            ["t"] = _type,
            ["id"] = _messageId,
            ["ts"] = _ts,
        };
        if (!string.IsNullOrEmpty(_ref)) obj["ref"] = _ref;
        if (_seq is not null) obj["seq"] = _seq.Value;
        if (!string.IsNullOrEmpty(_batchId)) obj["batch_id"] = _batchId;
        if (!string.IsNullOrEmpty(_stationId)) obj["station_id"] = _stationId;
        obj["data"] = _data.DeepClone();
        foreach (var kv in _extra)
        {
            if (!obj.ContainsKey(kv.Key))
            {
                obj[kv.Key] = kv.Value?.DeepClone();
            }
        }
        return obj;
    }

    public static StationMessage FromJsonObject(JsonObject? obj, bool strict = false)
    {
        if (obj is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "消息必须是 JSON 对象");
        }
        if (!obj.TryGetPropertyValue("v", out var versionNode))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "缺少版本字段 v");
        }
        if (!JsonNodeHelpers.TryGetInt(versionNode, out var version))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "版本 v 必须是整数");
        }
        StationProtocol.CheckVersion(version, strict);

        if (!obj.TryGetPropertyValue("t", out var typeNode) ||
            !JsonNodeHelpers.TryGetString(typeNode, out var eventType) ||
            string.IsNullOrEmpty(eventType))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "缺少事件名 t");
        }
        if (strict && !StationEvents.IsKnown(eventType))
        {
            throw new ProtocolException(StationProtocolCodes.UnknownEvent, $"未知事件 '{eventType}'");
        }

        var kind = StationKinds.Push;
        if (obj.TryGetPropertyValue("kind", out var kindNode))
        {
            if (!JsonNodeHelpers.TryGetString(kindNode, out kind) || !StationKinds.All.Contains(kind))
            {
                throw new ProtocolException(StationProtocolCodes.BadMessage, $"未知消息类别 '{kindNode}'");
            }
        }

        var messageId = "";
        if (obj.TryGetPropertyValue("id", out var idNode) &&
            !JsonNodeHelpers.TryGetString(idNode, out messageId))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "id 必须是字符串");
        }
        var refId = "";
        if (obj.TryGetPropertyValue("ref", out var refNode) &&
            !JsonNodeHelpers.TryGetString(refNode, out refId))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "ref 必须是字符串");
        }

        var ts = 0.0;
        if (obj.TryGetPropertyValue("ts", out var tsNode))
        {
            if (!JsonNodeHelpers.TryGetDouble(tsNode, out ts))
            {
                throw new ProtocolException(StationProtocolCodes.BadMessage, "ts 必须是数字");
            }
        }

        int? seq = null;
        if (obj.TryGetPropertyValue("seq", out var seqNode) && seqNode is not null)
        {
            if (!JsonNodeHelpers.TryGetInt(seqNode, out var seqValue))
            {
                throw new ProtocolException(StationProtocolCodes.BadMessage, "seq 必须是整数");
            }
            if (seqValue < 0 || seqValue > StationProtocol.MaxSeq)
            {
                throw new ProtocolException(StationProtocolCodes.BadMessage, "seq 越界");
            }
            seq = seqValue;
        }

        var batchId = "";
        if (obj.TryGetPropertyValue("batch_id", out var batchNode) &&
            !JsonNodeHelpers.TryGetString(batchNode, out batchId))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "batch_id 必须是字符串");
        }
        var stationId = "";
        if (obj.TryGetPropertyValue("station_id", out var stationNode) &&
            !JsonNodeHelpers.TryGetString(stationNode, out stationId))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "station_id 必须是字符串");
        }

        JsonObject data = new();
        if (obj.TryGetPropertyValue("data", out var dataNode) && dataNode is not null)
        {
            if (dataNode is not JsonObject dataObj)
            {
                throw new ProtocolException(StationProtocolCodes.BadMessage, "data 必须是对象");
            }
            data = (JsonObject)dataObj.DeepClone();
        }

        var extra = new JsonObject();
        foreach (var kv in obj)
        {
            if (!MessageKeys.Contains(kv.Key))
            {
                extra[kv.Key] = kv.Value?.DeepClone();
            }
        }

        return new StationMessage
        {
            Type = eventType,
            Kind = kind,
            Version = version,
            MessageId = messageId,
            RefId = refId,
            Ts = ts,
            Seq = seq,
            BatchId = batchId,
            StationId = stationId,
            Data = data,
            Extra = extra,
        };
    }

    public static StationMessage FromJson(string text, bool strict = false) =>
        StationProtocolCodec.DecodeMessage(text, strict);

    public StationMessage Validate(bool requireStationId = false) =>
        StationMessageValidation.ValidateMessage(this, requireStationId);
}

/// <summary>消息语义校验：版本、类别、批次/站点字段、格式与体积。</summary>
public static class StationMessageValidation
{
    public static StationMessage ValidateMessage(
        StationMessage? message,
        bool requireStationId = false,
        bool? requireBatchId = null,
        int? maxBytes = null)
    {
        if (message is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "validate_message 需要 Message");
        }
        StationProtocol.CheckVersion(message.Version);
        if (!StationKinds.All.Contains(message.Kind))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, $"未知消息类别 '{message.Kind}'");
        }
        if (string.IsNullOrEmpty(message.Type))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "事件名必须是非空字符串");
        }

        var needBatch = requireBatchId ?? StationEvents.RequiresBatch.Contains(message.Type);
        if (needBatch)
        {
            if (string.IsNullOrEmpty(message.BatchId))
            {
                throw new ProtocolException(
                    StationProtocolCodes.BadMessage,
                    $"事件 {message.Type} 必须带 batch_id（§7.1）");
            }
            StationIds.ValidateBatchId(message.BatchId);
        }
        else if (!string.IsNullOrEmpty(message.BatchId))
        {
            StationIds.ValidateBatchId(message.BatchId);
        }

        if (requireStationId && string.IsNullOrEmpty(message.StationId))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "消息必须带 station_id（§7.1）");
        }
        if (!string.IsNullOrEmpty(message.StationId))
        {
            StationIds.ValidateStationId(message.StationId);
        }

        if (message.Data is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "data 必须是对象");
        }

        if (maxBytes is not null)
        {
            var size = StationProtocolCodec.EncodeBytes(message).Length;
            if (size > maxBytes.Value)
            {
                throw new ProtocolException(
                    StationProtocolCodes.FrameTooLarge,
                    $"消息 {size} 字节 > 上限 {maxBytes.Value}");
            }
        }
        return message;
    }
}

/// <summary>消息构造器与指令校验（对应 Python build_* / validate_* / command_*）。</summary>
public static class ProtocolMessages
{
    public static StationMessage BuildMessage(
        string eventType,
        string kind = StationKinds.Push,
        JsonObject? data = null,
        string batchId = "",
        string stationId = "",
        string messageId = "",
        string refId = "",
        int? seq = null,
        double? ts = null,
        JsonObject? extra = null)
    {
        if (string.IsNullOrEmpty(eventType))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "事件名必须是非空字符串");
        }
        return new StationMessage
        {
            Type = eventType,
            Kind = kind,
            Version = StationProtocol.Version,
            MessageId = messageId,
            RefId = refId,
            Ts = ts ?? StationProtocol.NowTs(),
            Seq = seq,
            BatchId = batchId,
            StationId = stationId,
            Data = data ?? new JsonObject(),
            Extra = extra ?? new JsonObject(),
        };
    }

    public static StationMessage BuildPush(
        string eventType,
        JsonObject? data = null,
        string batchId = "",
        string stationId = "",
        string messageId = "",
        double? ts = null,
        JsonObject? extra = null) =>
        BuildMessage(eventType, StationKinds.Push, data, batchId, stationId, messageId, "", null, ts, extra);

    public static StationMessage BuildRequest(
        string eventType,
        JsonObject? data = null,
        string? refId = null,
        string batchId = "",
        string stationId = "",
        string messageId = "",
        int? seq = null,
        double? ts = null,
        JsonObject? extra = null) =>
        BuildMessage(eventType, StationKinds.Request, data, batchId, stationId, messageId, refId ?? "", seq, ts, extra);

    public static StationMessage BuildResponse(
        string requestType,
        string refId,
        JsonObject? data = null,
        bool ok = true,
        string? code = null,
        string message = "",
        string? batchId = null,
        string? stationId = null,
        string messageId = "",
        double? ts = null,
        JsonObject? extra = null)
    {
        if (string.IsNullOrEmpty(requestType))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "无法从请求推导响应事件名");
        }
        var responseType = requestType.EndsWith("_ack", StringComparison.Ordinal)
            ? requestType
            : requestType + "_ack";
        return BuildResponseCore(
            responseType, refId, data, ok, code, message, batchId ?? "", stationId ?? "",
            messageId, ts, extra);
    }

    public static StationMessage BuildResponse(
        StationMessage request,
        JsonObject? data = null,
        bool ok = true,
        string? code = null,
        string message = "",
        string? eventType = null,
        string? batchId = null,
        string? stationId = null,
        string messageId = "",
        double? ts = null,
        JsonObject? extra = null)
    {
        if (request is null || string.IsNullOrEmpty(request.Type))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "build_response 需要 Message 或请求 id");
        }
        var responseType = eventType ?? request.Type + "_ack";
        return BuildResponseCore(
            responseType, request.MessageId, data, ok, code, message,
            batchId ?? request.BatchId, stationId ?? request.StationId,
            messageId, ts, extra);
    }

    public static StationMessage BuildErrorResponse(
        string requestType,
        string refId,
        string code,
        string message = "",
        string? batchId = null,
        string? stationId = null,
        string messageId = "",
        double? ts = null,
        JsonObject? extra = null)
    {
        StationErrorCodes.Validate(code);
        return BuildResponse(
            requestType, refId, null, false, code, message ?? "",
            batchId, stationId, messageId, ts, extra);
    }

    public static StationMessage BuildErrorResponse(
        StationMessage request,
        string code,
        string message = "",
        string? eventType = null,
        string? batchId = null,
        string? stationId = null,
        string messageId = "",
        double? ts = null,
        JsonObject? extra = null)
    {
        StationErrorCodes.Validate(code);
        return BuildResponse(
            request, null, false, code, message ?? "", eventType,
            batchId, stationId, messageId, ts, extra);
    }

    private static StationMessage BuildResponseCore(
        string responseType,
        string requestId,
        JsonObject? data,
        bool ok,
        string? code,
        string message,
        string batchId,
        string stationId,
        string messageId,
        double? ts,
        JsonObject? extra)
    {
        if (string.IsNullOrEmpty(requestId))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "请求缺少 id，无法响应");
        }
        var payload = data is null ? new JsonObject() : (JsonObject)data.DeepClone();
        foreach (var reserved in new[] { "success", "code", "message" })
        {
            if (payload.ContainsKey(reserved))
            {
                throw new ProtocolException(StationProtocolCodes.BadMessage, $"响应 data 不能预置 '{reserved}'");
            }
        }
        payload["success"] = ok;
        if (ok)
        {
            if (!string.IsNullOrEmpty(message)) payload["message"] = message;
        }
        else
        {
            if (code is null)
            {
                throw new ProtocolException(StationProtocolCodes.BadMessage, "失败响应必须带 code");
            }
            StationErrorCodes.Validate(code);
            payload["code"] = code;
            payload["message"] = message ?? "";
        }
        return BuildMessage(
            responseType, StationKinds.Response, payload, batchId, stationId,
            messageId, requestId, null, ts, extra);
    }

    public static StationMessage ValidateMessage(
        StationMessage? message,
        bool requireStationId = false,
        bool? requireBatchId = null,
        int? maxBytes = null) =>
        StationMessageValidation.ValidateMessage(message, requireStationId, requireBatchId, maxBytes);

    /// <summary>校验消息方向；expected 非空时要求与事件方向一致。返回事件方向。</summary>
    public static string ValidateDirection(StationMessage message, string? expected = null)
    {
        if (message is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "validate_direction 需要 Message");
        }
        var direction = StationEvents.DirectionFor(message.Type)
            ?? throw new ProtocolException(StationProtocolCodes.UnknownEvent, $"未知事件 '{message.Type}'");
        if (expected is not null && !string.Equals(direction, expected, StringComparison.Ordinal))
        {
            throw new ProtocolException(
                StationProtocolCodes.BadMessage,
                $"事件 {message.Type} 方向应为 {expected}，实际 {direction}");
        }
        return direction;
    }

    public static double CommandTtl(string? commandType)
    {
        if (commandType is null || !StationCommands.Ttl.TryGetValue(commandType, out var ttl))
        {
            throw new ProtocolException(StationProtocolCodes.UnknownCommand, $"未知指令类型 '{commandType ?? "null"}'");
        }
        return ttl;
    }

    public static double CommandExpiresAt(string? commandType, double issuedAt)
    {
        if (double.IsNaN(issuedAt) || double.IsInfinity(issuedAt))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "issued_at 必须是数字");
        }
        return issuedAt + CommandTtl(commandType);
    }

    public static bool IsQueueable(string? commandType)
    {
        CommandTtl(commandType); // 未知类型直接抛
        return commandType is not null && StationCommands.Queueable.Contains(commandType);
    }

    /// <summary>
    /// 校验一条面板指令，返回剩余有效期（秒）。
    /// 过期（超出 ±容差）→ EXPIRED；过期时刻明显超出 TTL（时钟偏差过大）→ CLOCK_SKEW。
    /// </summary>
    public static double ValidateCommand(JsonObject? command, double? now = null, double? tolerance = null)
    {
        if (command is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "指令必须是对象");
        }
        JsonNode? typeNode = null;
        if (!command.TryGetPropertyValue("type", out typeNode))
        {
            command.TryGetPropertyValue("t", out typeNode);
        }
        string? commandType = JsonNodeHelpers.TryGetString(typeNode, out var parsedType) ? parsedType : null;
        var ttl = CommandTtl(commandType);

        string? cmdId = null;
        if (command.TryGetPropertyValue("cmd_id", out var cmdNode) &&
            JsonNodeHelpers.TryGetString(cmdNode, out var parsedCmdId))
        {
            cmdId = parsedCmdId;
        }
        StationIds.ValidateCommandId(cmdId);

        if (!command.TryGetPropertyValue("expires_at", out var expiresNode) ||
            !JsonNodeHelpers.TryGetDouble(expiresNode, out var expiresAt))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "指令缺少数字 expires_at");
        }

        var current = now ?? StationProtocol.NowTs();
        var allowed = tolerance ?? StationProtocol.ClockSkewTolerance;
        var remaining = expiresAt - current;

        if (remaining > ttl + allowed)
        {
            throw new ProtocolException(
                StationErrorCodes.ClockSkew,
                string.Format(CultureInfo.InvariantCulture, "时钟偏差过大（剩余 {0:F1}s > TTL {1:F0}s）", remaining, ttl));
        }
        if (remaining < -allowed)
        {
            throw new ProtocolException(
                StationErrorCodes.Expired,
                string.Format(CultureInfo.InvariantCulture, "指令已过期 {0:F1}s", -remaining));
        }
        return remaining;
    }
}

/// <summary>进程内有界幂等缓存：claim 判新 / 重放 / 同键不同负载（冲突）；满容量丢最旧。</summary>
public sealed class IdempotencyCache
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string?> _fingerprints = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonNode?> _results = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();

    public IdempotencyCache(int maxEntries = StationProtocol.OutboxMaxEntries)
    {
        if (maxEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "max_entries 必须是正整数");
        }
        MaxEntries = maxEntries;
    }

    public int MaxEntries { get; }

    public int Count
    {
        get
        {
            lock (_gate) return _fingerprints.Count;
        }
    }

    /// <summary>返回 ClaimNew / ClaimReplay / ClaimConflict。</summary>
    public string Claim(string key, string? fingerprint = null)
    {
        if (string.IsNullOrEmpty(key))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "幂等键必须是非空字符串");
        }
        lock (_gate)
        {
            if (_fingerprints.TryGetValue(key, out var stored))
            {
                if (fingerprint is not null && stored is not null &&
                    !string.Equals(fingerprint, stored, StringComparison.Ordinal))
                {
                    return StationProtocol.ClaimConflict;
                }
                return StationProtocol.ClaimReplay;
            }
            _fingerprints[key] = fingerprint;
            _order.AddLast(key);
            Trim();
            return StationProtocol.ClaimNew;
        }
    }

    public void StoreResult(string key, JsonNode? result)
    {
        lock (_gate)
        {
            if (key is null || !_fingerprints.ContainsKey(key))
            {
                throw new KeyNotFoundException(key ?? "");
            }
            _results[key] = result?.DeepClone();
        }
    }

    public JsonNode? GetResult(string key)
    {
        lock (_gate)
        {
            return _results.TryGetValue(key, out var result) ? result?.DeepClone() : null;
        }
    }

    public bool Seen(string key)
    {
        lock (_gate)
        {
            return key is not null && _fingerprints.ContainsKey(key);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _fingerprints.Clear();
            _results.Clear();
            _order.Clear();
        }
    }

    private void Trim()
    {
        while (_fingerprints.Count > MaxEntries && _order.First is not null)
        {
            var oldest = _order.First.Value;
            _order.RemoveFirst();
            _fingerprints.Remove(oldest);
            _results.Remove(oldest);
        }
    }
}
