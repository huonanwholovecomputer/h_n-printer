using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

public enum EngineIoPacketType
{
    Unknown,
    Open,
    Close,
    Ping,
    Pong,
    Message,
    Upgrade,
    Noop,
}

/// <summary>从 Socket.IO 文本帧解析出的入站包（Engine.IO v4；仅文本帧，二进制帧由适配器单独扩展）。</summary>
public sealed record SocketIoIncomingPacket(
    EngineIoPacketType EngineType,
    int? SocketIoType = null,
    string? EventName = null,
    JsonNode? Payload = null,
    string? ConnectSid = null,
    string? ErrorMessage = null,
    string? Raw = null)
{
    /// <summary>Socket.IO CONNECT（Engine.IO message 4 + Socket.IO CONNECT 0 = "40"）。</summary>
    public bool IsConnect => EngineType == EngineIoPacketType.Message && SocketIoType == 0;

    /// <summary>Socket.IO EVENT（"42[...]"）。</summary>
    public bool IsEvent => EngineType == EngineIoPacketType.Message && SocketIoType == 2 && EventName is not null;
}

/// <summary>
/// Engine.IO v4 / Socket.IO v4 文本协议编解码（与 python-socketio 默认客户端/Flask-SocketIO 后端一致）。
/// 纯函数无网络依赖，供 Socket.IO WebSocket 适配器与单测使用。
/// 帧：Engine.IO 首位 0=open 1=close 2=ping 3=pong 4=message 5=upgrade 6=noop；
/// message 后接 Socket.IO 类型：0=CONNECT("40")、2=EVENT("42[...]")、4=CONNECT_ERROR("44{...}")。
/// </summary>
public static class SocketIoCodec
{
    public const string PongFrame = "3";
    public const string NamespaceConnectFrame = "40";

    /// <summary>编码客户端发往后端的事件：42["name",payload]；payload 为 null 时只带事件名（如 ping）。</summary>
    public static string EncodeEvent(string eventName, JsonNode? payload = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        var array = new JsonArray { JsonValue.Create(eventName) };
        if (payload is not null)
        {
            array.Add(payload.DeepClone());
        }

        return "42" + array.ToJsonString();
    }

    /// <summary>解析一帧文本；空/未知/格式坏的事件帧返回 EngineType=Unknown 或 EventName=null（不抛异常）。</summary>
    public static SocketIoIncomingPacket Parse(string? frame)
    {
        if (string.IsNullOrEmpty(frame))
        {
            return Unknown(frame);
        }

        var raw = frame;
        switch (frame[0])
        {
            case '0':
                return new SocketIoIncomingPacket(EngineIoPacketType.Open, ConnectSid: ConnectSidFromJson(frame[1..]), Raw: raw);
            case '1':
                return new SocketIoIncomingPacket(EngineIoPacketType.Close, Raw: raw);
            case '2':
                return new SocketIoIncomingPacket(EngineIoPacketType.Ping, Raw: raw);
            case '3':
                return new SocketIoIncomingPacket(EngineIoPacketType.Pong, Raw: raw);
            case '4':
                return ParseMessage(frame[1..], raw);
            case '5':
                return new SocketIoIncomingPacket(EngineIoPacketType.Upgrade, Raw: raw);
            case '6':
                return new SocketIoIncomingPacket(EngineIoPacketType.Noop, Raw: raw);
            default:
                return Unknown(raw);
        }
    }

    private static SocketIoIncomingPacket ParseMessage(string body, string raw)
    {
        if (body.Length == 0 || body[0] is < '0' or > '6')
        {
            return Unknown(raw);
        }

        var sioType = body[0] - '0';
        var rest = body[1..];
        switch (sioType)
        {
            case 0: // CONNECT / CONNECT_ACK
                return new SocketIoIncomingPacket(EngineIoPacketType.Message, 0, ConnectSid: ConnectSidFromJson(rest), Raw: raw);
            case 1:
                return new SocketIoIncomingPacket(EngineIoPacketType.Message, 1, Raw: raw);
            case 2:
            {
                if (string.IsNullOrWhiteSpace(rest))
                {
                    return Unknown(raw);
                }

                try
                {
                    if (JsonNode.Parse(rest) is not JsonArray array || array.Count == 0 || array[0] is not JsonValue first
                        || !first.TryGetValue<string>(out var eventName) || string.IsNullOrWhiteSpace(eventName))
                    {
                        return Unknown(raw);
                    }

                    var payload = array.Count > 1 ? array[1]?.DeepClone() : null;
                    return new SocketIoIncomingPacket(EngineIoPacketType.Message, 2, eventName, payload, Raw: raw);
                }
                catch (JsonException)
                {
                    return Unknown(raw);
                }
            }
            case 3:
                return new SocketIoIncomingPacket(EngineIoPacketType.Message, 3, Raw: raw);
            case 4:
            {
                string? message = null;
                try
                {
                    if (JsonNode.Parse(rest) is JsonObject obj && obj["message"] is JsonValue mv && mv.TryGetValue<string>(out var text))
                    {
                        message = text;
                    }
                }
                catch (JsonException)
                {
                }

                return new SocketIoIncomingPacket(EngineIoPacketType.Message, 4, ErrorMessage: message, Raw: raw);
            }
            default:
                return new SocketIoIncomingPacket(EngineIoPacketType.Message, sioType, Raw: raw);
        }
    }

    private static string? ConnectSidFromJson(string rest)
    {
        if (string.IsNullOrWhiteSpace(rest))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(rest) is JsonObject obj && obj["sid"] is JsonValue sv && sv.TryGetValue<string>(out var sid))
            {
                return sid;
            }
        }
        catch (JsonException)
        {
        }

        return rest.Trim();
    }

    private static SocketIoIncomingPacket Unknown(string? raw) => new(EngineIoPacketType.Unknown, Raw: raw);
}
