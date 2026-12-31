using System.Collections.Frozen;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Station;

/// <summary>主协议 + 面板串口帧的 JSON / UTF-8 编解码。</summary>
public static class StationProtocolCodec
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 256,
    };

    // ------------------------------------------------------------------ Message

    /// <summary>Message → 紧凑 JSON（不转义中文，UTF-8 友好）。</summary>
    public static string Encode(StationMessage message)
    {
        if (message is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "encode 需要 Message");
        }
        try
        {
            return message.ToJsonObject().ToJsonString(CompactOptions);
        }
        catch (ProtocolException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "JSON 序列化失败", ex);
        }
    }

    public static byte[] EncodeBytes(StationMessage message) =>
        Encoding.UTF8.GetBytes(Encode(message));

    public static string Dumps(JsonNode? value)
    {
        try
        {
            return value is null ? "null" : value.ToJsonString(CompactOptions);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "JSON 序列化失败", ex);
        }
    }

    public static JsonNode? Loads(string text)
    {
        if (text is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "loads 只接受 str");
        }
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }
        try
        {
            return JsonNode.Parse(text, nodeOptions: null, documentOptions: DocumentOptions);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new ProtocolException(StationProtocolCodes.MalformedJson, "JSON 解析失败", ex);
        }
    }

    public static StationMessage DecodeMessage(string text, bool strict = false, int? maxBytes = null)
    {
        if (text is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "期望 str 或 bytes");
        }
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }
        if (maxBytes is not null)
        {
            var size = Encoding.UTF8.GetByteCount(text);
            if (size > maxBytes.Value)
            {
                throw new ProtocolException(
                    StationProtocolCodes.FrameTooLarge,
                    $"消息 {size} 字节 > 上限 {maxBytes.Value}");
            }
        }
        var parsed = Loads(text);
        if (parsed is not JsonObject obj)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "消息必须是 JSON 对象");
        }
        return StationMessage.FromJsonObject(obj, strict);
    }

    public static StationMessage DecodeMessage(byte[] raw, bool strict = false, int? maxBytes = null)
    {
        if (raw is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "期望 str 或 bytes");
        }
        string text;
        try
        {
            text = StrictUtf8.GetString(raw);
        }
        catch (DecoderFallbackException ex)
        {
            throw new ProtocolException(StationProtocolCodes.BadEncoding, "不是合法 UTF-8 字节", ex);
        }
        return DecodeMessage(text, strict, maxBytes);
    }

    public static bool TryDecodeMessage(
        string text,
        out StationMessage? message,
        bool strict = false,
        int? maxBytes = null)
    {
        try
        {
            message = DecodeMessage(text, strict, maxBytes);
            return true;
        }
        catch (ProtocolException)
        {
            message = null;
            return false;
        }
    }

    public static bool TryDecodeMessage(
        byte[] raw,
        out StationMessage? message,
        bool strict = false,
        int? maxBytes = null)
    {
        try
        {
            message = DecodeMessage(raw, strict, maxBytes);
            return true;
        }
        catch (ProtocolException)
        {
            message = null;
            return false;
        }
    }

    // ------------------------------------------------------------------ Panel frame（附录 A）

    /// <summary>面板单行帧：紧凑 JSON + \n；序列化前校验类型/seq/字段/体积。</summary>
    public static string EncodeFrame(PanelMessage message)
    {
        if (message is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "encode_frame 需要 PanelMessage");
        }
        StationPanel.Validate(message);
        var body = Dumps(message.ToJsonObject());
        var size = Encoding.UTF8.GetByteCount(body);
        if (size > StationProtocol.FrameMaxBytes)
        {
            throw new ProtocolException(
                StationProtocolCodes.FrameTooLarge,
                $"面板帧 {size} 字节 > {StationProtocol.FrameMaxBytes}");
        }
        return body + "\n";
    }

    public static byte[] EncodeFrameBytes(PanelMessage message) =>
        Encoding.UTF8.GetBytes(EncodeFrame(message));

    public static PanelMessage DecodeFrame(string raw, bool strict = false)
    {
        if (raw is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "期望 str 或 bytes");
        }
        if (raw.Length > 0 && raw[0] == '\uFEFF')
        {
            raw = raw[1..];
        }
        string body;
        if (raw.EndsWith("\r\n", StringComparison.Ordinal))
        {
            body = raw[..^2];
        }
        else if (raw.EndsWith("\n", StringComparison.Ordinal))
        {
            body = raw[..^1];
        }
        else
        {
            body = raw;
        }
        if (body.IndexOf('\n') >= 0 || body.IndexOf('\r') >= 0)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "面板帧必须是单行");
        }
        var size = Encoding.UTF8.GetByteCount(body);
        if (size == 0)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "面板帧为空");
        }
        if (size > StationProtocol.FrameMaxBytes)
        {
            throw new ProtocolException(
                StationProtocolCodes.FrameTooLarge,
                $"面板帧 {size} 字节 > {StationProtocol.FrameMaxBytes}");
        }
        var parsed = Loads(body);
        if (parsed is not JsonObject obj)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "面板帧必须是 JSON 对象");
        }
        return PanelMessage.FromJsonObject(obj, strict);
    }

    public static PanelMessage DecodeFrame(byte[] raw, bool strict = false)
    {
        if (raw is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "期望 str 或 bytes");
        }
        string text;
        try
        {
            text = StrictUtf8.GetString(raw);
        }
        catch (DecoderFallbackException ex)
        {
            throw new ProtocolException(StationProtocolCodes.BadEncoding, "不是合法 UTF-8 字节", ex);
        }
        return DecodeFrame(text, strict);
    }
}

/// <summary>面板串口协议 v1 的消息类型（附录 A）。</summary>
public static class StationPanel
{
    public const string HostToPanel = "host_to_panel";
    public const string PanelToHost = "panel_to_host";

    public const string Disp = "disp";
    public const string Expect = "expect";
    public const string Reset = "reset";
    public const string Ping = "ping";
    public const string Sheet = "sheet";
    public const string Btn = "btn";
    public const string Boot = "boot";
    public const string Selftest = "selftest";
    public const string Overflow = "overflow";
    public const string Pong = "pong";

    public static readonly IReadOnlyDictionary<string, string> Directions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Disp] = HostToPanel,
        [Expect] = HostToPanel,
        [Reset] = HostToPanel,
        [Ping] = HostToPanel,
        [Sheet] = PanelToHost,
        [Btn] = PanelToHost,
        [Boot] = PanelToHost,
        [Selftest] = PanelToHost,
        [Overflow] = PanelToHost,
        [Pong] = PanelToHost,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> All = Directions.Keys.ToFrozenSet(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> HostTypes = Directions
        .Where(kv => kv.Value == HostToPanel).Select(kv => kv.Key).ToFrozenSet(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> PanelTypes = Directions
        .Where(kv => kv.Value == PanelToHost).Select(kv => kv.Key).ToFrozenSet(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> Leds = new[] { "green", "blue", "amber", "red", "off" }
        .ToFrozenSet(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> Buttons = new[] { "flip", "pause", "pickup", "mute" }
        .ToFrozenSet(StringComparer.Ordinal);

    public static string? DirectionFor(string? panelType) =>
        panelType is not null && Directions.TryGetValue(panelType, out var direction) ? direction : null;

    public static PanelMessage Build(string type, int? seq = null, JsonObject? fields = null)
    {
        var message = new PanelMessage(type, StationProtocol.Version, seq, fields);
        return Validate(message);
    }

    public static PanelMessage BuildPanelMessage(string type, int? seq = null, JsonObject? fields = null) =>
        Build(type, seq, fields);

    public static PanelMessage Validate(PanelMessage? message, string? direction = null)
    {
        if (message is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "validate_panel_message 需要 PanelMessage");
        }
        if (!All.Contains(message.Type))
        {
            throw new ProtocolException(StationProtocolCodes.UnknownEvent, $"未知面板消息类型 '{message.Type}'");
        }

        var actualDirection = Directions[message.Type];
        if (direction is null)
        {
            direction = actualDirection;
        }
        else if (direction != HostToPanel && direction != PanelToHost)
        {
            throw new ArgumentException($"direction 只能是 '{HostToPanel}' / '{PanelToHost}'", nameof(direction));
        }
        else if (!string.Equals(actualDirection, direction, StringComparison.Ordinal))
        {
            throw new ProtocolException(
                StationProtocolCodes.BadMessage,
                $"面板类型 '{message.Type}' 不属于方向 '{direction}'");
        }

        if (direction == HostToPanel && message.Seq is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "主机→面板消息必须带 seq（附录 A）");
        }

        if (message.Type == Disp &&
            message.Fields.TryGetPropertyValue("led", out var ledNode) && ledNode is not null)
        {
            if (!JsonNodeHelpers.TryGetString(ledNode, out var led) || !Leds.Contains(led))
            {
                throw new ProtocolException(
                    StationProtocolCodes.BadMessage,
                    $"disp.led 只能是 {string.Join("/", Leds.OrderBy(x => x, StringComparer.Ordinal))}");
            }
        }

        if (message.Type == Btn &&
            message.Fields.TryGetPropertyValue("id", out var btnNode) && btnNode is not null)
        {
            if (!JsonNodeHelpers.TryGetString(btnNode, out var button) || !Buttons.Contains(button))
            {
                throw new ProtocolException(
                    StationProtocolCodes.BadMessage,
                    $"btn.id 只能是 {string.Join("/", Buttons.OrderBy(x => x, StringComparer.Ordinal))}");
            }
        }

        if (message.Fields.TryGetPropertyValue("n", out var countNode))
        {
            if (!JsonNodeHelpers.TryGetInt(countNode, out var n) || n < 0)
            {
                throw new ProtocolException(StationProtocolCodes.BadMessage, "计数字段 n 必须是非负整数");
            }
        }

        var size = Encoding.UTF8.GetByteCount(StationProtocolCodec.Dumps(message.ToJsonObject()));
        if (size > StationProtocol.FrameMaxBytes)
        {
            throw new ProtocolException(
                StationProtocolCodes.FrameTooLarge,
                $"面板帧 {size} 字节 > {StationProtocol.FrameMaxBytes}");
        }
        return message;
    }
}

/// <summary>面板串口帧：{"v":1,"seq":42,"t":"disp",...}\n，UTF-8 单行 ≤512 字节。</summary>
public sealed class PanelMessage
{
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) { "v", "seq", "t" };

    private string _type = "";
    private int _version = StationProtocol.Version;
    private int? _seq;
    private JsonObject _fields = new();

    public PanelMessage()
    {
    }

    public PanelMessage(string type, int version = StationProtocol.Version, int? seq = null, JsonObject? fields = null)
    {
        Type = type;
        Version = version;
        Seq = seq;
        Fields = fields ?? new JsonObject();
    }

    public string Type
    {
        get => _type;
        set
        {
            if (string.IsNullOrEmpty(value))
            {
                throw new ProtocolException(StationProtocolCodes.BadMessage, "面板消息缺少 t");
            }
            _type = value;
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

    public JsonObject Fields
    {
        get => _fields;
        set
        {
            var obj = value is null ? new JsonObject() : (JsonObject)value.DeepClone();
            var clash = Reserved.Where(obj.ContainsKey).OrderBy(x => x, StringComparer.Ordinal).ToList();
            if (clash.Count > 0)
            {
                throw new ProtocolException(
                    StationProtocolCodes.BadMessage,
                    $"面板字段不能占用保留字 {string.Join(", ", clash)}");
            }
            _fields = obj;
        }
    }

    public JsonObject ToJsonObject()
    {
        if (string.IsNullOrEmpty(_type))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "面板消息缺少 t");
        }
        var obj = new JsonObject
        {
            ["v"] = _version,
            ["t"] = _type,
        };
        if (_seq is not null) obj["seq"] = _seq.Value;
        foreach (var kv in _fields)
        {
            obj[kv.Key] = kv.Value?.DeepClone();
        }
        return obj;
    }

    public static PanelMessage FromJsonObject(JsonObject? obj, bool strict = false)
    {
        if (obj is null)
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "面板帧必须是 JSON 对象");
        }
        var version = StationProtocol.Version;
        if (obj.TryGetPropertyValue("v", out var versionNode))
        {
            if (!JsonNodeHelpers.TryGetInt(versionNode, out version))
            {
                throw new ProtocolException(StationProtocolCodes.BadMessage, "版本 v 必须是整数");
            }
            StationProtocol.CheckVersion(version, strict);
        }
        if (!obj.TryGetPropertyValue("t", out var typeNode) ||
            !JsonNodeHelpers.TryGetString(typeNode, out var panelType) ||
            string.IsNullOrEmpty(panelType))
        {
            throw new ProtocolException(StationProtocolCodes.BadMessage, "面板帧缺少 t");
        }
        if (strict && !StationPanel.All.Contains(panelType))
        {
            throw new ProtocolException(StationProtocolCodes.UnknownEvent, $"未知面板类型 '{panelType}'");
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

        var fields = new JsonObject();
        foreach (var kv in obj)
        {
            if (!Reserved.Contains(kv.Key))
            {
                fields[kv.Key] = kv.Value?.DeepClone();
            }
        }
        return new PanelMessage(panelType, version, seq, fields);
    }

    public static PanelMessage FromJson(string text, bool strict = false) =>
        StationProtocolCodec.DecodeFrame(text, strict);
}
