using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class W7CloudParityTests
{
    private sealed class NoopIssuer : ICloudDeviceTokenIssuer
    {
        public Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default)
            => Task.FromResult(CloudTokenIssueResult.Failed(0, "TEST-NOT-USED"));
    }
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();
        public List<string> Urls { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var body = request.RequestUri!.AbsolutePath.Contains("pull_queued_orders", StringComparison.Ordinal) ? "{\"success\":true,\"orders\":[]}" : "{\"success\":true}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static CloudPrintTask Parse(string json)
    {
        Assert.True(CloudPrintTaskParser.TryParse(JsonNode.Parse(json), out var task));
        return task!;
    }

    [Fact]
    public void Cloud_task_parses_admin_source_and_normalized_md_engine()
    {
        var admin = Parse("""{"task_id":1,"uploader_is_admin":true,"options":{"md_engine":"Browser"}}""");
        var normal = Parse("""{"task_id":2,"uploader_is_admin":false,"md_engine":"pandoc"}""");
        var invalid = Parse("""{"task_id":3,"options":{"md_engine":"evil-engine"}}""");
        Assert.True(CloudTaskSourcePolicy.ComAllowed(admin));
        Assert.False(CloudTaskSourcePolicy.ComAllowed(normal));
        Assert.False(CloudTaskSourcePolicy.ComAllowed(null));
        Assert.False(CloudTaskSourcePolicy.ComAllowed(invalid));
        Assert.Equal("browser", admin.MdEngine);
        Assert.Equal("pandoc", normal.MdEngine);
        Assert.Equal("", invalid.MdEngine);
        // 源字段显式安全性：true/1 字符串等宽松真值视为管理员；缺失不得放行
        Assert.True(CloudTaskSourcePolicy.ComAllowed(Parse("""{"task_id":4,"uploader_is_admin":"1"}""")));
    }

    [Fact]
    public async Task Markdown_thumbnail_upload_adds_engine_only_for_known_isolated_engines()
    {
        var handler = new RecordingHandler();
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("TEST-DEVICE-TOKEN", "TEST-LEGACY-TOKEN", "client-1"), new NoopIssuer());
        var client = new CloudHttpClient(new HttpClient(handler), "https://cloud.example.test", "client-1", recovery);
        var bytes = Encoding.UTF8.GetBytes("TEST-MD-THUMB");
        Assert.True((await client.UploadCloudThumbAsync("file-md-1", 1, "p", "png", bytes, "BROWSER")).Success);
        Assert.True((await client.UploadCloudThumbAsync("file-md-1", 2, "t", "png", bytes, "auto")).Success);
        Assert.True((await client.UploadCloudThumbAsync("file-md-1", 3, "z", "png", bytes, "evil")).Success);
        Assert.True((await client.UploadCloudThumbAsync("file-md-1", 1, "p", "png", bytes)).Success); // 旧签名仍可用
        Assert.Equal(4, handler.Bodies.Count);
        var b1 = JsonNode.Parse(handler.Bodies[0])!.AsObject();
        Assert.Equal("file-md-1", b1["file_id"]!.GetValue<string>());
        Assert.Equal("p", b1["size"]!.GetValue<string>());
        Assert.Equal("browser", b1["engine"]!.GetValue<string>());
        var b2 = JsonNode.Parse(handler.Bodies[1])!.AsObject();
        Assert.Equal("t", b2["size"]!.GetValue<string>());
        Assert.False(b2.ContainsKey("engine")); // auto 不是预览隔离引擎，不发送 engine
        var b3 = JsonNode.Parse(handler.Bodies[2])!.AsObject();
        Assert.False(b3.ContainsKey("engine")); // 非法值按未指定
        var b4 = JsonNode.Parse(handler.Bodies[3])!.AsObject();
        Assert.False(b4.ContainsKey("engine"));
    }

    [Fact]
    public async Task Pull_queued_orders_reports_available_md_engines_query_when_catalog_injected()
    {
        var handler = new RecordingHandler();
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("TEST-DEVICE-TOKEN", "TEST-LEGACY-TOKEN", "client-1"), new NoopIssuer());
        var client = new CloudHttpClient(new HttpClient(handler), "https://cloud.example.test", "client-1", recovery);
        await client.PullQueuedOrdersAsync(new CloudTaskInbox());
        Assert.DoesNotContain("md_engines=", handler.Urls[0]); // 默认未注入 → 旧契约 URL 完全不变
        client.MdEnginesReport = () => "auto,browser,pandoc";
        await client.PullQueuedOrdersAsync(new CloudTaskInbox());
        Assert.Contains("client_id=client-1&sched_proto=1&md_engines=auto%2Cbrowser%2Cpandoc", handler.Urls[1]);
    }
}
