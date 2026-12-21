using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Hn.LocalServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Hn.Integration.Tests;

public class LocalHttpHostTests
{
    [Fact]
    public async Task Starts_on_loopback_ephemeral_port_serves_health_and_stops_idempotently()
    {
        var host = await LocalHttpHost.StartAsync();
        Assert.True(host.Port > 0);
        Assert.Equal($"http://127.0.0.1:{host.Port}", host.BaseUrl);
        using var http = new HttpClient { BaseAddress = new Uri(host.BaseUrl) };
        using (var response = await http.GetAsync("/healthz"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.True(json["success"]!.GetValue<bool>());
            Assert.Equal("ok", json["status"]!.GetValue<string>());
            Assert.Equal("hn-local-host", json["service"]!.GetValue<string>());
            Assert.False(json["auth_required"]!.GetValue<bool>());
        }

        await host.DisposeAsync();
        await host.DisposeAsync(); // idempotent
        var afterStop = await Record.ExceptionAsync(async () =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var response = await http.GetAsync("/healthz", cts.Token);
        });
        Assert.NotNull(afterStop);
        Assert.True(afterStop is HttpRequestException or TaskCanceledException or OperationCanceledException, afterStop.ToString());
    }

    [Fact]
    public async Task Rejects_non_loopback_host_header_and_accepts_localhost_alias()
    {
        var host = await LocalHttpHost.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(host.BaseUrl) };
            using (var bad = new HttpRequestMessage(HttpMethod.Get, "/healthz"))
            {
                bad.Headers.Host = "evil.example";
                using var response = await http.SendAsync(bad);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Contains("host_not_allowed", await response.Content.ReadAsStringAsync());
            }

            using (var good = new HttpRequestMessage(HttpMethod.Get, "/healthz"))
            {
                good.Headers.Host = "localhost";
                using var response = await http.SendAsync(good);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Optional_shared_token_guards_all_but_health_and_does_not_accept_query_token()
    {
        const string token = "TEST-LOCAL-ACCESS-TOKEN";
        var host = await LocalHttpHost.StartAsync(new LocalHttpHostOptions { AccessToken = token }, app =>
        {
            app.MapGet("/api/protected", () => Results.Json(new { success = true, value = "TEST-PROTECTED-OK" }));
        });
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(host.BaseUrl) };
            using (var health = await http.GetAsync("/healthz"))
            {
                Assert.Equal(HttpStatusCode.OK, health.StatusCode);
                Assert.True(JsonNode.Parse(await health.Content.ReadAsStringAsync())!["auth_required"]!.GetValue<bool>());
            }

            using (var noToken = await http.GetAsync("/api/protected"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
                Assert.Contains("unauthorized", await noToken.Content.ReadAsStringAsync());
            }

            using (var queryToken = await http.GetAsync("/api/protected?token=" + token))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, queryToken.StatusCode);
            }

            using (var wrong = new HttpRequestMessage(HttpMethod.Get, "/api/protected"))
            {
                wrong.Headers.Add("X-Agent-Token", "TEST-WRONG-TOKEN");
                using var response = await http.SendAsync(wrong);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }

            using (var good = new HttpRequestMessage(HttpMethod.Get, "/api/protected"))
            {
                good.Headers.Add("X-Agent-Token", token);
                using var response = await http.SendAsync(good);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("TEST-PROTECTED-OK", JsonNode.Parse(await response.Content.ReadAsStringAsync())!["value"]!.GetValue<string>());
            }
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Shared_host_can_register_w4b_or_w6_routes_and_read_request_bodies()
    {
        var host = await LocalHttpHost.StartAsync(new LocalHttpHostOptions { AccessToken = "TEST-AGENT-TOKEN", ServiceName = "hn-shared" }, app =>
        {
            app.MapPost("/api/echo", async context =>
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var body = await reader.ReadToEndAsync(context.RequestAborted);
                await context.Response.WriteAsJsonAsync(new { success = true, received = body });
            });
        });
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(host.BaseUrl) };
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/echo");
            request.Headers.Add("X-Agent-Token", "TEST-AGENT-TOKEN");
            request.Content = new StringContent("TEST-BODY-123", Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.Equal("TEST-BODY-123", json["received"]!.GetValue<string>());

            using var badHost = new HttpRequestMessage(HttpMethod.Post, "/api/echo");
            badHost.Headers.Host = "attacker.example";
            badHost.Headers.Add("X-Agent-Token", "TEST-AGENT-TOKEN");
            badHost.Content = new StringContent("x", Encoding.UTF8, "text/plain");
            using var rejected = await http.SendAsync(badHost);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Multiple_ephemeral_hosts_get_distinct_ports_and_invalid_port_or_hosts_are_rejected()
    {
        Assert.True(LocalHttpHost.IsLoopbackHost("127.0.0.1"));
        Assert.True(LocalHttpHost.IsLoopbackHost("localhost"));
        Assert.True(LocalHttpHost.IsLoopbackHost("::1"));
        Assert.True(LocalHttpHost.IsLoopbackHost("[::1]"));
        Assert.False(LocalHttpHost.IsLoopbackHost("127.0.0.2"));
        Assert.False(LocalHttpHost.IsLoopbackHost("evil.example"));
        Assert.False(LocalHttpHost.IsLoopbackHost(""));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => LocalHttpHost.StartAsync(new LocalHttpHostOptions { Port = -1 }));

        var first = await LocalHttpHost.StartAsync();
        var second = await LocalHttpHost.StartAsync();
        try
        {
            Assert.NotEqual(first.Port, second.Port);
            using var http1 = new HttpClient { BaseAddress = new Uri(first.BaseUrl) };
            using var http2 = new HttpClient { BaseAddress = new Uri(second.BaseUrl) };
            Assert.Equal(HttpStatusCode.OK, (await http1.GetAsync("/healthz")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http2.GetAsync("/healthz")).StatusCode);
        }
        finally
        {
            await first.DisposeAsync();
            await second.DisposeAsync();
        }
    }
}
