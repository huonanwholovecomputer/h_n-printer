using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Hn.Station.Tests;

public class M5ControlStatusTests : IDisposable
{
    private readonly string _root;

    public M5ControlStatusTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "hn-m5-control-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ------------------------------------------------------------------ helpers

    private string NewDir(string name)
    {
        var dir = Path.Combine(_root, name + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static StationConfig NewConfig(Action<StationConfig>? mutate = null)
    {
        var cfg = new StationConfig
        {
            StationId = "station-test-01",
            StationName = "测试站",
            ApiUrl = "http://127.0.0.1:5000",
            Token = "TEST-TOKEN",
            DryRun = true,
            DataDir = "data",
            AllowRemote = false,
            PrinterName = "",
            Paper = "A4",
            DuplexMode = "none",
            AutoStart = true,
            SecondRotate180 = true,
        };
        mutate?.Invoke(cfg);
        return cfg;
    }

    private static string SaveConfig(string path, Action<StationConfig>? mutate = null)
    {
        var cfg = NewConfig(mutate);
        cfg.Save(path);
        return path;
    }

    private sealed record RecordedRequest(
        string Method,
        string Url,
        Dictionary<string, string> Headers,
        byte[]? Body)
    {
        public string BodyText => Body is null ? "" : Encoding.UTF8.GetString(Body);

        public JsonObject BodyJson => JsonNode.Parse(BodyText)!.AsObject();

        public string Header(string name) => Headers.TryGetValue(name, out var value) ? value : "";
    }

    private sealed class FakeTransport : ICloudTransport
    {
        private readonly Queue<CloudHttpResponse> _responses = new();
        private readonly Queue<Exception> _errors = new();

        public List<RecordedRequest> Requests { get; } = new();
        public bool Disposed { get; private set; }

        public FakeTransport Json(int status, string json)
        {
            _responses.Enqueue(new CloudHttpResponse(status, Encoding.UTF8.GetBytes(json)));
            return this;
        }

        public FakeTransport Empty(int status = 200)
        {
            _responses.Enqueue(new CloudHttpResponse(status, Array.Empty<byte>()));
            return this;
        }

        public FakeTransport Fail(Exception ex)
        {
            _errors.Enqueue(ex);
            return this;
        }

        public Task<CloudHttpResponse> RequestAsync(
            string method,
            string url,
            IReadOnlyDictionary<string, string>? headers = null,
            byte[]? body = null,
            CancellationToken ct = default)
        {
            var copy = headers is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : headers.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            Requests.Add(new RecordedRequest(method, url, copy, body?.ToArray()));
            if (_errors.Count > 0)
            {
                return Task.FromException<CloudHttpResponse>(_errors.Dequeue());
            }
            if (_responses.Count > 0)
            {
                return Task.FromResult(_responses.Dequeue());
            }
            return Task.FromResult(new CloudHttpResponse(200, Encoding.UTF8.GetBytes("{\"success\":true}")));
        }

        public Task<CloudDownloadResult> DownloadToFileAsync(
            string url,
            string destinationPath,
            IReadOnlyDictionary<string, string>? headers = null,
            long maxBytes = 100 * 1024 * 1024,
            CancellationToken ct = default) =>
            throw new NotSupportedException();

        public void Dispose()
        {
            Disposed = true;
        }
    }

    // ------------------------------------------------------------------ 1. control: claiming

    [Fact]
    public async Task SetClaiming_UsesExpectedUrlHeadersBodyAndMessages()
    {
        var transport = new FakeTransport()
            .Json(200, "{\"success\":true,\"message\":\"server-claim\",\"code\":\"OK\",\"extra\":{\"a\":1}}")
            .Json(200, "{\"success\":true,\"message\":\"server-release\",\"extra\":{\"b\":2}}");
        var control = new StationControl(NewConfig(), transport);

        var on = await control.SetClaimingAsync(true);
        Assert.True(on.Ok);
        Assert.Equal("已启用接单：工作台与移动端现在可选择本站", on.Message);
        Assert.Equal("", on.Code);
        Assert.Equal(200, on.Status);
        Assert.NotNull(on.Data);
        Assert.Equal("server-claim", on.Data!["message"]!.GetValue<string>());
        Assert.Equal("OK", on.Data!["code"]!.GetValue<string>());
        Assert.Equal(1, on.Data!["extra"]!["a"]!.GetValue<int>());

        var req = transport.Requests[0];
        Assert.Equal("POST", req.Method);
        Assert.Equal("http://127.0.0.1:5000/api/printer/claim", req.Url);
        Assert.Equal("application/json", req.Header("Accept"));
        Assert.Equal("application/json; charset=utf-8", req.Header("Content-Type"));
        Assert.Equal("TEST-TOKEN", req.Header("X-Printer-Token"));
        Assert.Equal("station-test-01", req.Header("X-Client-Id"));
        Assert.Equal("hn-station-console/0.3", req.Header("User-Agent"));
        Assert.False(req.Headers.ContainsKey("X-Station-API"));
        Assert.False(req.Headers.ContainsKey("X-Station-Id"));
        Assert.Contains("测试站", req.BodyText); // UTF-8 原文，不转义中文
        var body = req.BodyJson;
        Assert.Equal(2, body.Count);
        Assert.Equal("station-test-01", body["client_id"]!.GetValue<string>());
        Assert.Equal("测试站", body["device_name"]!.GetValue<string>());

        var off = await control.SetClaimingAsync(false);
        Assert.True(off.Ok);
        Assert.Equal("已停止接单：本站已从接单列表中移除", off.Message);
        Assert.Equal("", off.Code);
        Assert.NotNull(off.Data);
        Assert.Equal("server-release", off.Data!["message"]!.GetValue<string>());
        var rel = transport.Requests[1];
        Assert.Equal("POST", rel.Method);
        Assert.Equal("http://127.0.0.1:5000/api/printer/release", rel.Url);
        Assert.Equal("client_id", rel.BodyJson.Select(kv => kv.Key).Single());
        Assert.Equal("station-test-01", rel.BodyJson["client_id"]!.GetValue<string>());
        Assert.False(rel.Headers.ContainsKey("X-Station-API"));
        Assert.False(rel.Headers.ContainsKey("X-Station-Id"));
        Assert.Equal("station-test-01", rel.Header("X-Client-Id"));
        Assert.Equal("TEST-TOKEN", rel.Header("X-Printer-Token"));
        Assert.False(transport.Disposed);

        // station_name 为空时 device_name 退回 station_id
        var t2 = new FakeTransport();
        var cfg2 = NewConfig(c => { c.StationName = ""; c.ApiUrl = "http://127.0.0.1:5000/"; });
        var c2 = new StationControl(cfg2, t2);
        var r2 = await c2.SetClaimingAsync(true);
        Assert.True(r2.Ok);
        Assert.Equal("http://127.0.0.1:5000/api/printer/claim", t2.Requests[0].Url);
        Assert.Equal("station-test-01", t2.Requests[0].BodyJson["device_name"]!.GetValue<string>());
    }

    [Fact]
    public async Task ConfigReassignment_IsUsedByNextRequest()
    {
        var transport = new FakeTransport();
        var control = new StationControl(NewConfig(), transport);
        var cfg2 = NewConfig(c =>
        {
            c.ApiUrl = "http://127.0.0.1:5999";
            c.Token = "TOKEN-2";
            c.StationId = "station-two";
        });
        control.Config = cfg2;
        var res = await control.SetClaimingAsync(true);
        Assert.True(res.Ok);
        var req = transport.Requests[0];
        Assert.Equal("http://127.0.0.1:5999/api/printer/claim", req.Url);
        Assert.Equal("TOKEN-2", req.Header("X-Printer-Token"));
        Assert.Equal("station-two", req.Header("X-Client-Id"));
        Assert.Equal("station-two", req.BodyJson["client_id"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ 2. control: pause/resume/bind/register

    [Fact]
    public async Task PauseResume_BindOwner_UseExpectedPayloadsAndPassthrough()
    {
        var transport = new FakeTransport()
            .Json(200, "{\"success\":true,\"message\":\"paused\",\"code\":\"XX\"}")
            .Json(200, "{\"success\":true}")
            .Json(200, "{\"success\":true,\"message\":\"resumed\"}")
            .Json(200, "{\"success\":true,\"message\":\"bound\",\"code\":\"B1\",\"x\":5}")
            .Json(409, "{\"success\":false,\"code\":\"STATION_PAUSED\",\"message\":\"已暂停\"}");
        var control = new StationControl(NewConfig(), transport);

        var pause = await control.PauseStationAsync("  换纸  ", " HARD ");
        Assert.True(pause.Ok);
        Assert.Equal("站点已暂停接单（换纸）", pause.Message);
        Assert.Equal("", pause.Code);
        Assert.Equal(200, pause.Status);
        Assert.NotNull(pause.Data);
        Assert.Equal("paused", pause.Data!["message"]!.GetValue<string>());
        var preq = transport.Requests[0];
        Assert.Equal("http://127.0.0.1:5000/api/station/pause", preq.Url);
        Assert.Equal("1", preq.Header("X-Station-API"));
        Assert.Equal("station-test-01", preq.Header("X-Station-Id"));
        Assert.Equal("station-test-01", preq.Header("X-Client-Id"));
        Assert.Equal("TEST-TOKEN", preq.Header("X-Printer-Token"));
        Assert.Equal("hn-station-console/0.3", preq.Header("User-Agent"));
        Assert.Equal(new[] { "station_id", "reason", "mode" }, preq.BodyJson.Select(kv => kv.Key).ToArray());
        Assert.Equal("station-test-01", preq.BodyJson["station_id"]!.GetValue<string>());
        Assert.Equal("换纸", preq.BodyJson["reason"]!.GetValue<string>());
        Assert.Equal("hard", preq.BodyJson["mode"]!.GetValue<string>());

        // 截断与非法 mode 归一化
        var longReason = "  " + new string('长', 250);
        var pause2 = await control.PauseStationAsync(longReason, "weird");
        Assert.True(pause2.Ok);
        Assert.Equal("站点已暂停接单（" + new string('长', 40) + "）", pause2.Message);
        var preq2 = transport.Requests[1];
        Assert.Equal(200, preq2.BodyJson["reason"]!.GetValue<string>().Length);
        Assert.Equal(new string('长', 200), preq2.BodyJson["reason"]!.GetValue<string>());
        Assert.Equal("soft", preq2.BodyJson["mode"]!.GetValue<string>());

        var resume = await control.ResumeStationAsync();
        Assert.True(resume.Ok);
        Assert.Equal("站点已恢复接单", resume.Message);
        Assert.Equal("", resume.Code);
        Assert.NotNull(resume.Data);
        Assert.Equal("resumed", resume.Data!["message"]!.GetValue<string>());
        var rreq = transport.Requests[2];
        Assert.Equal("http://127.0.0.1:5000/api/station/resume", rreq.Url);
        Assert.Equal("1", rreq.Header("X-Station-API"));
        Assert.Equal("station-test-01", rreq.Header("X-Station-Id"));
        Assert.Equal(new[] { "station_id" }, rreq.BodyJson.Select(kv => kv.Key).ToArray());
        Assert.Equal("station-test-01", rreq.BodyJson["station_id"]!.GetValue<string>());

        var bind = await control.BindOwnerAsync("  " + new string('名', 40) + "  ");
        Assert.True(bind.Ok);
        Assert.Equal("bound", bind.Message); // 原样透传，无自定义成功文案
        Assert.Equal("B1", bind.Code);
        Assert.Equal(200, bind.Status);
        Assert.Equal(5, bind.Data!["x"]!.GetValue<int>());
        var breq = transport.Requests[3];
        Assert.Equal("http://127.0.0.1:5000/api/printer/bind_owner", breq.Url);
        Assert.False(breq.Headers.ContainsKey("X-Station-API"));
        Assert.False(breq.Headers.ContainsKey("X-Station-Id"));
        Assert.Equal(new[] { "client_id", "owner_name" }, breq.BodyJson.Select(kv => kv.Key).ToArray());
        Assert.Equal("station-test-01", breq.BodyJson["client_id"]!.GetValue<string>());
        Assert.Equal(30, breq.BodyJson["owner_name"]!.GetValue<string>().Length);

        var failed = await control.PauseStationAsync();
        Assert.False(failed.Ok);
        Assert.Equal("已暂停", failed.Message);
        Assert.Equal("STATION_PAUSED", failed.Code);
        Assert.Equal(409, failed.Status);
        Assert.Null(failed.Data);
        var freq = transport.Requests[4];
        Assert.Equal("", freq.BodyJson["reason"]!.GetValue<string>());
        Assert.Equal("soft", freq.BodyJson["mode"]!.GetValue<string>());
        Assert.False(transport.Disposed);
    }

    [Fact]
    public async Task Register_ValidatesLocally_AndSyncsOwnerBinding()
    {
        var transport = new FakeTransport()
            .Json(200, "{\"success\":true,\"message\":\"注册成功\",\"data_x\":1}")
            .Json(200, "{\"success\":true}");
        var cfg = NewConfig();
        var control = new StationControl(cfg, transport);

        var badQueue1 = await control.RegisterStationAsync(maxQueue: 0);
        Assert.False(badQueue1.Ok);
        Assert.Equal("队列上限必须在 1..100 之间", badQueue1.Message);
        Assert.Equal("INVALID_ARG", badQueue1.Code);
        Assert.Equal(0, badQueue1.Status);
        Assert.Null(badQueue1.Data);

        var badQueue2 = await control.RegisterStationAsync(maxQueue: 101);
        Assert.False(badQueue2.Ok);
        Assert.Equal("队列上限必须在 1..100 之间", badQueue2.Message);
        Assert.Equal("INVALID_ARG", badQueue2.Code);

        var badDuplex = await control.RegisterStationAsync(duplex: " BOGUS ");
        Assert.False(badDuplex.Ok);
        Assert.Equal("双面能力必须是 none / auto / manual", badDuplex.Message);
        Assert.Equal("INVALID_ARG", badDuplex.Code);
        Assert.Empty(transport.Requests); // 本地校验失败不发送请求

        var reg = await control.RegisterStationAsync(
            name: null,
            ownerName: "  店主  ",
            location: " 一楼 ",
            duplex: " MANUAL ",
            autoStart: false,
            maxQueue: 15,
            syncOwnerBinding: true);
        Assert.True(reg.Ok);
        Assert.Equal("站点档案与能力已同步到云端", reg.Message);
        Assert.Equal("", reg.Code);
        Assert.Equal(200, reg.Status);
        Assert.NotNull(reg.Data);
        Assert.Equal(1, reg.Data!["data_x"]!.GetValue<int>());
        Assert.Equal("注册成功", reg.Data!["message"]!.GetValue<string>());
        Assert.Equal(2, transport.Requests.Count);

        var registerReq = transport.Requests[0];
        Assert.Equal("POST", registerReq.Method);
        Assert.Equal("http://127.0.0.1:5000/api/station/register", registerReq.Url);
        Assert.Equal("1", registerReq.Header("X-Station-API"));
        Assert.Equal("station-test-01", registerReq.Header("X-Station-Id"));
        Assert.Equal("station-test-01", registerReq.Header("X-Client-Id"));
        Assert.Equal(
            new[] { "station_id", "name", "owner_name", "location", "max_queue", "auto_start", "capabilities" },
            registerReq.BodyJson.Select(kv => kv.Key).ToArray());
        var rb = registerReq.BodyJson;
        Assert.Equal("station-test-01", rb["station_id"]!.GetValue<string>());
        Assert.Equal("测试站", rb["name"]!.GetValue<string>());
        Assert.Equal("店主", rb["owner_name"]!.GetValue<string>());
        Assert.Equal("一楼", rb["location"]!.GetValue<string>());
        Assert.Equal(15, rb["max_queue"]!.GetValue<int>());
        Assert.False(rb["auto_start"]!.GetValue<bool>());
        var caps = rb["capabilities"]!.AsObject();
        Assert.Equal(2, caps.Count);
        Assert.Equal("manual", caps["duplex"]!.GetValue<string>());
        Assert.False(caps["auto_start"]!.GetValue<bool>());

        var bindReq = transport.Requests[1];
        Assert.Equal("http://127.0.0.1:5000/api/printer/bind_owner", bindReq.Url);
        Assert.False(bindReq.Headers.ContainsKey("X-Station-API"));
        Assert.Equal(new[] { "client_id", "owner_name" }, bindReq.BodyJson.Select(kv => kv.Key).ToArray());
        Assert.Equal("店主", bindReq.BodyJson["owner_name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Register_OwnerSyncFailure_StillOkWithWarning_AndTruncationRules()
    {
        var transport = new FakeTransport()
            .Json(200, "{\"success\":true,\"message\":\"registered\"}")
            .Json(500, "{\"success\":false,\"code\":\"OWNER_ERR\",\"message\":\"绑定炸了\"}");
        var control = new StationControl(NewConfig(), transport);

        var res = await control.RegisterStationAsync(ownerName: "店主", duplex: "none", syncOwnerBinding: true);
        Assert.True(res.Ok);
        Assert.Equal("站点档案与能力已同步到云端（所有者同步失败：绑定炸了）", res.Message);
        Assert.Equal("", res.Code);
        Assert.Equal(200, res.Status);
        Assert.Equal("registered", res.Data!["message"]!.GetValue<string>());
        Assert.Equal(2, transport.Requests.Count);

        // 截断 / 原样写空串 / 不传能力时不写 capabilities
        var t2 = new FakeTransport();
        var c2 = new StationControl(NewConfig(), t2);
        var r2 = await c2.RegisterStationAsync(
            name: "  " + new string('名', 80) + "  ",
            ownerName: "",
            location: "  " + new string('地', 200) + "  ",
            duplex: null,
            autoStart: null,
            maxQueue: 100,
            syncOwnerBinding: false);
        Assert.True(r2.Ok);
        Assert.Equal("站点档案与能力已同步到云端", r2.Message);
        Assert.Single(t2.Requests);
        var body = t2.Requests[0].BodyJson;
        Assert.Equal(
            new[] { "station_id", "name", "owner_name", "location", "max_queue" },
            body.Select(kv => kv.Key).ToArray());
        Assert.Equal(new string('名', 64), body["name"]!.GetValue<string>());
        Assert.Equal("", body["owner_name"]!.GetValue<string>());
        Assert.Equal(new string('地', 128), body["location"]!.GetValue<string>());
        Assert.Equal(100, body["max_queue"]!.GetValue<int>());

        // name="" → 不写 name；ownerName=null 且 sync=true → 不同步不发起绑定请求
        var t3 = new FakeTransport();
        var c3 = new StationControl(NewConfig(), t3);
        var r3 = await c3.RegisterStationAsync(name: "", duplex: "none", syncOwnerBinding: true);
        Assert.True(r3.Ok);
        Assert.Single(t3.Requests);
        var b3 = t3.Requests[0].BodyJson;
        Assert.Equal(new[] { "station_id", "capabilities" }, b3.Select(kv => kv.Key).ToArray());
        Assert.Equal("none", b3["capabilities"]!["duplex"]!.GetValue<string>());
        Assert.Single(b3["capabilities"]!.AsObject());
    }

    // ------------------------------------------------------------------ 3. control: station command

    [Fact]
    public async Task SendStationCommand_PayloadTruncationDuplicateAndLabels()
    {
        var transport = new FakeTransport()
            .Json(200, "{\"success\":true,\"duplicate\":false,\"command\":{\"cmd_id\":\"server\"}}")
            .Json(200, "{\"success\":true,\"duplicate\":true}")
            .Json(200, "{\"success\":true}")
            .Json(200, "{\"success\":true}")
            .Json(200, "{\"success\":true}");
        var control = new StationControl(NewConfig(), transport);

        var bad = await control.SendStationCommandAsync("  NOPE  ");
        Assert.False(bad.Ok);
        Assert.Equal("不支持的指令类型：nope", bad.Message);
        Assert.Equal("INVALID_COMMAND", bad.Code);
        Assert.Equal(0, bad.Status);
        Assert.Null(bad.Data);
        Assert.Empty(transport.Requests);

        var res = await control.SendStationCommandAsync(
            " START_PRINT ",
            taskId: 7,
            orderId: 9,
            batchId: "  " + new string('b', 140),
            reason: "  " + new string('r', 250),
            source: "  " + new string('s', 40),
            cmdId: "",
            ttlSeconds: 15);
        Assert.True(res.Ok);
        Assert.Equal("已下发「开始出纸」指令", res.Message);
        Assert.Equal("", res.Code);
        Assert.Equal(200, res.Status);
        Assert.NotNull(res.Data);
        Assert.Equal("server", res.Data!["command"]!["cmd_id"]!.GetValue<string>());

        var req = transport.Requests[0];
        Assert.Equal("POST", req.Method);
        Assert.Equal("http://127.0.0.1:5000/api/station/command", req.Url);
        Assert.Equal("1", req.Header("X-Station-API"));
        Assert.Equal("station-test-01", req.Header("X-Station-Id"));
        Assert.Equal("station-test-01", req.Header("X-Client-Id"));
        Assert.Equal(
            new[] { "station_id", "command", "cmd_id", "source", "task_id", "order_id", "batch_id", "reason", "ttl_seconds" },
            req.BodyJson.Select(kv => kv.Key).ToArray());
        var body = req.BodyJson;
        Assert.Equal("station-test-01", body["station_id"]!.GetValue<string>());
        Assert.Equal("start_print", body["command"]!.GetValue<string>());
        var cmdId = body["cmd_id"]!.GetValue<string>();
        Assert.Matches("^cmd-[0-9a-f]{16}$", cmdId);
        Assert.Equal(32, body["source"]!.GetValue<string>().Length);
        Assert.Equal(new string('s', 32), body["source"]!.GetValue<string>());
        Assert.Equal(7, body["task_id"]!.GetValue<int>());
        Assert.Equal(9, body["order_id"]!.GetValue<int>());
        Assert.Equal(new string('b', 128), body["batch_id"]!.GetValue<string>());
        Assert.Equal(new string('r', 200), body["reason"]!.GetValue<string>());
        Assert.Equal(15, body["ttl_seconds"]!.GetValue<int>());

        // duplicate=true + 显式 cmdId + 缺省 source + 省略空参数
        var dup = await control.SendStationCommandAsync("flip_confirm", cmdId: "  my-cmd  ", source: "");
        Assert.True(dup.Ok);
        Assert.Equal("已确认翻纸，下发「继续打第 2 趟」指令（已有同指令在执行，已自动去重）", dup.Message);
        var dreq = transport.Requests[1];
        Assert.Equal(new[] { "station_id", "command", "cmd_id", "source" }, dreq.BodyJson.Select(kv => kv.Key).ToArray());
        Assert.Equal("my-cmd", dreq.BodyJson["cmd_id"]!.GetValue<string>());
        Assert.Equal("host_ui", dreq.BodyJson["source"]!.GetValue<string>());
        Assert.Equal("flip_confirm", dreq.BodyJson["command"]!.GetValue<string>());

        var skip = await control.SendStationCommandAsync("flip_skip", taskId: 1, ttlSeconds: 0);
        Assert.True(skip.Ok);
        Assert.Equal("已下发「跳过第 2 趟（进补救）」指令", skip.Message);
        Assert.Equal(
            new[] { "station_id", "command", "cmd_id", "source", "task_id" },
            transport.Requests[2].BodyJson.Select(kv => kv.Key).ToArray());

        var pause = await control.SendStationCommandAsync("pause");
        Assert.True(pause.Ok);
        Assert.Equal("已下发暂停指令", pause.Message);

        var resume = await control.SendStationCommandAsync("resume");
        Assert.True(resume.Ok);
        Assert.Equal("已下发恢复指令", resume.Message);
        Assert.False(transport.Disposed);
    }

    // ------------------------------------------------------------------ 4. control: errors / sanitize

    [Fact]
    public async Task PostJson_Errors_ParseCodeAndSanitizeToken()
    {
        // 非 2xx：解析 JSON code/message，message 中的 token 脱敏，data 为 null
        var t1 = new FakeTransport()
            .Json(500, "{\"success\":false,\"code\":\"E_SERVER\",\"message\":\"失败 TEST-TOKEN 内幕\",\"echo\":\"TEST-TOKEN\"}");
        var c1 = new StationControl(NewConfig(), t1);
        var r1 = await c1.PauseStationAsync();
        Assert.False(r1.Ok);
        Assert.Equal("失败 *** 内幕", r1.Message);
        Assert.Equal("E_SERVER", r1.Code);
        Assert.Equal(500, r1.Status);
        Assert.Null(r1.Data);
        Assert.DoesNotContain("TEST-TOKEN", r1.Message);

        // 非 2xx 且 body 非 JSON → HTTP <status>
        var t2 = new FakeTransport().Json(502, "gateway boom");
        var r2 = await new StationControl(NewConfig(), t2).PauseStationAsync();
        Assert.False(r2.Ok);
        Assert.Equal("HTTP 502", r2.Message);
        Assert.Equal("", r2.Code);
        Assert.Equal(502, r2.Status);
        Assert.Null(r2.Data);

        // 非 2xx 且 body 是空对象 → HTTP <status>
        var t2b = new FakeTransport().Json(503, "{}");
        var r2b = await new StationControl(NewConfig(), t2b).PauseStationAsync();
        Assert.Equal("HTTP 503", r2b.Message);

        // 网络异常 → NETWORK_ERROR（token 脱敏）
        var t3 = new FakeTransport().Fail(new HttpRequestException("boom TEST-TOKEN"));
        var r3 = await new StationControl(NewConfig(), t3).PauseStationAsync();
        Assert.False(r3.Ok);
        Assert.Equal("网络错误：boom ***", r3.Message);
        Assert.Equal("NETWORK_ERROR", r3.Code);
        Assert.Equal(0, r3.Status);
        Assert.Null(r3.Data);
        Assert.DoesNotContain("TEST-TOKEN", r3.Message);

        // 成功但 body 空 / 非 JSON / 非对象 → BAD_RESPONSE
        var t4 = new FakeTransport().Empty(200);
        var r4 = await new StationControl(NewConfig(), t4).PauseStationAsync();
        Assert.False(r4.Ok);
        Assert.Equal("服务端返回格式异常（HTTP 200）", r4.Message);
        Assert.Equal("BAD_RESPONSE", r4.Code);
        Assert.Equal(200, r4.Status);
        Assert.Null(r4.Data);

        var t5 = new FakeTransport().Json(200, "not json");
        var r5 = await new StationControl(NewConfig(), t5).PauseStationAsync();
        Assert.Equal("BAD_RESPONSE", r5.Code);
        Assert.Equal("服务端返回格式异常（HTTP 200）", r5.Message);

        var t6 = new FakeTransport().Json(200, "[1,2,3]");
        var r6 = await new StationControl(NewConfig(), t6).PauseStationAsync();
        Assert.Equal("BAD_RESPONSE", r6.Code);
        Assert.Equal(200, r6.Status);
    }

    [Fact]
    public async Task PostJson_SuccessFlagDefaults_DataIsCompleteResponseClone()
    {
        var t = new FakeTransport()
            .Json(200, "{}")
            .Json(200, "{\"success\":true}")
            .Json(200, "{\"success\":1,\"message\":\"numeric\",\"code\":\"C\",\"nested\":{\"k\":[1,2]}}")
            .Json(200, "{\"success\":true,\"message\":\"\",\"code\":\"\",\"echo\":\"TEST-TOKEN\"}");
        var control = new StationControl(NewConfig(), t);

        // BindOwner 直接透传服务端结果（无自定义成功文案），便于核对默认文案
        var r1 = await control.BindOwnerAsync("店主");
        Assert.False(r1.Ok);
        Assert.Equal("操作失败", r1.Message);
        Assert.Equal("", r1.Code);
        Assert.Equal(200, r1.Status);
        Assert.NotNull(r1.Data);
        Assert.Empty(r1.Data!);

        var r2 = await control.BindOwnerAsync("店主");
        Assert.True(r2.Ok);
        Assert.Equal("操作成功", r2.Message);
        Assert.Equal("", r2.Code);

        var r3 = await control.BindOwnerAsync("店主");
        Assert.False(r3.Ok); // success=1 非布尔 true
        Assert.Equal("numeric", r3.Message); // message 存在时用服务端文案
        Assert.Equal("C", r3.Code);
        Assert.Equal(2, r3.Data!["nested"]!["k"]![1]!.GetValue<int>());

        var r4 = await control.BindOwnerAsync("店主");
        Assert.True(r4.Ok);
        Assert.Equal("操作成功", r4.Message);
        Assert.Equal("TEST-TOKEN", r4.Data!["echo"]!.GetValue<string>()); // data 保留服务端完整响应，不脱敏
        Assert.DoesNotContain("TEST-TOKEN", r4.Message);
        Assert.False(t.Disposed); // 注入的 transport 不被 Dispose
    }

    // ------------------------------------------------------------------ 5. update_local_config

    [Fact]
    public async Task UpdateLocalConfig_ChangesSavesAndValidates()
    {
        var dir = NewDir("cfg-update");
        var path = Path.Combine(dir, "station_config.json");
        SaveConfig(path, c =>
        {
            c.PrinterName = "";
            c.Paper = "A4";
        });
        var control = new StationControl(NewConfig(), new FakeTransport());
        var checkedPrinters = new List<string>();
        var fakeChecker = new Func<string, PrinterQueueStatus>(name =>
        {
            checkedPrinters.Add(name);
            return new StationPrinterQueueStatus(true, "打印队列正常");
        });

        var fullPath = Path.GetFullPath(path);
        var r1 = await control.UpdateLocalConfigAsync(
            path,
            printerName: "  ",
            stationName: "  新站名  ",
            paper: " a3 ",
            autoStart: false,
            secondRotate180: false);
        Assert.True(r1.Ok);
        Assert.Equal("配置已保存（如切换了运行模式或打印机，重启站点后台任务后生效）", r1.Message);
        Assert.Equal("", r1.Code);
        Assert.Equal(0, r1.Status);
        Assert.NotNull(r1.Data);
        Assert.Equal(fullPath, r1.Data!["config_path"]!.GetValue<string>());
        Assert.True(r1.Data!["changed"]!.GetValue<bool>());
        Assert.True(r1.Data!["dry_run"]!.GetValue<bool>());
        var saved = StationConfig.Load(path);
        Assert.Equal("新站名", saved.StationName);
        Assert.Equal("A3", saved.Paper);
        Assert.False(saved.AutoStart);
        Assert.False(saved.SecondRotate180);
        Assert.True(saved.DryRun);
        Assert.Equal("新站名", control.Config.StationName);
        Assert.Equal("A3", control.Config.Paper);
        Assert.Empty(checkedPrinters); // 演练模式不检查打印队列

        // 同值再次保存 → changed=false
        var r2 = await control.UpdateLocalConfigAsync(
            path,
            printerName: "",
            stationName: "新站名",
            paper: "A3",
            autoStart: false,
            secondRotate180: false);
        Assert.True(r2.Ok);
        Assert.Equal("本地配置无变更", r2.Message);
        Assert.Equal(fullPath, r2.Data!["config_path"]!.GetValue<string>());
        Assert.False(r2.Data!["changed"]!.GetValue<bool>());

        // 切真机但打印机名为空 → CONFIG_INVALID，文件不变
        var bytesBefore = File.ReadAllBytes(path);
        var r3 = await control.UpdateLocalConfigAsync(path, dryRun: false, printerName: "");
        Assert.False(r3.Ok);
        Assert.Equal("CONFIG_INVALID", r3.Code);
        Assert.Contains("printer_name", r3.Message);
        Assert.Equal(bytesBefore, File.ReadAllBytes(path));

        var r4 = await control.UpdateLocalConfigAsync(path, paper: "A9");
        Assert.False(r4.Ok);
        Assert.Equal("CONFIG_INVALID", r4.Code);
        Assert.Contains("paper", r4.Message);

        var r5 = await control.UpdateLocalConfigAsync(path, duplexMode: "bogus");
        Assert.False(r5.Ok);
        Assert.Equal("CONFIG_INVALID", r5.Code);
        Assert.Contains("duplex_mode", r5.Message);

        // 真机 + 队列存在 → 成功
        var realControl = new StationControl(NewConfig(), new FakeTransport(), null, fakeChecker);
        var r6 = await realControl.UpdateLocalConfigAsync(path, dryRun: false, printerName: "  FakePrinter  ");
        Assert.True(r6.Ok);
        Assert.Equal("配置已保存（如切换了运行模式或打印机，重启站点后台任务后生效）", r6.Message);
        Assert.Equal(new[] { "FakePrinter" }, checkedPrinters.ToArray());
        Assert.False(r6.Data!["dry_run"]!.GetValue<bool>());
        var realSaved = StationConfig.Load(path);
        Assert.False(realSaved.DryRun);
        Assert.Equal("FakePrinter", realSaved.PrinterName);
        Assert.False(realControl.Config.DryRun);

        // 真机 + 队列不存在 → PRINTER_NOT_FOUND，文件不变
        var bytesBeforeFail = File.ReadAllBytes(path);
        var missingControl = new StationControl(NewConfig(), new FakeTransport(), null,
            _ => new StationPrinterQueueStatus(false, "找不到打印队列（x）"));
        var r7 = await missingControl.UpdateLocalConfigAsync(path, dryRun: false, printerName: "Ghost");
        Assert.False(r7.Ok);
        Assert.Equal("PRINTER_NOT_FOUND", r7.Code);
        Assert.Equal("真机校验失败：找不到打印队列（x）", r7.Message);
        Assert.Equal(bytesBeforeFail, File.ReadAllBytes(path));

        var emptyMsgControl = new StationControl(NewConfig(), new FakeTransport(), null,
            _ => new StationPrinterQueueStatus(false, ""));
        var r7b = await emptyMsgControl.UpdateLocalConfigAsync(path, dryRun: false, printerName: "Ghost");
        Assert.False(r7b.Ok);
        Assert.Equal("PRINTER_NOT_FOUND", r7b.Code);
        Assert.Equal("真机校验失败：Ghost", r7b.Message);

        // 真机 + Exists=null → 保存成功但带警告
        var unknownControl = new StationControl(NewConfig(), new FakeTransport(), null,
            _ => new StationPrinterQueueStatus(null, "未设置打印机"));
        var r8 = await unknownControl.UpdateLocalConfigAsync(path, dryRun: true);
        Assert.True(r8.Ok);
        var r8b = await unknownControl.UpdateLocalConfigAsync(path, dryRun: false, printerName: "RealName");
        Assert.True(r8b.Ok);
        Assert.EndsWith("（未检测到打印机）", r8b.Message);
        Assert.False(StationConfig.Load(path).DryRun);
    }

    [Fact]
    public async Task UpdateLocalConfig_ReadError_AndVerifyFlagBypass()
    {
        var missingDir = NewDir("cfg-missing");
        var missingPath = Path.Combine(missingDir, "nope.json");
        var control = new StationControl(NewConfig(), new FakeTransport());
        var r = await control.UpdateLocalConfigAsync(missingPath, stationName: "x");
        Assert.False(r.Ok);
        Assert.Equal("CONFIG_READ_ERROR", r.Code);
        Assert.StartsWith("读取配置失败：", r.Message);
        Assert.Null(r.Data);

        var dir = NewDir("cfg-bypass");
        var path = Path.Combine(dir, "station_config.json");
        SaveConfig(path);
        var checkerCalled = false;
        var bypass = new StationControl(NewConfig(), new FakeTransport(), null, _ =>
        {
            checkerCalled = true;
            return new StationPrinterQueueStatus(false, "不应该被调用");
        });
        var ok = await bypass.UpdateLocalConfigAsync(
            path, dryRun: false, printerName: "NoCheck", verifyPrinterOnReal: false);
        Assert.True(ok.Ok);
        Assert.False(checkerCalled);
        var saved = StationConfig.Load(path);
        Assert.False(saved.DryRun);
        Assert.Equal("NoCheck", saved.PrinterName);
    }

    // ------------------------------------------------------------------ 6. FAULT / logs

    [Fact]
    public void ClearFaultFile_AndReadRecentLogs_WorkOnTempFiles()
    {
        var dir = NewDir("fault-logs");
        var path = Path.Combine(dir, "station_config.json");
        var cfg = NewConfig(c => c.DataDir = Path.Combine(dir, "data"));
        cfg.Save(path);
        var control = new StationControl(cfg, new FakeTransport());

        // 不存在 → Ok
        var none = control.ClearFaultFile();
        Assert.True(none.Ok);
        Assert.Equal("当前没有 FAULT 故障标记", none.Message);
        Assert.Null(none.Data);

        cfg.EnsureDirs();
        var faultPath = Path.Combine(cfg.DataDirPath, "FAULT");
        File.WriteAllText(faultPath, "卡纸 JAM", new UTF8Encoding(false));
        var cleared = control.ClearFaultFile(cfg);
        Assert.True(cleared.Ok);
        Assert.Equal("已清除 FAULT 标记（若站点任务已退出，请重启站点后台任务）", cleared.Message);
        Assert.Equal(faultPath, cleared.Data!["path"]!.GetValue<string>());
        Assert.False(File.Exists(faultPath));

        File.WriteAllText(faultPath, "JAM2", new UTF8Encoding(false));
        var clearedDefault = control.ClearFaultFile();
        Assert.True(clearedDefault.Ok);
        Assert.False(File.Exists(faultPath));

        // 日志读取：过滤空行/空白行，trimEnd('\r')，返回末 N 行
        var logPath = Path.Combine(cfg.LogsDir, "station.log");
        File.WriteAllText(logPath, "l1\n\n  \nl2\r\nl3\n", new UTF8Encoding(false));
        Assert.Equal(new[] { "l2", "l3" }, control.ReadRecentLogs(cfg, 2).ToArray());
        Assert.Equal(new[] { "l3" }, control.ReadRecentLogs(cfg, 0).ToArray());
        Assert.Equal(new[] { "l1", "l2", "l3" }, control.ReadRecentLogs(maxLines: 100).ToArray());

        // 不存在的日志 → 空列表
        var otherCfg = NewConfig(c => c.DataDir = Path.Combine(dir, "no-data"));
        otherCfg.Save(Path.Combine(dir, "other_config.json"));
        Assert.Empty(control.ReadRecentLogs(otherCfg, 10));
    }

    // ------------------------------------------------------------------ 7. FetchCloudStateAsync

    [Fact]
    public async Task FetchCloudState_NormalizesFullResponseAndSendsExpectedRequest()
    {
        var json = """
        {
          "success": true,
          "claiming": true,
          "take_orders": true,
          "paused": false,
          "pause_reason": "",
          "queue_depth": 3,
          "max_queue": 20,
          "current": {"batch_id": "b1", "stage": "printing_pass1"},
          "stage": "printing_pass1",
          "awaiting_flip": {"batch_id": "b2", "task_id": 5},
          "pending_commands": [{"cmd_id": "c1", "command": "flip_confirm"}],
          "queue_preview": [{"task_id": 1, "file_name": "a.pdf"}],
          "station": {
            "status": "online",
            "online": true,
            "name": "测试站A",
            "owner_name": "店主",
            "location": "一楼大厅",
            "last_seen": "2026-12-30 12:00:00",
            "capabilities": {"duplex": "manual", "auto_start": false}
          }
        }
        """;
        var transport = new FakeTransport().Json(200, json);
        var cfg = NewConfig(c => c.ApiUrl = "http://127.0.0.1:5000/");
        var control = new StationControl(cfg, transport);
        var state = await control.FetchCloudStateAsync(3.0);

        Assert.True(state.Success);
        Assert.Equal("", state.Error);
        Assert.Equal("online", state.Status);
        Assert.True(state.Online);
        Assert.False(state.Paused);
        Assert.Equal("", state.PauseReason);
        Assert.True(state.TakeOrders);
        Assert.True(state.Claiming);
        Assert.Equal(3, state.QueueDepth);
        Assert.Equal(20, state.MaxQueue);
        Assert.Equal("2026-12-30 12:00:00", state.LastSeen);
        Assert.NotNull(state.Current);
        Assert.Equal("b1", state.Current!["batch_id"]!.GetValue<string>());
        Assert.Equal("printing_pass1", state.Stage);
        Assert.Equal("manual", state.Capabilities["duplex"]!.GetValue<string>());
        Assert.False(state.AutoStart);
        Assert.Equal("测试站A", state.StationName);
        Assert.Equal("店主", state.OwnerName);
        Assert.Equal("一楼大厅", state.Location);
        Assert.NotNull(state.AwaitingFlip);
        Assert.Equal("b2", state.AwaitingFlip!["batch_id"]!.GetValue<string>());
        Assert.Single(state.PendingCommands);
        Assert.Equal("c1", state.PendingCommands[0]["cmd_id"]!.GetValue<string>());
        Assert.Single(state.QueuePreview);
        Assert.Equal(1, state.QueuePreview[0]["task_id"]!.GetValue<int>());

        var req = transport.Requests[0];
        Assert.Equal("GET", req.Method);
        Assert.Equal("http://127.0.0.1:5000/api/station/state?client_id=station-test-01", req.Url);
        Assert.Equal("application/json", req.Header("Accept"));
        Assert.Equal("1", req.Header("X-Station-API"));
        Assert.Equal("TEST-TOKEN", req.Header("X-Printer-Token"));
        Assert.Equal("station-test-01", req.Header("X-Station-Id"));
        Assert.Equal("hn-station-status-ui/0.2", req.Header("User-Agent"));
        Assert.Null(req.Body);
        Assert.False(transport.Disposed);

        var obj = state.ToJsonObject();
        var expectedKeys = new[]
        {
            "success", "status", "online", "paused", "pause_reason", "take_orders", "claiming",
            "queue_depth", "max_queue", "last_seen", "current", "stage", "capabilities", "auto_start",
            "station_name", "owner_name", "location", "awaiting_flip", "pending_commands", "queue_preview",
        };
        Assert.Equal(
            expectedKeys.OrderBy(k => k, StringComparer.Ordinal).ToArray(),
            obj.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.True(obj["success"]!.GetValue<bool>());
        Assert.Equal("online", obj["status"]!.GetValue<string>());
        Assert.True(obj["online"]!.GetValue<bool>());
        Assert.False(obj["paused"]!.GetValue<bool>());
        Assert.Equal("", obj["pause_reason"]!.GetValue<string>());
        Assert.True(obj["take_orders"]!.GetValue<bool>());
        Assert.True(obj["claiming"]!.GetValue<bool>());
        Assert.Equal(3, obj["queue_depth"]!.GetValue<int>());
        Assert.Equal(20, obj["max_queue"]!.GetValue<int>());
        Assert.Equal("2026-12-30 12:00:00", obj["last_seen"]!.GetValue<string>());
        Assert.Equal("b1", obj["current"]!["batch_id"]!.GetValue<string>());
        Assert.Equal("printing_pass1", obj["stage"]!.GetValue<string>());
        Assert.Equal("manual", obj["capabilities"]!["duplex"]!.GetValue<string>());
        Assert.False(obj["auto_start"]!.GetValue<bool>());
        Assert.Equal("测试站A", obj["station_name"]!.GetValue<string>());
        Assert.Equal("店主", obj["owner_name"]!.GetValue<string>());
        Assert.Equal("一楼大厅", obj["location"]!.GetValue<string>());
        Assert.Equal("b2", obj["awaiting_flip"]!["batch_id"]!.GetValue<string>());
        Assert.Single(obj["pending_commands"]!.AsArray());
        Assert.Single(obj["queue_preview"]!.AsArray());
    }

    [Fact]
    public async Task FetchCloudState_DefaultsFallbacks()
    {
        // 最小响应：take_orders 缺省 false，claiming 兜底 = !paused → take_orders
        var t1 = new FakeTransport().Json(200, "{\"success\":true}");
        var s1 = await new StationControl(NewConfig(), t1).FetchCloudStateAsync();
        Assert.True(s1.Success);
        Assert.Equal("", s1.Status);
        Assert.False(s1.Online);
        Assert.False(s1.Paused);
        Assert.False(s1.TakeOrders);
        Assert.False(s1.Claiming);
        Assert.Equal(0, s1.QueueDepth);
        Assert.Equal(0, s1.MaxQueue);
        Assert.Equal("", s1.LastSeen);
        Assert.Null(s1.Current);
        Assert.Equal("", s1.Stage);
        Assert.NotNull(s1.Capabilities);
        Assert.Empty(s1.Capabilities);
        Assert.True(s1.AutoStart);
        Assert.Equal("", s1.StationName);
        Assert.Equal("", s1.OwnerName);
        Assert.Equal("", s1.Location);
        Assert.Null(s1.AwaitingFlip);
        Assert.Empty(s1.PendingCommands);
        Assert.Empty(s1.QueuePreview);
        var s1json = s1.ToJsonObject();
        Assert.Equal(20, s1json.Count);
        Assert.False(s1json["claiming"]!.GetValue<bool>());
        Assert.Null(s1json["current"]);
        Assert.Null(s1json["awaiting_flip"]);

        // status=paused → paused=true、claiming=null、take_orders=false；state 字段兜底
        var t2 = new FakeTransport().Json(200,
            "{\"success\":true,\"status\":\"paused\",\"pause_reason\":\"换纸\",\"paused\":true," +
            "\"station\":{\"status\":\"online\",\"last_seen\":\"yesterday\"}}");
        var s2 = await new StationControl(NewConfig(), t2).FetchCloudStateAsync();
        Assert.True(s2.Success);
        Assert.Equal("paused", s2.Status);
        Assert.True(s2.Paused);
        Assert.Equal("换纸", s2.PauseReason);
        Assert.False(s2.TakeOrders);
        Assert.False(s2.Online);
        Assert.Null(s2.Claiming);
        Assert.Equal("yesterday", s2.LastSeen);
        Assert.Null(s2.ToJsonObject()["claiming"]);

        // top 字段优先；station.claiming 兜底；caps.auto_start 兜底
        var t3 = new FakeTransport().Json(200,
            "{\"success\":true,\"status\":\"online\",\"online\":true,\"take_orders\":true," +
            "\"capabilities\":{\"auto_start\":false},\"station\":{\"claiming\":true}}");
        var s3 = await new StationControl(NewConfig(), t3).FetchCloudStateAsync();
        Assert.True(s3.Online);
        Assert.True(s3.TakeOrders);
        Assert.True(s3.Claiming);
        Assert.False(s3.AutoStart);

        // top online=true 但 station.status=online 时 online 兜底
        var t4 = new FakeTransport().Json(200,
            "{\"success\":true,\"station\":{\"status\":\"online\",\"online\":true,\"claiming\":false}}");
        var s4 = await new StationControl(NewConfig(), t4).FetchCloudStateAsync();
        Assert.Equal("online", s4.Status);
        Assert.True(s4.Online);
        Assert.False(s4.Claiming);
        Assert.False(s4.TakeOrders);

        // 显式 online=false 优先于 status == online
        var t5 = new FakeTransport().Json(200, "{\"success\":true,\"status\":\"online\",\"online\":false}");
        var s5 = await new StationControl(NewConfig(), t5).FetchCloudStateAsync();
        Assert.False(s5.Online);

        // top capabilities 优先于 station.capabilities
        var t6 = new FakeTransport().Json(200,
            "{\"success\":true,\"capabilities\":{\"duplex\":\"auto\"},\"station\":{\"capabilities\":{\"duplex\":\"manual\"}}}");
        var s6 = await new StationControl(NewConfig(), t6).FetchCloudStateAsync();
        Assert.Equal("auto", s6.Capabilities["duplex"]!.GetValue<string>());
    }

    [Fact]
    public async Task FetchCloudState_falls_back_to_top_level_owner_and_station_max_queue()
    {
        var top = new FakeTransport().Json(200,
            "{\"success\":true,\"owner_name\":\"顶层店主\",\"max_queue\":12,\"station\":{\"name\":\"测试站A\"}}");
        var s1 = await new StationControl(NewConfig(), top).FetchCloudStateAsync();
        Assert.True(s1.Success);
        Assert.Equal("顶层店主", s1.OwnerName);
        Assert.Equal(12, s1.MaxQueue);

        var nested = new FakeTransport().Json(200,
            "{\"success\":true,\"station\":{\"name\":\"测试站B\",\"owner_name\":\"站内店主\",\"max_queue\":15}}");
        var s2 = await new StationControl(NewConfig(), nested).FetchCloudStateAsync();
        Assert.True(s2.Success);
        Assert.Equal("站内店主", s2.OwnerName);
        Assert.Equal(15, s2.MaxQueue);
    }

    [Fact]
    public async Task FetchCloudState_FailuresNeverThrow()
    {
        // 非 2xx → "HTTP <status>"
        var t1 = new FakeTransport().Json(503, "{\"success\":false,\"message\":\"down\"}");
        var s1 = await new StationControl(NewConfig(), t1).FetchCloudStateAsync();
        Assert.False(s1.Success);
        Assert.Equal("HTTP 503", s1.Error);
        var j1 = s1.ToJsonObject();
        Assert.Equal(new[] { "error", "success" }, j1.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.False(j1["success"]!.GetValue<bool>());
        Assert.Equal("HTTP 503", j1["error"]!.GetValue<string>());

        // 网络异常 → "类型名: 消息"（不抛）
        var t2 = new FakeTransport().Fail(new HttpRequestException("boom"));
        var s2 = await new StationControl(NewConfig(), t2).FetchCloudStateAsync();
        Assert.False(s2.Success);
        Assert.StartsWith("HttpRequestException: boom", s2.Error);

        // 200 但 success!=true → 云端返回失败 + message[:160]
        var t3 = new FakeTransport().Json(200, "{\"success\":false,\"message\":\"站点不存在\"}");
        var s3 = await new StationControl(NewConfig(), t3).FetchCloudStateAsync();
        Assert.False(s3.Success);
        Assert.Equal("云端返回失败：站点不存在", s3.Error);

        var t3b = new FakeTransport().Json(200, "{\"success\":false}");
        var s3b = await new StationControl(NewConfig(), t3b).FetchCloudStateAsync();
        Assert.Equal("云端返回失败：unknown", s3b.Error);

        var longMsg = new string('错', 200);
        var t3c = new FakeTransport().Json(200, "{\"success\":false,\"message\":\"" + longMsg + "\"}");
        var s3c = await new StationControl(NewConfig(), t3c).FetchCloudStateAsync();
        Assert.Equal("云端返回失败：" + new string('错', 160), s3c.Error);

        // 坏 JSON → 不抛，错误以异常类型名开头
        var t4 = new FakeTransport().Json(200, "oops");
        var s4 = await new StationControl(NewConfig(), t4).FetchCloudStateAsync();
        Assert.False(s4.Success);
        Assert.StartsWith("JsonException:", s4.Error);

        // 非对象 JSON → 云端返回失败：unknown
        var t5 = new FakeTransport().Json(200, "[1,2]");
        var s5 = await new StationControl(NewConfig(), t5).FetchCloudStateAsync();
        Assert.False(s5.Success);
        Assert.Equal("云端返回失败：unknown", s5.Error);

        // 错误消息中的 token 脱敏
        var t6 = new FakeTransport().Json(200, "{\"success\":false,\"message\":\"bad TEST-TOKEN\"}");
        var s6 = await new StationControl(NewConfig(), t6).FetchCloudStateAsync();
        Assert.False(s6.Success);
        Assert.Equal("云端返回失败：bad ***", s6.Error);
        Assert.DoesNotContain("TEST-TOKEN", s6.Error);
    }

    // ------------------------------------------------------------------ 8. BuildStatusSnapshot

    private const string LedgerDdl = """
        CREATE TABLE IF NOT EXISTS batches (
            batch_id        TEXT PRIMARY KEY,
            station_id      TEXT NOT NULL DEFAULT '',
            order_id        TEXT NOT NULL DEFAULT '',
            task_ids        TEXT NOT NULL DEFAULT '[]',
            stage           TEXT NOT NULL,
            expected_sheets INTEGER NOT NULL DEFAULT 0,
            counted_sheets  INTEGER NOT NULL DEFAULT 0,
            page_count      INTEGER NOT NULL DEFAULT 0,
            dryrun_path     TEXT NOT NULL DEFAULT '',
            created_at      REAL NOT NULL,
            updated_at      REAL NOT NULL,
            note            TEXT NOT NULL DEFAULT ''
        );
        CREATE INDEX IF NOT EXISTS idx_batches_stage ON batches(stage);
        CREATE TABLE IF NOT EXISTS outbox (
            seq            INTEGER PRIMARY KEY AUTOINCREMENT,
            event_id       TEXT NOT NULL UNIQUE,
            batch_id       TEXT NOT NULL DEFAULT '',
            event_type     TEXT NOT NULL,
            payload        TEXT NOT NULL,
            created_at     REAL NOT NULL,
            attempts       INTEGER NOT NULL DEFAULT 0,
            next_attempt_at REAL NOT NULL DEFAULT 0,
            sent_at        REAL NOT NULL DEFAULT 0,
            last_error     TEXT NOT NULL DEFAULT ''
        );
        CREATE INDEX IF NOT EXISTS idx_outbox_pending ON outbox(sent_at, next_attempt_at, seq);
        CREATE INDEX IF NOT EXISTS idx_outbox_batch ON outbox(batch_id, event_type);
        """;

    private static void InsertBatch(
        SqliteConnection conn,
        string batchId,
        string stage,
        int expected,
        int counted,
        int pages,
        double updatedAt,
        string note = "")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "INSERT INTO batches (batch_id, station_id, order_id, task_ids, stage, expected_sheets," +
            " counted_sheets, page_count, dryrun_path, created_at, updated_at, note)" +
            " VALUES ($id, 'station-snap-01', '', '[]', $stage, $exp, $cnt, $pages, '', $ts, $ts, $note)";
        cmd.Parameters.AddWithValue("$id", batchId);
        cmd.Parameters.AddWithValue("$stage", stage);
        cmd.Parameters.AddWithValue("$exp", expected);
        cmd.Parameters.AddWithValue("$cnt", counted);
        cmd.Parameters.AddWithValue("$pages", pages);
        cmd.Parameters.AddWithValue("$ts", updatedAt);
        cmd.Parameters.AddWithValue("$note", note);
        cmd.ExecuteNonQuery();
    }

    private static void InsertOutbox(
        SqliteConnection conn,
        string eventId,
        string eventType,
        double sentAt,
        string lastError,
        double ts)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "INSERT INTO outbox (event_id, batch_id, event_type, payload, created_at, attempts," +
            " next_attempt_at, sent_at, last_error) VALUES ($eid, '', $type, '{}', $ts, 0, 0, $sent, $err)";
        cmd.Parameters.AddWithValue("$eid", eventId);
        cmd.Parameters.AddWithValue("$type", eventType);
        cmd.Parameters.AddWithValue("$ts", ts);
        cmd.Parameters.AddWithValue("$sent", sentAt);
        cmd.Parameters.AddWithValue("$err", lastError);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void BuildStatusSnapshot_ReadsAliveFaultLogsLedgerAndSystem()
    {
        var dir = NewDir("snapshot");
        var cfgPath = Path.Combine(dir, "station_config.json");
        SaveConfig(cfgPath, c =>
        {
            c.StationId = "station-snap-01";
            c.StationName = "快照站";
            c.DryRun = true;
            c.DataDir = "data";
            c.PrinterName = "P1";
            c.Paper = "A4";
        });
        var cfg = StationConfig.Load(cfgPath);
        cfg.EnsureDirs();
        var dataDir = cfg.DataDirPath;

        var localNow = new DateTime(2026, 12, 30, 15, 0, 0, DateTimeKind.Local);
        var now = (double)new DateTimeOffset(localNow).ToUnixTimeSeconds();

        // station.alive：mtime = now - 10 → alive=true, age≈10
        var alivePath = Path.Combine(dataDir, "station.alive");
        File.WriteAllText(alivePath, "123", new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(alivePath, DateTimeOffset.FromUnixTimeSeconds((long)now - 10).UtcDateTime);

        // FAULT：mtime = now - 30
        var faultPath = Path.Combine(dataDir, "FAULT");
        File.WriteAllText(faultPath, "  卡纸 JAM  ", new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(faultPath, DateTimeOffset.FromUnixTimeSeconds((long)now - 30).UtcDateTime);

        // 日志：16 条时间戳行（>12），含空行/空白行；最后一条在 now-45
        var logPath = Path.Combine(cfg.LogsDir, "station.log");
        var logLines = new List<string>();
        for (var i = 0; i < 16; i++)
        {
            var ts = localNow.AddSeconds(-(60 - i));
            logLines.Add(ts.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " 日志行 " + i);
            if (i == 3)
            {
                logLines.Add("");
            }
            if (i == 7)
            {
                logLines.Add("   ");
            }
        }
        var lastLine = logLines[^1];
        File.WriteAllText(logPath, string.Join("\n", logLines) + "\n", new UTF8Encoding(false));

        // 账本（WAL，与 Python DDL 相同），关闭连接后再读快照
        var startOfDay = (double)new DateTimeOffset(
            new DateTime(localNow.Year, localNow.Month, localNow.Day, 0, 0, 0, DateTimeKind.Local)).ToUnixTimeSeconds();
        var dbPath = cfg.LedgerPath;
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
               {
                   DataSource = dbPath,
                   Pooling = false,
               }.ToString()))
        {
            conn.Open();
            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA journal_mode=WAL;";
                pragma.ExecuteScalar();
            }
            using (var ddl = conn.CreateCommand())
            {
                ddl.CommandText = LedgerDdl;
                ddl.ExecuteNonQuery();
            }

            var recentStages = new[]
            {
                "awaiting_flip", "printing_pass2", "done", "aborted", "printing_pass1", "planned",
                "done", "done", "aborted", "done", "done", "awaiting_flip",
            };
            var recentIds = new[]
            {
                "await001-0000-0000-0000-000000000000",
                "pass2001-0000-0000-0000-000000000000",
                "done0001-0000-0000-0000-000000000000",
                "abort001-0000-0000-0000-000000000000",
                "pass1001-0000-0000-0000-000000000000",
                "plan0001-0000-0000-0000-000000000000",
                "done0002-0000-0000-0000-000000000000",
                "done0003-0000-0000-0000-000000000000",
                "abort002-0000-0000-0000-000000000000",
                "done0004-0000-0000-0000-000000000000",
                "done0005-0000-0000-0000-000000000000",
                "await002-0000-0000-0000-000000000000",
            };
            for (var i = 0; i < recentIds.Length; i++)
            {
                // 最新的一条（i=0）用完整字段验证
                var expected = i == 0 ? 3 : 1;
                var counted = i == 0 ? 1 : 0;
                var pages = i == 0 ? 6 : 2;
                InsertBatch(conn, recentIds[i], recentStages[i], expected, counted, pages, now - i * 10);
            }
            // 今日较早的 done（落在最近 12 之外，但仍计入今日完成）
            InsertBatch(conn, "done0006-0000-0000-0000-000000000000", "done", 1, 1, 2, now - 5000);
            // 昨日 done / aborted（不计入今日）
            InsertBatch(conn, "done0007-0000-0000-0000-000000000000", "done", 1, 1, 2, startOfDay - 3600);
            InsertBatch(conn, "abort003-0000-0000-0000-000000000000", "aborted", 1, 0, 2, startOfDay - 7200);
            // 补救跳过：计入最近批次但不是失败；今日失败计数必须排除。
            InsertBatch(conn, "remedy01-0000-0000-0000-000000000000", "aborted", 1, 1, 2, now - 4000,
                "[REMEDY_SKIP] 手动双面第 2 趟由操作员跳过");

            InsertOutbox(conn, "evt-1", "print_success", 0, "", now - 100);
            InsertOutbox(conn, "evt-2", "print_fail", 0, "first fail", now - 90);
            InsertOutbox(conn, "evt-3", "station_state", 0, new string('E', 250), now - 80);
            InsertOutbox(conn, "evt-4", "print_success", now - 10, "sent-but-had-error", now - 70);
            InsertOutbox(conn, "evt-5", "print_keepalive", 0, "", now - 60);
        }

        var snap = StationStatus.BuildStatusSnapshot(cfgPath, now);

        Assert.True(snap.ConfigOk);
        Assert.Equal("", snap.Error);
        Assert.Equal(now, snap.GeneratedAt);
        Assert.Equal("station-snap-01", snap.StationId);
        Assert.True(snap.DryRun);
        Assert.Equal("P1", snap.PrinterName);
        Assert.Equal("A4", snap.Paper);
        Assert.Equal("快照站", snap.StationName);
        Assert.Equal(dataDir, snap.DataDir);
        Assert.True(snap.Alive);
        Assert.Equal(10.0, snap.AliveAge!.Value, 3);
        Assert.Equal("卡纸 JAM", snap.Fault);
        Assert.Equal(30.0, snap.FaultAge!.Value, 3);
        Assert.Equal(lastLine, snap.LastLogLine);
        Assert.Equal(now - 45, snap.LastLogAt!.Value, 3);
        Assert.Equal(45.0, snap.LastLogAge!.Value, 3);

        Assert.True(snap.LedgerOk);
        Assert.Equal("", snap.LedgerError);
        Assert.Equal(12, snap.Recent.Count);
        var first = snap.Recent[0];
        Assert.Equal("await001-0000-0000-0000-000000000000", first.BatchId);
        Assert.Equal("await001", first.BatchShort);
        Assert.Equal("awaiting_flip", first.Stage);
        Assert.Equal("待人工翻纸", first.StageLabel);
        Assert.Equal(3, first.ExpectedSheets);
        Assert.Equal(1, first.CountedSheets);
        Assert.Equal(6, first.PageCount);
        Assert.Equal(now, first.UpdatedAt);
        Assert.Equal(localNow.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture), first.Time);
        Assert.Equal("pass2001", snap.Recent[1].BatchShort);
        Assert.Equal("printing_pass1", snap.Recent[4].Stage);
        Assert.Equal("待打印", snap.Recent[5].StageLabel);
        Assert.Equal("失败", snap.Recent[8].StageLabel);
        Assert.Equal("已完成", snap.Recent[10].StageLabel);
        Assert.Equal("await002", snap.Recent[11].BatchShort);

        Assert.Equal(5, snap.Active.Count);
        Assert.Equal(
            new[] { "await001", "pass2001", "pass1001", "plan0001", "await002" },
            snap.Active.Select(b => b.BatchShort).ToArray());
        Assert.Equal(6, snap.TodayDone);
        Assert.Equal(2, snap.TodayFailed);
        Assert.Equal(4, snap.OutboxPending);
        Assert.Equal("station_state", snap.OutboxLastEvent);
        Assert.Equal(new string('E', 200), snap.OutboxLastError);

        Assert.NotNull(snap.System);
        var sys = snap.System!.ToJsonObject();
        Assert.Equal(
            new[] { "cpu_pct", "mem_pct", "ok", "total_mb", "used_mb" },
            sys.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());

        var json = snap.ToJsonObject();
        var expectedKeys = new[]
        {
            "config_ok", "error", "generated_at", "station_id", "dry_run", "printer_name", "paper",
            "station_name", "data_dir", "fault", "fault_age", "alive", "alive_age", "last_log_line",
            "last_log_at", "last_log_age", "ledger_ok", "ledger_error", "recent", "active",
            "today_done", "today_failed", "outbox_pending", "outbox_last_error", "outbox_last_event",
            "system",
        };
        Assert.Equal(
            expectedKeys.OrderBy(k => k, StringComparer.Ordinal).ToArray(),
            json.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.True(json["config_ok"]!.GetValue<bool>());
        Assert.Equal(12, json["recent"]!.AsArray().Count);
        Assert.Equal(5, json["active"]!.AsArray().Count);
        Assert.Equal(10.0, json["alive_age"]!.GetValue<double>(), 3);
        Assert.Equal("station-snap-01", json["station_id"]!.GetValue<string>());
        Assert.NotNull(json["system"]);
        var firstJson = json["recent"]!.AsArray()[0]!.AsObject();
        Assert.Equal(
            new[]
            {
                "batch_id", "batch_short", "stage", "stage_label", "expected_sheets",
                "counted_sheets", "page_count", "updated_at", "time",
            }.OrderBy(k => k, StringComparer.Ordinal).ToArray(),
            firstJson.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.Equal("await001", firstJson["batch_short"]!.GetValue<string>());
    }

    [Fact]
    public void BuildStatusSnapshot_remedy_skip_is_not_counted_as_failed()
    {
        var dir = NewDir("snapshot-remedy");
        var cfgPath = Path.Combine(dir, "station_config.json");
        SaveConfig(cfgPath, c => { c.StationId = "station-snap-01"; c.DryRun = true; });
        var cfg = StationConfig.Load(cfgPath);
        cfg.EnsureDirs();
        var now = (double)new DateTimeOffset(2026, 12, 30, 15, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var localNow = DateTimeOffset.FromUnixTimeSeconds((long)now).ToLocalTime();
        var startOfDay = (double)new DateTimeOffset(
            new DateTime(localNow.Year, localNow.Month, localNow.Day, 0, 0, 0, DateTimeKind.Local)).ToUnixTimeSeconds();
        var stamp = startOfDay + 3600;
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
               {
                   DataSource = cfg.LedgerPath,
                   Pooling = false,
               }.ToString()))
        {
            conn.Open();
            using (var ddl = conn.CreateCommand())
            {
                ddl.CommandText = LedgerDdl;
                ddl.ExecuteNonQuery();
            }
            InsertBatch(conn, "done0001-0000-0000-0000-000000000000", "done", 2, 2, 4, stamp);
            InsertBatch(conn, "abort001-0000-0000-0000-000000000000", "aborted", 2, 0, 4, stamp + 1);
            InsertBatch(conn, "remedy01-0000-0000-0000-000000000000", "aborted", 2, 1, 3, stamp + 2,
                "[REMEDY_SKIP] 手动双面第 2 趟已跳过，已入补救台账");
        }

        var snap = StationStatus.BuildStatusSnapshot(cfgPath, now);
        Assert.True(snap.LedgerOk);
        Assert.Equal(1, snap.TodayDone);
        Assert.Equal(1, snap.TodayFailed);
        Assert.Equal(3, snap.Recent.Count);
        var remedy = snap.Recent.Single(b => b.BatchId.StartsWith("remedy01", StringComparison.Ordinal));
        Assert.Equal(StationBatchStages.Aborted, remedy.Stage);
        Assert.True(remedy.IsRemedySkip);
        Assert.Equal("已跳过（补救）", remedy.StageLabel);
        Assert.DoesNotContain("is_remedy_skip", remedy.ToJsonObject().Select(kv => kv.Key));
        var ordinary = snap.Recent.Single(b => b.BatchId.StartsWith("abort001", StringComparison.Ordinal));
        Assert.False(ordinary.IsRemedySkip);
        Assert.Equal("失败", ordinary.StageLabel);
    }

    [Fact]
    public void BuildStatusSnapshot_ConfigFailureAndOldLedger()
    {
        // 配置不存在
        var missingDir = NewDir("snap-missing");
        var missingPath = Path.Combine(missingDir, "station_config.json");
        var now = 1800000000.0;
        var snap = StationStatus.BuildStatusSnapshot(missingPath, now);
        Assert.False(snap.ConfigOk);
        Assert.StartsWith("FileNotFoundException:", snap.Error);
        Assert.Equal(now, snap.GeneratedAt);
        Assert.True(snap.DryRun);
        Assert.Equal("", snap.StationId);
        Assert.Equal("", snap.DataDir);
        Assert.False(snap.Alive);
        Assert.Null(snap.AliveAge);
        Assert.Equal("", snap.Fault);
        Assert.Null(snap.FaultAge);
        Assert.Equal("", snap.LastLogLine);
        Assert.Null(snap.LastLogAt);
        Assert.Null(snap.LastLogAge);
        Assert.False(snap.LedgerOk);
        Assert.Equal("", snap.LedgerError);
        Assert.Empty(snap.Recent);
        Assert.Empty(snap.Active);
        Assert.Equal(0, snap.TodayDone);
        Assert.Equal(0, snap.TodayFailed);
        Assert.Equal(0, snap.OutboxPending);
        Assert.Null(snap.System);
        var json = snap.ToJsonObject();
        Assert.False(json.ContainsKey("system"));
        Assert.False(json["config_ok"]!.GetValue<bool>());
        Assert.True(json.ContainsKey("error"));
        Assert.Equal(25, json.Count);
        Assert.Equal("", json["last_log_line"]!.GetValue<string>());

        // 配置损坏 → 错误文本包含类型名
        var badDir = NewDir("snap-bad");
        var badPath = Path.Combine(badDir, "station_config.json");
        File.WriteAllText(badPath, "{not valid json", new UTF8Encoding(false));
        var bad = StationStatus.BuildStatusSnapshot(badPath, now);
        Assert.False(bad.ConfigOk);
        Assert.Contains("ArgumentException", bad.Error);
        Assert.Null(bad.System);
        Assert.False(bad.ToJsonObject().ContainsKey("system"));

        // 旧库缺表 → LedgerOk=false 且不崩
        var oldDir = NewDir("snap-old");
        var oldCfgPath = Path.Combine(oldDir, "station_config.json");
        SaveConfig(oldCfgPath);
        var oldCfg = StationConfig.Load(oldCfgPath);
        oldCfg.EnsureDirs();
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
               {
                   DataSource = oldCfg.LedgerPath,
                   Pooling = false,
               }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE other (x INTEGER);";
            cmd.ExecuteNonQuery();
        }
        var oldSnap = StationStatus.BuildStatusSnapshot(oldCfgPath, now);
        Assert.True(oldSnap.ConfigOk);
        Assert.False(oldSnap.LedgerOk);
        Assert.NotEqual("", oldSnap.LedgerError);
        Assert.Empty(oldSnap.Recent);
        Assert.Empty(oldSnap.Active);
        Assert.Equal(0, oldSnap.TodayDone);
        Assert.NotNull(oldSnap.System);
        Assert.False(oldSnap.Alive);
        Assert.Equal("", oldSnap.Fault);

        // 没有账本文件 → LedgerOk=false、LedgerError=""
        var noLedgerDir = NewDir("snap-noledger");
        var noLedgerPath = Path.Combine(noLedgerDir, "station_config.json");
        SaveConfig(noLedgerPath);
        var noLedger = StationStatus.BuildStatusSnapshot(noLedgerPath, now);
        Assert.True(noLedger.ConfigOk);
        Assert.False(noLedger.LedgerOk);
        Assert.Equal("", noLedger.LedgerError);
        Assert.NotNull(noLedger.System);
    }

    [Fact]
    public void BuildStatusSnapshot_StaleAliveAndPartialFirstLogLine()
    {
        var dir = NewDir("snap-stale");
        var cfgPath = Path.Combine(dir, "station_config.json");
        SaveConfig(cfgPath, c => c.DryRun = true);
        var cfg = StationConfig.Load(cfgPath);
        cfg.EnsureDirs();
        var localNow = new DateTime(2026, 12, 30, 15, 0, 0, DateTimeKind.Local);
        var now = (double)new DateTimeOffset(localNow).ToUnixTimeSeconds();

        // alive 太旧（100s > 75s）→ alive=false 但 age 保留
        var alivePath = Path.Combine(cfg.DataDirPath, "station.alive");
        File.WriteAllText(alivePath, "old", new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(alivePath, DateTimeOffset.FromUnixTimeSeconds((long)now - 100).UtcDateTime);

        // 日志 > 24000 字节，24KB 窗口的中点切在无时间戳的半行上 → 丢弃首行
        var logPath = Path.Combine(cfg.LogsDir, "station.log");
        var stampLine = localNow.AddSeconds(-5).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " tail line";
        File.WriteAllText(logPath, new string('a', 30000) + "\n" + stampLine + "\n", new UTF8Encoding(false));

        var snap = StationStatus.BuildStatusSnapshot(cfgPath, now);
        Assert.True(snap.ConfigOk);
        Assert.False(snap.Alive);
        Assert.Equal(100.0, snap.AliveAge!.Value, 3);
        Assert.Equal("", snap.Fault);
        Assert.Null(snap.FaultAge);
        Assert.Equal(stampLine, snap.LastLogLine);
        Assert.Equal(now - 5, snap.LastLogAt!.Value, 3);
        Assert.Equal(5.0, snap.LastLogAge!.Value, 3);
        Assert.False(snap.LedgerOk);
        Assert.Equal("", snap.LedgerError); // 没有账本文件时跳过读取，不算错误
    }

    // ------------------------------------------------------------------ 9. DescribeStatus

    private static StationStatusSnapshot Snap(
        bool configOk = true,
        string error = "",
        bool alive = true,
        bool dryRun = false,
        string printerName = "P1020",
        double? aliveAge = null,
        string fault = "",
        params StationBatchSnapshot[] active) => new()
    {
        ConfigOk = configOk,
        Error = error,
        Alive = alive,
        DryRun = dryRun,
        PrinterName = printerName,
        AliveAge = aliveAge,
        Fault = fault,
        Recent = active,
        Active = active,
    };

    private static StationBatchSnapshot Batch(string stage) => new()
    {
        BatchId = "abcd1234-0000-0000-0000-000000000000",
        BatchShort = "abcd1234",
        Stage = stage,
        StageLabel = stage,
        ExpectedSheets = 2,
        CountedSheets = 1,
        PageCount = 4,
        UpdatedAt = 100,
        Time = "12-30 15:00:00",
    };

    private static StationCloudState Cloud(
        bool success = true,
        bool online = true,
        bool paused = false,
        bool takeOrders = true,
        string pauseReason = "") => new()
    {
        Success = success,
        Online = online,
        Paused = paused,
        TakeOrders = takeOrders,
        PauseReason = pauseReason,
        Status = online ? "online" : "offline",
    };

    [Fact]
    public void DescribeStatus_ConfigAliveFaultBranches()
    {
        var d1 = StationStatus.DescribeStatus(Snap(configOk: false));
        Assert.Equal(new StatusDescription("error", "无法读取站点配置", "station_config.json 不存在或格式错误"), d1);

        var d1b = StationStatus.DescribeStatus(Snap(configOk: false, error: "boom"));
        Assert.Equal("error", d1b.Level);
        Assert.Equal("无法读取站点配置", d1b.Title);
        Assert.Equal("boom", d1b.Detail);

        var d2 = StationStatus.DescribeStatus(Snap(alive: false));
        Assert.Equal("error", d2.Level);
        Assert.Equal("站点任务未在运行", d2.Title);
        Assert.Equal("还没有 station.alive 心跳文件。", d2.Detail);

        var d3 = StationStatus.DescribeStatus(Snap(alive: false, aliveAge: 30, fault: "卡纸"));
        Assert.Equal("error", d3.Level);
        Assert.Equal("站点任务未在运行", d3.Title);
        Assert.Equal(
            "最近一次心跳：30 秒前。站点任务可能未运行，或正在网络退避重试。 当前还留有 FAULT：卡纸",
            d3.Detail);

        var d4 = StationStatus.DescribeStatus(Snap(fault: "JAM"));
        Assert.Equal("error", d4.Level);
        Assert.Equal("站点已停止领单 · 需要人工处理", d4.Title);
        Assert.Equal("FAULT：JAM。处理打印机/出纸槽后，管理员清除 FAULT 并重启任务。", d4.Detail);

        // AgeText 阈值
        Assert.Contains("最近一次心跳：119 秒前。", StationStatus.DescribeStatus(Snap(alive: false, aliveAge: 119.9)).Detail);
        Assert.Contains("最近一次心跳：0 秒前。", StationStatus.DescribeStatus(Snap(alive: false, aliveAge: -5)).Detail);
        Assert.Contains("最近一次心跳：2 分钟前。", StationStatus.DescribeStatus(Snap(alive: false, aliveAge: 120)).Detail);
        Assert.Contains("最近一次心跳：119 分钟前。", StationStatus.DescribeStatus(Snap(alive: false, aliveAge: 7199)).Detail);
        Assert.Contains("最近一次心跳：2 小时前。", StationStatus.DescribeStatus(Snap(alive: false, aliveAge: 7200)).Detail);
    }

    [Fact]
    public void DescribeStatus_ActiveBatchBranches()
    {
        var flip = StationStatus.DescribeStatus(Snap(dryRun: true, active: Batch("awaiting_flip")));
        Assert.Equal("warn", flip.Level);
        Assert.Equal("待人工翻纸 · 等待第 2 趟确认", flip.Title);
        Assert.Equal("批次 abcd1234 · 共 4 页 · 预计 2 张（已计 1 张） · 当前为演练模式，不出纸", flip.Detail);

        var pass2 = StationStatus.DescribeStatus(Snap(dryRun: false, active: Batch("printing_pass2")));
        Assert.Equal("info", pass2.Level);
        Assert.Equal("正在打印第 2 趟", pass2.Title);
        Assert.Equal("批次 abcd1234 · 共 4 页 · 预计 2 张（已计 1 张）", pass2.Detail);

        var pass1 = StationStatus.DescribeStatus(Snap(dryRun: false, active: Batch("printing_pass1")));
        Assert.Equal("info", pass1.Level);
        Assert.Equal("正在打印", pass1.Title);

        var prep = StationStatus.DescribeStatus(Snap(dryRun: false, active: Batch("planned")));
        Assert.Equal("info", prep.Level);
        Assert.Equal("正在准备打印任务", prep.Title);
        Assert.Equal("批次 abcd1234 · 共 4 页 · 预计 2 张（已计 1 张）", prep.Detail);

        // 多个 active 时取第一条（已是 updated_at 降序）
        var multi = StationStatus.DescribeStatus(Snap(dryRun: false, active: new[] { Batch("printing_pass1"), Batch("awaiting_flip") }));
        Assert.Equal("正在打印", multi.Title);
        Assert.Equal("info", multi.Level);
    }

    [Fact]
    public void DescribeStatus_IdleCloudPrinterBranches()
    {
        // 演练模式待机：云端尚未允许接单 → 追加提示；否则只有基础文案
        var dryA = StationStatus.DescribeStatus(Snap(dryRun: true), Cloud(takeOrders: false));
        Assert.Equal(new StatusDescription("warn", "演练模式 · 运行正常", "演练模式（dry_run=true）不会真实出纸。 云端尚未允许本站接单。"), dryA);

        var dryB = StationStatus.DescribeStatus(Snap(dryRun: true), Cloud(takeOrders: true));
        Assert.Equal("演练模式（dry_run=true）不会真实出纸。", dryB.Detail);

        // 云端 paused
        var paused = StationStatus.DescribeStatus(Snap(dryRun: false), Cloud(paused: true, takeOrders: false, pauseReason: "换纸"));
        Assert.Equal("warn", paused.Level);
        Assert.Equal("站点已暂停接单", paused.Title);
        Assert.Equal("换纸", paused.Detail);

        var pausedDefault = StationStatus.DescribeStatus(Snap(dryRun: false), Cloud(paused: true, takeOrders: false, pauseReason: ""));
        Assert.Equal("云端状态为 paused", pausedDefault.Detail);

        var longReason = new string('因', 300);
        var pausedTrunc = StationStatus.DescribeStatus(Snap(dryRun: false), Cloud(paused: true, takeOrders: false, pauseReason: longReason));
        Assert.Equal(240, pausedTrunc.Detail.Length);

        // 云端 online=false
        var offline = StationStatus.DescribeStatus(Snap(dryRun: false), Cloud(online: false));
        Assert.Equal("warn", offline.Level);
        Assert.Equal("云端看不到站点在线", offline.Title);
        Assert.Equal("最近云端心跳已超时；等待下一轮 print/pull 心跳。", offline.Detail);

        // 云端 take_orders=false
        var noTake = StationStatus.DescribeStatus(Snap(dryRun: false), Cloud(takeOrders: false));
        Assert.Equal("warn", noTake.Level);
        Assert.Equal("在线 · 尚未启用接单", noTake.Title);
        Assert.Equal("云端尚未允许本站接单（take_orders=false），不会收到订单。", noTake.Detail);

        // 真机 printer exists=false
        var noPrinter = StationStatus.DescribeStatus(
            Snap(dryRun: false),
            Cloud(),
            new StationPrinterQueueStatus(false, "找不到打印队列（x）"));
        Assert.Equal("error", noPrinter.Level);
        Assert.Equal("找不到打印队列", noPrinter.Title);
        Assert.Equal("找不到打印队列（x）", noPrinter.Detail);

        var noPrinterEmptyMsg = StationStatus.DescribeStatus(
            Snap(dryRun: false, printerName: "P1020"),
            Cloud(),
            new StationPrinterQueueStatus(false, ""));
        Assert.Equal("P1020", noPrinterEmptyMsg.Detail);

        // 演练模式下 printer=false 不阻断
        var dryPrinter = StationStatus.DescribeStatus(
            Snap(dryRun: true),
            Cloud(),
            new StationPrinterQueueStatus(false, "找不到打印队列（x）"));
        Assert.Equal("warn", dryPrinter.Level);
        Assert.Equal("演练模式 · 运行正常", dryPrinter.Title);
        Assert.Equal("演练模式（dry_run=true）不会真实出纸。", dryPrinter.Detail);

        // 正常待机：cloud 成功 / 读不到
        var ok = StationStatus.DescribeStatus(Snap(dryRun: false), Cloud());
        Assert.Equal(new StatusDescription("ok", "正常待机", "等待云端订单…"), ok);

        var noCloud = StationStatus.DescribeStatus(Snap(dryRun: false));
        Assert.Equal(new StatusDescription("ok", "正常待机", "云端状态暂时读取不到，站点仍在本地运行。"), noCloud);

        var cloudFail = StationStatus.DescribeStatus(Snap(dryRun: false), StationCloudState.Failure("HTTP 500"));
        Assert.Equal("云端状态暂时读取不到，站点仍在本地运行。", cloudFail.Detail);

        var printerOk = StationStatus.DescribeStatus(Snap(dryRun: false), Cloud(), new StationPrinterQueueStatus(true, "打印队列正常"));
        Assert.Equal("ok", printerOk.Level);
        Assert.Equal("正常待机", printerOk.Title);
    }

    // ------------------------------------------------------------------ 10. system / printers

    [Fact]
    public void ListWindowsPrinters_AndCheckPrinterQueue_DoNotThrow()
    {
        var control = new StationControl(NewConfig(), new FakeTransport());
        // 方法组（返回派生类型 StationPrinterQueueStatus）可直接赋给 Func<string, PrinterQueueStatus>
        var withMethodGroup = new StationControl(NewConfig(), new FakeTransport(), null, StationStatus.CheckPrinterQueue);
        Assert.NotNull(withMethodGroup);
        var printers = control.ListWindowsPrinters();
        Assert.NotNull(printers);
        Assert.Equal(printers.Distinct(StringComparer.Ordinal).Count(), printers.Count);
        Assert.Equal(printers.OrderBy(p => p, StringComparer.Ordinal).ToArray(), printers.ToArray());
        Assert.All(printers, p => Assert.False(string.IsNullOrWhiteSpace(p)));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Empty(printers);
        }

        var empty = StationStatus.CheckPrinterQueue("");
        Assert.Null(empty.Exists);
        Assert.Equal("未设置打印机", empty.Message);
        var whitespace = StationStatus.CheckPrinterQueue("   ");
        Assert.Null(whitespace.Exists);
        Assert.Equal("未设置打印机", whitespace.Message);

        if (OperatingSystem.IsWindows())
        {
            var missing = StationStatus.CheckPrinterQueue("__HN_NO_SUCH_PRINTER_" + Guid.NewGuid().ToString("N"));
            Assert.False(missing.Exists);
            Assert.StartsWith("找不到打印队列（", missing.Message);
        }
    }

    [Fact]
    public void SampleSystemResources_TwoCallsReturnValidStructure()
    {
        var first = StationStatus.SampleSystemResources();
        Thread.Sleep(80);
        var second = StationStatus.SampleSystemResources();
        foreach (var snap in new[] { first, second })
        {
            Assert.NotNull(snap);
            var json = snap.ToJsonObject();
            Assert.Equal(
                new[] { "cpu_pct", "mem_pct", "ok", "total_mb", "used_mb" },
                json.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
            if (OperatingSystem.IsWindows())
            {
                Assert.True(snap.Ok);
                Assert.True(snap.TotalMb > 0);
                Assert.NotNull(snap.MemPct);
                Assert.InRange(snap.MemPct!.Value, 0, 100);
                Assert.InRange(snap.UsedMb, 0, snap.TotalMb);
                if (snap.CpuPct.HasValue)
                {
                    Assert.InRange(snap.CpuPct.Value, 0.0, 100.0);
                }
                Assert.True(json["ok"]!.GetValue<bool>());
                Assert.True(json["total_mb"]!.GetValue<long>() > 0);
                if (snap.CpuPct.HasValue)
                {
                    Assert.Equal(snap.CpuPct.Value, json["cpu_pct"]!.GetValue<double>(), 6);
                }
                else
                {
                    Assert.Null(json["cpu_pct"]);
                }
            }
            else
            {
                Assert.False(snap.Ok);
                Assert.Null(snap.CpuPct);
                Assert.Null(snap.MemPct);
                Assert.Equal(0, snap.UsedMb);
                Assert.Equal(0, snap.TotalMb);
            }
        }
    }

    // ------------------------------------------------------------------ 11. JSON keys

    [Fact]
    public void ToJsonObject_CompleteKeysForSnapshotAndCloudState()
    {
        // 快照：默认初始结构（无 system）
        var emptySnap = new StationStatusSnapshot();
        var sjson = emptySnap.ToJsonObject();
        var snapshotKeys = new[]
        {
            "config_ok", "error", "generated_at", "station_id", "dry_run", "printer_name", "paper",
            "station_name", "data_dir", "fault", "fault_age", "alive", "alive_age", "last_log_line",
            "last_log_at", "last_log_age", "ledger_ok", "ledger_error", "recent", "active",
            "today_done", "today_failed", "outbox_pending", "outbox_last_error", "outbox_last_event",
        };
        Assert.Equal(
            snapshotKeys.OrderBy(k => k, StringComparer.Ordinal).ToArray(),
            sjson.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.False(sjson.ContainsKey("system"));
        Assert.True(sjson["dry_run"]!.GetValue<bool>());
        Assert.Null(sjson["fault_age"]);
        Assert.Null(sjson["alive_age"]);
        Assert.Null(sjson["last_log_at"]);
        Assert.Null(sjson["last_log_age"]);
        Assert.Empty(sjson["recent"]!.AsArray());

        // 快照带 system / active / recent
        var doneBatch = Batch("done");
        doneBatch.StageLabel = "已完成";
        var fullSnap = new StationStatusSnapshot
        {
            ConfigOk = true,
            GeneratedAt = 123.5,
            StationId = "s1",
            DryRun = false,
            System = new SystemResourceSnapshot
            {
                Ok = true,
                CpuPct = 12.3,
                MemPct = 45,
                UsedMb = 1000,
                TotalMb = 4096,
            },
            Recent = new[] { doneBatch },
            Active = Array.Empty<StationBatchSnapshot>(),
        };
        var fjson = fullSnap.ToJsonObject();
        Assert.True(fjson.ContainsKey("system"));
        Assert.Equal(26, fjson.Count);
        var sysJson = fjson["system"]!.AsObject();
        Assert.True(sysJson["ok"]!.GetValue<bool>());
        Assert.Equal(12.3, sysJson["cpu_pct"]!.GetValue<double>(), 6);
        Assert.Equal(45, sysJson["mem_pct"]!.GetValue<int>());
        Assert.Equal(1000, sysJson["used_mb"]!.GetValue<long>());
        Assert.Equal(4096, sysJson["total_mb"]!.GetValue<long>());
        var batchJson = fjson["recent"]!.AsArray()[0]!.AsObject();
        Assert.Equal("abcd1234", batchJson["batch_short"]!.GetValue<string>());
        Assert.Equal("已完成", batchJson["stage_label"]!.GetValue<string>());
        Assert.Equal("done", batchJson["stage"]!.GetValue<string>());
        Assert.Equal("12-30 15:00:00", batchJson["time"]!.GetValue<string>());

        // 空 system 采样 JSON 键与默认值
        var sysEmpty = new SystemResourceSnapshot().ToJsonObject();
        Assert.Equal(
            new[] { "cpu_pct", "mem_pct", "ok", "total_mb", "used_mb" },
            sysEmpty.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.False(sysEmpty["ok"]!.GetValue<bool>());
        Assert.Null(sysEmpty["cpu_pct"]);
        Assert.Null(sysEmpty["mem_pct"]);
        Assert.Equal(0, sysEmpty["used_mb"]!.GetValue<long>());
        Assert.Equal(0, sysEmpty["total_mb"]!.GetValue<long>());

        // 云端状态成功：20 键；claiming=null 仍保留键
        var cloud = new StationCloudState
        {
            Success = true,
            Status = "online",
            Online = true,
            Paused = false,
            PauseReason = "",
            TakeOrders = true,
            Claiming = null,
            QueueDepth = 2,
            MaxQueue = 10,
            LastSeen = "now",
            Current = new JsonObject { ["batch_id"] = "b1" },
            Stage = "printing_pass2",
            Capabilities = new JsonObject { ["duplex"] = "manual" },
            AutoStart = false,
            StationName = "站",
            OwnerName = "主",
            Location = "地",
            AwaitingFlip = new JsonObject { ["batch_id"] = "b2" },
            PendingCommands = new[] { new JsonObject { ["cmd_id"] = "c1" } },
            QueuePreview = new[] { new JsonObject { ["task_id"] = 1 } },
        };
        var cjson = cloud.ToJsonObject();
        var cloudKeys = new[]
        {
            "success", "status", "online", "paused", "pause_reason", "take_orders", "claiming",
            "queue_depth", "max_queue", "last_seen", "current", "stage", "capabilities", "auto_start",
            "station_name", "owner_name", "location", "awaiting_flip", "pending_commands", "queue_preview",
        };
        Assert.Equal(
            cloudKeys.OrderBy(k => k, StringComparer.Ordinal).ToArray(),
            cjson.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.Equal(20, cjson.Count);
        Assert.True(cjson["success"]!.GetValue<bool>());
        Assert.True(cjson.ContainsKey("claiming"));
        Assert.Null(cjson["claiming"]);
        Assert.Equal("b1", cjson["current"]!["batch_id"]!.GetValue<string>());
        Assert.Equal("manual", cjson["capabilities"]!["duplex"]!.GetValue<string>());
        Assert.Equal("b2", cjson["awaiting_flip"]!["batch_id"]!.GetValue<string>());
        Assert.Equal("c1", cjson["pending_commands"]!.AsArray()[0]!["cmd_id"]!.GetValue<string>());
        Assert.Equal(1, cjson["queue_preview"]!.AsArray()[0]!["task_id"]!.GetValue<int>());

        // 云端状态失败：只有 success/error
        var failure = StationCloudState.Failure("HTTP 500").ToJsonObject();
        Assert.Equal(
            new[] { "error", "success" },
            failure.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.False(failure["success"]!.GetValue<bool>());
        Assert.Equal("HTTP 500", failure["error"]!.GetValue<string>());
    }
}
