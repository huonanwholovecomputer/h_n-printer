using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

/// <summary>
/// 本机 client_id 持久化（对齐 Python CloudClient：hostname-&lt;suffix&gt;，suffix 存数据目录 .client_id）。
/// 同机多实例/升级保持同一 client_id；文件不可读时仍用本次生成的 suffix 保证进程内可用。
/// 最终长度 ≤64（服务端限制）。
/// </summary>
public static class CloudClientIdentity
{
    public const string FileName = ".client_id";

    public static string Resolve(string dataDirectory, string? hostName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var host = (string.IsNullOrWhiteSpace(hostName) ? Environment.MachineName : hostName).Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            host = "desktop";
        }

        var suffix = ReadExistingSuffix(dataDirectory);
        if (string.IsNullOrEmpty(suffix))
        {
            suffix = Guid.NewGuid().ToString("N")[..10];
            TryWriteSuffix(dataDirectory, suffix);
        }

        var maxHost = Math.Max(1, 64 - 1 - suffix.Length);
        if (host.Length > maxHost)
        {
            host = host[..maxHost];
        }

        return host + "-" + suffix;
    }

    private static string ReadExistingSuffix(string dataDirectory)
    {
        try
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetFullPath(dataDirectory), FileName);
            if (!File.Exists(path)) return "";
            var text = File.ReadAllText(path, Encoding.UTF8).Trim();
            var clean = new string(text.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
            return clean.Length > 32 ? clean[..32] : clean;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "";
        }
    }

    private static void TryWriteSuffix(string dataDirectory, string suffix)
    {
        try
        {
            var dir = System.IO.Path.GetFullPath(dataDirectory);
            Directory.CreateDirectory(dir);
            File.WriteAllText(System.IO.Path.Combine(dir, FileName), suffix, new UTF8Encoding(false));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }
}

/// <summary>
/// 云端客户端配置（从 print_config.json 根对象读取 Python 同名键，只读不改写）：
///   cloud_enabled / cloud_api_url / cloud_token / cloud_device_token / cloud_auto_accept / cloud_owner_name；
///   client_id 优先显式 cloud_client_id，否则 CloudClientIdentity.Resolve(dataDirectory, hostName)；
/// 默认占位地址 https://your-server.com 视为未配置。ToString 脱敏，不泄露 token。
/// </summary>
public sealed record CloudClientOptions
{
    public bool Enabled { get; init; }
    public string ApiUrl { get; init; } = "";
    public string Token { get; init; } = "";
    public string DeviceToken { get; init; } = "";
    public string ClientId { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public bool AutoAccept { get; init; }
    public string OwnerName { get; init; } = "";
    /// <summary>配置 cloud_take_orders：启用接单（连接后向后端 claim，成为可接单设备）。</summary>
    public bool TakeOrders { get; init; }
    /// <summary>配置 cloud_convert_worker：本机是否参与云端文档转换/页数分析（默认 true）。</summary>
    public bool ConvertWorker { get; init; } = true;
    /// <summary>可选独立 WebSocket 地址（cloud_ws_url；留空跟随 cloud_api_url）。</summary>
    public string WsUrl { get; init; } = "";
    /// <summary>
    /// 实时协议：auto = 先试 C# 后端原生 /ws/printer，非认证失败再回落 Socket.IO（兼容旧 Python 后端）；
    /// socketio / native = 强制。仅 FromConfig 未配置 cloud_realtime 时默认 auto；直接 new 的既有测试保持 socketio。
    /// </summary>
    public string RealtimeProtocol { get; init; } = "socketio";

    public bool HasLegacyToken => !string.IsNullOrWhiteSpace(Token);
    public bool HasDeviceToken => !string.IsNullOrWhiteSpace(DeviceToken);
    public bool HasAnyToken => HasLegacyToken || HasDeviceToken;

    public bool IsConfigured =>
        Enabled
        && HasAnyToken
        && !string.IsNullOrWhiteSpace(ClientId)
        && ClientId.Length <= 64
        && Uri.TryCreate(ApiUrl, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && !uri.Host.Equals("your-server.com", StringComparison.OrdinalIgnoreCase);

    public CloudCredentials ToCredentials() => new(DeviceToken, Token, ClientId);

    public CloudClientOptions WithDeviceToken(string? deviceToken) => this with { DeviceToken = deviceToken ?? "" };

    public static CloudClientOptions FromConfig(JsonObject? root, string dataDirectory, string? hostName = null)
    {
        var host = (string.IsNullOrWhiteSpace(hostName) ? Environment.MachineName : hostName).Trim();
        string Str(string key) => root?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
        bool Bool(string key) => root?[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        var apiUrl = Str("cloud_api_url").TrimEnd('/');
        var explicitClientId = Str("cloud_client_id");
        var clientId = !string.IsNullOrWhiteSpace(explicitClientId) && explicitClientId.Length <= 64
            ? explicitClientId
            : CloudClientIdentity.Resolve(dataDirectory, host);
        var realtime = Str("cloud_realtime").Trim().ToLowerInvariant();
        if (realtime is not ("auto" or "socketio" or "native")) realtime = "auto";
        var convertWorker = root?["cloud_convert_worker"] is JsonValue cw && cw.TryGetValue<bool>(out var cwVal) ? cwVal : true;
        var wsUrl = Str("cloud_ws_url").TrimEnd('/');
        return new CloudClientOptions
        {
            Enabled = Bool("cloud_enabled"),
            ApiUrl = apiUrl,
            Token = Str("cloud_token"),
            DeviceToken = Str("cloud_device_token"),
            ClientId = clientId,
            DeviceName = host.Length > 64 ? host[..64] : host,
            AutoAccept = Bool("cloud_auto_accept"),
            OwnerName = Str("cloud_owner_name"),
            TakeOrders = Bool("cloud_take_orders"),
            ConvertWorker = convertWorker,
            WsUrl = wsUrl,
            RealtimeProtocol = realtime,
        };
    }

    public override string ToString() =>
        $"CloudClientOptions {{ Enabled = {Enabled}, ApiUrl = {ApiUrl}, ClientId = {ClientId}, HasDeviceToken = {HasDeviceToken}, HasLegacyToken = {HasLegacyToken}, TakeOrders = {TakeOrders}, RealtimeProtocol = {RealtimeProtocol} }}";
}
