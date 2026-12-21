using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Http;
using Hn.Backend.Pricing;

namespace Hn.Backend.Endpoints;

public static class PricingPublicEndpoints
{
    public static void Map(WebApplication app)
    {
        var pricing = app.Services.GetRequiredService<PricingConfigService>();
        var publicConfig = app.Services.GetRequiredService<PublicConfigService>();
        var auth = app.Services.GetRequiredService<AuthService>();

        // 公开只读：无需任何登录/设备 token。
        app.MapGet("/api/ping", () => Results.Json(new JsonObject { ["msg"] = "pong", ["status"] = "ok" }));
        app.MapGet("/api/pricing", async (CancellationToken ct) => WebJson.Result(await pricing.GetAsync(ct).ConfigureAwait(false)));
        app.MapGet("/api/retention_config", () => Results.Json(publicConfig.GetRetentionConfig()));

        // 定价写权限：本机设备 token 的 admin scope（仅 X-Printer-Token 头，不接受 ?token/body token）。
        app.MapPost("/api/pricing", async (HttpContext context) =>
        {
            var ct = context.RequestAborted;
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin", ct).ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, ct).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            return WebJson.Result(await pricing.SaveAsync(data, ct).ConfigureAwait(false));
        });
    }
}
