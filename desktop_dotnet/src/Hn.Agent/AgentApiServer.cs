using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.LocalServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Hn.Agent;

public sealed class AgentApiOptions
{
    /// <summary>X-Agent-Token（必须 ≥32 字符；同时写入 agent_api.json）；不写进日志/URL。</summary>
    public string Token { get; init; } = "";
    public string StateFile { get; init; } = "";
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; }
    public string App { get; init; } = "HN 打印工具";
    public string AppVersion { get; init; } = "";
    public int Schema { get; init; } = 1;
    public bool Enabled { get; init; } = true;
}

public sealed class AgentOpException : Exception
{
    public string Code { get; }
    public int HttpStatus { get; }

    public AgentOpException(string code, string message, int httpStatus = 500) : base(message)
    {
        Code = code;
        HttpStatus = httpStatus;
    }
}

public delegate Task<JsonNode?> AgentOpHandler(JsonObject parameters, CancellationToken cancellationToken);

/// <summary>
/// W6 Agent 回环 HTTP 端点（最小契约骨架；与 W4b 共用 LocalHttpHost）：
///   · POST /api，头 X-Agent-Token，体 {"op": "...", "params": {...}}（最多 1MiB）；响应 {"ok":true,"result":...}
///     或 {"ok":false,"error":{"code","message"}}；错误码 bad_request/too_large/unknown_op/internal/unauthorized；
///   · 只接受 loopback Host（由 LocalHttpHost 中间件）、无 CORS 头；401 由宿主直接返回；
///   · StartAsync 成功后在 StateFile 原子写 agent_api.json：enabled/schema/host/port/token/pid/app_version/app/started_at/updated_at；
///     目录不存在会创建；写入失败会停止宿主并抛错；
///   · DisposeAsync：停止宿主；只有状态文件仍是本实例（token 与 port 匹配）才删除，避免误删后启动实例的状态；
///   · 内置 `ping` op 仅返回服务存活；status/tabs/files 等业务 op 尚未实现，由调用方注册 handlers（本类不冒充完整 agent_ops）。
/// </summary>
public sealed class AgentApiServer : IAsyncDisposable
{
    public const int MaxBodyBytes = 1 << 20;
    private readonly string _token;
    private readonly string _stateFile;
    private readonly int _port;
    private readonly string _app;
    private readonly string _appVersion;
    private readonly int _schema;
    private readonly bool _enabled;
    private readonly long _startedAt;
    private readonly string _host;
    private LocalHttpHost? _hostService;
    private int _disposed;

    private AgentApiServer(AgentApiOptions options)
    {
        _token = options.Token;
        _stateFile = options.StateFile;
        _port = options.Port;
        _app = options.App;
        _appVersion = options.AppVersion;
        _schema = options.Schema;
        _enabled = options.Enabled;
        _host = options.Host;
        _startedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    public string BaseUrl => _hostService?.BaseUrl ?? "";
    public LocalHttpHost Host => _hostService ?? throw new InvalidOperationException("Agent API 尚未启动");

    public static string GenerateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static async Task<AgentApiServer> StartAsync(
        AgentApiOptions options,
        IReadOnlyDictionary<string, AgentOpHandler>? handlers = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Token) || options.Token.Length < 32)
            throw new ArgumentException("Agent token 至少 32 字符", nameof(options));
        if (string.IsNullOrWhiteSpace(options.StateFile))
            throw new ArgumentException("StateFile 不能为空", nameof(options));
        if (!string.Equals(options.Host, "127.0.0.1", StringComparison.Ordinal))
            throw new ArgumentException("Agent API 只允许绑定 127.0.0.1", nameof(options));

        var server = new AgentApiServer(options);
        var map = handlers is null
            ? new Dictionary<string, AgentOpHandler>(new AgentOpsService().Handlers(), StringComparer.Ordinal)
            : new Dictionary<string, AgentOpHandler>(handlers, StringComparer.Ordinal);
        map.TryAdd("ping", (_, _) => Task.FromResult<JsonNode?>(new JsonObject
        {
            ["pong"] = true,
            ["service"] = "hn-agent-api",
            ["pid"] = Environment.ProcessId,
        }));

        var host = await LocalHttpHost.StartAsync(
            new LocalHttpHostOptions { Port = options.Port, AccessToken = options.Token, ServiceName = "hn-agent-api" },
            app =>
            {
                app.MapGet("/ping", () => Results.Json(new JsonObject
                {
                    ["ok"] = true,
                    ["app"] = "h_n-printer",
                    ["schema"] = options.Schema,
                    ["version"] = options.AppVersion,
                    ["pid"] = Environment.ProcessId,
                    ["port"] = server._hostService?.Port ?? options.Port,
                }));
                app.MapPost("/api", context => HandleAsync(context, map));
            },
            cancellationToken).ConfigureAwait(false);
        server._hostService = host;
        try
        {
            server.WriteStateFile();
        }
        catch
        {
            await host.DisposeAsync().ConfigureAwait(false);
            server._hostService = null;
            throw;
        }

        return server;
    }

    private static async Task HandleAsync(HttpContext context, Dictionary<string, AgentOpHandler> handlers)
    {
        byte[] body;
        if (context.Request.ContentLength is long declared && declared > MaxBodyBytes)
        {
            await WriteErrorAsync(context, 413, "too_large", "请求体超过 1MiB 上限").ConfigureAwait(false);
            return;
        }

        using (var memory = new MemoryStream())
        {
            var buffer = new byte[8192];
            int read;
            while ((read = await context.Request.Body.ReadAsync(buffer.AsMemory(), context.RequestAborted).ConfigureAwait(false)) > 0)
            {
                if (memory.Length + read > MaxBodyBytes)
                {
                    await WriteErrorAsync(context, 413, "too_large", "请求体超过 1MiB 上限").ConfigureAwait(false);
                    return;
                }

                memory.Write(buffer, 0, read);
            }

            body = memory.ToArray();
        }

        JsonObject? envelope;
        try { envelope = JsonNode.Parse(Encoding.UTF8.GetString(body)) as JsonObject; }
        catch (JsonException) { envelope = null; }
        if (envelope is null)
        {
            await WriteErrorAsync(context, 400, "bad_request", "请求体必须是 JSON 对象").ConfigureAwait(false);
            return;
        }

        var op = (envelope["op"] is JsonValue opValue && opValue.TryGetValue<string>(out var opText) ? opText : "").Trim();
        if (op.Length == 0 || op.Length > 64)
        {
            await WriteErrorAsync(context, 400, "bad_request", "缺少 op 或 op 过长").ConfigureAwait(false);
            return;
        }

        JsonObject parameters;
        if (envelope["params"] is null) parameters = new JsonObject();
        else if (envelope["params"] is JsonObject jsonParams) parameters = (JsonObject)jsonParams.DeepClone();
        else
        {
            await WriteErrorAsync(context, 400, "bad_request", "params 必须是对象").ConfigureAwait(false);
            return;
        }

        if (!handlers.TryGetValue(op, out var handler))
        {
            await WriteErrorAsync(context, 404, "unknown_op", $"未知 op：{op}").ConfigureAwait(false);
            return;
        }

        try
        {
            var result = await handler(parameters, context.RequestAborted).ConfigureAwait(false);
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync(new JsonObject { ["ok"] = true, ["result"] = result }.ToJsonString()).ConfigureAwait(false);
        }
        catch (AgentOpException exception)
        {
            await WriteErrorAsync(context, StatusFor(exception), exception.Code, exception.Message).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            await WriteErrorAsync(context, 500, "internal", "op 执行异常").ConfigureAwait(false);
        }
    }

    private static async Task WriteErrorAsync(HttpContext context, int status, string code, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        var json = new JsonObject
        {
            ["ok"] = false,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        };
        await context.Response.WriteAsync(json.ToJsonString(), context.RequestAborted).ConfigureAwait(false);
    }

    private static int StatusFor(AgentOpException exception) => exception.Code switch
    {
        "not_found" or "unknown_op" => 404,
        "approval_denied" or "wrong_password" => 403,
        "frozen" or "busy" or "cloud_locked" or "confirm_required" or "no_member" or "pages_pending" or "print_blocked" or "needs_setup" or "finance_error" or "finance_timeout" => 409,
        "timeout" => 504,
        "too_large" => 413,
        "internal" => 500,
        "shutdown" => 503,
        _ => exception.HttpStatus == 500 ? 400 : exception.HttpStatus,
    };

    private void WriteStateFile()
    {
        var path = Path.GetFullPath(_stateFile);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var port = _hostService?.Port ?? _port;
        var root = new JsonObject
        {
            ["enabled"] = _enabled,
            ["schema"] = _schema,
            ["host"] = "127.0.0.1",
            ["port"] = port,
            ["token"] = _token,
            ["pid"] = Environment.ProcessId,
            ["app_version"] = _appVersion,
            ["app"] = _app,
            ["started_at"] = _startedAt,
            ["updated_at"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        };
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }

    private void TryDeleteOwnState(int expectedPort)
    {
        try
        {
            var path = Path.GetFullPath(_stateFile);
            if (!File.Exists(path)) return;
            if (JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject root
                && root["port"] is JsonValue pv && pv.TryGetValue<int>(out var port)
                && root["token"] is JsonValue tv && tv.TryGetValue<string>(out var token)
                && port == expectedPort
                && string.Equals(token, _token, StringComparison.Ordinal))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var host = _hostService;
        var actualPort = host?.Port ?? _port;
        _hostService = null;
        if (host is not null) await host.DisposeAsync().ConfigureAwait(false);
        TryDeleteOwnState(actualPort);
    }
}
