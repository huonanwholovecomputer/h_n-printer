using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Hn.LocalServer;

public sealed class LocalHttpHostOptions
{
    /// <summary>监听端口；0=由系统分配临时端口（测试/同机多实例）。始终只绑定 127.0.0.1。</summary>
    public int Port { get; init; }

    /// <summary>可选共享访问令牌；非空时除 /healthz 外所有请求必须带 X-Agent-Token 头（不接受查询串 token）。</summary>
    public string? AccessToken { get; init; }

    public string ServiceName { get; init; } = "hn-local-host";
}

/// <summary>
/// W4b/W6 共享回环 HTTP 宿主最小骨架（Kestrel，Microsoft.AspNetCore.App；不带 ASP.NET 项目 SDK）：
///   · 只绑定 127.0.0.1；Host 头只接受 127.0.0.1/localhost/::1（拒绝 DNS rebinding/伪造 Host）；
///   · 统一 /healthz（无需令牌）；若配置 AccessToken，其它路径必须 `X-Agent-Token` 常量时间匹配，否则 401 JSON；
///   · 不读取查询串 token；不暴露任何 Python 引擎/文件路径/生产地址；
///   · 路由由 W4b 结算端点与 W6 Agent 端点通过 configureEndpoints 注册到同一宿主；当前只提供基础中间件与 healthz，
///     不代表 stats_server/agent 路由已完成；
///   · StartAsync(Port=0) 从 IServerAddressesFeature 取实际端口；DisposeAsync 幂等停止并释放 Kestrel。
/// </summary>
public sealed class LocalHttpHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private int _disposed;

    private LocalHttpHost(WebApplication app, int port)
    {
        _app = app;
        Port = port;
    }

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public static async Task<LocalHttpHost> StartAsync(
        LocalHttpHostOptions? options = null,
        Action<WebApplication>? configureEndpoints = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new LocalHttpHostOptions();
        if (options.Port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(options), "端口必须在 0..65535");
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(LocalHttpHost).Assembly.GetName().Name,
            Args = Array.Empty<string>(),
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{options.Port}");
        var app = builder.Build();
        var accessToken = options.AccessToken ?? "";
        var serviceName = string.IsNullOrWhiteSpace(options.ServiceName) ? "hn-local-host" : options.ServiceName!;
        var tokenBytes = accessToken.Length > 0 ? Encoding.UTF8.GetBytes(accessToken) : Array.Empty<byte>();

        app.Use(async (context, next) =>
        {
            var host = context.Request.Host.Host;
            if (!IsLoopbackHost(host))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync("{\"success\":false,\"error\":\"host_not_allowed\"}", context.RequestAborted).ConfigureAwait(false);
                return;
            }

            if (tokenBytes.Length > 0 && !string.Equals(context.Request.Path, "/healthz", StringComparison.OrdinalIgnoreCase) && !string.Equals(context.Request.Path, "/ping", StringComparison.OrdinalIgnoreCase))
            {
                var provided = context.Request.Headers["X-Agent-Token"].ToString();
                var providedBytes = Encoding.UTF8.GetBytes(provided);
                var authorized = providedBytes.Length == tokenBytes.Length
                    && CryptographicOperations.FixedTimeEquals(providedBytes, tokenBytes);
                if (!authorized)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.ContentType = "application/json; charset=utf-8";
                    await context.Response.WriteAsync("{\"success\":false,\"error\":\"unauthorized\"}", context.RequestAborted).ConfigureAwait(false);
                    return;
                }
            }

            await next().ConfigureAwait(false);
        });

        app.MapGet("/healthz", () => Results.Json(new
        {
            success = true,
            status = "ok",
            service = serviceName,
            auth_required = tokenBytes.Length > 0,
        }));
        configureEndpoints?.Invoke(app);
        await app.StartAsync(cancellationToken).ConfigureAwait(false);

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
        var address = addresses?.FirstOrDefault();
        if (address is null || !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Port <= 0)
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException("本地 HTTP 宿主未报告监听地址");
        }

        return new LocalHttpHost(app, uri.Port);
    }

    public static bool IsLoopbackHost(string? host)
    {
        var normalized = (host ?? "").Trim().Trim('[', ']').ToLowerInvariant();
        return normalized is "127.0.0.1" or "localhost" or "::1";
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _app.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
