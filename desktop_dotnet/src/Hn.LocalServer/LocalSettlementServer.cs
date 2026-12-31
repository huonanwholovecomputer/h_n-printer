using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Hn.PrintWatch;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Hn.LocalServer;

public sealed record LocalSettlementOptions
{
    public int Port { get; init; }
    public string DataDirectory { get; init; } = "";
    public string StaticDirectory { get; init; } = "";
    public string? ExternalLedgerPath { get; init; }
    public string? PrintConfigPath { get; init; }
    public string? DataFile { get; init; }
    public string FinanceMode { get; init; } = "local";
    public string OwnerName { get; init; } = "";
    public string LaunchToken { get; init; } = "";
    public string CloudApiUrl { get; init; } = "";
    public string CloudToken { get; init; } = "";
    public int MaxRequestBodyBytes { get; init; } = 10 * 1024 * 1024;
    public string PrintModelJson { get; init; } = "{\"boot\":8.0,\"sheet\":3.5,\"flip\":0.0,\"manual\":1,\"source\":\"default\"}";
    public string LocalDbPath { get; init; } = "";
    public string BindingsFile { get; init; } = "";
    public string LogsDirectory { get; init; } = "";
    public string ClientId { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public bool TakeOrders { get; init; }
    /// <summary>跨机缩略图回源（/api/admin/local_order_thumb）的单次请求超时；默认 15s（测试可调小）。</summary>
    public TimeSpan ThumbProxyTimeout { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>跨机缩略图回源允许的最大字节数；默认 4MiB（与 stats_server._LOCAL_ORDER_THUMB_MAX_BYTES 一致）。</summary>
    public int ThumbProxyMaxBytes { get; init; } = 4 * 1024 * 1024;
}

/// <summary>
/// Hn.LocalServer（W4b 冲刺 B1）承接 stats_server.py 的本地结算服务，注册到共享 LocalHttpHost：
///   · 只绑 127.0.0.1（LocalHttpHost）+ Host 白名单 + X-Launch-Token 启动令牌（API 只认请求头；HTML 入口兼容 ?token=）；
///   · 静态：托管既有 local_print_tool/finance/settlement.html（不修改原文件），注入 __LAUNCH_TOKEN__/__FINANCE_MODE__/__PRINT_MODEL_JSON__；
///     路径严格限制在静态根内（拒绝 .. / 反斜杠 / NUL），HTML 不缓存；chart.umd.min.js 公共豁免（与 Python 一致）；
///   · GET /api/local/external_prints：ExternalPrintStore → 与云端 revenue 同构的外部单（只纳入 confirmed；页数/张数按单一真相）；
///   · POST /api/local/external_prints/status|meta：人工订正只允许终态/归属/类型；只认 confirmed 记录；坏账本 500 明确不假装成功；
///   · /api/proxy/*：严格白名单 + 归一化拒绝越界；出站 thread token 走 X-Printer-Token 头；缩略图/预览端点绝不在代理白名单；
///   · /api/local/file_preview/<id>：独立只读二进制路由（不进 /api/proxy）；校验 file_id/page；
///   · GET /api/local/data：读本地 print_data（剥离 _finance_credentials；缺失 exists=false）；
///   · GET /api/local/order_thumb/<订单号>：命中本机返回 X-Thumb-Source: local；本机缺失且配置 CloudApiUrl+CloudToken 时
///     回源 GET /api/admin/local_order_thumb（限体积/类型/超时，401/403/404/502 中文 message，成功带 X-Thumb-Source: cloud）。
/// </summary>
public sealed class LocalSettlementServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions ResponseJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly HttpClient ProxyClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    { Timeout = TimeSpan.FromSeconds(15) };

    private static readonly Regex PreviewId = new("^[0-9A-Za-z_-]{1,64}$", RegexOptions.CultureInvariant);
    private readonly LocalSettlementOptions _options;
    private readonly LocalHttpHost _host;
    private readonly string _launchToken;
    private readonly byte[] _launchTokenBytes;
    private readonly string _dataDirectory;
    private readonly string _staticDirectory;
    private readonly string _ledgerPath;
    private readonly string _printConfigPath;
    private readonly string _dataFile;
    private readonly string _bindingsFile;
    private readonly string _localDbFile;
    private readonly FinanceSecurity _finance;
    private readonly LocalThumbStore _thumbs;
    private readonly HttpClient _thumbClient;
    private readonly TimeSpan _thumbTimeout;
    private readonly int _thumbMaxBytes;

    private LocalSettlementServer(LocalSettlementOptions options, LocalHttpHost host, string launchToken)
    {
        _options = options;
        _host = host;
        _launchToken = launchToken;
        _launchTokenBytes = Encoding.UTF8.GetBytes(launchToken);
        _dataDirectory = Path.GetFullPath(string.IsNullOrWhiteSpace(options.DataDirectory) ? AppContext.BaseDirectory : options.DataDirectory);
        _staticDirectory = ResolveStaticDirectory(options.StaticDirectory);
        _ledgerPath = Path.GetFullPath(options.ExternalLedgerPath ?? Path.Combine(_dataDirectory, "external_prints.json"));
        _printConfigPath = Path.GetFullPath(options.PrintConfigPath ?? Path.Combine(_dataDirectory, "print_config.json"));
        _dataFile = Path.GetFullPath(options.DataFile ?? Path.Combine(_dataDirectory, "print_data.json"));
        _bindingsFile = Path.GetFullPath(string.IsNullOrWhiteSpace(options.BindingsFile) ? Path.Combine(_dataDirectory, "user_bindings.json") : options.BindingsFile);
        _localDbFile = Path.GetFullPath(string.IsNullOrWhiteSpace(options.LocalDbPath) ? Path.Combine(_dataDirectory, "printer-local.db") : options.LocalDbPath);
        _finance = new FinanceSecurity(_dataFile, string.IsNullOrWhiteSpace(options.LogsDirectory) ? Path.Combine(_dataDirectory, "logs") : options.LogsDirectory, options.FinanceMode);
        _thumbs = new LocalThumbStore(_dataDirectory);
        _thumbTimeout = options.ThumbProxyTimeout > TimeSpan.Zero ? options.ThumbProxyTimeout : TimeSpan.FromSeconds(15);
        _thumbMaxBytes = options.ThumbProxyMaxBytes > 0 ? options.ThumbProxyMaxBytes : 4 * 1024 * 1024;
        _thumbClient = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        })
        { Timeout = _thumbTimeout };
    }

    public LocalHttpHost Host => _host;
    public string BaseUrl => _host.BaseUrl;
    public string LaunchToken => _launchToken;
    public string LaunchUrl => $"{BaseUrl}/?token={Uri.EscapeDataString(_launchToken)}";
    public string StaticDirectory => _staticDirectory;
    public string LedgerPath => _ledgerPath;

    public static async Task<LocalSettlementServer> StartAsync(LocalSettlementOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new LocalSettlementOptions();
        var token = string.IsNullOrWhiteSpace(options.LaunchToken) ? NewToken() : options.LaunchToken;
        LocalSettlementServer? server = null;
        var host = await LocalHttpHost.StartAsync(new LocalHttpHostOptions { Port = options.Port, ServiceName = "hn-settlement" }, app =>
        {
            // security headers on every response (incl. 403/404)
            app.Use(async (context, next) =>
            {
                context.Response.OnStarting(() =>
                {
                    context.Response.Headers["X-Frame-Options"] = "DENY";
                    context.Response.Headers["Referrer-Policy"] = "no-referrer";
                    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                    return Task.CompletedTask;
                });
                if (HttpMethods.IsOptions(context.Request.Method))
                {
                    context.Response.StatusCode = 204;
                    var origin = context.Request.Headers.Origin.ToString();
                    if (string.Equals(origin, server?.BaseUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        context.Response.Headers["Access-Control-Allow-Origin"] = origin;
                        context.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, DELETE, OPTIONS";
                        context.Response.Headers["Access-Control-Allow-Headers"] = "X-Launch-Token, X-Finance-Session, Content-Type";
                        context.Response.Headers["Access-Control-Max-Age"] = "600";
                    }
                    return;
                }
                await next().ConfigureAwait(false);
            });
            // raw proxy middleware: inspect original encoded target before routing normalizes it
            app.Use(async (context, next) =>
            {
                var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? (context.Request.Path + context.Request.QueryString);
                var queryIndex = rawTarget.IndexOf('?');
                var rawPath = queryIndex >= 0 ? rawTarget[..queryIndex] : rawTarget;
                if (rawPath.StartsWith(SettlementProxyPolicy.Prefix, StringComparison.Ordinal))
                {
                    await server!.HandleProxyAsync(context, rawPath, queryIndex >= 0 ? rawTarget[(queryIndex + 1)..] : "", server).ConfigureAwait(false);
                    return;
                }
                await next().ConfigureAwait(false);
            });

            app.MapGet("/api/health", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                var cloudReachable = await server.ProbeCloudHealthAsync(context.RequestAborted).ConfigureAwait(false);
                await WriteJsonAsync(context, 200, new JsonObject
                {
                    ["success"] = true,
                    ["status"] = "ok",
                    ["service"] = "hn-settlement",
                    ["finance_mode"] = server._options.FinanceMode,
                    ["cloud"] = cloudReachable,
                }).ConfigureAwait(false);
            });
            app.MapGet("/api/local/external_prints", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                try
                {
                    var store = new ExternalPrintStore(server._ledgerPath);
                    IReadOnlyList<ExternalPrintRecord> items;
                    try { items = store.Load(); } catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException) { items = Array.Empty<ExternalPrintRecord>(); }
                    var (simplex, duplex) = SettlementMath.PricesFromConfig(server._printConfigPath);
                    var owner = server.ResolveOwnerName();
                    var query = context.Request.Query;
                    var payload = SettlementMath.BuildExternalPrintsPayload(items, simplex, duplex, owner, query["start_date"].ToString(), query["end_date"].ToString());
                    await WriteJsonAsync(context, 200, payload).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    await WriteJsonAsync(context, 500, new JsonObject { ["success"] = false, ["code"] = "internal_error", ["message"] = "读取外部打印账本失败（" + exception.GetType().Name + "）" }).ConfigureAwait(false);
                }
            });
            app.MapPost("/api/local/external_prints/status", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                if (!await server.RequireFinanceWriteAsync(context, "orderstatus").ConfigureAwait(false)) return;
                var (body, bad) = await ReadJsonObjectAsync(context, server._options.MaxRequestBodyBytes).ConfigureAwait(false);
                if (body is null) { await WriteJsonAsync(context, bad, new JsonObject { ["success"] = false, ["code"] = "bad_json", ["message"] = bad == 413 ? "请求体过大" : "请求体不是合法 JSON 对象" }).ConfigureAwait(false); return; }
                try
                {
                    var store = new ExternalPrintStore(server._ledgerPath);
                    var result = SettlementMath.SetExternalOrderStatus(store, body["order_id"]?.ToString(), body["status"]?.ToString(), body["by"]?.ToString() ?? "");
                    var response = new JsonObject { ["success"] = result.Ok, ["message"] = result.Ok ? "状态已订正" : result.Message };
                    if (!result.Ok) response["code"] = result.Code;
                    foreach (var pair in result.Info) response[pair.Key] = pair.Value?.DeepClone();
                    await WriteJsonAsync(context, result.HttpStatus, response).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    await WriteJsonAsync(context, 500, new JsonObject { ["success"] = false, ["code"] = "internal_error", ["message"] = "账本写入失败（" + exception.GetType().Name + "）" }).ConfigureAwait(false);
                }
            });
            app.MapPost("/api/local/external_prints/meta", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                if (!await server.RequireFinanceWriteAsync(context, "orderstatus").ConfigureAwait(false)) return;
                var (body, bad) = await ReadJsonObjectAsync(context, server._options.MaxRequestBodyBytes).ConfigureAwait(false);
                if (body is null) { await WriteJsonAsync(context, bad, new JsonObject { ["success"] = false, ["code"] = "bad_json", ["message"] = bad == 413 ? "请求体过大" : "请求体不是合法 JSON 对象" }).ConfigureAwait(false); return; }
                var hasOwner = body.ContainsKey("owner_name");
                var hasType = body.ContainsKey("order_type");
                var owner = hasOwner ? (body["owner_name"]?.ToString() ?? "").Trim() : null;
                if (hasOwner && string.IsNullOrEmpty(owner))
                {
                    await WriteJsonAsync(context, 400, new JsonObject { ["success"] = false, ["code"] = "bad_owner", ["message"] = "所属人不能为空" }).ConfigureAwait(false);
                    return;
                }

                try
                {
                    var store = new ExternalPrintStore(server._ledgerPath);
                    var result = SettlementMath.SetExternalOrderMeta(store, body["order_id"]?.ToString(), owner, hasType ? (body["order_type"]?.ToString() ?? "") : null);
                    var response = new JsonObject { ["success"] = result.Ok, ["message"] = result.Ok ? "已更新" : result.Message };
                    if (!result.Ok) response["code"] = result.Code;
                    foreach (var pair in result.Info) response[pair.Key] = pair.Value?.DeepClone();
                    await WriteJsonAsync(context, result.HttpStatus, response).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    await WriteJsonAsync(context, 500, new JsonObject { ["success"] = false, ["code"] = "internal_error", ["message"] = "账本写入失败（" + exception.GetType().Name + "）" }).ConfigureAwait(false);
                }
            });
            app.MapGet("/api/local/data", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                await server.ServeLocalDataAsync(context).ConfigureAwait(false);
            });
            app.MapPost("/api/local/data", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                if (!await server.RequireFinanceWriteAsync(context, null).ConfigureAwait(false)) return;
                await server.HandlePostLocalDataAsync(context).ConfigureAwait(false);
            });
            app.MapDelete("/api/local/data", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                if (!await server.RequireFinanceWriteAsync(context, null).ConfigureAwait(false)) return;
                await server.HandleDeleteLocalDataAsync(context).ConfigureAwait(false);
            });
            app.MapGet("/api/local/finance_auth/status", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                await server.HandleFinanceStatusAsync(context).ConfigureAwait(false);
            });
            app.MapPost("/api/local/finance_auth/status", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                await server.HandleFinanceStatusAsync(context).ConfigureAwait(false);
            });
            app.MapPost("/api/local/finance_auth/unlock", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                await server.HandleFinanceUnlockAsync(context).ConfigureAwait(false);
            });
            app.MapPost("/api/local/finance_auth/setup", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                await server.HandleFinanceSetupAsync(context).ConfigureAwait(false);
            });
            app.MapPost("/api/local/finance_auth/password", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                await server.HandleFinancePasswordAsync(context).ConfigureAwait(false);
            });
            app.MapPost("/api/local/finance_auth/logout", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                var revoked = server._finance.RevokeSession(context.Request.Headers["X-Finance-Session"].ToString());
                await WriteJsonAsync(context, 200, new JsonObject { ["success"] = true, ["revoked"] = revoked }).ConfigureAwait(false);
            });
            app.MapPost("/api/local/finance_integrity/ack", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                if (!await server.RequireFinanceWriteAsync(context, null).ConfigureAwait(false)) return;
                await server.HandleFinanceIntegrityAckAsync(context).ConfigureAwait(false);
            });
            app.MapGet("/api/local/bindings", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                await WriteJsonAsync(context, 200, new JsonObject { ["success"] = true, ["bindings"] = server.LoadBindings() }).ConfigureAwait(false);
            });
            app.MapPost("/api/local/bindings", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                if (!await server.RequireFinanceWriteAsync(context, null).ConfigureAwait(false)) return;
                await server.HandlePostBindingsAsync(context).ConfigureAwait(false);
            });
            app.MapGet("/api/local/device", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                await WriteJsonAsync(context, 200, new JsonObject
                {
                    ["success"] = true,
                    ["device"] = new JsonObject
                    {
                        ["client_id"] = server._options.ClientId ?? "",
                        ["device_name"] = server._options.DeviceName ?? Environment.MachineName,
                        ["take_orders"] = server._options.TakeOrders,
                    },
                }).ConfigureAwait(false);
            });
            app.MapGet("/api/local/orders", async (HttpContext context) =>
            {
                if (!server!.RequireToken(context)) return;
                var query = context.Request.Query;
                var (payload, ok, _) = LocalOrdersProjection.Project(server._localDbFile, query["owner"].ToString(), query["start_date"].ToString(), query["end_date"].ToString());
                await WriteJsonAsync(context, ok ? 200 : 500, payload).ConfigureAwait(false);
            });
            app.MapGet("/api/local/order_thumb/{order}", async (HttpContext context, string order) =>
            {
                if (!server!.RequireToken(context)) return;
                await server.ServeOrderThumbAsync(context, order).ConfigureAwait(false);
            });
            app.MapGet("/api/local/file_preview/{id}", async (HttpContext context, string id) =>
            {
                if (!server!.RequireToken(context)) return;
                if (!PreviewId.IsMatch(id)) { await WriteJsonAsync(context, 400, new JsonObject { ["success"] = false, ["code"] = "bad_file_id", ["message"] = "非法文件 ID" }).ConfigureAwait(false); return; }
                var pageRaw = context.Request.Query["page"].ToString();
                var page = int.TryParse(pageRaw, out var p) && p > 0 ? p : 1;
                await server.ServeFilePreviewAsync(context, id, page).ConfigureAwait(false);
            });
            app.MapMethods("/{**path}", new[] { "GET", "HEAD" }, async (HttpContext context) => await server!.ServeStaticAsync(context).ConfigureAwait(false));
        }, cancellationToken).ConfigureAwait(false);
        server = new LocalSettlementServer(options, host, token);
        return server;
    }

    private static string NewToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(24);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string ResolveStaticDirectory(string configured)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured);
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "finance"));
        candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "local_print_tool", "finance"));
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            candidates.Add(Path.Combine(dir.FullName, "local_print_tool", "finance"));
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(Path.Combine(candidate, "settlement.html"))) return Path.GetFullPath(candidate);
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException) { }
        }

        return Path.GetFullPath(candidates[0]);
    }

    private bool TokenValid(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate)) return false;
        var bytes = Encoding.UTF8.GetBytes(candidate);
        return bytes.Length == _launchTokenBytes.Length && CryptographicOperations.FixedTimeEquals(bytes, _launchTokenBytes);
    }

    private bool RequireToken(HttpContext context)
    {
        if (TokenValid(context.Request.Headers["X-Launch-Token"].ToString())) return true;
        _ = WriteJsonAsync(context, 403, new JsonObject { ["success"] = false, ["message"] = "未授权：请通过本地打印工具打开收支清算" });
        return false;
    }

    private string ResolveOwnerName()
    {
        if (!string.IsNullOrWhiteSpace(_options.OwnerName)) return _options.OwnerName.Trim();
        try
        {
            if (File.Exists(_printConfigPath))
            {
                var root = JsonNode.Parse(File.ReadAllText(_printConfigPath)) as JsonObject;
                foreach (var key in new[] { "cloud_owner_name", "owner_name", "device_owner", "owner" })
                {
                    if (root?[key] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)) return text.Trim();
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        return "";
    }

    private static async Task<(JsonObject? Body, int Status)> ReadJsonObjectAsync(HttpContext context, int maxBytes)
    {
        if (context.Request.ContentLength is > 0 && context.Request.ContentLength > maxBytes) return (null, 413);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes) return (null, 413);
            buffer.Write(chunk, 0, read);
        }

        try
        {
            var node = JsonNode.Parse(Encoding.UTF8.GetString(buffer.ToArray()));
            return node is JsonObject obj ? (obj, 200) : (null, 400);
        }
        catch (JsonException)
        {
            return (null, 400);
        }
    }

    private static string? RequiredFinanceModuleForWrite(string path) => path switch
    {
        "/api/local/external_prints/status" or "/api/local/external_prints/meta" => "orderstatus",
        "/api/proxy/admin/order_status" or "/api/proxy/admin/order_type" or "/api/proxy/admin/order_user" => "orderstatus",
        "/api/proxy/pricing" => "settings",
        "/api/proxy/printer/bind_owner" or "/api/proxy/printer/devices/delete" or "/api/proxy/printer/devices/cleanup" or "/api/proxy/printer/capability" => "auth",
        _ => null,
    };

    private async Task<bool> RequireFinanceWriteAsync(HttpContext context, string? module)
    {
        var token = context.Request.Headers["X-Finance-Session"].ToString();
        var (ok, code, message, _) = _finance.VerifyWriteSession(token, module);
        if (ok) return true;
        var status = code == "finance_session_expired" ? 401 : 403;
        _finance.Audit("write_denied", module ?? "-", new JsonObject { ["path"] = context.Request.Path.Value ?? "", ["code"] = code });
        await WriteJsonAsync(context, status, new JsonObject { ["success"] = false, ["code"] = code, ["message"] = message }).ConfigureAwait(false);
        return false;
    }

    private JsonNode LoadBindings()
    {
        try
        {
            if (!File.Exists(_bindingsFile)) return new JsonObject();
            return JsonNode.Parse(File.ReadAllText(_bindingsFile, Encoding.UTF8)) ?? new JsonObject();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return new JsonObject();
        }
    }

    private async Task HandlePostBindingsAsync(HttpContext context)
    {
        var (body, bad) = await ReadJsonObjectAsync(context, _options.MaxRequestBodyBytes).ConfigureAwait(false);
        if (body is null)
        {
            await WriteJsonAsync(context, bad == 413 ? 413 : 400, new JsonObject { ["success"] = false, ["message"] = bad == 413 ? "请求体过大" : "绑定配置必须是 JSON 对象" }).ConfigureAwait(false);
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(_bindingsFile);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            var temp = _bindingsFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, body.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true }), new UTF8Encoding(false));
            File.Move(temp, _bindingsFile, overwrite: true);
            _finance.Audit("bindings_write", "bindings", new JsonObject { ["keys"] = body.Count });
            await WriteJsonAsync(context, 200, new JsonObject { ["success"] = true, ["message"] = "绑定已保存" }).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["success"] = false, ["message"] = exception.Message }).ConfigureAwait(false);
        }
    }

    private async Task HandlePostLocalDataAsync(HttpContext context)
    {
        var (body, bad) = await ReadJsonObjectAsync(context, _options.MaxRequestBodyBytes).ConfigureAwait(false);
        if (body is null)
        {
            await WriteJsonAsync(context, bad == 413 ? 413 : 400, new JsonObject { ["success"] = false, ["code"] = "bad_request", ["message"] = "请求体不是合法 JSON" }).ConfigureAwait(false);
            return;
        }
        var dataNode = body.ContainsKey("data") ? body["data"] : body;
        if (dataNode is not JsonObject data)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["success"] = false, ["code"] = "bad_data", ["message"] = "data 必须是对象" }).ConfigureAwait(false);
            return;
        }
        try
        {
            _finance.WriteData(data);
            await WriteJsonAsync(context, 200, new JsonObject { ["success"] = true, ["message"] = "数据已保存" }).ConfigureAwait(false);
        }
        catch (FinanceReadOnlyException exception)
        {
            await WriteJsonAsync(context, 423, new JsonObject { ["success"] = false, ["code"] = "integrity_readonly", ["read_only"] = true, ["message"] = exception.Message }).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["success"] = false, ["message"] = "保存失败: " + exception.GetType().Name + "（" + Path.GetFileName(_dataFile) + "）" }).ConfigureAwait(false);
        }
    }

    private async Task HandleDeleteLocalDataAsync(HttpContext context)
    {
        try
        {
            _finance.DeleteData();
            await WriteJsonAsync(context, 200, new JsonObject { ["success"] = true, ["message"] = "本地数据已清空" }).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["success"] = false, ["message"] = "删除失败: " + exception.GetType().Name }).ConfigureAwait(false);
        }
    }

    private async Task HandleFinanceStatusAsync(HttpContext context)
    {
        if (_finance.Integrity == "unknown") _finance.CheckIntegrity();
        var payload = _finance.StatusPayload(context.Request.Headers["X-Finance-Session"].ToString());
        var output = new JsonObject { ["success"] = true };
        foreach (var pair in payload) output[pair.Key] = pair.Value?.DeepClone();
        await WriteJsonAsync(context, 200, output).ConfigureAwait(false);
    }

    private async Task HandleFinanceUnlockAsync(HttpContext context)
    {
        var (body, _) = await ReadJsonObjectAsync(context, _options.MaxRequestBodyBytes).ConfigureAwait(false);
        if (body is null)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["success"] = false, ["code"] = "bad_request", ["message"] = "请求体不是合法 JSON" }).ConfigureAwait(false);
            return;
        }
        var module = body["module"] is JsonValue mv && mv.TryGetValue<string>(out var moduleText) ? moduleText : "";
        var password = body["password"] is JsonValue pv && pv.TryGetValue<string>(out var passwordText) ? passwordText : "";
        var (ok, code, info) = _finance.Unlock(module, password);
        if (ok)
        {
            var output = new JsonObject { ["success"] = true };
            foreach (var pair in info) output[pair.Key] = pair.Value?.DeepClone();
            await WriteJsonAsync(context, 200, output).ConfigureAwait(false);
            return;
        }
        var status = code is "needs_setup" or "default_password" or "wrong_password" ? 403 : 400;
        await WriteJsonAsync(context, status, new JsonObject { ["success"] = false, ["code"] = code, ["message"] = info["message"]?.ToString() ?? "解锁失败" }).ConfigureAwait(false);
    }

    private async Task HandleFinanceSetupAsync(HttpContext context)
    {
        var (body, _) = await ReadJsonObjectAsync(context, _options.MaxRequestBodyBytes).ConfigureAwait(false);
        if (body is null)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["success"] = false, ["code"] = "bad_request", ["message"] = "请求体不是合法 JSON" }).ConfigureAwait(false);
            return;
        }
        var module = body["module"] is JsonValue mv && mv.TryGetValue<string>(out var mt) && !string.IsNullOrWhiteSpace(mt) ? mt : "all";
        var password = body["new_password"] is JsonValue pv && pv.TryGetValue<string>(out var pt) ? pt : "";
        var (ok, code, info) = _finance.Setup(module, password);
        if (ok)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["success"] = true, ["modules"] = info?["modules"]?.DeepClone(), ["stored"] = info?["stored"]?.DeepClone() }).ConfigureAwait(false);
            return;
        }
        var status = code is "already_configured" or "read_only" ? 403 : 400;
        await WriteJsonAsync(context, status, new JsonObject { ["success"] = false, ["code"] = code, ["message"] = info?["message"]?.ToString() ?? "设置密码失败" }).ConfigureAwait(false);
    }

    private async Task HandleFinancePasswordAsync(HttpContext context)
    {
        var (body, _) = await ReadJsonObjectAsync(context, _options.MaxRequestBodyBytes).ConfigureAwait(false);
        if (body is null)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["success"] = false, ["code"] = "bad_request", ["message"] = "请求体不是合法 JSON" }).ConfigureAwait(false);
            return;
        }
        var module = body["module"] is JsonValue mv && mv.TryGetValue<string>(out var mt) ? mt : "";
        var newPassword = body["new_password"] is JsonValue pv && pv.TryGetValue<string>(out var pt) ? pt : "";
        var token = context.Request.Headers["X-Finance-Session"].ToString();
        var (ok, code, info) = _finance.ChangePassword(module, newPassword, token);
        if (ok)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["success"] = true, ["module"] = module, ["stored_hash"] = info["stored_hash"]?.ToString() ?? "" }).ConfigureAwait(false);
            return;
        }
        var status = code == "finance_session_expired" ? 401 : code == "finance_session_forbidden" ? 403 : 400;
        var message = code == "finance_session_forbidden" ? "修改密码需要先解锁「设置」模块" : info["message"]?.ToString() ?? "改密失败";
        await WriteJsonAsync(context, status, new JsonObject { ["success"] = false, ["code"] = code, ["message"] = message }).ConfigureAwait(false);
    }

    private async Task HandleFinanceIntegrityAckAsync(HttpContext context)
    {
        var (body, _) = await ReadJsonObjectAsync(context, _options.MaxRequestBodyBytes).ConfigureAwait(false);
        var confirm = body?["confirm"] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
        var (ok, code, info) = _finance.AcknowledgeIntegrity(confirm);
        if (ok)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["success"] = true, ["integrity"] = info["integrity"]?.ToString() ?? "resealed" }).ConfigureAwait(false);
            return;
        }
        await WriteJsonAsync(context, 400, new JsonObject { ["success"] = false, ["code"] = code, ["message"] = info["message"]?.ToString() ?? "确认失败" }).ConfigureAwait(false);
    }

    private async Task ServeOrderThumbAsync(HttpContext context, string order)
    {
        var orderNumber = (order ?? "").Trim().Trim('/');
        if (orderNumber.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["success"] = false, ["message"] = "订单号不能为空" }).ConfigureAwait(false);
            return;
        }
        var name = context.Request.Query["name"].ToString().Trim();
        var page = int.TryParse(context.Request.Query["page"].ToString(), out var parsed) ? parsed : 1;
        page = Math.Clamp(page, 1, 999);
        var result = _thumbs.Read(orderNumber, name, page);
        if (result.Data is null)
        {
            if (result.Status != 404)
            {
                await WriteJsonAsync(context, result.Status, new JsonObject
                {
                    ["success"] = false,
                    ["message"] = result.Error is { Length: > 0 } error ? error : "本机缩略图文件异常",
                }).ConfigureAwait(false);
                return;
            }
            var apiUrl = (_options.CloudApiUrl ?? "").Trim().TrimEnd('/');
            var token = (_options.CloudToken ?? "").Trim();
            if (apiUrl.Length > 0 && token.Length > 0)
            {
                await ProxyCloudLocalOrderThumbAsync(context, apiUrl, token, orderNumber, name, page, result.Pages).ConfigureAwait(false);
                return;
            }
            await WriteJsonAsync(context, 404, new JsonObject
            {
                ["success"] = false,
                ["message"] = result.Error is { Length: > 0 } msg
                    ? msg
                    : "本机未找到该单缩略图（当前未连接云端，无法查看其他电脑的本地单；若是本机旧单，重打一次即可生成）",
            }).ConfigureAwait(false);
            return;
        }
        var data = result.Data;
        context.Response.StatusCode = 200;
        context.Response.ContentType = result.ContentType;
        context.Response.ContentLength = data.Length;
        context.Response.Headers["X-Preview-Page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.Response.Headers["X-Preview-Pages"] = result.Pages.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.Response.Headers["X-Thumb-Source"] = "local";
        context.Response.Headers["Cache-Control"] = "no-store";
        await context.Response.Body.WriteAsync(data, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task ProxyCloudLocalOrderThumbAsync(
        HttpContext context, string apiUrl, string token, string orderNumber, string name, int page, int localPages)
    {
        if (!Uri.TryCreate(apiUrl, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            await WriteJsonAsync(context, 502, new JsonObject
            {
                ["success"] = false,
                ["message"] = "本机未找到该单缩略图，尝试从云端拉取失败（请检查网络连接后重试）",
            }).ConfigureAwait(false);
            return;
        }
        var url = $"{apiUrl}/api/admin/local_order_thumb?order_number={Uri.EscapeDataString(orderNumber)}"
            + $"&name={Uri.EscapeDataString(name)}&page={page.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("X-Printer-Token", token);
        HttpResponseMessage response;
        try
        {
            response = await _thumbClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException or InvalidOperationException)
        {
            await WriteJsonAsync(context, 502, new JsonObject
            {
                ["success"] = false,
                ["message"] = "本机未找到该单缩略图，尝试从云端拉取失败（请检查网络连接后重试）",
            }).ConfigureAwait(false);
            return;
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            var contentType = (response.Content.Headers.ContentType?.MediaType ?? "").Trim().ToLowerInvariant();
            if (status == 200 && contentType is "image/webp" or "image/jpeg" or "image/png")
            {
                byte[]? body;
                bool tooLarge;
                try
                {
                    (body, tooLarge) = await ReadContentLimitedAsync(response.Content, _thumbMaxBytes, context.RequestAborted).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException or InvalidOperationException)
                {
                    await WriteJsonAsync(context, 502, new JsonObject
                    {
                        ["success"] = false,
                        ["message"] = "本机未找到该单缩略图，尝试从云端拉取失败（请检查网络连接后重试）",
                    }).ConfigureAwait(false);
                    return;
                }

                if (tooLarge || body is null || body.Length == 0)
                {
                    await WriteJsonAsync(context, 502, new JsonObject
                    {
                        ["success"] = false,
                        ["message"] = "云端返回的缩略图异常（体积超限）",
                    }).ConfigureAwait(false);
                    return;
                }

                context.Response.StatusCode = 200;
                context.Response.ContentType = contentType;
                context.Response.ContentLength = body.Length;
                context.Response.Headers["X-Preview-Page"] = SafeHeaderValue(response, "X-Preview-Page", page);
                context.Response.Headers["X-Preview-Pages"] = SafeHeaderValue(response, "X-Preview-Pages", page);
                context.Response.Headers["X-Thumb-Source"] = "cloud";
                context.Response.Headers["Cache-Control"] = "no-store";
                await context.Response.Body.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
                return;
            }

            // 明确区分各类原因：旧服务端未部署接口 / 权限不足 / 云端无图或已过期清理。
            string cloudMessage = "";
            var isJson = false;
            try
            {
                var (errorBody, _) = await ReadContentLimitedAsync(response.Content, 256 * 1024, context.RequestAborted).ConfigureAwait(false);
                if (errorBody is { Length: > 0 } && JsonNode.Parse(errorBody) is JsonObject errorObject)
                {
                    isJson = true;
                    cloudMessage = errorObject["message"] is JsonValue messageValue && messageValue.TryGetValue<string>(out var message)
                        ? message.Trim()
                        : "";
                }
            }
            catch (Exception exception) when (exception is JsonException or HttpRequestException or TaskCanceledException or OperationCanceledException or IOException or InvalidOperationException or NotSupportedException)
            {
                isJson = false;
                cloudMessage = "";
            }

            if (status is 401 or 403)
            {
                var reason = cloudMessage.Length > 0 ? cloudMessage : "打印机令牌缺少管理员权限或已失效";
                await WriteJsonAsync(context, status, new JsonObject
                {
                    ["success"] = false,
                    ["message"] = $"本机未找到该单缩略图；云端拒绝访问（{reason}）",
                }).ConfigureAwait(false);
                return;
            }

            if (status == 404)
            {
                string message;
                if (!isJson)
                {
                    message = "本机未找到该单缩略图，且云端尚未更新跨机本地缩略图接口（请更新服务端后重试）";
                }
                else if (cloudMessage.Length > 0)
                {
                    message = $"本机未找到该单缩略图；{cloudMessage}";
                }
                else if (page > 1 && localPages > 0)
                {
                    message = $"这一页没有本地缩略图（本机共 {localPages} 页，云端也未找到第 {page} 页）";
                }
                else
                {
                    message = "本机和云端均未找到该单缩略图（可能打印时离线、版本过旧未回传，或已按保留期清理）";
                }
                await WriteJsonAsync(context, 404, new JsonObject { ["success"] = false, ["message"] = message }).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(context, 502, new JsonObject
            {
                ["success"] = false,
                ["message"] = $"本机未找到该单缩略图；云端返回异常（HTTP {status}）",
            }).ConfigureAwait(false);
        }
    }

    private static async Task<(byte[]? Data, bool TooLarge)> ReadContentLimitedAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long declared && declared > maxBytes) return (null, true);
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes) return (null, true);
            buffer.Write(chunk, 0, read);
        }
        return (buffer.ToArray(), false);
    }

    private static string SafeHeaderValue(HttpResponseMessage response, string headerName, int fallback)
    {
        var fallbackText = fallback.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!response.Headers.TryGetValues(headerName, out var values)) return fallbackText;
        var text = string.Join(",", values).Trim();
        if (text.Length == 0 || text.Length > 16 || text.Any(c => c < ' ' || c == '\x7f')) return fallbackText;
        return text;
    }

    private async Task<bool> ProbeCloudHealthAsync(CancellationToken cancellationToken)
    {
        if (!string.Equals(_options.FinanceMode, "cloud", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(_options.CloudApiUrl))
        {
            return false;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            var url = _options.CloudApiUrl.TrimEnd('/') + "/api/pricing";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(_options.CloudToken)) req.Headers.TryAddWithoutValidation("X-Printer-Token", _options.CloudToken);
            if (!string.IsNullOrWhiteSpace(_options.ClientId)) req.Headers.TryAddWithoutValidation("X-Client-Id", _options.ClientId);
            using var resp = await ProxyClient.SendAsync(req, cts.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    private static async Task WriteJsonAsync(HttpContext context, int status, JsonNode payload)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(payload.ToJsonString(ResponseJson), context.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleProxyAsync(HttpContext context, string rawPath, string rawQuery, LocalSettlementServer server)
    {
        if (!server.RequireToken(context)) return;
        var (target, code) = SettlementProxyPolicy.Normalize(rawPath);
        if (code.Length > 0)
        {
            await WriteJsonAsync(context, code == "bad_path" ? 400 : 403, new JsonObject
            {
                ["success"] = false,
                ["code"] = "proxy_path_" + code,
                ["message"] = "代理路径越界或不在白名单内",
            }).ConfigureAwait(false);
            return;
        }

        var method = context.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsPost(method))
        {
            await WriteJsonAsync(context, 405, new JsonObject { ["success"] = false, ["message"] = "不支持的方法" }).ConfigureAwait(false);
            return;
        }

        if (HttpMethods.IsPost(method) && !await RequireFinanceWriteAsync(context, RequiredFinanceModuleForWrite(target)).ConfigureAwait(false)) return;

        if (string.IsNullOrWhiteSpace(_options.CloudApiUrl))
        {
            await WriteJsonAsync(context, 502, new JsonObject { ["success"] = false, ["message"] = "未配置云端 API（无法代理）" }).ConfigureAwait(false);
            return;
        }

        byte[]? requestBody = null;
        if (HttpMethods.IsPost(method))
        {
            if (context.Request.ContentLength is > 0 && context.Request.ContentLength > _options.MaxRequestBodyBytes)
            {
                await WriteJsonAsync(context, 413, new JsonObject { ["success"] = false, ["message"] = "请求体过大" }).ConfigureAwait(false);
                return;
            }

            using var ms = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > _options.MaxRequestBodyBytes)
                {
                    await WriteJsonAsync(context, 413, new JsonObject { ["success"] = false, ["message"] = "请求体过大" }).ConfigureAwait(false);
                    return;
                }
                ms.Write(chunk, 0, read);
            }
            requestBody = ms.ToArray();
        }

        var safeQuery = SettlementProxyPolicy.StripTokenFromQuery(rawQuery);
        var url = _options.CloudApiUrl.TrimEnd('/') + target + (safeQuery.Length > 0 ? "?" + safeQuery : "");
        using var request = new HttpRequestMessage(HttpMethods.IsPost(method) ? HttpMethod.Post : HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(_options.CloudToken)) request.Headers.TryAddWithoutValidation("X-Printer-Token", _options.CloudToken);
        if (!string.IsNullOrWhiteSpace(_options.ClientId)) request.Headers.TryAddWithoutValidation("X-Client-Id", _options.ClientId);
        if (requestBody is not null)
        {
            request.Content = new ByteArrayContent(requestBody);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        try
        {
            using var response = await ProxyClient.SendAsync(request, context.RequestAborted).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(context.RequestAborted).ConfigureAwait(false);
            JsonNode? parsed;
            try { parsed = JsonNode.Parse(bytes); }
            catch (JsonException)
            {
                await WriteJsonAsync(context, 502, new JsonObject { ["success"] = false, ["message"] = "云端响应格式错误" }).ConfigureAwait(false);
                return;
            }
            if (parsed is null)
            {
                await WriteJsonAsync(context, 502, new JsonObject { ["success"] = false, ["message"] = "云端响应格式错误" }).ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsPost(method) && target == "/api/pricing" && parsed is JsonObject okObject && okObject["success"] is JsonValue okValue && okValue.TryGetValue<bool>(out var success) && success && requestBody is not null)
            {
                try
                {
                    var requestObject = JsonNode.Parse(Encoding.UTF8.GetString(requestBody)) as JsonObject;
                    if (requestObject?["pricing"] is JsonObject pricing && pricing.Count > 0) MirrorCloudPricing(pricing);
                }
                catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or ArgumentException) { }
            }
            await WriteJsonAsync(context, (int)response.StatusCode, parsed).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
        {
            await WriteJsonAsync(context, 502, new JsonObject { ["success"] = false, ["message"] = "请求云端失败: 网络错误" }).ConfigureAwait(false);
        }
    }

    private void MirrorCloudPricing(JsonObject pricing)
    {
        try
        {
            var cachePath = Path.Combine(_dataDirectory, "pricing_cache.json");
            var cache = new JsonObject
            {
                ["pricing"] = pricing.DeepClone(),
                ["source"] = "cloud",
                ["fetched_at"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            };
            AtomicWriteTextLocal(cachePath, cache.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true }));
            AtomicWriteTextLocal(Path.Combine(_dataDirectory, "pricing_touch.json"), DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
            _finance.Audit("pricing_write", "settings", new JsonObject { ["keys"] = new JsonArray(pricing.Select(pair => (JsonNode?)pair.Key).OrderBy(k => k?.ToString(), StringComparer.Ordinal).ToArray()) }, new JsonObject { ["success"] = true });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }

    private static void AtomicWriteTextLocal(string path, string text)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }

    private async Task ServeFilePreviewAsync(HttpContext context, string id, int page)
    {
        if (string.IsNullOrWhiteSpace(_options.CloudApiUrl))
        {
            await WriteJsonAsync(context, 502, new JsonObject { ["success"] = false, ["message"] = "未配置云端 API" }).ConfigureAwait(false);
            return;
        }

        var url = $"{_options.CloudApiUrl.TrimEnd('/')}/api/admin/file_preview/{Uri.EscapeDataString(id)}?page={page}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(_options.CloudToken)) request.Headers.TryAddWithoutValidation("X-Printer-Token", _options.CloudToken);
        try
        {
            using var response = await ProxyClient.SendAsync(request, context.RequestAborted).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(context.RequestAborted).ConfigureAwait(false);
            if (bytes.Length > 8 * 1024 * 1024)
            {
                await WriteJsonAsync(context, 502, new JsonObject { ["success"] = false, ["message"] = "预览图超过上限" }).ConfigureAwait(false);
                return;
            }
            context.Response.StatusCode = (int)response.StatusCode;
            context.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            foreach (var name in new[] { "X-Preview-Page", "X-Preview-Pages" })
            {
                if (response.Headers.TryGetValues(name, out var values)) context.Response.Headers[name] = string.Join(",", values);
            }
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
        {
            await WriteJsonAsync(context, 502, new JsonObject { ["success"] = false, ["message"] = "请求云端预览失败" }).ConfigureAwait(false);
        }
    }

    private async Task ServeLocalDataAsync(HttpContext context)
    {
        _finance.CheckIntegrity();
        var (data, exists) = _finance.LoadData();
        if (!exists)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["success"] = true, ["data"] = null, ["exists"] = false, ["integrity"] = "absent", ["read_only"] = false }).ConfigureAwait(false);
            return;
        }
        if (data is null)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["success"] = false, ["message"] = "读取失败: JsonException" }).ConfigureAwait(false);
            return;
        }
        var node = data.DeepClone().AsObject();
        node.Remove("_finance_credentials");
        var payload = new JsonObject
        {
            ["success"] = true,
            ["data"] = node,
            ["exists"] = true,
            ["integrity"] = _finance.Integrity,
            ["read_only"] = _finance.ReadOnly,
        };
        if (_finance.ReadOnly)
        {
            var mac = _finance.CurrentMac();
            payload["current_mac"] = mac.Length > 16 ? mac[..16] : mac;
        }
        await WriteJsonAsync(context, 200, payload).ConfigureAwait(false);
    }

    private async Task ServeStaticAsync(HttpContext context)
    {
        var method = context.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method))
        {
            if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(context, 404, new JsonObject { ["success"] = false, ["message"] = "未找到" }).ConfigureAwait(false);
                return;
            }
            await WriteJsonAsync(context, 405, new JsonObject { ["success"] = false, ["message"] = "不支持的方法" }).ConfigureAwait(false);
            return;
        }

        var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
        var rawPath = rawTarget.Split('?')[0];
        string decoded;
        try { decoded = Uri.UnescapeDataString(rawPath); }
        catch (UriFormatException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["success"] = false, ["message"] = "非法路径" }).ConfigureAwait(false);
            return;
        }

        if (decoded.Contains('\\') || decoded.Contains('\0'))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["success"] = false, ["message"] = "非法路径" }).ConfigureAwait(false);
            return;
        }

        if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["success"] = false, ["message"] = "未找到" }).ConfigureAwait(false);
            return;
        }

        var relative = (decoded == "/" || decoded.Length == 0 ? "/settlement.html" : decoded).TrimStart('/');
        if (relative.Split('/').Any(segment => segment is "" or "." or ".."))
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["success"] = false, ["message"] = "未找到" }).ConfigureAwait(false);
            return;
        }

        var full = Path.GetFullPath(Path.Combine(_staticDirectory, relative.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = _staticDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["success"] = false, ["message"] = "未找到" }).ConfigureAwait(false);
            return;
        }

        var isHtml = full.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || full.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
        var isPublicChart = string.Equals(relative, "chart.umd.min.js", StringComparison.OrdinalIgnoreCase);
        if (!isPublicChart)
        {
            var headerOk = TokenValid(context.Request.Headers["X-Launch-Token"].ToString());
            var queryOk = isHtml && TokenValid(SettlementProxyPolicy.ExtractTokenQuery(context.Request.QueryString.Value));
            if (!headerOk && !queryOk)
            {
                await WriteJsonAsync(context, 403, new JsonObject { ["success"] = false, ["message"] = "未授权：请通过本地打印工具打开收支清算" }).ConfigureAwait(false);
                return;
            }
        }

        if (isHtml)
        {
            var html = await File.ReadAllTextAsync(full, context.RequestAborted).ConfigureAwait(false);
            html = html.Replace("__LAUNCH_TOKEN__", _launchToken, StringComparison.Ordinal)
                .Replace("__FINANCE_MODE__", _options.FinanceMode, StringComparison.Ordinal)
                .Replace("__PRINT_MODEL_JSON__", _options.PrintModelJson.Replace("'", "\\'", StringComparison.Ordinal), StringComparison.Ordinal);
            var bytes = Encoding.UTF8.GetBytes(html);
            context.Response.StatusCode = 200;
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
            context.Response.Headers["Pragma"] = "no-cache";
            context.Response.Headers["Expires"] = "0";
            context.Response.ContentLength = bytes.Length;
            if (!HttpMethods.IsHead(method)) await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var content = await File.ReadAllBytesAsync(full, context.RequestAborted).ConfigureAwait(false);
        context.Response.StatusCode = 200;
        context.Response.ContentType = MimeFor(full);
        context.Response.ContentLength = content.Length;
        if (!HttpMethods.IsHead(method)) await context.Response.Body.WriteAsync(content, context.RequestAborted).ConfigureAwait(false);
    }

    private static string MimeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        ".woff2" => "font/woff2",
        _ => "application/octet-stream",
    };

    public async ValueTask DisposeAsync()
    {
        _thumbClient.Dispose();
        await _host.DisposeAsync().ConfigureAwait(false);
    }
}
