using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudThumbnailTests
{
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Responses { get; } = new();
        public List<(string Url, string Token, string ClientId, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var token = request.Headers.TryGetValues(CloudCredentials.PrinterTokenHeader, out var t) ? string.Join(",", t) : "";
            var clientId = request.Headers.TryGetValues(CloudCredentials.ClientIdHeader, out var c) ? string.Join(",", c) : "";
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Requests.Add((request.RequestUri!.AbsoluteUri, token, clientId, body));
            if (Responses.Count == 0) throw new InvalidOperationException("no scripted response");
            return Responses.Dequeue()(request);
        }
    }

    private sealed class StubIssuer : ICloudDeviceTokenIssuer
    {
        public int Calls { get; private set; }
        public Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(CloudTokenIssueResult.Succeeded("TEST-FRESH-DEVICE-TOKEN"));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static CloudHttpClient Create(ScriptedHandler handler, CloudDeviceTokenRecovery recovery) =>
        new(new HttpClient(handler), "https://cloud.example.test", "client-1", recovery);

    [Fact]
    public void Local_order_key_is_order_number_plus_file_name_md5_with_strip_lower()
    {
        var key = LocalOrderThumbnailKey.Create(" TEST-ORDER-01 ", "TEST-Report 01.PDF");
        Assert.Equal("TEST-ORDER-01", key.OrderNumber);
        Assert.Equal("TEST-Report 01.PDF", key.FileName);
        Assert.Equal("6e1bb0bd6815ec5e19e362d17cb0d303", key.FileNameMd5);
        Assert.Equal(key.FileNameMd5, LocalOrderThumbnailKey.HashFileName("  test-report 01.pdf  "));
        Assert.Equal(key.FileNameMd5, LocalOrderThumbnailKey.HashFileName("TEST-REPORT 01.PDF"));
        Assert.NotEqual(LocalOrderThumbnailKey.HashFileName("TEST-Report 01.PDF"), LocalOrderThumbnailKey.HashFileName("TEST-Report 02.PDF"));
        Assert.Throws<ArgumentException>(() => LocalOrderThumbnailKey.Create(" ", "TEST.pdf"));
        Assert.Throws<ArgumentException>(() => LocalOrderThumbnailKey.Create("TEST-ORDER", "  "));
        Assert.Throws<ArgumentException>(() => LocalOrderThumbnailKey.HashFileName(""));
    }

    [Fact]
    public async Task Cloud_thumb_posts_file_id_page_size_fmt_base64_and_reports_server_failure()
    {
        var handler = new ScriptedHandler();
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true}"));
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":false,\"message\":\"不支持的缩略图格式\"}"));
        handler.Responses.Enqueue(_ => throw new HttpRequestException("网络断开"));
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("TEST-DEVICE-TOKEN", "TEST-LEGACY-TOKEN", "client-1"), new StubIssuer());
        var client = Create(handler, recovery);
        var bytes = Encoding.UTF8.GetBytes("TEST-THUMBNAIL-PNG-BYTES");

        var ok = await client.UploadCloudThumbAsync("file-1", 1, "p", "png", bytes);
        Assert.True(ok.Success, ok.Error);
        var req = Assert.Single(handler.Requests);
        Assert.Equal("https://cloud.example.test/api/local/file_thumb", req.Url);
        Assert.Equal("TEST-DEVICE-TOKEN", req.Token);
        Assert.Equal("client-1", req.ClientId);
        var body = JsonNode.Parse(req.Body)!.AsObject();
        Assert.Equal("file-1", body["file_id"]!.GetValue<string>());
        Assert.Equal(1, body["page"]!.GetValue<int>());
        Assert.Equal("p", body["size"]!.GetValue<string>());
        Assert.Equal("png", body["fmt"]!.GetValue<string>());
        Assert.Equal(bytes, Convert.FromBase64String(body["data"]!.GetValue<string>()));
        Assert.False(body.ContainsKey("source"));
        Assert.DoesNotContain("token", req.Url, StringComparison.OrdinalIgnoreCase);

        var businessFailure = await client.UploadCloudThumbAsync("file-1", 2, "z", "jpeg", bytes);
        Assert.False(businessFailure.Success);
        Assert.Contains("不支持的缩略图格式", businessFailure.Error);

        var networkFailure = await client.UploadCloudThumbAsync("file-1", 1, "p", "png", bytes);
        Assert.False(networkFailure.Success);
        Assert.Contains("网络断开", networkFailure.Error);
    }

    [Fact]
    public async Task Local_order_thumb_posts_only_order_number_name_page_fmt_base64_and_heals_403_with_fresh_header()
    {
        var handler = new ScriptedHandler();
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.Forbidden, "Forbidden"));
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true}"));
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.BadRequest, "{\"success\":false,\"message\":\"订单不存在\"}"));
        var issuer = new StubIssuer();
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("TEST-DEAD-DEVICE-TOKEN", "TEST-LEGACY-TOKEN", "client-1"), issuer);
        var client = Create(handler, recovery);
        var bytes = Encoding.UTF8.GetBytes("TEST-ORDER-THUMB-JPEG-BYTES");

        var result = await client.UploadLocalOrderThumbAsync(" TEST-ORDER-01 ", "TEST-Report 01.PDF", 2, "jpeg", bytes);
        Assert.True(result.Success, result.Error);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("TEST-DEAD-DEVICE-TOKEN", handler.Requests[0].Token);
        Assert.Equal("TEST-FRESH-DEVICE-TOKEN", handler.Requests[1].Token);
        Assert.Equal(1, issuer.Calls);
        foreach (var request in handler.Requests)
        {
            Assert.Equal("https://cloud.example.test/api/local/order_thumb", request.Url);
            var body = JsonNode.Parse(request.Body)!.AsObject();
            Assert.Equal("TEST-ORDER-01", body["order_number"]!.GetValue<string>());
            Assert.Equal("TEST-Report 01.PDF", body["name"]!.GetValue<string>());
            Assert.Equal(2, body["page"]!.GetValue<int>());
            Assert.Equal("jpeg", body["fmt"]!.GetValue<string>());
            Assert.Equal(bytes, Convert.FromBase64String(body["data"]!.GetValue<string>()));
            Assert.False(body.ContainsKey("file_id"));
            Assert.False(body.ContainsKey("id"));
            Assert.False(body.ContainsKey("size"));
            Assert.False(body.ContainsKey("original_name"));
        }

        var rejected = await client.UploadLocalOrderThumbAsync("TEST-ORDER-01", "TEST-Report 01.PDF", 1, "png", bytes);
        Assert.False(rejected.Success);
        Assert.Contains("订单不存在", rejected.Error);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Thumbnail_inputs_are_validated_before_any_network_request()
    {
        var handler = new ScriptedHandler();
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("TEST-DEVICE-TOKEN", "TEST-LEGACY-TOKEN", "client-1"), new StubIssuer());
        var client = Create(handler, recovery);
        var bytes = new byte[] { 1, 2, 3 };

        Assert.False((await client.UploadCloudThumbAsync("", 1, "p", "png", bytes)).Success);
        Assert.False((await client.UploadCloudThumbAsync("file-1", 0, "p", "png", bytes)).Success);
        Assert.False((await client.UploadCloudThumbAsync("file-1", 1, "x", "png", bytes)).Success);
        Assert.False((await client.UploadCloudThumbAsync("file-1", 1, "p", "", bytes)).Success);
        Assert.False((await client.UploadCloudThumbAsync("file-1", 1, "p", "png", Array.Empty<byte>())).Success);

        Assert.False((await client.UploadLocalOrderThumbAsync(" ", "TEST.pdf", 1, "png", bytes)).Success);
        Assert.False((await client.UploadLocalOrderThumbAsync("TEST-ORDER", "", 1, "png", bytes)).Success);
        Assert.False((await client.UploadLocalOrderThumbAsync("TEST-ORDER", "TEST.pdf", 0, "png", bytes)).Success);
        Assert.False((await client.UploadLocalOrderThumbAsync("TEST-ORDER", "TEST.pdf", 1, "", bytes)).Success);
        Assert.False((await client.UploadLocalOrderThumbAsync("TEST-ORDER", "TEST.pdf", 1, "png", Array.Empty<byte>())).Success);
        Assert.Empty(handler.Requests);
    }
}
