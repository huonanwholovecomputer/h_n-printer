using System.Net;
using System.Text;
using System.Text.Json;
using Hn.Agent.Client;
using Xunit;

namespace Hn.Core.Tests.Agent;

/// <summary>
/// <c>Hn.Agent.Client</c> 的契约测试：URL / 令牌 / op / params / 错误码。
/// 全部用假 HTTP，不连真实主程序、不打印。
/// </summary>
public sealed class AgentClientTests
{
    private const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<string, HttpResponseMessage> _responder;

        public StubHandler(Func<string, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public HttpRequestMessage? LastRequest { get; private set; }

        public string? LastBody { get; private set; }

        public string? LastToken { get; private set; }

        /// <summary>真正发出去的请求数（断言「没确认/闸门关着 ⇒ 一个请求都不发」）。</summary>
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastRequest = request;
            LastToken = request.Headers.TryGetValues("X-Agent-Token", out var values)
                ? values.FirstOrDefault()
                : null;
            LastBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return _responder(LastBody ?? string.Empty);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static AgentClient NewClient(StubHandler handler, bool allowPrint = false) =>
        new(
            new AgentClientOptions
            {
                BaseUrl = "http://127.0.0.1:10056",
                Token = Token,
                RequestTimeout = TimeSpan.FromSeconds(5),
                AllowPrint = allowPrint,
            },
            handler);

    [Fact]
    public async Task Status_sends_op_and_parses_snake_case()
    {
        var handler = new StubHandler(_ => Json("""
            {"ok":true,"result":{"app":"h_n-printer","version":"4.9.0","pid":123,
             "tab_count":3,"current_tab":"a","printing_tab":"","busy":false,
             "stack_mode":true,"printer_name":"HP 1020","members":2,
             "cloud_enabled":true,"cloud_connected":true,"pending_calls":0,
             "notes":["正在取号/上报订单"]}}
            """));
        using var client = NewClient(handler);

        var status = await client.StatusAsync();

        Assert.Equal("h_n-printer", status.App);
        Assert.Equal("4.9.0", status.Version);
        Assert.Equal(3, status.TabCount);
        Assert.True(status.StackMode);
        Assert.Equal("HP 1020", status.PrinterName);
        Assert.Single(status.Notes);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal("/api", handler.LastRequest.RequestUri!.AbsolutePath);
        Assert.Equal(Token, handler.LastToken);
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("status", body.RootElement.GetProperty("op").GetString());
        Assert.Equal(JsonValueKind.Object, body.RootElement.GetProperty("params").ValueKind);
    }

    [Fact]
    public async Task Tabs_get_parses_jobs_and_sends_tab_param()
    {
        var handler = new StubHandler(_ => Json("""
            {"ok":true,"result":{"tab":"a","files":1,"pages":5,"cost":1.1,
             "pages_unknown":false,"frozen":false,"printing":false,"owner_name":"张三",
             "is_admin_print":false,"delivery_enabled":false,"delivery_location":"",
             "urgency":"低","cover_page":false,"remark":"",
             "jobs":[{"index":0,"name":"a.pdf","path":"C:\\a.pdf","copies":2,
                      "duplex":"on","page_range":"1-3","page_count":5,"pages_selected":3,
                      "simplex_enabled":false,"simplex_pages":"","remark":"",
                      "engine":"pdf","dpi":0,"image_orientation":"auto","cost":1.1,"order_id":7}]}}
            """));
        using var client = NewClient(handler);

        var detail = await client.TabsGetAsync("a");

        Assert.Equal("a", detail.Tab);
        Assert.Single(detail.Jobs);
        Assert.Equal("a.pdf", detail.Jobs[0].Name);
        Assert.Equal(2, detail.Jobs[0].Copies);
        Assert.Equal(7, detail.Jobs[0].OrderId);
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("tabs.get", body.RootElement.GetProperty("op").GetString());
        Assert.Equal("a", body.RootElement.GetProperty("params").GetProperty("tab").GetString());
    }

    [Fact]
    public async Task Print_always_sends_confirm_true()
    {
        var handler = new StubHandler(_ => Json("""
            {"ok":true,"result":{"started":true,"tab":"a","files":2}}
            """));
        using var client = NewClient(handler, allowPrint: true);

        var result = await client.PrintAsync("a");

        Assert.True(result.Started);
        Assert.Equal(2, result.Files);
        Assert.Equal(1, handler.Calls);
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("tabs.print", body.RootElement.GetProperty("op").GetString());
        Assert.True(body.RootElement.GetProperty("params").GetProperty("confirm").GetBoolean());
    }

    [Fact]
    public async Task Print_is_disabled_by_default_and_sends_no_request()
    {
        var handler = new StubHandler(_ => Json("""{"ok":true,"result":{"started":true}}"""));
        using var client = NewClient(handler);

        var exception = await Assert.ThrowsAsync<AgentException>(() => client.PrintAsync("a"));

        Assert.Equal(AgentErrorCodes.PrintDisabled, exception.Code);
        Assert.Contains("HN_AGENT_ALLOW_PRINT", exception.Message);
        Assert.False(client.PrintEnabled);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void Print_enabled_follows_option()
    {
        using var off = NewClient(new StubHandler(_ => Json("""{"ok":true,"result":{}}""")));
        using var on = NewClient(new StubHandler(_ => Json("""{"ok":true,"result":{}}""")), allowPrint: true);

        Assert.False(off.PrintEnabled);
        Assert.True(on.PrintEnabled);
    }

    [Fact]
    public async Task Files_add_sends_new_tab_and_options()
    {
        var handler = new StubHandler(_ => Json("""
            {"ok":true,"result":{"tab":"b","added":1,"requested":1,"jobs":[]}}
            """));
        using var client = NewClient(handler);

        await client.FilesAddAsync(
            null,
            new[] { @"C:\a.pdf" },
            new Dictionary<string, object?> { ["copies"] = 2 },
            newTab: true);

        using var body = JsonDocument.Parse(handler.LastBody!);
        var parameters = body.RootElement.GetProperty("params");
        Assert.True(parameters.GetProperty("new_tab").GetBoolean());
        Assert.Equal(@"C:\a.pdf", parameters.GetProperty("paths")[0].GetString());
        Assert.Equal(2, parameters.GetProperty("options").GetProperty("copies").GetInt32());
    }

    [Fact]
    public async Task Server_error_maps_code_message_and_status()
    {
        var handler = new StubHandler(_ => Json(
            """{"ok":false,"error":{"code":"frozen","message":"标签页 a 已冻结"}}""",
            HttpStatusCode.Conflict));
        using var client = NewClient(handler, allowPrint: true);

        var exception = await Assert.ThrowsAsync<AgentException>(() => client.PrintAsync("a"));
        Assert.Equal("frozen", exception.Code);
        Assert.Equal(409, exception.HttpStatus);
        Assert.Contains("已冻结", exception.Message);
    }

    [Fact]
    public async Task Unauthorized_maps_401()
    {
        var handler = new StubHandler(_ => Json(
            """{"ok":false,"error":{"code":"unauthorized","message":"缺少或错误的 X-Agent-Token"}}""",
            HttpStatusCode.Unauthorized));
        using var client = NewClient(handler);

        var exception = await Assert.ThrowsAsync<AgentException>(() => client.StatusAsync());
        Assert.Equal("unauthorized", exception.Code);
        Assert.Equal(401, exception.HttpStatus);
    }

    [Fact]
    public void Missing_state_file_is_not_running()
    {
        var missing = Path.Combine(Path.GetTempPath(), "hn-agent-missing-" + Guid.NewGuid().ToString("N") + ".json");
        var exception = Assert.Throws<AgentException>(() => AgentClient.ReadState(missing));
        Assert.Equal(AgentErrorCodes.NotRunning, exception.Code);
        Assert.Contains("主程序没运行", exception.Message);
    }

    [Fact]
    public async Task State_file_supplies_port_and_token()
    {
        var stateFile = Path.Combine(Path.GetTempPath(), "hn-agent-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(stateFile, $$"""
            {"enabled":true,"schema":1,"host":"127.0.0.1","port":10056,"token":"{{Token}}",
             "pid":42,"app_version":"4.9.0","app":"h_n-printer"}
            """);
        try
        {
            var handler = new StubHandler(_ => Json("""{"ok":true,"result":{"app":"h_n-printer"}}"""));
            using var client = new AgentClient(
                new AgentClientOptions { StateFile = stateFile, RequestTimeout = TimeSpan.FromSeconds(5) },
                handler);

            await client.StatusAsync();

            Assert.Equal("http://127.0.0.1:10056/api", handler.LastRequest!.RequestUri!.ToString());
            Assert.Equal(Token, handler.LastToken);
            Assert.Equal(10056, client.LastState!.Port);
        }
        finally
        {
            File.Delete(stateFile);
        }
    }

    [Fact]
    public void Every_wrapped_op_exists_in_python_contract_fixture()
    {
        var contract = AgentContractFixture.Ops();

        foreach (var op in AgentOpNames.All)
        {
            Assert.Contains(op, contract);
        }

        Assert.Equal(AgentOpNames.All.Count, AgentOpNames.All.Distinct(StringComparer.Ordinal).Count());
        foreach (var alias in new[]
                 {
                     "tabs_list", "tabs_get", "tabs_create", "tabs_update", "tabs_print",
                     "files_add", "files_update", "files_remove", "files_reorder",
                 })
        {
            Assert.DoesNotContain(alias, contract);
        }
    }

    [Fact]
    public async Task Files_update_sends_dotted_op_and_fields()
    {
        var handler = new StubHandler(_ => Json("""
            {"ok":true,"result":{"index":1,"name":"b.pdf","copies":2,"page_range":"1-3"}}
            """));
        using var client = NewClient(handler);

        var job = await client.FilesUpdateAsync(
            "a",
            1,
            new Dictionary<string, object?> { ["copies"] = 2, ["page_range"] = "1-3" });

        Assert.Equal(1, job.Index);
        Assert.Equal("b.pdf", job.Name);
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("files.update", body.RootElement.GetProperty("op").GetString());
        var parameters = body.RootElement.GetProperty("params");
        Assert.Equal("a", parameters.GetProperty("tab").GetString());
        Assert.Equal(1, parameters.GetProperty("index").GetInt32());
        Assert.Equal(2, parameters.GetProperty("copies").GetInt32());
        Assert.Equal("1-3", parameters.GetProperty("page_range").GetString());
    }

    [Fact]
    public async Task Files_remove_and_reorder_send_dotted_ops()
    {
        var handler = new StubHandler(body => body.Contains("\"files.remove\"", StringComparison.Ordinal)
            ? Json("""{"ok":true,"result":{"tab":"a","removed":"b.pdf","files":1}}""")
            : Json("""{"ok":true,"result":{"tab":"a","changed":true,"moved":1,"start":0,"files":[]}}"""));
        using var client = NewClient(handler);

        var removed = await client.FilesRemoveAsync("a", 1);
        Assert.Equal("b.pdf", removed.Removed);
        using (var body = JsonDocument.Parse(handler.LastBody!))
        {
            Assert.Equal("files.remove", body.RootElement.GetProperty("op").GetString());
            Assert.Equal(1, body.RootElement.GetProperty("params").GetProperty("index").GetInt32());
        }

        var reordered = await client.FilesReorderAsync("a", 1, delta: -1);
        Assert.True(reordered.Changed);
        using (var body = JsonDocument.Parse(handler.LastBody!))
        {
            Assert.Equal("files.reorder", body.RootElement.GetProperty("op").GetString());
            Assert.Equal(-1, body.RootElement.GetProperty("params").GetProperty("delta").GetInt32());
        }
    }

    [Fact]
    public async Task Tabs_create_and_update_send_dotted_ops()
    {
        var handler = new StubHandler(body => body.Contains("\"tabs.create\"", StringComparison.Ordinal)
            ? Json("""{"ok":true,"result":{"tab":"5","current_tab":"5"}}""")
            : Json("""{"ok":true,"result":{"tab":"a","files":1,"remark":"加急"}}"""));
        using var client = NewClient(handler);

        var tab = await client.TabsCreateAsync(switchTo: false);
        Assert.Equal("5", tab);
        using (var body = JsonDocument.Parse(handler.LastBody!))
        {
            Assert.Equal("tabs.create", body.RootElement.GetProperty("op").GetString());
            Assert.False(body.RootElement.GetProperty("params").GetProperty("switch").GetBoolean());
        }

        var brief = await client.TabsUpdateAsync(
            "a",
            new Dictionary<string, object?> { ["remark"] = "加急" });
        Assert.Equal("加急", brief.Remark);
        using (var body = JsonDocument.Parse(handler.LastBody!))
        {
            Assert.Equal("tabs.update", body.RootElement.GetProperty("op").GetString());
            Assert.Equal("加急", body.RootElement.GetProperty("params").GetProperty("remark").GetString());
        }
    }

    [Fact]
    public async Task Malformed_result_maps_to_internal_agent_exception()
    {
        var handler = new StubHandler(_ => Json("""
            {"ok":true,"result":{"index":0,"name":"a.pdf","copies":"不是数字"}}
            """));
        using var client = NewClient(handler);

        var exception = await Assert.ThrowsAsync<AgentException>(
            () => client.FilesUpdateAsync("a", 0, new Dictionary<string, object?> { ["copies"] = 1 }));

        Assert.Equal("internal", exception.Code);
        Assert.Contains("result 与契约不符", exception.Message);
    }

    [Fact]
    public void Bad_state_file_is_bad_state()
    {
        var stateFile = Path.Combine(Path.GetTempPath(), "hn-agent-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(stateFile, "{not json");
        try
        {
            var exception = Assert.Throws<AgentException>(() => AgentClient.ReadState(stateFile));
            Assert.Equal(AgentErrorCodes.BadState, exception.Code);
        }
        finally
        {
            File.Delete(stateFile);
        }
    }
}
