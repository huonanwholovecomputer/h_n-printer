using System.Text.Json;
using Hn.Contracts.Json;

namespace Hn.Backend.Auth;

public sealed record WeChatSessionResult(bool Ok, string OpenId, long ErrCode, string ErrMsg)
{
    public static WeChatSessionResult Success(string openId) => new(true, openId, 0, "");
    public static WeChatSessionResult Error(long errCode, string errMsg) => new(false, "", errCode, errMsg ?? "");
}

public interface IWeChatSessionClient
{
    Task<WeChatSessionResult> ExchangeAsync(string code, string appId, string appSecret, CancellationToken cancellationToken = default);
}

/// <summary>微信 jscode2session 客户端：只用于本地配置/测试注入真实凭证后的调用；异常不输出 URL/secret。</summary>
public sealed class HttpWeChatSessionClient : IWeChatSessionClient
{
    private readonly HttpClient _http;
    private readonly ILogger<HttpWeChatSessionClient> _logger;

    public HttpWeChatSessionClient(HttpClient http, ILogger<HttpWeChatSessionClient> logger)
    {
        _http = http;
        _logger = logger;
    }

    public async Task<WeChatSessionResult> ExchangeAsync(string code, string appId, string appSecret, CancellationToken cancellationToken = default)
    {
        try
        {
            var url = "https://api.weixin.qq.com/sns/jscode2session?appid=" + Uri.EscapeDataString(appId)
                + "&secret=" + Uri.EscapeDataString(appSecret)
                + "&js_code=" + Uri.EscapeDataString(code) + "&grant_type=authorization_code";
            using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return WeChatSessionResult.Error(-1, "微信接口返回格式异常");
            var errCode = root.TryGetProperty("errcode", out var ec) ? FlexibleJson.ReadLong(ec, 0) : 0;
            if (errCode != 0)
            {
                var msg = root.TryGetProperty("errmsg", out var em) ? FlexibleJson.ReadString(em) : "未知错误";
                return WeChatSessionResult.Error(errCode, msg);
            }
            var openId = root.TryGetProperty("openid", out var o) ? FlexibleJson.ReadString(o) : "";
            return openId.Length > 0 ? WeChatSessionResult.Success(openId) : WeChatSessionResult.Error(-2, "微信接口缺少 openid");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("wechat login timed out");
            return WeChatSessionResult.Error(-3, "timeout");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException)
        {
            // 绝不打印 URL（带 AppSecret）或异常 message；只记类型。
            _logger.LogWarning("wechat login transport failed type={Type}", exception.GetType().Name);
            return WeChatSessionResult.Error(-3, "unavailable");
        }
    }
}
