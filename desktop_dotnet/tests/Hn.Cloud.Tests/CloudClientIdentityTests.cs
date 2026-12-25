using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudClientIdentityTests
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

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-client-id-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Identity_persists_suffix_and_returns_stable_host_suffix_within_64_chars()
    {
        var dir = TempDir();
        try
        {
            var first = CloudClientIdentity.Resolve(dir, "TEST-HOST");
            var suffixPath = Path.Combine(dir, ".client_id");
            Assert.True(File.Exists(suffixPath));
            var suffix = File.ReadAllText(suffixPath).Trim();
            Assert.Equal(10, suffix.Length);
            Assert.Equal("TEST-HOST-" + suffix, first);
            Assert.Equal(first, CloudClientIdentity.Resolve(dir, "TEST-HOST"));
            Assert.Equal("OTHER-HOST-" + suffix, CloudClientIdentity.Resolve(dir, "OTHER-HOST"));
            var longHost = new string('A', 100);
            var longId = CloudClientIdentity.Resolve(dir, longHost);
            Assert.True(longId.Length <= 64);
            Assert.EndsWith("-" + suffix, longId);

            File.WriteAllText(suffixPath, "  fixed-suffix  ");
            Assert.Equal("TEST-HOST-fixed-suffix", CloudClientIdentity.Resolve(dir, "TEST-HOST"));
            Assert.StartsWith("TEST-HOST-", CloudClientIdentity.Resolve(Path.Combine(dir, "missing-dir"), "TEST-HOST"));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Options_read_python_config_keys_and_mask_tokens_in_tostring()
    {
        var dir = TempDir();
        try
        {
            var root = Obj("""
            {"cloud_enabled":true,"cloud_api_url":"https://cloud.example.test/","cloud_token":"legacy-secret",
             "cloud_device_token":"device-secret","cloud_auto_accept":true,"cloud_owner_name":"测试店主","cloud_client_id":"client-1",
             "cloud_take_orders":true,"cloud_realtime":"native"}
            """);
            var options = CloudClientOptions.FromConfig(root, dir, "TEST-HOST");
            Assert.True(options.Enabled);
            Assert.Equal("https://cloud.example.test", options.ApiUrl);
            Assert.Equal("legacy-secret", options.Token);
            Assert.Equal("device-secret", options.DeviceToken);
            Assert.True(options.AutoAccept);
            Assert.Equal("测试店主", options.OwnerName);
            Assert.Equal("client-1", options.ClientId);
            Assert.Equal("TEST-HOST", options.DeviceName);
            Assert.True(options.TakeOrders);
            Assert.Equal("native", options.RealtimeProtocol);
            Assert.True(options.HasLegacyToken);
            Assert.True(options.HasDeviceToken);
            Assert.True(options.IsConfigured);
            var text = options.ToString();
            Assert.DoesNotContain("legacy-secret", text);
            Assert.DoesNotContain("device-secret", text);
            Assert.Equal("legacy-secret", options.ToCredentials().LegacyToken);
            Assert.Equal("device-secret", options.ToCredentials().DeviceToken);
            Assert.Equal("new", options.WithDeviceToken("new").DeviceToken);

            var fallback = CloudClientOptions.FromConfig(Obj("{\"cloud_enabled\":true,\"cloud_api_url\":\"https://cloud.example.test\",\"cloud_token\":\"t\"}"), dir, "TEST-HOST");
            Assert.StartsWith("TEST-HOST-", fallback.ClientId);
            Assert.True(fallback.IsConfigured);
            Assert.False(fallback.TakeOrders);
            Assert.Equal("auto", fallback.RealtimeProtocol);
            Assert.Equal("auto", CloudClientOptions.FromConfig(Obj("{\"cloud_enabled\":true,\"cloud_realtime\":\"bogus\"}"), dir).RealtimeProtocol);
            Assert.Equal("socketio", new CloudClientOptions().RealtimeProtocol);

            Assert.False(CloudClientOptions.FromConfig(Obj("{\"cloud_enabled\":false,\"cloud_api_url\":\"https://cloud.example.test\",\"cloud_token\":\"t\"}"), dir).IsConfigured);
            Assert.False(CloudClientOptions.FromConfig(Obj("{\"cloud_enabled\":true,\"cloud_api_url\":\"https://your-server.com\",\"cloud_token\":\"t\"}"), dir).IsConfigured);
            Assert.False(CloudClientOptions.FromConfig(Obj("{\"cloud_enabled\":true,\"cloud_api_url\":\"https://cloud.example.test\"}"), dir).IsConfigured);
            Assert.False(CloudClientOptions.FromConfig(Obj("{\"cloud_enabled\":true,\"cloud_api_url\":\"ftp://cloud.example.test\",\"cloud_token\":\"t\"}"), dir).IsConfigured);
            Assert.False(CloudClientOptions.FromConfig(null, dir).IsConfigured);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Issuer_posts_legacy_auth_client_id_label_and_scopes_and_returns_rotated_token()
    {
        var handler = new ScriptedHandler();
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"token\":\"NEW-DEVICE-TOKEN\",\"scopes\":[\"print\",\"admin\"]}"));
        var issuer = new CloudHttpDeviceTokenIssuer(new HttpClient(handler), "https://cloud.example.test/", "client-1", "门店机");
        var result = await issuer.IssueAsync(new CloudCredentials("dead-device", "legacy-admin", "client-1"));
        Assert.True(result.Success, result.Message);
        Assert.Equal("NEW-DEVICE-TOKEN", result.DeviceToken);
        Assert.Equal(new[] { "print", "admin" }, result.Scopes!.ToArray());
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://cloud.example.test/api/printer/token/create", request.Url);
        Assert.Equal("legacy-admin", request.Token); // 优先用全局迁移 token
        Assert.Equal("client-1", request.ClientId);
        var body = JsonNode.Parse(request.Body)!;
        Assert.Equal("client-1", body["client_id"]!.GetValue<string>());
        Assert.Equal("门店机", body["label"]!.GetValue<string>());
        Assert.Equal(new[] { "print", "admin" }, body["scopes"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.DoesNotContain("legacy-admin", request.Body);
    }

    [Fact]
    public async Task Issuer_retries_with_device_token_on_legacy_403_and_reports_business_and_network_failures()
    {
        var handler = new ScriptedHandler();
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.Forbidden, "{\"success\":false,\"message\":\"legacy 被拒\"}"));
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"token\":\"TOKEN-2\",\"scopes\":[\"print\"]}"));
        var issuer = new CloudHttpDeviceTokenIssuer(new HttpClient(handler), "https://cloud.example.test", "client-1");
        var result = await issuer.IssueAsync(new CloudCredentials("device-token", "legacy-admin", "client-1"));
        Assert.True(result.Success);
        Assert.Equal("TOKEN-2", result.DeviceToken);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("legacy-admin", handler.Requests[0].Token);
        Assert.Equal("device-token", handler.Requests[1].Token);

        var h2 = new ScriptedHandler();
        h2.Responses.Enqueue(_ => Json(HttpStatusCode.BadRequest, "{\"success\":false,\"message\":\"token 无效\"}"));
        var failed = await new CloudHttpDeviceTokenIssuer(new HttpClient(h2), "https://cloud.example.test", "client-1").IssueAsync(new CloudCredentials(null, "legacy", "client-1"));
        Assert.False(failed.Success);
        Assert.Equal(400, failed.StatusCode);
        Assert.Equal("token 无效", failed.Message);
        Assert.Single(h2.Requests);

        var h3 = new ScriptedHandler();
        h3.Responses.Enqueue(_ => throw new HttpRequestException("网络不可达"));
        var network = await new CloudHttpDeviceTokenIssuer(new HttpClient(h3), "https://cloud.example.test", "client-1").IssueAsync(new CloudCredentials(null, "legacy", "client-1"));
        Assert.False(network.Success);
        Assert.Contains("网络不可达", network.Message);

        var h4 = new ScriptedHandler();
        var noToken = await new CloudHttpDeviceTokenIssuer(new HttpClient(h4), "https://cloud.example.test", "client-1").IssueAsync(new CloudCredentials(null, null, "client-1"));
        Assert.False(noToken.Success);
        Assert.Empty(h4.Requests);
    }
}
