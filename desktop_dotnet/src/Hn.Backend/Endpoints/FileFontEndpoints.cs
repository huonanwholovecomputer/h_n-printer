using System.Globalization;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Downloads;
using Hn.Backend.Files;
using Hn.Backend.Fonts;
using Hn.Backend.Http;
using Hn.Backend.Users;

namespace Hn.Backend.Endpoints;

/// <summary>P4-D 文件上传/我的文件/预览/缩略图/审计/字体库 11 条/下载令牌通道。</summary>
public static class FileFontEndpoints
{
    private static async Task<AuthenticatedUser?> MediaUserAsync(HttpContext context, LoginTokenService tokens, AuthService auth)
    {
        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..].Trim() : "";
        if (token.Length == 0) token = (context.Request.Query["token"].ToString() ?? "").Trim();
        if (token.Length == 0) token = (context.Request.Query["access_token"].ToString() ?? "").Trim();
        if (token.Length == 0) return null;
        try
        {
            var validation = await tokens.ValidateAsync(token, context.RequestAborted).ConfigureAwait(false);
            if (!validation.Ok) return null;
            return await auth.ResolveUserAsync(validation.OpenId, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException) { return null; }
    }

    public static void Map(WebApplication app)
    {
        var auth = app.Services.GetRequiredService<AuthService>();
        var tokens = app.Services.GetRequiredService<LoginTokenService>();
        var limiter = app.Services.GetRequiredService<InMemoryRateLimiter>();
        var files = app.Services.GetRequiredService<FileStorageService>();
        var preview = app.Services.GetRequiredService<FilePreviewService>();
        var thumbs = app.Services.GetRequiredService<ThumbnailService>();
        var audit = app.Services.GetRequiredService<FileAuditService>();
        var fonts = app.Services.GetRequiredService<FontLibraryService>();
        var downloads = app.Services.GetRequiredService<DownloadTokenService>();

        // ---------- 文件列表/详情/删除/页数 ----------
        app.MapGet("/api/file_page/{fileId}", async (HttpContext context, string fileId) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await files.GetFilePageAsync(user, fileId, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/cancel_page_analysis", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(files.CancelPageAnalysis(user));
        });

        app.MapDelete("/api/file/{fileId}", async (HttpContext context, string fileId) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await files.DeleteMyFileAsync(user, fileId, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/file_detail/{fileId}", async (HttpContext context, string fileId) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await files.GetFileDetailAsync(user, fileId, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/my_files", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            if (!limiter.TryAcquire("my_files:" + user.OpenId, 60, TimeSpan.FromMinutes(1)))
                return WebJson.Fail(429, "请求过于频繁，请稍后再试");
            return WebJson.Result(await files.ListMyFilesAsync(user, WebJson.QueryInt(context, "page", 1), WebJson.QueryInt(context, "per_page", 20), context.RequestAborted).ConfigureAwait(false));
        });

        // ---------- 上传 ----------
        app.MapPost("/api/upload", async (HttpContext context) =>
        {
            var (user, failure) = await auth.RequirePrinterAccessAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            if (!limiter.TryAcquire("upload:" + user.OpenId, 20, TimeSpan.FromMinutes(1)))
                return WebJson.Fail(429, "上传过于频繁，请稍后再试");
            return WebJson.Result(await files.UploadAsync(context, user.OpenId, "", context.RequestAborted).ConfigureAwait(false));
        });

        // ---------- 预览（媒体端点：Bearer 头或 ?token=；管理端用设备 admin token） ----------
        app.MapGet("/api/file_preview/{fileId}", async (HttpContext context, string fileId) =>
        {
            var user = await MediaUserAsync(context, tokens, auth).ConfigureAwait(false);
            if (user is null) return WebJson.Fail(401, "未登录，请先授权");
            var page = WebJson.QueryInt(context, "page", 1);
            var (result, bytes, mime) = await preview.GetPreviewAsync(user, false, fileId, page, context.RequestAborted).ConfigureAwait(false);
            if (bytes is null) return WebJson.Result(result);
            context.Response.Headers["X-Preview-Page"] = Math.Clamp(page, 1, 999).ToString(CultureInfo.InvariantCulture);
            context.Response.Headers.CacheControl = "private, max-age=3600";
            return Results.Bytes(bytes, mime!);
        });

        app.MapGet("/api/file_preview/{fileId}/info", async (HttpContext context, string fileId) =>
        {
            var user = await MediaUserAsync(context, tokens, auth).ConfigureAwait(false);
            if (user is null) return WebJson.Fail(401, "未登录，请先授权");
            return WebJson.Result(await preview.GetInfoAsync(user, fileId, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/admin/file_preview/{fileId}", async (HttpContext context, string fileId) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var page = WebJson.QueryInt(context, "page", 1);
            var (result, bytes, mime) = await preview.GetPreviewAsync(null, true, fileId, page, context.RequestAborted).ConfigureAwait(false);
            if (bytes is null) return WebJson.Result(result);
            return Results.Bytes(bytes, mime!);
        });

        // ---------- 缩略图上传 ----------
        app.MapPost("/api/local/file_thumb", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            return WebJson.Result(await thumbs.UploadFileThumbAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/local/order_thumb", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            return WebJson.Result(await thumbs.UploadOrderThumbAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        // ---------- 文件访问审计 ----------
        app.MapGet("/api/admin/file_audit", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            if (!user.IsAdmin) return WebJson.Fail(403, "需要管理员权限");
            if (!limiter.TryAcquire("file_audit:" + user.OpenId, 30, TimeSpan.FromMinutes(1)))
                return WebJson.Fail(429, "查询过于频繁，请稍后再试");
            var q = context.Request.Query;
            var stats = (q["stats"].ToString() ?? "").Trim().ToLowerInvariant() is "1" or "true" or "yes";
            return WebJson.Result(await audit.QueryAsync(q["file_id"], q["openid"], q["action"], q["result"], q["since"], q["until"],
                WebJson.QueryInt(context, "limit", 100), stats, context.RequestAborted).ConfigureAwait(false));
        });

        // ---------- 签名下载（打印机客户端凭 ?t= 令牌取文件；token 不进日志） ----------
        app.MapGet("/api/download/{fileId}", async (HttpContext context, string fileId) =>
        {
            var signed = app.Services.GetRequiredService<SignedDownloadService>();
            var outcome = await signed.OpenAsync(fileId, context.Request.Query["t"].ToString(), context.RequestAborted).ConfigureAwait(false);
            if (outcome.Error is not null) return WebJson.Result(outcome.Error);
            return Results.File(outcome.PhysicalPath!, "application/octet-stream", fileDownloadName: outcome.OriginalName, enableRangeProcessing: true);
        });

        // ---------- 下载令牌 ----------
        app.MapPost("/api/dl/grant", async (HttpContext context) =>
        {
            JsonObject? data = null;
            if (context.Request.HasJsonContentType()) data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            else if (context.Request.HasFormContentType)
            {
                var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
                data = new JsonObject { ["code"] = form["code"].ToString(), ["version"] = form["version"].ToString(), ["hwid"] = form["hwid"].ToString() };
            }
            var ip = context.Request.Headers["X-Forwarded-For"].ToString().Split(',')[0].Trim();
            if (ip.Length == 0) ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            return WebJson.Result(await downloads.GrantAsync(data, ip, ip, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/dl/{**token}", async (HttpContext context, string token) =>
        {
            var fetch = await downloads.FetchAsync(token, context.RequestAborted).ConfigureAwait(false);
            if (fetch.Location is not null && fetch.Status == 302)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.Redirect(fetch.Location, permanent: false);
            }
            var message = System.Net.WebUtility.HtmlEncode(fetch.ErrorMessage ?? "下载通道不可用");
            return Results.Content($"<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>下载提示</title></head><body><p>{message}</p></body></html>", "text/html; charset=utf-8", statusCode: fetch.Status);
        });

        // ---------- 云端字体库（设备端 6 条） ----------
        app.MapGet("/api/fonts/catalog", async (HttpContext context) =>
        {
            var (device, failure) = await auth.AuthenticateDeviceAsync(context).ConfigureAwait(false);
            if (device is null) return WebJson.Fail(403, "token 无效");
            var (status, body) = await fonts.CatalogAsync(context.Request.Headers.IfNoneMatch.ToString(), context.RequestAborted).ConfigureAwait(false);
            if (status == 304) return Results.StatusCode(304);
            return Results.Json(body!, statusCode: 200);
        });

        app.MapGet("/api/fonts/{fontId}/file", async (HttpContext context, string fontId) =>
        {
            var (device, failure) = await auth.AuthenticateDeviceAsync(context).ConfigureAwait(false);
            if (device is null) return WebJson.Fail(403, "token 无效");
            var result = await fonts.DownloadAsync(fontId, device.ClientId, context.RequestAborted).ConfigureAwait(false);
            if (result.Error is not null) return WebJson.Result(result.Error);
            context.Response.Headers["X-Font-Sha256"] = result.Sha256;
            context.Response.Headers.CacheControl = "private, max-age=0";
            context.Response.Headers.AcceptRanges = "bytes";
            return Results.File(result.Data!, "application/octet-stream", fileDownloadName: result.DisplayName);
        });

        app.MapPost("/api/fonts/wants", async (HttpContext context) =>
        {
            var (device, failure) = await auth.AuthenticateDeviceAsync(context).ConfigureAwait(false);
            if (device is null) return WebJson.Result(new ServiceResult(200, new JsonObject { ["success"] = false, ["message"] = "token 无效" }));
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await fonts.ReportWantsAsync(data, device.ClientId, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/fonts/holds", async (HttpContext context) =>
        {
            var (device, failure) = await auth.AuthenticateDeviceAsync(context).ConfigureAwait(false);
            if (device is null) return WebJson.Result(new ServiceResult(200, new JsonObject { ["success"] = false, ["message"] = "token 无效" }));
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await fonts.ReportHoldsAsync(data, device.ClientId, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/fonts/upload", async (HttpContext context) =>
        {
            var (device, failure) = await auth.AuthenticateDeviceAsync(context).ConfigureAwait(false);
            if (device is null) return WebJson.Result(new ServiceResult(200, new JsonObject { ["success"] = false, ["message"] = "token 无效" }));
            if (!context.Request.HasFormContentType) return WebJson.Result(new ServiceResult(200, new JsonObject { ["success"] = false, ["message"] = "缺少字体文件" }));
            var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(await fonts.UploadAsync(form, device.ClientId, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/fonts/public", async (HttpContext context) =>
        {
            var result = await fonts.GetPublicAsync(context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(result);
        });

        // ---------- 云端字体库（管理端 5 条，设备 admin scope） ----------
        app.MapGet("/api/fonts/admin/list", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await fonts.AdminListAsync(context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/fonts/admin/update", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Result(new ServiceResult(200, new JsonObject { ["success"] = false, ["message"] = "请求体必须是 JSON 对象" }));
            return WebJson.Result(await fonts.AdminUpdateAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/fonts/admin/delete", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await fonts.AdminDeleteAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/fonts/admin/bind", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await fonts.AdminBindAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/fonts/admin/stats", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await fonts.AdminStatsAsync(WebJson.QueryInt(context, "days", 30), context.RequestAborted).ConfigureAwait(false));
        });
    }
}
