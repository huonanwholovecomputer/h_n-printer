using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Cloud;
using Xunit;

namespace Hn.Cloud.Tests;

public class CloudBatch1Tests
{
    private sealed class ScriptHandler : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Responses { get; } = new();
        public List<(string Method, string Path, string Body)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            Requests.Add((request.Method.Method, request.RequestUri!.PathAndQuery, body));
            if (Responses.Count == 0)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true}", Encoding.UTF8, "application/json"),
                });
            }
            return Task.FromResult(Responses.Dequeue()(request));
        }
    }

    private sealed class NoopIssuer : ICloudDeviceTokenIssuer
    {
        public Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default) =>
            Task.FromResult(CloudTokenIssueResult.Failed(403, "noop"));
    }

    private static HttpResponseMessage Json(string text, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Http_client_supports_reject_mode_pause_deferred_and_capability_endpoints()
    {
        var handler = new ScriptHandler();
        handler.Responses.Enqueue(_ => Json("{\"success\":true,\"message\":\"订单已打回\"}"));
        handler.Responses.Enqueue(_ => Json("{\"success\":true,\"message\":\"ok\"}"));
        handler.Responses.Enqueue(_ => Json("{\"success\":true,\"message\":\"ok\"}"));
        handler.Responses.Enqueue(_ => Json("{\"success\":true,\"written\":1}"));

        using var http = new HttpClient(handler);
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("TEST-DEV", "TEST-LEGACY", "TEST-CID"), new NoopIssuer());
        var client = new CloudHttpClient(http, "https://cloud.example.test", "TEST-CID", recovery);

        var rej = await client.PostRejectOrderAsync(123, "缺纸");
        Assert.True(rej.Success);
        Assert.Equal("/api/reject_order", handler.Requests[0].Path);
        var rejBody = JsonNode.Parse(handler.Requests[0].Body)!.AsObject();
        Assert.Equal(123, rejBody["order_id"]!.GetValue<int>());
        Assert.Equal("缺纸", rejBody["reason"]!.GetValue<string>());

        var mode = await client.PostDeviceModeAsync(false, true, "schedule", "午休", "2026-12-28 13:30:00");
        Assert.True(mode.Success);
        Assert.Equal("/api/printer/mode", handler.Requests[1].Path);
        var modeBody = JsonNode.Parse(handler.Requests[1].Body)!.AsObject();
        Assert.False(modeBody["accept_orders"]!.GetValue<bool>());
        Assert.True(modeBody["convert_worker"]!.GetValue<bool>());
        Assert.Equal("schedule", modeBody["pause_source"]!.GetValue<string>());

        var def = await client.PostPauseDeferredAsync(77, 123, "午休暂停");
        Assert.True(def.Success);
        Assert.Equal("/api/printer/pause_deferred", handler.Requests[2].Path);
        var defBody = JsonNode.Parse(handler.Requests[2].Body)!.AsObject();
        Assert.Equal(77, defBody["task_id"]!.GetValue<int>());
        Assert.Equal(123, defBody["order_id"]!.GetValue<int>());

        var cap = await client.PostPrinterCapabilityAsync(new JsonObject
        {
            ["capabilities"] = new JsonArray(new JsonObject
            {
                ["printer_name"] = "TEST-1020",
                ["auto_duplex"] = false,
                ["source"] = "manual",
            }),
        });
        Assert.True(cap.Success);
        Assert.Equal("/api/printer/capability", handler.Requests[3].Path);
        var capBody = JsonNode.Parse(handler.Requests[3].Body)!.AsObject();
        Assert.Equal("TEST-CID", capBody["client_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Token_issuer_honors_HN_NO_DEVICE_TOKEN_ROTATE_hard_rule_18()
    {
        var prev = Environment.GetEnvironmentVariable("HN_NO_DEVICE_TOKEN_ROTATE");
        Environment.SetEnvironmentVariable("HN_NO_DEVICE_TOKEN_ROTATE", "1");
        try
        {
            var handler = new ScriptHandler();
            using var http = new HttpClient(handler);
            var issuer = new CloudHttpDeviceTokenIssuer(http, "https://cloud.example.test", "TEST-CID", "desktop");
            var res = await issuer.IssueAsync(new CloudCredentials("TEST-DEV", "TEST-LEGACY", "TEST-CID"));
            Assert.False(res.Success);
            Assert.Equal(403, res.StatusCode);
            Assert.Empty(handler.Requests); // must not make any HTTP call
        }
        finally
        {
            Environment.SetEnvironmentVariable("HN_NO_DEVICE_TOKEN_ROTATE", prev);
        }
    }

    [Fact]
    public void Inbox_remove_pending_and_remove_pending_by_order_work()
    {
        var inbox = new CloudTaskInbox();
        Assert.True(CloudPrintTaskParser.TryParse(new JsonObject
        {
            ["task_id"] = 10,
            ["order_id"] = 500,
            ["order_number"] = "HN-500",
            ["file_name"] = "a.pdf",
        }, out var t1));
        Assert.True(CloudPrintTaskParser.TryParse(new JsonObject
        {
            ["task_id"] = 11,
            ["order_id"] = 500,
            ["order_number"] = "HN-500",
            ["file_name"] = "b.pdf",
        }, out var t2));

        Assert.True(inbox.TryAccept(t1!, out _));
        Assert.True(inbox.TryAccept(t2!, out _));
        Assert.Equal(2, inbox.PendingCount);

        var removed = inbox.RemovePendingByOrder(500);
        Assert.Equal(2, removed.Count);
        Assert.Equal(0, inbox.PendingCount);
        Assert.Equal(0, inbox.TerminalCount);
    }
}
