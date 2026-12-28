using System.Text.Json.Nodes;

namespace Hn.Cloud;

/// <summary>
/// 云端凭据（X-Printer-Token / X-Client-Id 请求头）。token 绝不拼进 URL query；
/// 实际认证 token 优先本机专用 DeviceToken，缺失时回退全局迁移 LegacyToken（与 Python auth_token 一致）。
/// ToString 不输出 token 值，避免日志泄漏。
/// </summary>
public sealed record CloudCredentials(string? DeviceToken, string? LegacyToken, string ClientId = "")
{
    public const string PrinterTokenHeader = "X-Printer-Token";
    public const string ClientIdHeader = "X-Client-Id";

    public string AuthToken => !string.IsNullOrWhiteSpace(DeviceToken) ? DeviceToken! : LegacyToken ?? string.Empty;

    public bool HasDeviceToken => !string.IsNullOrWhiteSpace(DeviceToken);

    public IReadOnlyDictionary<string, string> BuildHeaders()
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        var token = AuthToken;
        if (!string.IsNullOrWhiteSpace(token))
        {
            headers[PrinterTokenHeader] = token;
        }

        if (!string.IsNullOrWhiteSpace(ClientId))
        {
            headers[ClientIdHeader] = ClientId.Trim();
        }

        return headers;
    }

    public CloudCredentials WithoutDeviceToken() => this with { DeviceToken = null };

    public override string ToString() =>
        $"CloudCredentials(deviceToken={(HasDeviceToken ? "<set>" : "<none>")}, legacyToken={(string.IsNullOrWhiteSpace(LegacyToken) ? "<none>" : "<set>")}, clientId={ClientId})";
}

/// <summary>Socket.IO 实时通道的固定端点与非秘密查询参数（token 不在 query 中）。</summary>
public sealed record CloudRealtimeEndpoint(Uri Endpoint, IReadOnlyDictionary<string, string> Query)
{
    private static bool TryParseRealtimeBaseUri(string apiBaseUrl, out Uri baseUri)
    {
        if (Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp
                || parsed.Scheme == Uri.UriSchemeHttps
                || parsed.Scheme == Uri.UriSchemeWs
                || parsed.Scheme == Uri.UriSchemeWss))
        {
            baseUri = parsed;
            return true;
        }

        baseUri = null!;
        return false;
    }

    /// <param name="apiBaseUrl">云端 API 或 WebSocket 基地址（http/https/ws/wss）；Socket.IO 端点固定为 /socket.io/。</param>
    /// <param name="clientId">设备 client_id；后端校验非空且 ≤64，且 per-device token 必须与它匹配。</param>
    /// <param name="deviceName">计算机名（可空，≤64）。</param>
    /// <param name="logProtocol">按文件拉取日志协议版本（V2 = 2，旧客户端为 0）。</param>
    /// <param name="scheduleProtocol">预约打印协议版本（1 = 支持）。</param>
    public static CloudRealtimeEndpoint ForSocketIo(
        string apiBaseUrl,
        string clientId,
        string deviceName = "",
        int logProtocol = 2,
        int scheduleProtocol = 1)
    {
        if (!TryParseRealtimeBaseUri(apiBaseUrl, out var baseUri))
        {
            throw new ArgumentException("云端地址必须是 http/https/ws/wss 绝对地址", nameof(apiBaseUrl));
        }

        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > 64)
        {
            throw new ArgumentException("client_id 必须非空且不超过 64 字符", nameof(clientId));
        }

        var builder = new UriBuilder(baseUri)
        {
            Port = baseUri.IsDefaultPort ? -1 : baseUri.Port,
            Path = "/socket.io/",
            Query = "EIO=4&transport=websocket",
        };
        var query = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["EIO"] = "4",
            ["transport"] = "websocket",
            ["client_id"] = clientId,
            ["log_proto"] = logProtocol.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["sched_proto"] = scheduleProtocol.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            query["device_name"] = deviceName.Length <= 64 ? deviceName : deviceName[..64];
        }

        return new CloudRealtimeEndpoint(builder.Uri, query);
    }

    /// <summary>C# Hn.Backend 原生 WebSocket 端点：ws(s)://host/ws/printer；认证只走请求头，query 为空。</summary>
    public static CloudRealtimeEndpoint ForNative(string apiBaseUrl, string clientId)
    {
        if (!TryParseRealtimeBaseUri(apiBaseUrl, out var baseUri))
        {
            throw new ArgumentException("云端地址必须是 http/https/ws/wss 绝对地址", nameof(apiBaseUrl));
        }

        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > 64)
        {
            throw new ArgumentException("client_id 必须非空且不超过 64 字符", nameof(clientId));
        }

        var isSecure = baseUri.Scheme == Uri.UriSchemeHttps || baseUri.Scheme == Uri.UriSchemeWss;
        var builder = new UriBuilder(baseUri)
        {
            Scheme = isSecure ? Uri.UriSchemeWss : Uri.UriSchemeWs,
            Port = baseUri.IsDefaultPort ? -1 : baseUri.Port,
            Path = "/ws/printer",
            Query = "",
        };
        return new CloudRealtimeEndpoint(builder.Uri, new Dictionary<string, string>(StringComparer.Ordinal));
    }
}

public sealed record CloudTokenIssueResult(
    bool Success,
    string? DeviceToken = null,
    IReadOnlyList<string>? Scopes = null,
    int StatusCode = 0,
    string? Message = null)
{
    public static CloudTokenIssueResult Succeeded(string deviceToken, IReadOnlyList<string>? scopes = null) =>
        new(true, deviceToken, scopes ?? Array.Empty<string>());

    public static CloudTokenIssueResult Failed(int statusCode = 0, string? message = null) =>
        new(false, null, Array.Empty<string>(), statusCode, message);
}

/// <summary>为本机签发/轮换设备 token 的入口（实现可调 POST /api/printer/token/create；测试用 fake）。</summary>
public interface ICloudDeviceTokenIssuer
{
    Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default);
}

/// <summary>
/// 硬规矩 18 的客户端状态机（与传输解耦，纯逻辑可红单测）：
///   · 只认 401/403；每次断线只救一次（HealDone，连上成功后 OnConnected 清零）；
///   · 手里没有本机 DeviceToken（纯全局迁移 token）时不硬签，直接返回 false；
///   · 重签成功：用新 DeviceToken 替换凭据，回调落盘；调用方必须重新 BuildHeaders() 建连（握手头刷新）；
///   · 失败/异常不抛（除取消），保留清掉死 DeviceToken 后的凭据（回退 LegacyToken），不阻塞重连。
/// </summary>
public sealed class CloudDeviceTokenRecovery
{
    private readonly ICloudDeviceTokenIssuer _issuer;
    private readonly Func<CloudCredentials, CancellationToken, Task>? _onTokenIssued;
    private CloudCredentials _credentials;
    private bool _healDone;

    public CloudDeviceTokenRecovery(
        CloudCredentials credentials,
        ICloudDeviceTokenIssuer issuer,
        Func<CloudCredentials, CancellationToken, Task>? onTokenIssued = null)
    {
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _issuer = issuer ?? throw new ArgumentNullException(nameof(issuer));
        _onTokenIssued = onTokenIssued;
    }

    public CloudCredentials Credentials => _credentials;
    public bool HealDone => _healDone;

    /// <summary>每次握手前调用，取最新凭据的请求头（保证重签后的新 token 被用于下一次长连握手）。</summary>
    public IReadOnlyDictionary<string, string> BuildHeaders() => _credentials.BuildHeaders();

    /// <summary>连接成功（Socket.IO connect/namespace 握手成功）后调用：下一次断线 401/403 还能再救一次。</summary>
    public void OnConnected() => _healDone = false;

    public async Task<bool> RecoverAsync(int statusCode, CancellationToken cancellationToken = default)
    {
        if (statusCode is not (401 or 403))
        {
            return false;
        }

        if (_healDone)
        {
            return false;
        }

        _healDone = true;
        var dead = _credentials;
        if (!dead.HasDeviceToken)
        {
            return false;
        }

        // 先清掉死掉的本机 token（回退 LegacyToken），避免重签失败后继续拿死 token 无限重连。
        _credentials = dead.WithoutDeviceToken();
        CloudTokenIssueResult result;
        try
        {
            result = await _issuer.IssueAsync(dead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }

        if (!result.Success || string.IsNullOrWhiteSpace(result.DeviceToken))
        {
            return false;
        }

        _credentials = dead with { DeviceToken = result.DeviceToken };
        if (_onTokenIssued is not null)
        {
            try
            {
                await _onTokenIssued(_credentials, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // 落盘失败不否决本次内存中的新 token；下一次持久化/重启前仍由上层负责提示。
            }
        }

        return true;
    }
}

/// <summary>W2 云端事件名常量（与 Python cloud_client / Flask-SocketIO 后端一致；仅列已核对的核心事件）。</summary>
public static class CloudEventNames
{
    public const string Connect = "connect";
    public const string Disconnect = "disconnect";
    public const string PrintTask = "print_task";
    public const string StartPrint = "start_print";
    public const string PrinterState = "printer_state";
    public const string OrderCanceled = "order_canceled";
    public const string DeviceModeState = "device_mode_state";
    public const string PauseDeferred = "pause_deferred";
    public const string StartPrinting = "start_printing";
    public const string PrintKeepalive = "print_keepalive";
    public const string FontAvailable = "font_available";
    public const string AuthFail = "auth_fail";
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string PrintSuccess = "print_success";
    public const string PrintFail = "print_fail";
    public const string PageCountResult = "page_count_result";
    public const string PageRangeTruncated = "page_range_truncated";
}
