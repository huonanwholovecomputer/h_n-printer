using System.Text.Json.Nodes;

namespace Hn.Cloud;

/// <summary>实时通道连接阶段（W2：Socket.IO 适配器与 Phase 4 原生 WebSocket/SSE 适配器共用）。</summary>
public enum RealtimeChannelState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Faulted,
}

/// <summary>实时通道收到的一条事件。</summary>
public sealed record RealtimeEvent(string Name, JsonNode? Payload);

public sealed record RealtimeChannelStateChanged(RealtimeChannelState State, Exception? Error = null);

/// <summary>实时通道连接/握手失败；HttpStatusCode 用于识别 401/403 认证拒绝。</summary>
public sealed class RealtimeChannelException : Exception
{
    public int? HttpStatusCode { get; }
    public bool IsAuthReject => HttpStatusCode is 401 or 403;
    /// <summary>true 表示来自服务端 auth_fail 事件（区别于普通握手 401/403）；供重连策略计 auth_fail 次数。</summary>
    public bool IsAuthFailEvent { get; }

    public RealtimeChannelException(string message, int? httpStatusCode = null, Exception? innerException = null, bool isAuthFailEvent = false)
        : base(message, innerException)
    {
        HttpStatusCode = httpStatusCode;
        IsAuthFailEvent = isAuthFailEvent;
    }
}

/// <summary>
/// 一次建连请求：Endpoint 固定，Headers 由调用方在每次握手前用最新凭据重建（403 重签后刷新握手头）；
/// Query 只放 client_id/device_name 等非秘密参数，token 一律走 Headers（X-Printer-Token）。
/// </summary>
public sealed record RealtimeConnectRequest(
    Uri Endpoint,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyDictionary<string, string> Query);

/// <summary>
/// W2 实时通道抽象。Socket.IO（Phase 3 对接现有 Python 后端）与原生 WebSocket/SSE（Phase 4 预置）
/// 都实现该接口；上层订单/任务分发不依赖具体传输。
/// </summary>
public interface IRealtimeChannel : IAsyncDisposable
{
    string Name { get; }
    RealtimeChannelState State { get; }

    event EventHandler<RealtimeChannelStateChanged>? StateChanged;
    event EventHandler<RealtimeEvent>? EventReceived;

    Task ConnectAsync(RealtimeConnectRequest request, CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    Task SendEventAsync(string eventName, JsonNode? payload = null, CancellationToken cancellationToken = default);
}
