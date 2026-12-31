using Hn.Backend.Data;
using Hn.Backend.Runtime;
using Hn.Backend.Scheduler;
using Hn.Backend.Auth;
using Hn.Backend.Endpoints;
using Hn.Backend.Http;
using Hn.Backend.Pricing;
using Hn.Backend.Orders;
using Hn.Backend.Settlement;
using Hn.Backend.Users;
using Hn.Backend.Files;
using Hn.Backend.Fonts;
using Hn.Backend.Downloads;
using Hn.Backend.Devices;
using Hn.Backend.Publisher;
using Hn.Backend.Realtime;
using Hn.Backend.Admin;
using Hn.Backend.Logs;
using Hn.Backend.Station;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.HttpOverrides;
using System.Net;

namespace Hn.Backend;

public static class BackendApplication
{
    public static WebApplication Create(
        string[] args,
        BackendOptions? options = null,
        IWeChatSessionClient? weChatClient = null,
        IEnumerable<ILoggerProvider>? loggerProviders = null,
        IPreviewConverter? previewConverter = null,
        IDownloadUrlSigner? downloadSigner = null,
        IPdfPageRenderer? pdfPageRenderer = null,
        TimeProvider? timeProvider = null)
    {
        var effective = BackendOptions.FromEnvironment(options).NormalizeDerivedPaths();
        // 只提供下载码所需的四项 COS 配置时自动启用真实 V5 预签名器；缺项保持 Null → 503 cos_not_configured。
        var autoCosSigner = downloadSigner is null ? TencentCosDownloadUrlSigner.TryCreate(effective) : null;
        if (autoCosSigner is not null) effective = effective with { DownloadCosReady = true };
        var builder = WebApplication.CreateBuilder(args);
        // 框架请求日志（Info）会打印完整 URL（含误放的 ?token=）；默认降低到 Warning，业务签发日志仍 Info 且不含明文。
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Extensions.Http", LogLevel.Warning);
        if (loggerProviders is not null)
            foreach (var provider in loggerProviders) builder.Logging.AddProvider(provider);
        var factory = new SqliteConnectionFactory(effective.DatabasePath, effective.BusyTimeoutMs);
        SqliteDatabase.InitializeAsync(factory).GetAwaiter().GetResult();
        var memory = new MemoryBudgetGate(effective.MemoryLimitBytes, effective.MaxConcurrentConversions);
        builder.Services.AddSingleton(effective);
        builder.Services.AddSingleton(factory);
        builder.Services.AddSingleton(memory);
        if (timeProvider is not null)
            builder.Services.AddSingleton<TimeProvider>(timeProvider);
        else
            builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.AddSingleton<InMemoryRateLimiter>();
        builder.Services.AddSingleton<LoginTokenService>();
        builder.Services.AddSingleton<DeviceTokenService>();
        builder.Services.AddSingleton<AuthService>();
        builder.Services.AddSingleton<UserLicenseService>();
        builder.Services.AddSingleton<OrderLifecycleService>();
        builder.Services.AddSingleton<SettlementService>();
        builder.Services.AddSingleton<PricingConfigService>();
        builder.Services.AddSingleton<PublicConfigService>();
        builder.Services.AddSingleton<FileAuditService>();
        builder.Services.AddSingleton<FileStorageService>();
        builder.Services.AddSingleton<ThumbnailService>();
        builder.Services.AddSingleton<IPdfPageRenderer>(sp => pdfPageRenderer ?? new PdftoppmPdfRenderer(effective, sp.GetRequiredService<ILogger<PdftoppmPdfRenderer>>()));
        builder.Services.AddSingleton<ProcessPreviewConverter>();
        builder.Services.AddSingleton<IPreviewConverter>(sp => previewConverter ?? sp.GetRequiredService<ProcessPreviewConverter>());
        builder.Services.AddSingleton<FilePreviewService>();
        builder.Services.AddSingleton<FontLibraryService>();
        builder.Services.AddSingleton<IDownloadUrlSigner>(sp => downloadSigner ?? autoCosSigner ?? (IDownloadUrlSigner)new NullDownloadUrlSigner());
        builder.Services.AddSingleton<DownloadTokenService>();
        builder.Services.AddSingleton<SignedDownloadService>();
        builder.Services.AddSingleton<DeviceRegistryService>();
        builder.Services.AddSingleton<DeviceModeService>();
        builder.Services.AddSingleton<RealtimeHub>();
        builder.Services.AddSingleton<PublisherService>();
        builder.Services.AddSingleton<DownloadCodeAdminService>();
        builder.Services.AddSingleton<StorageSecurityService>();
        builder.Services.AddSingleton<LogService>();
        builder.Services.AddSingleton<StationCompatService>();
        builder.Services.AddSingleton<StationControlService>();
        builder.Services.AddSingleton<TimeoutTasksReclaimJob>();
        builder.Services.AddSingleton<ExpiredFilesCleanupJob>();
        builder.Services.AddSingleton<LocalThumbsCleanupJob>();
        builder.Services.AddSingleton<ExpiredDownloadTokensCleanupJob>();
        builder.Services.AddSingleton<IScheduledWriteJob>(sp => sp.GetRequiredService<TimeoutTasksReclaimJob>());
        builder.Services.AddSingleton<IScheduledWriteJob>(sp => sp.GetRequiredService<ExpiredFilesCleanupJob>());
        builder.Services.AddSingleton<IScheduledWriteJob>(sp => sp.GetRequiredService<LocalThumbsCleanupJob>());
        builder.Services.AddSingleton<IScheduledWriteJob>(sp => sp.GetRequiredService<ExpiredDownloadTokensCleanupJob>());
        if (weChatClient is not null)
            builder.Services.AddSingleton(weChatClient);
        else
            builder.Services.AddSingleton<IWeChatSessionClient>(sp =>
                new HttpWeChatSessionClient(new HttpClient { Timeout = TimeSpan.FromSeconds(3) }, sp.GetRequiredService<ILogger<HttpWeChatSessionClient>>()));
        builder.Services.AddSingleton(new CrossProcessConversionLock(effective.ConversionLockDirectory));
        builder.Services.AddSingleton(new SchedulerLeaseStore(factory));
        builder.Services.AddSingleton<SchedulerBackgroundService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SchedulerBackgroundService>());
        builder.Services.AddSingleton<BackendHealthService>();
        var app = builder.Build();
        // 反代真实客户端 IP：默认不信任任何转发头（防伪造 X-Forwarded-For 绕过限流）；
        // 部署在 nginx 后由 HN_BACKEND_TRUST_FORWARDED_HEADERS=1 显式启用，且只接受可信代理链（默认回环）。
        if (effective.TrustForwardedHeaders)
        {
            var forwarded = new ForwardedHeadersOptions { ForwardLimit = 1 };
            forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            forwarded.KnownIPNetworks.Clear();
            forwarded.KnownProxies.Clear();
            foreach (var raw in effective.TrustedForwardedProxies)
                if (IPAddress.TryParse(raw, out var ip)) forwarded.KnownProxies.Add(ip);
            app.UseForwardedHeaders(forwarded);
        }
        app.Services.GetRequiredService<PricingConfigService>().EnsureDefaultsAsync().GetAwaiter().GetResult();
        ConfigureRequestGuards(app);
        MapEndpoints(app);
        AuthUserEndpoints.Map(app);
        OrderEndpoints.Map(app);
        SettlementEndpoints.Map(app);
        PricingPublicEndpoints.Map(app);
        FileFontEndpoints.Map(app);
        DeviceSyncEndpoints.Map(app);
        RealtimeEndpoints.Map(app);
        AdminLogStationEndpoints.Map(app);
        return app;
    }

    private const long JsonBodyLimitBytes = 1024 * 1024;

    /// <summary>全局 JSON 1 MiB 限制（含 chunked 缓冲计数）+ 统一 JSON 错误信封（400/413/500，不泄堆栈/密钥）。</summary>
    private static void ConfigureRequestGuards(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Hn.Backend.RequestGuard");
            try
            {
                var contentType = context.Request.ContentType ?? "";
                if (contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
                {
                    if ((context.Request.ContentLength ?? 0) > JsonBodyLimitBytes)
                    {
                        await WriteErrorAsync(context, 413, "请求体过大").ConfigureAwait(false);
                        return;
                    }
                    if (context.Request.ContentLength is null && context.Request.Body.CanRead)
                    {
                        context.Request.EnableBuffering();
                        var buffer = new byte[16 * 1024];
                        long total = 0;
                        while (true)
                        {
                            var read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted).ConfigureAwait(false);
                            if (read == 0) break;
                            total += read;
                            if (total > JsonBodyLimitBytes)
                            {
                                await WriteErrorAsync(context, 413, "请求体过大").ConfigureAwait(false);
                                return;
                            }
                        }
                        context.Request.Body.Position = 0;
                    }
                }
                await next().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
            }
            catch (BadHttpRequestException exception)
            {
                if (!context.Response.HasStarted)
                    await WriteErrorAsync(context, exception.StatusCode == 413 ? 413 : 400, exception.StatusCode == 413 ? "请求体过大" : "请求体格式不合法").ConfigureAwait(false);
            }
            catch (JsonException)
            {
                if (!context.Response.HasStarted) await WriteErrorAsync(context, 400, "请求体格式不合法").ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogError("unhandled request error type={Type} path={Path}", exception.GetType().Name, context.Request.Path.Value);
                if (!context.Response.HasStarted) await WriteErrorAsync(context, 500, "服务器内部错误").ConfigureAwait(false);
            }
        });
    }

    private static async Task WriteErrorAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        var body = new JsonObject { ["success"] = false, ["message"] = message };
        var json = body.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        await context.Response.WriteAsync(json, context.RequestAborted).ConfigureAwait(false);
    }

    public static void MapEndpoints(WebApplication app)
    {
        var options = app.Services.GetRequiredService<BackendOptions>();
        app.MapGet("/healthz", () => Results.Json(new HealthzPayload("ok", "hn-backend", options.ServiceVersion)));
        app.MapGet("/api/health", async (BackendHealthService health, CancellationToken cancellationToken) =>
        {
            var snapshot = await health.GetAsync(cancellationToken).ConfigureAwait(false);
            return Results.Json(snapshot, statusCode: snapshot.Status == "ok" ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
        });
    }

    private sealed record HealthzPayload(
        [property: System.Text.Json.Serialization.JsonPropertyName("status")] string Status,
        [property: System.Text.Json.Serialization.JsonPropertyName("role")] string Role,
        [property: System.Text.Json.Serialization.JsonPropertyName("version")] string Version);
}
