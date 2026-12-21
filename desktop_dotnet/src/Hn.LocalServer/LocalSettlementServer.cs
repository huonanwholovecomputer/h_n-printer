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
    public int MaxRequestBodyBytes { get; init; } = 2 * 1024 * 1024;
    public string PrintModelJson { get; init; } = "{\"boot\":8.0,\"sheet\":3.5,\"flip\":0.0,\"manual\":1,\"source\":\"default\"}";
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
///   · GET /api/local/data：读本地 print_data（剥离 _finance_credentials；缺失 exists=false）。
/// 尚未承接（诚实边界）：财务密码会话/HMAC 完整性锁/审计轮转、离线本地订单库 /api/local/orders 的 SQLite 投影、
/// 本地订单缩略图 /api/local/order_thumb、绑定写入、云端改价镜像、完整耗材/折旧/覆盖率前端接口矩阵。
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
                await WriteJsonAsync(context, 200, new JsonObject { ["success"] = true, ["status"] = "ok", ["service"] = "hn-settlement" }).ConfigureAwait(false);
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
                foreach (var key in new[] { "owner_name", "device_owner", "owner" })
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
            await WriteJsonAsync(context, (int)response.StatusCode, parsed).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
        {
            await WriteJsonAsync(context, 502, new JsonObject { ["success"] = false, ["message"] = "请求云端失败: 网络错误" }).ConfigureAwait(false);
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
        if (!File.Exists(_dataFile))
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["success"] = true, ["data"] = null, ["exists"] = false, ["integrity"] = "absent", ["read_only"] = false }).ConfigureAwait(false);
            return;
        }
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(_dataFile));
            if (node is JsonObject obj) obj.Remove("_finance_credentials");
            await WriteJsonAsync(context, 200, new JsonObject { ["success"] = true, ["data"] = node, ["exists"] = true, ["integrity"] = "unchecked", ["read_only"] = false }).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["success"] = false, ["message"] = "读取失败: " + exception.GetType().Name }).ConfigureAwait(false);
        }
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

    public async ValueTask DisposeAsync() => await _host.DisposeAsync().ConfigureAwait(false);
}
