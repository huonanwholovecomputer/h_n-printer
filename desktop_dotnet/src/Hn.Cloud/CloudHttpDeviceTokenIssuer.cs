using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

/// <summary>
/// 本机设备 token 签发/轮换的 HTTP 实现（对齐 Python CloudClient.request_device_token，硬规矩 18 的传输层）：
///   · POST /api/printer/token/create，body {client_id,label,scopes:["print","admin"]}；
///   · 认证头用 LegacyToken（全局迁移 token，admin scope）优先；若只有（已死的）DeviceToken 则先用它，401/403 再用 LegacyToken 重试一次；
///     绝不把 token 放进 URL/body/日志；
///   · token 明文只在成功响应里返回一次，交给 CloudDeviceTokenRecovery 替换 + 回调落盘（调用方持久化）；
///   · 失败/网络异常返回 CloudTokenIssueResult.Failed（不抛，取消照抛）；只有恢复状态机（仅 401/403、每断线一次、已有本机 token）会调用 IssueAsync。
/// </summary>
public sealed class CloudHttpDeviceTokenIssuer : ICloudDeviceTokenIssuer
{
    private readonly HttpClient _http;
    private readonly string _apiBase;
    private readonly string _clientId;
    private readonly string _label;

    public CloudHttpDeviceTokenIssuer(HttpClient http, string apiBaseUrl, string clientId, string? label = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("云端地址必须是 http/https 绝对地址", nameof(apiBaseUrl));
        }

        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > 64)
        {
            throw new ArgumentException("client_id 必须非空且不超过 64 字符", nameof(clientId));
        }

        _apiBase = apiBaseUrl.TrimEnd('/');
        _clientId = clientId;
        _label = string.IsNullOrWhiteSpace(label) ? "desktop" : (label.Length > 64 ? label[..64] : label);
    }

    public async Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deadCredentials);
        var noRotate = (Environment.GetEnvironmentVariable("HN_NO_DEVICE_TOKEN_ROTATE") ?? "").Trim();
        if (noRotate is "1" or "true" or "TRUE" or "yes" or "YES")
        {
            return CloudTokenIssueResult.Failed(403, "HN_NO_DEVICE_TOKEN_ROTATE=1：测试环境下禁止签发或轮换设备 token");
        }

        var tokenOrder = new List<string>();
        if (!string.IsNullOrWhiteSpace(deadCredentials.LegacyToken)) tokenOrder.Add(deadCredentials.LegacyToken);
        if (!string.IsNullOrWhiteSpace(deadCredentials.DeviceToken) && !tokenOrder.Contains(deadCredentials.DeviceToken)) tokenOrder.Add(deadCredentials.DeviceToken);
        if (tokenOrder.Count == 0)
        {
            return CloudTokenIssueResult.Failed(401, "没有可用于签发的全局 token");
        }

        var uri = _apiBase + "/api/printer/token/create";
        CloudTokenIssueResult last = CloudTokenIssueResult.Failed();
        foreach (var token in tokenOrder)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            var headers = new CloudCredentials(token, null, _clientId).BuildHeaders();
            foreach (var header in headers)
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            var body = new JsonObject
            {
                ["client_id"] = _clientId,
                ["label"] = _label,
                ["scopes"] = new JsonArray("print", "admin"),
            };
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException or InvalidOperationException)
            {
                return CloudTokenIssueResult.Failed(0, "签发请求异常：" + exception.Message);
            }

            using (response)
            {
                string text;
                try
                {
                    text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is IOException or HttpRequestException or TaskCanceledException)
                {
                    return CloudTokenIssueResult.Failed((int)response.StatusCode, "签发响应读取失败：" + exception.Message);
                }

                JsonObject? root = null;
                try { root = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
                var status = (int)response.StatusCode;
                if (response.IsSuccessStatusCode && root is not null
                    && root["success"] is JsonValue sv && sv.TryGetValue<bool>(out var ok) && ok
                    && root["token"] is JsonValue tv && tv.TryGetValue<string>(out var issued) && !string.IsNullOrWhiteSpace(issued))
                {
                    var scopes = new List<string>();
                    if (root["scopes"] is JsonArray array)
                    {
                        foreach (var item in array)
                        {
                            if (item is JsonValue value && value.TryGetValue<string>(out var scope) && !string.IsNullOrWhiteSpace(scope))
                            {
                                scopes.Add(scope);
                            }
                        }
                    }

                    return new CloudTokenIssueResult(true, issued, scopes, status, null);
                }

                var message = root?["message"] is JsonValue mv && mv.TryGetValue<string>(out var m) ? m : text;
                if (message.Length > 160) message = message[..160];
                last = CloudTokenIssueResult.Failed(status, message);
                if (status is not (401 or 403))
                {
                    return last;
                }
            }
        }

        return last;
    }
}
