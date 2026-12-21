using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Agent;

namespace Hn.Integration.Tests;

public class AgentApiServerTests
{
    private const string Token = "TEST-AGENT-TOKEN-0123456789abcdef0123456789";

    private static string TempState(string prefix = "hn-agent-")
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "agent_api.json");
    }

    private static HttpClient Client(AgentApiServer server) =>
        new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(server.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };

    private static async Task<(HttpStatusCode Status, JsonObject Json)> PostAsync(HttpClient http, string json, string? token = Token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api");
        if (token is not null) request.Headers.TryAddWithoutValidation("X-Agent-Token", token);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonNode.Parse(text)!.AsObject());
    }

    [Fact]
    public async Task Start_writes_agent_api_state_serves_post_api_ping_and_dispose_removes_own_state()
    {
        var stateFile = TempState();
        try
        {
            var server = await AgentApiServer.StartAsync(new AgentApiOptions
            {
                Token = Token, StateFile = stateFile, App = "HN 打印工具", AppVersion = "3.0.0-test",
            });
            Assert.StartsWith("http://127.0.0.1:", server.BaseUrl);
            using (var http = Client(server))
            {
                var ping = await PostAsync(http, "{\"op\":\"ping\"}");
                Assert.Equal(HttpStatusCode.OK, ping.Status);
                Assert.True(ping.Json["ok"]!.GetValue<bool>());
                Assert.True(ping.Json["result"]!["pong"]!.GetValue<bool>());
                Assert.Equal("hn-agent-api", ping.Json["result"]!["service"]!.GetValue<string>());
                Assert.Equal(Environment.ProcessId, ping.Json["result"]!["pid"]!.GetValue<int>());

                using var health = await http.GetAsync("/healthz");
                Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            }

            var state = JsonNode.Parse(await File.ReadAllTextAsync(stateFile))!.AsObject();
            Assert.True(state["enabled"]!.GetValue<bool>());
            Assert.Equal(1, state["schema"]!.GetValue<int>());
            Assert.Equal("127.0.0.1", state["host"]!.GetValue<string>());
            Assert.True(state["port"]!.GetValue<int>() > 0);
            Assert.Equal(Token, state["token"]!.GetValue<string>());
            Assert.Equal(Environment.ProcessId, state["pid"]!.GetValue<int>());
            Assert.Equal("HN 打印工具", state["app"]!.GetValue<string>());
            Assert.Equal("3.0.0-test", state["app_version"]!.GetValue<string>());
            Assert.True(state["started_at"]!.GetValue<long>() > 0);
            Assert.NotEmpty(state["updated_at"]!.GetValue<string>());
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(stateFile)!, "*.tmp"));

            await server.DisposeAsync();
            await server.DisposeAsync();
            Assert.False(File.Exists(stateFile));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(stateFile)!, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Api_rejects_missing_or_bad_token_malformed_request_unknown_op_oversize_and_bad_host()
    {
        var stateFile = TempState();
        try
        {
            var server = await AgentApiServer.StartAsync(new AgentApiOptions { Token = Token, StateFile = stateFile });
            try
            {
                using var http = Client(server);
                Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(http, "{\"op\":\"ping\"}", null)).Status);
                Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(http, "{\"op\":\"ping\"}", "TEST-WRONG-TOKEN-0123456789abcdef0123456789")).Status);
                Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(http, "{\"op\":\"ping\"}", null)).Status);

                var malformed = await PostAsync(http, "not-json");
                Assert.Equal(HttpStatusCode.BadRequest, malformed.Status);
                Assert.Equal("bad_request", malformed.Json["error"]!["code"]!.GetValue<string>());
                Assert.Equal("bad_request", (await PostAsync(http, "{}")).Json["error"]!["code"]!.GetValue<string>());
                Assert.Equal("bad_request", (await PostAsync(http, "{\"op\":\"ping\",\"params\":[]}")).Json["error"]!["code"]!.GetValue<string>());
                var longOp = await PostAsync(http, "{\"op\":\"" + new string('x', 65) + "\"}");
                Assert.Equal("bad_request", longOp.Json["error"]!["code"]!.GetValue<string>());

                var unknown = await PostAsync(http, "{\"op\":\"no_such_op\"}");
                Assert.Equal(HttpStatusCode.NotFound, unknown.Status);
                Assert.Equal("unknown_op", unknown.Json["error"]!["code"]!.GetValue<string>());

                using var oversizedRequest = new HttpRequestMessage(HttpMethod.Post, "/api");
                oversizedRequest.Headers.TryAddWithoutValidation("X-Agent-Token", Token);
                oversizedRequest.Content = new StringContent("{\"op\":\"ping\",\"pad\":\"" + new string('x', AgentApiServer.MaxBodyBytes) + "\"}", Encoding.UTF8, "application/json");
                using var oversized = await http.SendAsync(oversizedRequest);
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
                Assert.Equal("too_large", JsonNode.Parse(await oversized.Content.ReadAsStringAsync())!["error"]!["code"]!.GetValue<string>());

                using var evil = new HttpRequestMessage(HttpMethod.Post, "/api");
                evil.Headers.Host = "evil.example";
                evil.Headers.TryAddWithoutValidation("X-Agent-Token", Token);
                evil.Content = new StringContent("{\"op\":\"ping\"}", Encoding.UTF8, "application/json");
                using var rejected = await http.SendAsync(evil);
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            }
            finally
            {
                await server.DisposeAsync();
            }
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(stateFile)!, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Registered_handlers_receive_params_and_errors_map_to_contract_envelopes()
    {
        var stateFile = TempState();
        try
        {
            var handlers = new Dictionary<string, AgentOpHandler>
            {
                ["echo"] = (p, _) => Task.FromResult<JsonNode?>(p.DeepClone()),
                ["fail"] = (_, _) => throw new AgentOpException("shutdown", "正在关闭", 503),
                ["crash"] = (_, _) => throw new InvalidOperationException("TEST-INTERNAL-DETAIL"),
            };
            var server = await AgentApiServer.StartAsync(new AgentApiOptions { Token = Token, StateFile = stateFile }, handlers);
            try
            {
                using var http = Client(server);
                var echo = await PostAsync(http, "{\"op\":\"echo\",\"params\":{\"value\":\"TEST-ECHO-123\"}}");
                Assert.Equal(HttpStatusCode.OK, echo.Status);
                Assert.Equal("TEST-ECHO-123", echo.Json["result"]!["value"]!.GetValue<string>());
                var empty = await PostAsync(http, "{\"op\":\"echo\"}");
                Assert.True(empty.Json["result"]!.AsObject().Count == 0);
                var shutdown = await PostAsync(http, "{\"op\":\"fail\"}");
                Assert.Equal(HttpStatusCode.ServiceUnavailable, shutdown.Status);
                Assert.Equal("shutdown", shutdown.Json["error"]!["code"]!.GetValue<string>());
                Assert.Equal("正在关闭", shutdown.Json["error"]!["message"]!.GetValue<string>());
                var crash = await PostAsync(http, "{\"op\":\"crash\"}");
                Assert.Equal(HttpStatusCode.InternalServerError, crash.Status);
                Assert.Equal("internal", crash.Json["error"]!["code"]!.GetValue<string>());
                Assert.DoesNotContain("TEST-INTERNAL-DETAIL", crash.Json["error"]!["message"]!.GetValue<string>());
            }
            finally
            {
                await server.DisposeAsync();
            }
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(stateFile)!, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Disposing_an_older_instance_keeps_state_file_owned_by_newer_instance()
    {
        var stateFile = TempState();
        try
        {
            const string tokenA = "TEST-AGENT-TOKEN-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
            const string tokenB = "TEST-AGENT-TOKEN-BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
            var a = await AgentApiServer.StartAsync(new AgentApiOptions { Token = tokenA, StateFile = stateFile });
            var b = await AgentApiServer.StartAsync(new AgentApiOptions { Token = tokenB, StateFile = stateFile });
            try
            {
                var state = JsonNode.Parse(await File.ReadAllTextAsync(stateFile))!.AsObject();
                Assert.Equal(tokenB, state["token"]!.GetValue<string>());
                var portB = state["port"]!.GetValue<int>();
                Assert.Equal(b.BaseUrl, $"http://127.0.0.1:{portB}");

                await a.DisposeAsync();
                Assert.True(File.Exists(stateFile));
                var afterA = JsonNode.Parse(await File.ReadAllTextAsync(stateFile))!.AsObject();
                Assert.Equal(tokenB, afterA["token"]!.GetValue<string>());
            }
            finally
            {
                await b.DisposeAsync();
            }

            Assert.False(File.Exists(stateFile));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(stateFile)!, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Options_require_loopback_host_and_long_token_and_token_generator_is_long_hex()
    {
        var generated = AgentApiServer.GenerateToken();
        Assert.Equal(64, generated.Length);
        Assert.Matches("^[0-9a-f]{64}$", generated);
        Assert.NotEqual(generated, AgentApiServer.GenerateToken());
        var stateFile = TempState();
        try
        {
            await Assert.ThrowsAsync<ArgumentException>(() => AgentApiServer.StartAsync(new AgentApiOptions { Token = "short", StateFile = stateFile }));
            await Assert.ThrowsAsync<ArgumentException>(() => AgentApiServer.StartAsync(new AgentApiOptions { Token = Token, StateFile = stateFile, Host = "0.0.0.0" }));
            Assert.False(File.Exists(stateFile));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(stateFile)!, recursive: true); } catch (IOException) { }
        }
    }
}
