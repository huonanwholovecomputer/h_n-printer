using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Users;

namespace Hn.Backend.Http;

public static class WebJson
{
    public static IResult Result(ServiceResult result) => Results.Json(result.Body, statusCode: result.Status);
    public static IResult Fail(int status, string message, string? code = null)
    {
        var body = new JsonObject { ["success"] = false, ["message"] = message };
        if (!string.IsNullOrEmpty(code)) body["code"] = code;
        return Results.Json(body, statusCode: status);
    }
    public static IResult AuthFailure(AuthFailure failure) => Fail(failure.StatusCode, failure.Message, failure.Code);

    /// <summary>读取 JSON 对象请求体（数组/标量/空/畸形返回 null；由端点回 400）。</summary>
    public static async Task<JsonObject?> ReadJsonObjectAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            if (context.Request.ContentLength == 0) return null;
            if (context.Request.Body.CanSeek) context.Request.Body.Position = 0;
            var node = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
            return node as JsonObject;
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    public static int QueryInt(HttpContext context, string key, int fallback)
    {
        var raw = context.Request.Query[key].ToString();
        return int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;
    }
}
