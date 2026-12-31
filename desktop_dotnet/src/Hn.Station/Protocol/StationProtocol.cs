using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Hn.Station;

/// <summary>
/// 常驻打印终端（station）协议常量（与 Python local_print_tool/station/protocol.py 对齐）。
/// 字符串值即线上契约，改值等于改协议。
/// </summary>
public static class StationProtocol
{
    public const int Version = 1;
    public const string Name = "hn-station-v1";
    public const int FrameMaxBytes = 512;
    public const double HeartbeatInterval = 30.0;
    public const double HeartbeatTimeout = 90.0;
    public const int OutboxMaxEntries = 5000;
    public const double OutboxReplayInterval = 60.0;
    public const int HttpRetryCount = 3;
    public const int MaxSeq = int.MaxValue;
    public const double ClockSkewTolerance = 3.0;

    public const int PanelMaxResends = 3;
    public const double PanelPongTimeout = 5.0;

    public const string ClaimNew = "new";
    public const string ClaimReplay = "replay";
    public const string ClaimConflict = "conflict";

    public const string DirStationToCloud = StationEvents.DirStationToCloud;
    public const string DirCloudToStation = StationEvents.DirCloudToStation;

    /// <summary>当前 epoch 秒（整数值的 double，与设计示例 ts:1764820000 同口径）。</summary>
    public static double NowTs() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>版本校验：v &lt; 1 拒绝；v &gt;= 1 接受；strict 下 v &gt; 本端版本拒绝（默认前向兼容）。</summary>
    public static int CheckVersion(int version, bool strict = false)
    {
        if (version < 1)
        {
            throw new ProtocolException(StationProtocolCodes.UnsupportedVersion, $"不支持的协议版本 {version}");
        }
        if (version > Version && strict)
        {
            throw new ProtocolException(StationProtocolCodes.UnsupportedVersion, $"协议版本 {version} 高于本端 {Version}");
        }
        return version;
    }
}

public static class StationKinds
{
    public const string Request = "request";
    public const string Response = "response";
    public const string Push = "push";

    public static readonly IReadOnlySet<string> All = new[] { Request, Response, Push }.ToFrozenSet(StringComparer.Ordinal);
}

public static class StationEvents
{
    // 既有 SocketIO 状态回报
    public const string StartPrinting = "start_printing";
    public const string PrintKeepalive = "print_keepalive";
    public const string PrintSuccess = "print_success";
    public const string PrintFail = "print_fail";
    public const string PageCountResult = "page_count_result";

    // 站点 → 云
    public const string Pass1Done = "pass1_done";
    public const string Pass1Progress = "pass1_progress";
    public const string Pass2Start = "pass2_start";
    public const string StationState = "station_state";
    public const string StationFault = "station_fault";
    public const string PickupDone = "pickup_done";

    // 云 → 站点
    public const string PrintTask = "print_task";
    public const string OrderCanceled = "order_canceled";
    public const string StationCommand = "station_command";
    public const string StationCommandAck = "station_command_ack";

    public const string DirStationToCloud = "station_to_cloud";
    public const string DirCloudToStation = "cloud_to_station";

    public static readonly IReadOnlyDictionary<string, string> Directions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [StartPrinting] = DirStationToCloud,
        [PrintKeepalive] = DirStationToCloud,
        [PrintSuccess] = DirStationToCloud,
        [PrintFail] = DirStationToCloud,
        [PageCountResult] = DirStationToCloud,
        [Pass1Done] = DirStationToCloud,
        [Pass1Progress] = DirStationToCloud,
        [Pass2Start] = DirStationToCloud,
        [StationState] = DirStationToCloud,
        [StationFault] = DirStationToCloud,
        [PickupDone] = DirStationToCloud,
        [PrintTask] = DirCloudToStation,
        [OrderCanceled] = DirCloudToStation,
        [StationCommand] = DirCloudToStation,
        [StationCommandAck] = DirStationToCloud,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> All = Directions.Keys.ToFrozenSet(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> StationToCloud = Directions
        .Where(kv => kv.Value == DirStationToCloud).Select(kv => kv.Key).ToFrozenSet(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> CloudToStation = Directions
        .Where(kv => kv.Value == DirCloudToStation).Select(kv => kv.Key).ToFrozenSet(StringComparer.Ordinal);

    /// <summary>§7.1：打印管线事件按 batch_id 幂等；站点状态类事件不是批次级。</summary>
    public static readonly IReadOnlySet<string> RequiresBatch = new[]
    {
        StartPrinting, PrintKeepalive, PrintSuccess, PrintFail, PageCountResult,
        Pass1Done, Pass1Progress, Pass2Start,
    }.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsKnown(string? eventType) => eventType is not null && All.Contains(eventType);

    public static string? DirectionFor(string? eventType) =>
        eventType is not null && Directions.TryGetValue(eventType, out var direction) ? direction : null;

    public static string EventDirection(string? eventType) =>
        DirectionFor(eventType) ?? throw new ProtocolException(StationProtocolCodes.UnknownEvent, $"未知事件 '{eventType ?? "null"}'");
}

public static class StationFaults
{
    public const string Jam = "jam";
    public const string PaperOut = "paper_out";
    public const string CountMismatch = "count_mismatch";
    public const string PanelOffline = "panel_offline";
    public const string DiskLow = "disk_low";

    public static readonly IReadOnlySet<string> All = new[] { Jam, PaperOut, CountMismatch, PanelOffline, DiskLow }
        .ToFrozenSet(StringComparer.Ordinal);
}

public static class StationCommands
{
    public const string FlipConfirm = "flip_confirm";
    public const string Pause = "pause";
    public const string Resume = "resume";
    public const string PickupDone = "pickup_done";
    public const string QueryState = "query_state";

    /// <summary>TTL（秒）：flip_confirm 15s / pause·resume 60s / pickup_done 24h / query_state 5s。</summary>
    public static readonly IReadOnlyDictionary<string, double> Ttl = new Dictionary<string, double>(StringComparer.Ordinal)
    {
        [FlipConfirm] = 15.0,
        [Pause] = 60.0,
        [Resume] = 60.0,
        [PickupDone] = 24 * 3600.0,
        [QueryState] = 5.0,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> All = Ttl.Keys.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>只有 pickup_done 允许排队；flip_confirm 过期必须丢弃（§7.2.1 硬规则 2）。</summary>
    public static readonly IReadOnlySet<string> Queueable = new[] { PickupDone }.ToFrozenSet(StringComparer.Ordinal);
}

public static class StationErrorCodes
{
    public const string TokenInvalid = "TOKEN_INVALID";
    public const string StationNotFound = "STATION_NOT_FOUND";
    public const string StationPaused = "STATION_PAUSED";
    public const string StationOffline = "STATION_OFFLINE";
    public const string Pass1Required = "PASS1_REQUIRED";
    public const string CodeInvalid = "CODE_INVALID";
    public const string CodeUsed = "CODE_USED";
    public const string CancelAfterPaper = "CANCEL_AFTER_PAPER";
    public const string Expired = "EXPIRED";
    public const string ClockSkew = "CLOCK_SKEW";

    public static readonly IReadOnlySet<string> All = new[]
    {
        TokenInvalid, StationNotFound, StationPaused, StationOffline, Pass1Required,
        CodeInvalid, CodeUsed, CancelAfterPaper, Expired, ClockSkew,
    }.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsKnown(string? code) => code is not null && All.Contains(code);

    public static string Validate(string? code)
    {
        if (!IsKnown(code))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, $"未知错误码 '{code ?? "null"}'");
        }
        return code!;
    }

    /// <summary>业务错误码 → HTTP 状态；未知一律 500（调用方应尽量先 validate）。</summary>
    public static int HttpStatusFor(string? code) => code switch
    {
        TokenInvalid => 403,
        StationNotFound => 404,
        StationPaused => 409,
        StationOffline => 409,
        Pass1Required => 409,
        CodeInvalid => 400,
        CodeUsed => 409,
        CancelAfterPaper => 409,
        Expired => 409,
        ClockSkew => 409,
        _ => 500,
    };
}

public static class StationProtocolCodes
{
    public const string MalformedJson = "MALFORMED_JSON";
    public const string BadEncoding = "BAD_ENCODING";
    public const string FrameTooLarge = "FRAME_TOO_LARGE";
    public const string BadMessage = "BAD_MESSAGE";
    public const string UnsupportedVersion = "UNSUPPORTED_VERSION";
    public const string UnknownEvent = "UNKNOWN_EVENT";
    public const string UnknownCommand = "UNKNOWN_COMMAND";

    public static readonly IReadOnlySet<string> All = new[]
    {
        MalformedJson, BadEncoding, FrameTooLarge, BadMessage, UnsupportedVersion, UnknownEvent, UnknownCommand,
    }.ToFrozenSet(StringComparer.Ordinal);
}

/// <summary>order_files.stage（§8.1）。空串 = 尚未进入站点流程。</summary>
public static class StationStages
{
    public const string Downloading = "downloading";
    public const string Ready = "ready";
    public const string PrintingPass1 = "printing_pass1";
    public const string AwaitingFlip = "awaiting_flip";
    public const string PrintingPass2 = "printing_pass2";
    public const string Printed = "printed";

    public static readonly string[] StageOrder =
    {
        "", Downloading, Ready, PrintingPass1, AwaitingFlip, PrintingPass2, Printed,
    };

    public static readonly IReadOnlySet<string> All = StageOrder.ToFrozenSet(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> PaperEmittedStages = new[]
    {
        PrintingPass1, AwaitingFlip, PrintingPass2, Printed,
    }.ToFrozenSet(StringComparer.Ordinal);

    public static int StageRank(string? stage)
    {
        var index = Array.IndexOf(StageOrder, stage);
        if (index < 0)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, $"未知 stage '{stage ?? "null"}'");
        }
        return index;
    }

    /// <summary>stage 处于 printing_pass1 及之后 ⇒ 纸已经出来过（取消要 409 CANCEL_AFTER_PAPER）。</summary>
    public static bool PaperEmitted(string? stage) => stage is not null && PaperEmittedStages.Contains(stage);
}

/// <summary>批次账本 stage（§6.4）。</summary>
public static class StationBatchStages
{
    public const string Planned = "planned";
    public const string PrintingPass1 = "printing_pass1";
    public const string AwaitingFlip = "awaiting_flip";
    public const string PrintingPass2 = "printing_pass2";
    public const string Done = "done";
    public const string Aborted = "aborted";

    public static readonly IReadOnlySet<string> All = new[]
    {
        Planned, PrintingPass1, AwaitingFlip, PrintingPass2, Done, Aborted,
    }.ToFrozenSet(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> Terminal = new[] { Done, Aborted }.ToFrozenSet(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> InFlight = new[]
    {
        PrintingPass1, AwaitingFlip, PrintingPass2,
    }.ToFrozenSet(StringComparer.Ordinal);
}

/// <summary>站点状态（§8.2）。</summary>
public static class StationStatuses
{
    public const string Offline = "offline";
    public const string Online = "online";
    public const string Paused = "paused";
    public const string Fault = "fault";
    public const string Draining = "draining";

    public static readonly IReadOnlySet<string> All = new[]
    {
        Offline, Online, Paused, Fault, Draining,
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>draining = 「打完这单再停」，仍可再接最多 1 单（§8.2）。</summary>
    public static readonly IReadOnlySet<string> Accepting = new[] { Online, Draining }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>online 正常领单；draining 只允许再收 ≤1 单（数量由调用方控制）。</summary>
    public static bool AcceptsOrders(string? status) => status is not null && Accepting.Contains(status);
}

/// <summary>协议层错误：code 为 StationProtocolCodes 或 StationErrorCodes 的字符串值。</summary>
public class ProtocolException : Exception
{
    public ProtocolException(string code, string message = "", Exception? innerException = null)
        : base(string.IsNullOrEmpty(message) ? code : message, innerException)
    {
        Code = code;
    }

    public string Code { get; }

    /// <summary>转成 {success:false, code, message}；本地码原样保留，不冒充业务码。</summary>
    public JsonObject AsBody() => new()
    {
        ["success"] = false,
        ["code"] = Code,
        ["message"] = Message,
    };
}

/// <summary>标识、取件码、幂等键与指纹工具。</summary>
public static class StationIds
{
    private const int ClientRequestIdMaxLen = 128;

    private static readonly Regex StationIdRegex = new(
        @"^[A-Za-z0-9][A-Za-z0-9_.:-]{0,63}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // RFC 4122 URL namespace: 6ba7b811-9dad-11d1-80b4-00c04fd430c8
    private static readonly byte[] UrlNamespaceBytes = Convert.FromHexString("6ba7b8119dad11d180b400c04fd430c8");

    public static string NewUuid() => Guid.NewGuid().ToString("D");

    public static string NewMessageId() => NewUuid();

    public static string NewBatchId() => NewUuid();

    public static string NewCommandId() => NewUuid();

    public static string NewClientRequestId() => NewUuid();

    private static bool IsCanonicalUuid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 36) return false;
        if (!Guid.TryParseExact(value, "D", out var parsed)) return false;
        return string.Equals(parsed.ToString("D"), value, StringComparison.Ordinal);
    }

    public static bool IsValidStationId(string? value) => value is not null && StationIdRegex.IsMatch(value);

    public static string ValidateStationId(string? value)
    {
        if (!IsValidStationId(value))
        {
            throw new ProtocolException(
                StationProtocolCodes.BadMessage,
                "station_id 必须是 1–64 位字母/数字/_.:-（示例 STATION-A-7f3c9d21）");
        }
        return value!;
    }

    public static bool IsValidBatchId(string? value) => IsCanonicalUuid(value);

    public static string ValidateBatchId(string? value)
    {
        if (!IsValidBatchId(value))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "batch_id 必须是 uuid4 规范小写串");
        }
        return value!;
    }

    public static bool IsValidCommandId(string? value) => IsCanonicalUuid(value);

    public static string ValidateCommandId(string? value)
    {
        if (!IsValidCommandId(value))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "cmd_id 必须是 UUID 规范小写串");
        }
        return value!;
    }

    public static bool IsValidClientRequestId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > ClientRequestIdMaxLen) return false;
        foreach (var ch in value)
        {
            if (ch < 32) return false;
        }
        return true;
    }

    public static string ValidateClientRequestId(string? value)
    {
        if (!IsValidClientRequestId(value))
        {
            throw new ProtocolException(
                StationProtocolCodes.BadMessage,
                $"client_request_id 必须是 1–{ClientRequestIdMaxLen} 字符且不含控制字符");
        }
        return value!;
    }

    // ------------------------------------------------------------------ 取件码（只存哈希，§7.5）

    public static string NewPickupCode(int length = 6)
    {
        if (length < 4 || length > 12)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "取件码长度只支持 4–12 位");
        }
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = (char)('0' + RandomNumberGenerator.GetInt32(10));
        }
        return new string(chars);
    }

    public static bool IsValidPickupCode(string? code, int length = 6)
    {
        if (code is null || code.Length != length) return false;
        foreach (var ch in code)
        {
            if (ch < '0' || ch > '9') return false;
        }
        return true;
    }

    public static string ValidatePickupCode(string? code, int length = 6)
    {
        if (!IsValidPickupCode(code, length))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, $"取件码必须是 {length} 位数字");
        }
        return code!;
    }

    /// <summary>展示/上报只给后 4 位（pickup_done.code_last4）。</summary>
    public static string CodeLast4(string? code, int length = 6)
    {
        var valid = ValidatePickupCode(code, length);
        return valid.Length <= 4 ? valid : valid[^4..];
    }

    public static string HashPickupCode(string? code, string? salt, int length = 6)
    {
        var valid = ValidatePickupCode(code, length);
        if (string.IsNullOrEmpty(salt))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "salt 必须是非空字符串");
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{salt}:{valid}"));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool VerifyPickupCode(string? code, string? expectedHash, string? salt, int length = 6)
    {
        if (!IsValidPickupCode(code, length)) return false;
        if (string.IsNullOrEmpty(expectedHash)) return false;
        if (string.IsNullOrEmpty(salt)) return false;
        string actual;
        try
        {
            actual = HashPickupCode(code, salt, length);
        }
        catch (ProtocolException)
        {
            return false;
        }
        var expected = expectedHash.ToLowerInvariant();
        var a = Encoding.UTF8.GetBytes(actual);
        var b = Encoding.UTF8.GetBytes(expected);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    // ------------------------------------------------------------------ 幂等键 / 指纹

    /// <summary>§6.4 / §8.5：云端按 (task_id, batch_id) 去重，这里给出稳定键。</summary>
    public static string TaskBatchKey(string? taskId, string? batchId)
    {
        if (string.IsNullOrEmpty(taskId))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "task_id 不能为空");
        }
        ValidateBatchId(batchId);
        return $"{taskId}:{batchId}";
    }

    public static string PayloadFingerprint(JsonObject payload)
    {
        if (payload is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "fingerprint 需要 Mapping");
        }
        return FingerprintOf(payload);
    }

    public static string PayloadFingerprint(JsonNode? payload)
    {
        if (payload is not JsonObject obj)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "fingerprint 需要 Mapping");
        }
        return FingerprintOf(obj);
    }

    private static string FingerprintOf(JsonObject payload)
    {
        string canonical;
        try
        {
            canonical = CanonicalJson.Serialize(payload);
        }
        catch (ProtocolException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "payload 无法规范化", ex);
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// 无服务端 batch_id 时的稳定派生：UUID v5(NAMESPACE_URL,
    /// "hn-station|{stationId}|{orderId}|{taskId}|{fingerprint}")。
    /// </summary>
    public static string DeriveBatchId(string stationId, string orderId, string taskId, string fingerprint = "")
    {
        ValidateStationId(stationId);
        var seed = $"hn-station|{stationId}|{orderId}|{taskId}|{fingerprint}";
        var batchId = Uuid5Url(seed);
        ValidateBatchId(batchId);
        return batchId;
    }

    /// <summary>UUID v5 (SHA-1, URL namespace)；输出规范小写带连字符。</summary>
    public static string Uuid5Url(string name)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var input = new byte[16 + nameBytes.Length];
        Buffer.BlockCopy(UrlNamespaceBytes, 0, input, 0, 16);
        Buffer.BlockCopy(nameBytes, 0, input, 16, nameBytes.Length);
        var hash = SHA1.HashData(input);
        var bytes = new byte[16];
        Buffer.BlockCopy(hash, 0, bytes, 0, 16);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..32]}";
    }
}

/// <summary>重试算术（指数退避 + 硬上限）。</summary>
public sealed record RetryPolicy
{
    public RetryPolicy(
        int? MaxRetries = 3,
        double BaseDelay = 1.0,
        double Factor = 3.0,
        double MaxDelay = 6.0)
    {
        if (MaxRetries is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxRetries), "max_retries 不能为负");
        }
        if (BaseDelay <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(BaseDelay), "base_delay 必须为正");
        }
        if (Factor < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(Factor), "factor 必须 >= 1");
        }
        if (MaxDelay < BaseDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxDelay), "max_delay 不能小于 base_delay");
        }
        this.MaxRetries = MaxRetries;
        this.BaseDelay = BaseDelay;
        this.Factor = Factor;
        this.MaxDelay = MaxDelay;
    }

    public int? MaxRetries { get; }
    public double BaseDelay { get; }
    public double Factor { get; }
    public double MaxDelay { get; }

    // §7.5 HTTP 5xx/超时：重试 3 次，间隔 1/3/6s。
    public static RetryPolicy HttpRetry { get; } = new(3, 1.0, 3.0, 6.0);

    // §7.1 拉单兜底：断线后 45s 起、×1.5 退避到 180s。
    public static RetryPolicy PullBackoff { get; } = new(null, 45.0, 1.5, 180.0);

    /// <summary>retry_index 从 1 起：min(base_delay * factor ** (retry_index - 1), max_delay)。</summary>
    public double Delay(int retryIndex)
    {
        if (retryIndex < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(retryIndex), "retry_index 从 1 起");
        }
        var raw = BaseDelay * Math.Pow(Factor, retryIndex - 1);
        return Math.Min(raw, MaxDelay);
    }

    public bool ShouldRetry(int retryIndex)
    {
        if (retryIndex < 1) return false;
        return MaxRetries is null || retryIndex <= MaxRetries.Value;
    }

    public IReadOnlyList<double> Delays()
    {
        var count = MaxRetries ?? 8;
        var list = new List<double>(count);
        for (var i = 1; i <= count; i++)
        {
            list.Add(Delay(i));
        }
        return list;
    }
}

/// <summary>按失败次数推进的重试状态机；RecordFailure() 返回下一次等待秒数或 null。</summary>
public sealed class RetryState
{
    public RetryState(RetryPolicy? policy = null, int attempts = 0)
    {
        Policy = policy ?? RetryPolicy.HttpRetry;
        Attempts = attempts;
    }

    public RetryPolicy Policy { get; }
    public int Attempts { get; set; }

    public void Reset() => Attempts = 0;

    public double? RecordFailure()
    {
        Attempts += 1;
        if (!Policy.ShouldRetry(Attempts)) return null;
        return Policy.Delay(Attempts);
    }

    public bool Exhausted => !Policy.ShouldRetry(Attempts + 1);
}

/// <summary>
/// 规范化 JSON（键递归按 Ordinal 排序、无空格、UTF-8 友好、不转义中文、拒绝 NaN/Infinity）。
/// 与 Python payload_fingerprint 对常规 JSON 值保持同字节输出。
/// </summary>
internal static class CanonicalJson
{
    public static string Serialize(JsonNode? node)
    {
        var sb = new StringBuilder();
        Write(sb, node);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                break;
            case JsonObject obj:
                sb.Append('{');
                var first = true;
                foreach (var kv in obj.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteString(sb, kv.Key);
                    sb.Append(':');
                    Write(sb, kv.Value);
                }
                sb.Append('}');
                break;
            case JsonArray arr:
                sb.Append('[');
                for (var i = 0; i < arr.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    Write(sb, arr[i]);
                }
                sb.Append(']');
                break;
            case JsonValue value:
                WriteValue(sb, value);
                break;
            default:
                throw new ProtocolException(StationProtocolCodes.BadMessage, "payload 无法规范化");
        }
    }

    private static void WriteValue(StringBuilder sb, JsonValue value)
    {
        switch (value.GetValueKind())
        {
            case JsonValueKind.Null:
                sb.Append("null");
                return;
            case JsonValueKind.True:
                sb.Append("true");
                return;
            case JsonValueKind.False:
                sb.Append("false");
                return;
            case JsonValueKind.String:
                WriteString(sb, value.GetValue<string>());
                return;
            case JsonValueKind.Number:
                WriteNumber(sb, value);
                return;
            default:
                throw new ProtocolException(StationProtocolCodes.BadMessage, "payload 无法规范化");
        }
    }

    private static void WriteNumber(StringBuilder sb, JsonValue value)
    {
        if (value.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
        {
            sb.Append(FormatNumberLiteral(el.GetRawText()));
            return;
        }
        if (value.TryGetValue<int>(out var i))
        {
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (value.TryGetValue<long>(out var l))
        {
            sb.Append(l.ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (value.TryGetValue<decimal>(out var m))
        {
            sb.Append(FormatDouble((double)m));
            return;
        }
        if (value.TryGetValue<double>(out var d))
        {
            sb.Append(FormatDouble(d));
            return;
        }
        if (value.TryGetValue<float>(out var f))
        {
            sb.Append(FormatDouble(f));
            return;
        }
        throw new ProtocolException(StationProtocolCodes.BadMessage, "payload 无法规范化");
    }

    private static string FormatNumberLiteral(string raw)
    {
        if (raw.IndexOf('.') < 0 && raw.IndexOf('e') < 0 && raw.IndexOf('E') < 0)
        {
            if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
            {
                return integer.ToString(CultureInfo.InvariantCulture);
            }
            return raw;
        }
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ||
            double.IsNaN(d) || double.IsInfinity(d))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "payload 无法规范化");
        }
        return FormatDouble(d);
    }

    private static string FormatDouble(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "payload 无法规范化");
        }
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        if (text.IndexOf('E') >= 0)
        {
            text = text.Replace('E', 'e');
            // Python 指数至少两位并带符号：1e+20 / 1e-05
            var eIndex = text.IndexOf('e');
            var mantissa = text[..eIndex];
            var exponent = text[(eIndex + 1)..];
            var sign = "+";
            if (exponent.StartsWith('+') || exponent.StartsWith('-'))
            {
                sign = exponent[..1];
                exponent = exponent[1..];
            }
            exponent = exponent.TrimStart('0');
            if (exponent.Length == 0) exponent = "0";
            if (exponent.Length == 1) exponent = "0" + exponent;
            text = mantissa + "e" + sign + exponent;
        }
        else if (text.IndexOf('.') < 0)
        {
            text += ".0";
        }
        return text;
    }

    private static void WriteString(StringBuilder sb, string value)
    {
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20)
                    {
                        sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }
        sb.Append('"');
    }
}

/// <summary>JSON 节点严格取值辅助（Config / Message / Panel 共用，内部实现）。</summary>
internal static class JsonNodeHelpers
{
    public static bool TryGetString(JsonNode? node, out string value)
    {
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String &&
            v.TryGetValue<string>(out var s))
        {
            value = s;
            return true;
        }
        value = "";
        return false;
    }

    public static bool TryGetBool(JsonNode? node, out bool value)
    {
        if (node is JsonValue v)
        {
            var kind = v.GetValueKind();
            if (kind == JsonValueKind.True)
            {
                value = true;
                return true;
            }
            if (kind == JsonValueKind.False)
            {
                value = false;
                return true;
            }
        }
        value = false;
        return false;
    }

    public static bool TryGetInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return false;
        if (v.TryGetValue<int>(out value)) return true;
        if (v.TryGetValue<JsonElement>(out var el) &&
            el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    public static bool TryGetDouble(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return false;
        if (v.TryGetValue<double>(out value)) return true;
        if (v.TryGetValue<long>(out var l))
        {
            value = l;
            return true;
        }
        if (v.TryGetValue<int>(out var i))
        {
            value = i;
            return true;
        }
        if (v.TryGetValue<decimal>(out var m))
        {
            value = (double)m;
            return true;
        }
        if (v.TryGetValue<float>(out var f))
        {
            value = f;
            return true;
        }
        if (v.TryGetValue<JsonElement>(out var el) &&
            el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value))
        {
            return true;
        }
        value = 0;
        return false;
    }
}
