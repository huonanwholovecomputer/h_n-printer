using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Http;
using Hn.Backend.Pricing;
using Hn.Backend.Users;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Endpoints;

public static class AuthUserEndpoints
{
    public static void Map(WebApplication app)
    {
        var auth = app.Services.GetRequiredService<AuthService>();
        var users = app.Services.GetRequiredService<UserLicenseService>();
        var options = app.Services.GetRequiredService<BackendOptions>();
        var devices = app.Services.GetRequiredService<DeviceTokenService>();
        var limiter = app.Services.GetRequiredService<InMemoryRateLimiter>();
        var weChat = app.Services.GetRequiredService<IWeChatSessionClient>();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Hn.Backend.Endpoints.AuthUser");

        // ==================== 登录 / 设备认证 ====================
        app.MapPost("/api/login", async (HttpContext context) =>
        {
            var ct = context.RequestAborted;
            var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (!limiter.TryAcquire("wxlogin:ip:" + ip, 10, TimeSpan.FromMinutes(1)))
            {
                context.Response.Headers.RetryAfter = "60";
                return WebJson.Fail(429, "登录过于频繁，请稍后再试");
            }
            var data = await WebJson.ReadJsonObjectAsync(context, ct).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            if (data["code"] is not JsonValue cv || !cv.TryGetValue<string>(out var code) || code.Length == 0)
                return WebJson.Fail(400, "缺少 code 参数");
            if (code.Length > 256) return WebJson.Fail(400, "code 参数不合法");
            if (string.IsNullOrEmpty(options.WeChatAppId) || string.IsNullOrEmpty(options.WeChatAppSecret))
                return WebJson.Fail(500, "服务器未配置微信 AppID/AppSecret");
            WeChatSessionResult result;
            try { result = await weChat.ExchangeAsync(code, options.WeChatAppId, options.WeChatAppSecret, ct).ConfigureAwait(false); }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
            {
                logger.LogWarning("wechat login failed type={Type}", exception.GetType().Name);
                return WebJson.Fail(502, "登录服务暂时不可用，请稍后重试");
            }
            if (!result.Ok)
            {
                if (result.ErrCode > 0)
                    return WebJson.Result(new ServiceResult(400, new JsonObject { ["success"] = false, ["message"] = $"微信登录失败: {(result.ErrMsg.Length > 0 ? result.ErrMsg : "未知错误")}", ["errcode"] = result.ErrCode }));
                return WebJson.Fail(502, "登录服务暂时不可用，请稍后重试");
            }
            return WebJson.Result(await users.CompleteWeChatLoginAsync(result.OpenId, ct).ConfigureAwait(false));
        });

        app.MapPost("/api/device_login", async (HttpContext context) =>
        {
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(await users.DeviceLoginAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        // ==================== 绑定 / 会话 ====================
        app.MapPost("/api/bind/create", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            if (!limiter.TryAcquire("bind_create:" + user.OpenId, 5, TimeSpan.FromHours(1))) return WebJson.Fail(429, "生成过于频繁，请稍后再试");
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(await users.BindCreateAsync(user.OpenId, data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/bind/redeem", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            if (!limiter.TryAcquire("bind_redeem:" + user.OpenId, 20, TimeSpan.FromMinutes(1))) return WebJson.Fail(429, "兑换过于频繁，请稍后再试");
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(await users.BindRedeemAsync(user.OpenId, data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/bind/devices", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await users.BindDevicesAsync(user.OpenId, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/bind/rename", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(await users.BindRenameAsync(user.OpenId, data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/bind/revoke", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(await users.BindRevokeAsync(user.OpenId, data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/logout_all", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await users.LogoutAllAsync(user.OpenId, context.RequestAborted).ConfigureAwait(false));
        });

        // ==================== 当前用户 / 主题 / 资料 / 头像 ====================
        app.MapGet("/api/me", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await users.GetMeAsync(user, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPut("/api/me/theme", async (HttpContext context) =>
        {
            var (user, failure) = await auth.RequirePrinterAccessAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            if (!limiter.TryAcquire("theme:" + user.OpenId, 30, TimeSpan.FromMinutes(1))) return WebJson.Fail(429, "操作过于频繁，请稍后再试");
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(await users.UpdateThemeAsync(user.OpenId, data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/profile", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            if (!limiter.TryAcquire("profile_get:" + user.OpenId, 60, TimeSpan.FromMinutes(1))) return WebJson.Fail(429, "请求过于频繁，请稍后再试");
            return WebJson.Result(await users.GetProfileAsync(user.OpenId, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/profile", async (HttpContext context) =>
        {
            var ct = context.RequestAborted;
            var (user, failure) = await auth.AuthenticateUserAsync(context, ct).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            if ((context.Request.ContentLength ?? 0) > 3 * 1024 * 1024) return WebJson.Fail(413, "请求体过大");
            if (!limiter.TryAcquire("profile_post:" + user.OpenId, 30, TimeSpan.FromMinutes(1))) return WebJson.Fail(429, "操作过于频繁，请稍后再试");
            var contentType = context.Request.ContentType ?? "";
            string nickname = "";
            string? avatarPath = null;
            if (contentType.Contains("json", StringComparison.OrdinalIgnoreCase) || contentType.Length == 0)
            {
                var data = await WebJson.ReadJsonObjectAsync(context, ct).ConfigureAwait(false);
                nickname = JsonRead.Str(data, "nickname");
            }
            else if (context.Request.HasFormContentType)
            {
                try
                {
                    var form = await context.Request.ReadFormAsync(ct).ConfigureAwait(false);
                    nickname = form["nickname"].ToString();
                    var file = form.Files.GetFile("avatar");
                    if (file is not null && file.Length > 0)
                    {
                        if (file.Length > 2 * 1024 * 1024) return WebJson.Fail(400, "头像文件不能超过 2MB");
                        await using var stream = file.OpenReadStream();
                        var head = new byte[12];
                        var read = 0;
                        while (read < head.Length)
                        {
                            var n = await stream.ReadAsync(head.AsMemory(read, head.Length - read), ct).ConfigureAwait(false);
                            if (n == 0) break;
                            read += n;
                        }
                        var ext = DetectAvatarExt(head.AsSpan(0, read));
                        if (ext is null) return WebJson.Fail(400, "头像文件格式不支持（仅支持 jpg/png/webp/gif）");
                        Directory.CreateDirectory(options.AvatarDirectory);
                        var safeId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user.OpenId))).ToLowerInvariant()[..24];
                        var path = Path.Combine(options.AvatarDirectory, safeId + ext);
                        await using var contentStream = file.OpenReadStream();
                        await using (var fs = File.Create(path)) await contentStream.CopyToAsync(fs, ct).ConfigureAwait(false);
                        avatarPath = path;
                    }
                }
                catch (InvalidDataException) { return WebJson.Fail(400, "头像文件格式不支持（仅支持 jpg/png/webp/gif）"); }
            }
            else
            {
                var data = await WebJson.ReadJsonObjectAsync(context, ct).ConfigureAwait(false);
                if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
                nickname = JsonRead.Str(data, "nickname");
            }
            return WebJson.Result(await users.UpdateProfileAsync(user.OpenId, nickname, avatarPath, ct).ConfigureAwait(false));
        });
        app.MapGet("/api/avatar", async (HttpContext context) =>
        {
            var openid = context.Request.Query["openid"].ToString();
            if (string.IsNullOrEmpty(openid)) return WebJson.Fail(400, "缺少 openid");
            var resolved = await users.ResolveAvatarAsync(openid, context.RequestAborted).ConfigureAwait(false);
            if (resolved is null) return WebJson.Fail(404, "无头像");
            context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
            return Results.File(resolved.Value.Path, resolved.Value.ContentType);
        });

        // ==================== 管理员查看历史授权/临时用户/管理员 ====================
        app.MapGet("/api/authorized_users", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await users.AuthorizedUsersAsync(admin, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/admin/temp_users", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await users.AdminTempUsersAsync(admin, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/admin/remove_user", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(await users.AdminRemoveUserAsync(admin, data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/admin/user_detail", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            var target = context.Request.Query["openid"].ToString().Trim();
            return WebJson.Result(await users.AdminUserDetailAsync(admin, target, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/admin/users", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await users.AdminUsersAsync(admin, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/admin/admins", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            var page = WebJson.QueryInt(context, "page", 1);
            var pageSize = WebJson.QueryInt(context, "page_size", 20);
            return WebJson.Result(await users.AdminAdminsAsync(admin, page, pageSize, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/admin/remove_admin", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(await users.AdminRemoveAdminAsync(admin, data, context.RequestAborted).ConfigureAwait(false));
        });

        // ==================== 许可密钥 ====================
        app.MapPost("/api/license/create", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(await users.LicenseCreateAsync(admin, data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/license/redeem", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            if (!limiter.TryAcquire("license_redeem:" + user.OpenId, 10, TimeSpan.FromMinutes(1))) return WebJson.Fail(429, "兑换过于频繁，请稍后再试");
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(await users.LicenseRedeemAsync(user.OpenId, data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/license/active", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await users.LicenseActiveAsync(admin, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/license/revoke", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(await users.LicenseRevokeAsync(admin, data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/license/finish", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(await users.LicenseFinishAsync(admin, data, context.RequestAborted).ConfigureAwait(false));
        });

        // ==================== 设备 token 签发/吊销（硬规矩 18） ====================
        app.MapPost("/api/printer/token/create", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            if (data["client_id"] is not JsonValue cidv || !cidv.TryGetValue<string>(out var rawCid)) return WebJson.Fail(400, "client_id 无效");
            var cid = rawCid.Trim();
            if (cid.Length is < 1 or > 64) return WebJson.Fail(400, "client_id 无效");
            List<string>? scopes = null;
            if (data.TryGetPropertyValue("scopes", out var scopesNode) && scopesNode is not null)
            {
                if (scopesNode is not JsonArray arr) return WebJson.Fail(400, "scopes 必须是数组");
                scopes = new List<string>();
                foreach (var s in arr)
                {
                    if (s is not JsonValue sv || !sv.TryGetValue<string>(out var text)) return WebJson.Fail(400, "scopes 只能包含 print/admin");
                    scopes.Add(text);
                }
                if (scopes.Count == 0) return WebJson.Fail(400, "scopes 不能为空");
            }
            var label = data["label"] is JsonValue lv && lv.TryGetValue<string>(out var ltxt) ? ltxt : "";
            try
            {
                var issued = await devices.IssueAsync(cid, label, scopes, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(new JsonObject
                {
                    ["success"] = true, ["client_id"] = issued.ClientId, ["token"] = issued.Token,
                    ["scopes"] = new JsonArray(issued.Scopes.Select(s => (JsonNode?)s).ToArray()),
                    ["message"] = "请立刻保存：明文只返回这一次",
                });
            }
            catch (ArgumentException exception)
            {
                return WebJson.Fail(400, exception.Message.Split('(')[0].Trim());
            }
        });
        app.MapPost("/api/printer/token/revoke", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            var cid = JsonRead.Str(data, "client_id").Trim();
            if (cid.Length == 0) return WebJson.Fail(400, "缺少 client_id");
            if (!await devices.RevokeAsync(cid, context.RequestAborted).ConfigureAwait(false))
                return WebJson.Fail(404, "该设备没有已签发的 token");
            return Results.Json(new JsonObject { ["success"] = true, ["client_id"] = cid, ["message"] = "已吊销" });
        });
    }

    private static string? DetectAvatarExt(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) return ".jpg";
        if (head.Length >= 8 && head[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return ".png";
        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WEBP"u8)) return ".webp";
        if (head.Length >= 4 && head[..4].SequenceEqual("GIF8"u8)) return ".gif";
        return null;
    }
}
