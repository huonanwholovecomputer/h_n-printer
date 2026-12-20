using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;

namespace Hn.Cloud;

/// <summary>
/// WebSocket 传输最小接口（供 SocketIoWebSocketChannel 使用；生产实现是 ClientWebSocket，
/// 测试可用脚本化 fake 验证握手头/帧顺序/心跳，无需真实网络/真实云端）。
/// </summary>
public interface IRealtimeWebSocket : IAsyncDisposable
{
    Task ConnectAsync(
        Uri endpoint,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> query,
        CancellationToken cancellationToken = default);

    Task SendTextAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>读取下一帧文本；服务端关闭/收到 Close 帧返回 null。</summary>
    Task<string?> ReceiveTextAsync(CancellationToken cancellationToken = default);

    Task CloseAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// ClientWebSocket 实现：直接连 `/socket.io/?EIO=4&transport=websocket`（Engine.IO v4 支持直连 WebSocket）。
/// 认证走 `X-Printer-Token`/`X-Client-Id` 请求头（SetRequestHeader），token 绝不拼进 URL；
/// 握手 HTTP 401/403 映射为 RealtimeChannelException(HttpStatusCode)，供上层硬规矩 18 状态机识别。
/// </summary>
public sealed class ClientWebSocketTransport : IRealtimeWebSocket
{
    private readonly ClientWebSocket _socket = new();
    private bool _disposed;

    public async Task ConnectAsync(
        Uri endpoint,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> query,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var uri = BuildUri(endpoint, query);
        foreach (var pair in headers)
        {
            if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            {
                _socket.Options.SetRequestHeader(pair.Key, pair.Value);
            }
        }

        try
        {
            await _socket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException exception)
        {
            int? status = exception.InnerException is HttpRequestException http && http.StatusCode is { } code
                ? (int)code
                : TryExtractStatus(exception.Message);
            throw new RealtimeChannelException("WebSocket 握手失败：" + exception.Message, status, exception);
        }
    }

    public async Task SendTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var bytes = Encoding.UTF8.GetBytes(text);
        await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> ReceiveTextAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var buffer = new byte[16 * 1024];
        using var stream = new MemoryStream();
        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            if (result.MessageType == WebSocketMessageType.Binary)
            {
                // Engine.IO 二进制帧（Socket.IO BINARY_EVENT）当前协议适配器不消费；
                // 丢弃整帧后继续读文本帧，不把二进制字节当 UTF-8 解析。
                while (!result.EndOfMessage)
                {
                    result = await _socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "client disconnect", cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or OperationCanceledException or IOException)
        {
            // 关闭阶段的网络异常不阻断退出；后续 Dispose 兜底释放。
        }
    }

    public ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _socket.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    public static Uri BuildUri(Uri endpoint, IReadOnlyDictionary<string, string> query)
    {
        var builder = new UriBuilder(endpoint);
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(builder.Query))
        {
            parts.Add(builder.Query.TrimStart('?'));
        }

        parts.AddRange(query.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value ?? string.Empty)));
        builder.Query = string.Join("&", parts.Where(p => !string.IsNullOrEmpty(p)));
        return builder.Uri;
    }

    private static int? TryExtractStatus(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return null;
        }

        if (message.Contains("403", StringComparison.Ordinal) || message.Contains("Forbidden", StringComparison.OrdinalIgnoreCase))
        {
            return 403;
        }

        if (message.Contains("401", StringComparison.Ordinal) || message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
        {
            return 401;
        }

        return null;
    }
}
