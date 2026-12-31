using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Agent;

namespace Hn.Integration.Tests;

public class AgentOpsServiceTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-w6-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string MakeFile(string dir, string name, string content = "TEST")
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content, Encoding.UTF8);
        return path;
    }

    private static async Task<(HttpStatusCode Status, JsonObject Json)> CallAsync(HttpClient client, string token, string op, object? parameters = null, string? rawBody = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api");
        if (token.Length > 0) request.Headers.TryAddWithoutValidation("X-Agent-Token", token);
        request.Content = new StringContent(rawBody ?? new JsonObject { ["op"] = op, ["params"] = parameters is null ? new JsonObject() : JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(parameters)) }.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonNode.Parse(text)!.AsObject());
    }

    private static async Task<JsonObject> OkAsync(HttpClient client, string token, string op, object? parameters = null)
    {
        var (status, json) = await CallAsync(client, token, op, parameters);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(json["ok"]!.GetValue<bool>(), json.ToJsonString());
        return json["result"]!.AsObject();
    }

    [Fact]
    public async Task Default_server_exposes_all_documented_ops_and_auth_envelope_errors()
    {
        var dir = TempDir();
        var state = Path.Combine(dir, "state", "agent_api.json");
        var token = AgentApiServer.GenerateToken();
        await using var server = await AgentApiServer.StartAsync(new AgentApiOptions { Token = token, StateFile = state, AppVersion = "3.0.0-test" });
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            Assert.True((await OkAsync(client, token, "ping"))["pong"]!.GetValue<bool>());
            var status = await OkAsync(client, token, "status");
            Assert.Equal("h_n-printer", status["app"]!.GetValue<string>());
            Assert.Equal(1, status["tab_count"]!.GetValue<int>());
            var tabs = await OkAsync(client, token, "tabs.list");
            Assert.Equal("1", tabs["current_tab"]!.GetValue<string>());
            Assert.Single(tabs["tabs"]!.AsArray());
            Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(client, "", "ping")).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(client, "wrong-token", "status")).Status);
            var (bad, badJson) = await CallAsync(client, token, "nope.op");
            Assert.Equal(HttpStatusCode.NotFound, bad);
            Assert.Equal("unknown_op", badJson["error"]!["code"]!.GetValue<string>());
            var (badReq, badReqJson) = await CallAsync(client, token, "", rawBody: "{\"op\":\"status\",\"params\":[]}");
            Assert.Equal(HttpStatusCode.BadRequest, badReq);
            Assert.Equal("bad_request", badReqJson["error"]!["code"]!.GetValue<string>());
            var (missingTab, missingTabJson) = await CallAsync(client, token, "tabs.get", new { tab = "999" });
            Assert.Equal(HttpStatusCode.NotFound, missingTab);
            Assert.Equal("not_found", missingTabJson["error"]!["code"]!.GetValue<string>());
            var stateJson = JsonNode.Parse(File.ReadAllText(state))!.AsObject();
            Assert.Equal(token, stateJson["token"]!.GetValue<string>());
            Assert.Equal(server.Host.Port, stateJson["port"]!.GetValue<int>());
            var (cloudOff, cloudOffJson) = await CallAsync(client, token, "cloud.orders");
            Assert.Equal(HttpStatusCode.BadRequest, cloudOff);
            Assert.Equal("cloud_off", cloudOffJson["error"]!["code"]!.GetValue<string>());
        }
        finally
        {
            await server.DisposeAsync();
            Assert.False(File.Exists(state));
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Tabs_files_bundles_reorder_lifecycle_and_error_codes()
    {
        var dir = TempDir();
        var state = Path.Combine(dir, "agent_api.json");
        var token = AgentApiServer.GenerateToken();
        var a = MakeFile(dir, "TEST-a.pdf");
        var b = MakeFile(dir, "TEST-b.png");
        var c = MakeFile(dir, "TEST-c.docx");
        await using var server = await AgentApiServer.StartAsync(new AgentApiOptions { Token = token, StateFile = state, AppVersion = "3.0.0-test" });
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var added = await OkAsync(client, token, "files.add", new { paths = new[] { a, b, c } });
            Assert.Equal("1", added["tab"]!.GetValue<string>());
            Assert.Equal(3, added["added"]!.GetValue<int>());
            Assert.True(added["brief"]!["pages_unknown"]!.GetValue<bool>());
            var rejectedHtml = Path.Combine(dir, "TEST-x.html");
            File.WriteAllText(rejectedHtml, "<html>");
            var (badExt, badExtJson) = await CallAsync(client, token, "files.add", new { paths = new[] { rejectedHtml } });
            Assert.Equal(HttpStatusCode.BadRequest, badExt);
            Assert.Equal("invalid", badExtJson["error"]!["code"]!.GetValue<string>());
            var (dup, dupJson) = await CallAsync(client, token, "files.add", new { paths = new[] { a } });
            Assert.Equal(HttpStatusCode.BadRequest, dup);
            Assert.Equal("rejected", dupJson["error"]!["code"]!.GetValue<string>());

            var updated = await OkAsync(client, token, "files.update", new { tab = "1", index = 0, copies = 2, duplex = "on", page_range = "1-3,5" });
            Assert.Equal(2, updated["copies"]!.GetValue<int>());
            Assert.Equal("on", updated["duplex"]!.GetValue<string>());
            Assert.Equal(0, updated["pages_selected"]!.GetValue<int>()); // 页数未知时 range 不猜
            var imgUpdated = await OkAsync(client, token, "files.update", new { tab = "1", index = 1, duplex = "on" });
            Assert.Equal("off", imgUpdated["duplex"]!.GetValue<string>()); // 图片单面硬闸门
            var (badCopies, badCopiesJson) = await CallAsync(client, token, "files.update", new { tab = "1", index = 0, copies = 0 });
            Assert.Equal(HttpStatusCode.BadRequest, badCopies);
            Assert.Equal("invalid", badCopiesJson["error"]!["code"]!.GetValue<string>());
            var (outOfRange, outJson) = await CallAsync(client, token, "files.update", new { tab = "1", index = 99, copies = 2 });
            Assert.Equal(HttpStatusCode.NotFound, outOfRange);
            Assert.Equal("not_found", outJson["error"]!["code"]!.GetValue<string>());
            var (emptyUpdate, emptyJson) = await CallAsync(client, token, "files.update", new { tab = "1", index = 0 });
            Assert.Equal(HttpStatusCode.BadRequest, emptyUpdate);
            Assert.Equal("invalid", emptyJson["error"]!["code"]!.GetValue<string>());

            var reordered = await OkAsync(client, token, "files.reorder", new { tab = "1", index = 2, target = 0 });
            Assert.True(reordered["changed"]!.GetValue<bool>());
            Assert.Equal("TEST-c.docx", reordered["files"]![0]!["name"]!.GetValue<string>());
            var delta = await OkAsync(client, token, "files.reorder", new { tab = "1", index = 0, delta = 1 });
            Assert.Equal("TEST-c.docx", delta["files"]![1]!["name"]!.GetValue<string>());
            var (badDelta, badDeltaJson) = await CallAsync(client, token, "files.reorder", new { tab = "1", index = 0, delta = 2 });
            Assert.Equal(HttpStatusCode.BadRequest, badDelta);
            Assert.Equal("invalid", badDeltaJson["error"]!["code"]!.GetValue<string>());

            var bundle = await OkAsync(client, token, "files.bundle", new { tab = "1", indices = new[] { 0, 2 }, label = "TEST-集" });
            var bid = bundle["bundle_id"]!.GetValue<string>();
            var list = await OkAsync(client, token, "bundles.list", new { tab = "1" });
            Assert.Equal(1, list["count"]!.GetValue<int>());
            Assert.Equal("TEST-集", list["bundles"]![0]!["label"]!.GetValue<string>());
            Assert.Equal(2, list["bundles"]![0]!["members"]!.AsArray().Count);
            var moved = await OkAsync(client, token, "files.reorder", new { tab = "1", index = 0, delta = 1 });
            Assert.Equal(2, moved["moved"]!.GetValue<int>()); // 集合整块移动，不拆开
            var unbundled = await OkAsync(client, token, "files.unbundle", new { tab = "1", bundle_id = bid });
            Assert.Equal(2, unbundled["freed"]!.GetValue<int>());
            Assert.Equal(0, (await OkAsync(client, token, "bundles.list", new { tab = "1" }))["count"]!.GetValue<int>());

            var removed = await OkAsync(client, token, "files.remove", new { tab = "1", index = 0 });
            Assert.Equal(2, removed["files"]!.GetValue<int>());
            var created = await OkAsync(client, token, "tabs.create", new { @switch = false });
            Assert.Equal("2", created["tab"]!.GetValue<string>());
            Assert.Equal("1", created["current_tab"]!.GetValue<string>());
            var tabUpdated = await OkAsync(client, token, "tabs.update", new { tab = "2", owner_name = "TEST-Member", delivery_enabled = true, urgency = "加急", remark = "TEST-备注" });
            Assert.Equal("TEST-Member", tabUpdated["owner_name"]!.GetValue<string>());
            Assert.Equal("加急", tabUpdated["urgency"]!.GetValue<string>());
            var detail = await OkAsync(client, token, "tabs.get", new { tab = "2" });
            Assert.Empty(detail["jobs"]!.AsArray());
            var (priceEmpty, priceEmptyJson) = await CallAsync(client, token, "tabs.price_detail", new { tab = "2" });
            Assert.Equal(HttpStatusCode.BadRequest, priceEmpty);
            Assert.Equal("empty", priceEmptyJson["error"]!["code"]!.GetValue<string>());
            // fb8775e：页数未确认（docx 未解析/损坏）时不得发价/取号。
            var (pendingPrice, pendingPriceJson) = await CallAsync(client, token, "tabs.price_detail", new { tab = "1" });
            Assert.Equal(HttpStatusCode.Conflict, pendingPrice);
            Assert.Equal("pages_pending", pendingPriceJson["error"]!["code"]!.GetValue<string>());
            await OkAsync(client, token, "tabs.clear", new { tab = "1" });
            var validPdf = Path.Combine(dir, "TEST-priced.pdf");
            File.WriteAllText(validPdf, "%PDF-1.4\n/Type /Page\n/Type /Page\n/Type /Page\n%%EOF");
            await OkAsync(client, token, "files.add", new { paths = new[] { validPdf } });
            var price = await OkAsync(client, token, "tabs.price_detail", new { tab = "1" });
            Assert.Contains("计费明细", price["text"]!.GetValue<string>());
            var cleared = await OkAsync(client, token, "tabs.clear", new { tab = "2" });
            Assert.Equal(0, cleared["removed"]!.GetValue<int>());
            var deleted = await OkAsync(client, token, "tabs.delete", new { tab = "2" });
            Assert.True(deleted["removed"]!.GetValue<bool>());
            Assert.Equal("1", deleted["current_tab"]!.GetValue<string>());
        }
        finally
        {
            await server.DisposeAsync();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Tabs_print_requires_confirm_and_is_record_only_gate_never_real_printer()
    {
        var dir = TempDir();
        var state = Path.Combine(dir, "agent_api.json");
        var token = AgentApiServer.GenerateToken();
        var a = MakeFile(dir, "TEST-print.pdf");
        await using var server = await AgentApiServer.StartAsync(new AgentApiOptions { Token = token, StateFile = state });
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            await OkAsync(client, token, "files.add", new { paths = new[] { a } });
            var (noConfirm, noConfirmJson) = await CallAsync(client, token, "tabs.print", new { tab = "1" });
            Assert.Equal(HttpStatusCode.Conflict, noConfirm);
            Assert.Equal("confirm_required", noConfirmJson["error"]!["code"]!.GetValue<string>());
            var printed = await OkAsync(client, token, "tabs.print", new { tab = "1", confirm = true });
            Assert.True(printed["started"]!.GetValue<bool>());
            Assert.Equal("record-only", printed["backend"]!.GetValue<string>());
            var (again, againJson) = await CallAsync(client, token, "tabs.print", new { tab = "1", confirm = true });
            Assert.Equal(HttpStatusCode.Conflict, again);
            Assert.Equal("frozen", againJson["error"]!["code"]!.GetValue<string>());
            var (frozenUpdate, frozenJson) = await CallAsync(client, token, "files.update", new { tab = "1", index = 0, copies = 2 });
            Assert.Equal(HttpStatusCode.Conflict, frozenUpdate);
            Assert.Equal("frozen", frozenJson["error"]!["code"]!.GetValue<string>());
            var (deleteFrozen, deleteJson) = await CallAsync(client, token, "tabs.delete", new { tab = "1" });
            Assert.Equal(HttpStatusCode.Conflict, deleteFrozen);
            Assert.Equal("frozen", deleteJson["error"]!["code"]!.GetValue<string>());
            var (forced, forcedJson) = await CallAsync(client, token, "tabs.delete", new { tab = "1", force = true });
            Assert.Equal(HttpStatusCode.OK, forced);
            Assert.True(forcedJson["result"]!["removed"]!.GetValue<bool>());
        }
        finally
        {
            await server.DisposeAsync();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Cloud_orders_and_owner_use_injected_host_callbacks_and_stable_errors()
    {
        var dir = TempDir();
        var state = Path.Combine(dir, "agent_api.json");
        var token = AgentApiServer.GenerateToken();
        JsonObject? seenQuery = null; JsonObject? seenOwner = null;
        var options = new AgentOpsOptions
        {
            CloudOrdersAsync = q => { seenQuery = (JsonObject)q.DeepClone(); return Task.FromResult<JsonObject?>(new JsonObject { ["orders"] = new JsonArray(new JsonObject { ["order_number"] = "HN20261221-0001" }), ["total"] = 1, ["limit"] = 5, ["offset"] = 0, ["since"] = "", ["until"] = "", ["summary"] = new JsonObject() }); },
            CloudOrderOwnerAsync = async p =>
            {
                seenOwner = (JsonObject)p.DeepClone();
                if (p["order"]!.GetValue<string>() == "HN-DENIED") throw new AgentOpException("approval_denied", "操作员取消", 403);
                await Task.Yield();
                return new JsonObject { ["order_id"] = 7, ["order_number"] = p["order"]!.GetValue<string>(), ["openid"] = p["openid"]!.GetValue<string>() };
            },
        };
        await using var server = await AgentApiServer.StartAsync(new AgentApiOptions { Token = token, StateFile = state }, new AgentOpsService(options).Handlers());
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var orders = await OkAsync(client, token, "cloud.orders", new { order = "HN20261221", status = "print_success", limit = 5 });
            Assert.Equal(1, orders["total"]!.GetValue<int>());
            Assert.Equal("HN20261221", seenQuery!["order"]!.GetValue<string>());
            Assert.Equal(5, seenQuery["limit"]!.GetValue<int>());
            var (badLimit, badLimitJson) = await CallAsync(client, token, "cloud.orders", new { limit = -1 });
            Assert.Equal(HttpStatusCode.BadRequest, badLimit);
            Assert.Equal("invalid", badLimitJson["error"]!["code"]!.GetValue<string>());
            var owner = await OkAsync(client, token, "cloud.order_owner", new { order = "HN20261221-0001", openid = "TEST-OPENID", by = "TEST-Op" });
            Assert.Equal("TEST-OPENID", owner["openid"]!.GetValue<string>());
            Assert.Equal("TEST-Op", seenOwner!["by"]!.GetValue<string>());
            var (ambiguous, ambJson) = await CallAsync(client, token, "cloud.order_owner", new { order = "HN20261221-0001", openid = "TEST-OPENID", user = "TEST-Member" });
            Assert.Equal(HttpStatusCode.BadRequest, ambiguous);
            Assert.Equal("invalid", ambJson["error"]!["code"]!.GetValue<string>());
            var (denied, deniedJson) = await CallAsync(client, token, "cloud.order_owner", new { order = "HN-DENIED", openid = "TEST-OPENID" });
            Assert.Equal(HttpStatusCode.Forbidden, denied);
            Assert.Equal("approval_denied", deniedJson["error"]!["code"]!.GetValue<string>());
        }
        finally
        {
            await server.DisposeAsync();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Files_add_accepts_wps_rtf_et_and_per_job_markdown_engine_options()
    {
        var dir = TempDir();
        var state = Path.Combine(dir, "agent_api.json");
        var token = AgentApiServer.GenerateToken();
        var wps = MakeFile(dir, "TEST-legacy.wps");
        var rtf = MakeFile(dir, "TEST-legacy.rtf");
        var et = MakeFile(dir, "TEST-sheet.et");
        await using var server = await AgentApiServer.StartAsync(new AgentApiOptions { Token = token, StateFile = state });
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var add = await OkAsync(client, token, "files.add", new { paths = new[] { wps, rtf, et } });
            Assert.Equal(3, add["added"]!.GetValue<int>());
            var updated = await OkAsync(client, token, "files.update", new { tab = "1", index = 0, md_engine = "Browser" });
            Assert.Equal("browser", updated["md_engine"]!.GetValue<string>());
            var etUpdated = await OkAsync(client, token, "files.update", new { tab = "1", index = 2, xlsx_options = new { print_range = "selection", selection = "TEST!A1:B2" } });
            Assert.Equal("selection", etUpdated["xlsx_options"]!["print_range"]!.GetValue<string>());
            var rtfUpdated = await OkAsync(client, token, "files.update", new { tab = "1", index = 1, md_engine = "pandoc" });
            Assert.Equal("pandoc", rtfUpdated["md_engine"]!.GetValue<string>());
            var (bad, badJson) = await CallAsync(client, token, "files.update", new { tab = "1", index = 0, md_engine = "evil-engine" });
            Assert.Equal(HttpStatusCode.BadRequest, bad);
            Assert.Equal("invalid", badJson["error"]!["code"]!.GetValue<string>());
            var detail = await OkAsync(client, token, "tabs.get", new { tab = "1" });
            Assert.Equal("browser", detail["jobs"]![0]!["md_engine"]!.GetValue<string>());
            Assert.Equal("pandoc", detail["jobs"]![1]!["md_engine"]!.GetValue<string>());
        }
        finally
        {
            await server.DisposeAsync();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Agent_ops_accept_validate_and_echo_color_collate_pages_per_sheet_with_pricing()
    {
        var dir = TempDir();
        var state = Path.Combine(dir, "agent_api.json");
        var token = AgentApiServer.GenerateToken();
        var pdf = Path.Combine(dir, "TEST-m2.pdf");
        File.WriteAllText(pdf, "%PDF-1.4\n" + string.Concat(Enumerable.Repeat("/Type /Page\n", 8)) + "%%EOF");
        var png = MakeFile(dir, "TEST-m2.png");
        await using var server = await AgentApiServer.StartAsync(new AgentApiOptions { Token = token, StateFile = state });
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var added = await OkAsync(client, token, "files.add", new
            {
                paths = new[] { pdf },
                options = new { color_mode = "color", collate = false, pages_per_sheet = 4, copies = 2, duplex = "on" },
            });
            var job = added["jobs"]![0]!;
            Assert.Equal("color", job["color_mode"]!.GetValue<string>());
            Assert.False(job["collate"]!.GetValue<bool>());
            Assert.Equal(4, job["pages_per_sheet"]!.GetValue<int>());
            Assert.Equal("on", job["duplex"]!.GetValue<string>());
            // 8 页彩色 N-up 4 双面 × 2 份：物理 2 版 = 1 张 × 0.60 × 2 = 1.20
            Assert.Equal(1.20, job["cost"]!.GetValue<double>(), 6);
            Assert.Equal(1.20, added["brief"]!["cost"]!.GetValue<double>(), 6);

            // N-up 后仅 1 版：单页硬闸门强制单面，彩色单面计价 1 张 × 0.40 × 2 = 0.80
            var nupSingle = await OkAsync(client, token, "files.update", new { tab = "1", index = 0, pages_per_sheet = 8 });
            Assert.Equal("off", nupSingle["duplex"]!.GetValue<string>());
            Assert.Equal(8, nupSingle["pages_per_sheet"]!.GetValue<int>());
            Assert.Equal(0.80, nupSingle["cost"]!.GetValue<double>(), 6);
            Assert.Equal("color", nupSingle["color_mode"]!.GetValue<string>());

            var updated = await OkAsync(client, token, "files.update", new { tab = "1", index = 0, color_mode = "bw", collate = true, pages_per_sheet = 2, duplex = "on" });
            Assert.Equal("bw", updated["color_mode"]!.GetValue<string>());
            Assert.True(updated["collate"]!.GetValue<bool>());
            Assert.Equal(2, updated["pages_per_sheet"]!.GetValue<int>());
            Assert.Equal("on", updated["duplex"]!.GetValue<string>());

            var detail = await OkAsync(client, token, "tabs.get", new { tab = "1" });
            var detailJob = detail["jobs"]![0]!;
            Assert.Equal("bw", detailJob["color_mode"]!.GetValue<string>());
            Assert.True(detailJob["collate"]!.GetValue<bool>());
            Assert.Equal(2, detailJob["pages_per_sheet"]!.GetValue<int>());

            var (badColor, badColorJson) = await CallAsync(client, token, "files.update", new { tab = "1", index = 0, color_mode = "sepia" });
            Assert.Equal(HttpStatusCode.BadRequest, badColor);
            Assert.Equal("invalid", badColorJson["error"]!["code"]!.GetValue<string>());
            var (badCollate, badCollateJson) = await CallAsync(client, token, "files.update", new { tab = "1", index = 0, collate = 1 });
            Assert.Equal(HttpStatusCode.BadRequest, badCollate);
            Assert.Equal("invalid", badCollateJson["error"]!["code"]!.GetValue<string>());
            var (badNupChoice, badNupJson) = await CallAsync(client, token, "files.update", new { tab = "1", index = 0, pages_per_sheet = 3 });
            Assert.Equal(HttpStatusCode.BadRequest, badNupChoice);
            Assert.Equal("invalid", badNupJson["error"]!["code"]!.GetValue<string>());

            var imageAdd = await OkAsync(client, token, "files.add", new { paths = new[] { png } });
            Assert.Equal("grayscale", imageAdd["jobs"]![0]!["color_mode"]!.GetValue<string>());
            Assert.True(imageAdd["jobs"]![0]!["collate"]!.GetValue<bool>());
            Assert.Equal(1, imageAdd["jobs"]![0]!["pages_per_sheet"]!.GetValue<int>());
            var (badImageNup, badImageNupJson) = await CallAsync(client, token, "files.update", new { tab = "1", index = 1, pages_per_sheet = 4 });
            Assert.Equal(HttpStatusCode.BadRequest, badImageNup);
            Assert.Equal("invalid", badImageNupJson["error"]!["code"]!.GetValue<string>());
        }
        finally
        {
            await server.DisposeAsync();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Agent_host_sync_roundtrips_color_collate_pages_per_sheet()
    {
        var dir = TempDir();
        try
        {
            var pdf = Path.Combine(dir, "TEST-host-m2.pdf");
            File.WriteAllText(pdf, "%PDF-1.4\n" + string.Concat(Enumerable.Repeat("/Type /Page\n", 8)) + "%%EOF");
            var captured = new List<AgentHostJob>();
            var service = new AgentOpsService(new AgentOpsOptions
            {
                ReadHostJobs = _ => new[]
                {
                    new AgentHostJob
                    {
                        Path = pdf, Name = "TEST-host-m2.pdf", Copies = 2, Duplex = "on", PageCount = 8, PagesKnown = true,
                        ColorMode = "color", Collate = false, PagesPerSheet = 4,
                    },
                },
                ApplyHostJobsAsync = (_, jobs, _) =>
                {
                    captured = jobs.ToList();
                    return Task.CompletedTask;
                },
            });
            var handlers = service.Handlers();
            var tabs = (await handlers["tabs.get"](new JsonObject { ["tab"] = "1" }, CancellationToken.None))!;
            var job = tabs["jobs"]![0]!;
            Assert.Equal("color", job["color_mode"]!.GetValue<string>());
            Assert.False(job["collate"]!.GetValue<bool>());
            Assert.Equal(4, job["pages_per_sheet"]!.GetValue<int>());
            Assert.Equal(1.20, job["cost"]!.GetValue<double>(), 6);
            Assert.Single(captured);
            Assert.Equal("color", captured[0].ColorMode);
            Assert.False(captured[0].Collate);
            Assert.Equal(4, captured[0].PagesPerSheet);

            var updated = (await handlers["files.update"](
                new JsonObject
                {
                    ["tab"] = "1", ["index"] = 0,
                    ["color_mode"] = "bw", ["collate"] = true, ["pages_per_sheet"] = 2,
                }, CancellationToken.None))!;
            Assert.Equal("bw", updated["color_mode"]!.GetValue<string>());
            Assert.True(updated["collate"]!.GetValue<bool>());
            Assert.Equal(2, updated["pages_per_sheet"]!.GetValue<int>());
            Assert.Single(captured);
            Assert.Equal("bw", captured[0].ColorMode);
            Assert.True(captured[0].Collate);
            Assert.Equal(2, captured[0].PagesPerSheet);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
