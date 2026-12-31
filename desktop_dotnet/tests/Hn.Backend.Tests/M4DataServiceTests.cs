using System.Net;
using System.Text.Json.Nodes;
using Hn.Backend.Orders;
using Microsoft.Extensions.DependencyInjection;

namespace Hn.Backend.Tests;

public class M4DataServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-m4data-svc-" + Guid.NewGuid().ToString("N"));
    public M4DataServiceTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static JsonObject PricingBody() => new()
    {
        ["simplex_price"] = 0.2, ["duplex_price"] = 0.3, ["cover_page_price"] = 0.1,
        ["delivery_percentages"] = new JsonObject(), ["urgency_prices"] = new JsonObject(),
    };

    [Fact]
    public async Task Pricing_get_includes_four_prices_save_validates_color_prices_atomically()
    {
        await using var host = await M4DataSupport.StartAsync(_root);
        var adminDevice = await M4DataSupport.IssueDeviceAsync(host, "TEST-M4-PRICING", "print", "admin");

        var initial = await M4DataSupport.SendAsync(host, HttpMethod.Get, "/api/pricing");
        M4DataSupport.Ok(initial);
        var ip = initial.Body["pricing"]!.AsObject();
        Assert.Equal(0.2, ip["simplex_price"]!.GetValue<double>(), 6);
        Assert.Equal(0.3, ip["duplex_price"]!.GetValue<double>(), 6);
        Assert.Equal(0.4, ip["color_simplex_price"]!.GetValue<double>(), 6);
        Assert.Equal(0.6, ip["color_duplex_price"]!.GetValue<double>(), 6);

        // 旧 pricing.json 缺彩价：GET 必须补默认而不是 500。
        await File.WriteAllTextAsync(host.Options.PricingPath,
            "{\"simplex_price\":0.2,\"duplex_price\":0.3,\"cover_page_price\":0.1}");
        var oldGet = await M4DataSupport.SendAsync(host, HttpMethod.Get, "/api/pricing");
        M4DataSupport.Ok(oldGet);
        var op = oldGet.Body["pricing"]!.AsObject();
        Assert.Equal(0.4, op["color_simplex_price"]!.GetValue<double>(), 6);
        Assert.Equal(0.6, op["color_duplex_price"]!.GetValue<double>(), 6);

        var save = await M4DataSupport.SendAsync(host, HttpMethod.Post, "/api/pricing",
            new JsonObject { ["pricing"] = new JsonObject { ["color_simplex_price"] = 0.45, ["color_duplex_price"] = 0.75 } },
            printerToken: adminDevice, clientId: "TEST-M4-PRICING");
        M4DataSupport.Ok(save);
        Assert.Equal(0.45, save.Body["pricing"]!["color_simplex_price"]!.GetValue<double>(), 6);
        Assert.Equal(0.75, save.Body["pricing"]!["color_duplex_price"]!.GetValue<double>(), 6);
        Assert.Equal(0.2, save.Body["pricing"]!["simplex_price"]!.GetValue<double>(), 6);
        var persisted = await M4DataSupport.SendAsync(host, HttpMethod.Get, "/api/pricing");
        Assert.Equal(0.45, persisted.Body["pricing"]!["color_simplex_price"]!.GetValue<double>(), 6);
        Assert.Equal(0.75, persisted.Body["pricing"]!["color_duplex_price"]!.GetValue<double>(), 6);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(host.Options.PricingPath)!, "pricing.json.*.tmp"));

        // 未传彩价时保留现有值。
        var keep = await M4DataSupport.SendAsync(host, HttpMethod.Post, "/api/pricing",
            new JsonObject { ["pricing"] = new JsonObject { ["simplex_price"] = 0.25 } },
            printerToken: adminDevice, clientId: "TEST-M4-PRICING");
        M4DataSupport.Ok(keep);
        Assert.Equal(0.45, keep.Body["pricing"]!["color_simplex_price"]!.GetValue<double>(), 6);
        Assert.Equal(0.75, keep.Body["pricing"]!["color_duplex_price"]!.GetValue<double>(), 6);

        var before = await File.ReadAllBytesAsync(host.Options.PricingPath);
        var invalid = new[]
        {
            new JsonObject { ["color_simplex_price"] = -0.01 },
            new JsonObject { ["color_simplex_price"] = 0 },
            new JsonObject { ["color_simplex_price"] = 100 },
            new JsonObject { ["color_simplex_price"] = "abc" },
            new JsonObject { ["color_simplex_price"] = true },
            new JsonObject { ["color_simplex_price"] = null },
            new JsonObject { ["color_duplex_price"] = 0.001 },
            new JsonObject { ["color_duplex_price"] = 100 },
        };
        foreach (var body in invalid)
        {
            var bad = await M4DataSupport.SendAsync(host, HttpMethod.Post, "/api/pricing",
                new JsonObject { ["pricing"] = body }, printerToken: adminDevice, clientId: "TEST-M4-PRICING");
            M4DataSupport.Fail(bad, HttpStatusCode.BadRequest);
            Assert.Equal(before, await File.ReadAllBytesAsync(host.Options.PricingPath));
        }

        // 彩价真正参与下单计价与 price_per_page。
        var save2 = await M4DataSupport.SendAsync(host, HttpMethod.Post, "/api/pricing",
            new JsonObject { ["pricing"] = new JsonObject { ["color_simplex_price"] = 0.45, ["color_duplex_price"] = 0.75 } },
            printerToken: adminDevice, clientId: "TEST-M4-PRICING");
        M4DataSupport.Ok(save2);
        var user = await M4DataSupport.LicensedUserTokenAsync(host, "TEST-M4-PRICING-USER");
        var submit = await M4DataSupport.SendAsync(host, HttpMethod.Post, "/api/submit_order", new JsonObject
        {
            ["client"] = "wechat",
            ["files"] = new JsonArray(new JsonObject
            {
                ["file_name"] = "TEST-color-price.pdf", ["page_count"] = 4, ["copies"] = 1,
                ["duplex"] = "on", ["color_mode"] = "color",
            }),
        }, bearer: user);
        M4DataSupport.Ok(submit);
        Assert.Equal(1.5, submit.Body["total_price"]!.GetValue<double>(), 6);
        Assert.Equal(1.5, submit.Body["files"]![0]!["total_price"]!.GetValue<double>(), 6);
        Assert.Equal(1.5, submit.Body["files"]![0]!["calc_price"]!.GetValue<double>(), 6);
        var pp = await M4DataSupport.ScalarAsync<double>(host,
            "SELECT price_per_page FROM order_files WHERE order_id=$o",
            c => c.Parameters.AddWithValue("$o", submit.Body["order_id"]!.GetValue<long>()));
        Assert.Equal(0.75, pp, 6);
    }

    [Fact]
    public async Task Apply_device_print_success_preserves_color_nup_price_and_parent_pages()
    {
        await using var host = await M4DataSupport.StartAsync(_root);
        var user = await M4DataSupport.LicensedUserTokenAsync(host, "TEST-M4-COLOR-SUCCESS-USER");
        var device = await M4DataSupport.IssueDeviceAsync(host, "TEST-M4-COLOR-SUCCESS-DEV", "print");
        var submit = await M4DataSupport.SendAsync(host, HttpMethod.Post, "/api/submit_order", new JsonObject
        {
            ["client"] = "wechat",
            ["files"] = new JsonArray(new JsonObject
            {
                ["file_name"] = "TEST-color-nup.pdf", ["page_count"] = 4, ["copies"] = 2,
                ["duplex"] = "off", ["color_mode"] = "color", ["collate"] = false,
                ["pages_per_sheet"] = 4, ["page_range"] = "1-3",
            }),
        }, bearer: user);
        M4DataSupport.Ok(submit);
        var orderId = submit.Body["order_id"]!.GetValue<long>();
        Assert.Equal(0.8, submit.Body["total_price"]!.GetValue<double>(), 6);
        Assert.Equal(2, submit.Body["total_page_count"]!.GetValue<int>());
        var taskId = await M4DataSupport.ScalarAsync<long>(host,
            "SELECT id FROM order_files WHERE order_id=$o", c => c.Parameters.AddWithValue("$o", orderId));
        Assert.Equal(0.8, await M4DataSupport.ScalarAsync<double>(host,
            "SELECT total_price FROM order_files WHERE id=$t", c => c.Parameters.AddWithValue("$t", taskId)), 6);
        Assert.Equal(0.4, await M4DataSupport.ScalarAsync<double>(host,
            "SELECT price_per_page FROM order_files WHERE id=$t", c => c.Parameters.AddWithValue("$t", taskId)), 6);
        await M4DataSupport.ExecSqlAsync(host,
            "UPDATE order_files SET status='printing', operator_client=$c, last_operator_client=$c WHERE id=$t",
            c =>
            {
                c.Parameters.AddWithValue("$c", "TEST-M4-COLOR-SUCCESS-DEV");
                c.Parameters.AddWithValue("$t", taskId);
            });
        await M4DataSupport.ExecSqlAsync(host, "UPDATE orders SET status='printing' WHERE id=$o",
            c => c.Parameters.AddWithValue("$o", orderId));

        var service = host.App.Services.GetRequiredService<OrderLifecycleService>();
        var applied = await service.ApplyDevicePrintSuccessAsync(checked((int)taskId), "TEST-M4-COLOR-SUCCESS-DEV", new JsonObject
        {
            ["task_id"] = taskId, ["page_count"] = 4, ["sheets"] = 8, ["dry_run"] = true,
        });
        Assert.Equal(200, applied.Result.Status);
        Assert.True(applied.Result.Body["success"]!.GetValue<bool>(), applied.Result.Body.ToJsonString());
        Assert.Equal(orderId, applied.OrderId);

        var detail = await M4DataSupport.SendAsync(host, HttpMethod.Get, $"/api/order/{orderId}", bearer: user);
        M4DataSupport.Ok(detail);
        var f0 = detail.Body["files"]![0]!.AsObject();
        Assert.Equal("sent", f0["status"]!.GetValue<string>());
        Assert.Equal(0.8, f0["total_price"]!.GetValue<double>(), 6);
        Assert.Equal("color", f0["color_mode"]!.GetValue<string>());
        Assert.Equal(4, f0["pages_per_sheet"]!.GetValue<int>());
        Assert.False(f0["collate"]!.GetValue<bool>());
        Assert.Equal("1-3", f0["page_range"]!.GetValue<string>());
        Assert.Equal(2, detail.Body["order"]!["page_count"]!.GetValue<int>());
        Assert.Equal(0.8, detail.Body["total_price"]!.GetValue<double>(), 6);
        Assert.Equal("sent", detail.Body["order"]!["status"]!.GetValue<string>());
        Assert.Equal(0.8, await M4DataSupport.ScalarAsync<double>(host,
            "SELECT total_price FROM orders WHERE id=$o", c => c.Parameters.AddWithValue("$o", orderId)), 6);
        Assert.Equal(2, await M4DataSupport.ScalarAsync<int>(host,
            "SELECT page_count FROM orders WHERE id=$o", c => c.Parameters.AddWithValue("$o", orderId)));
        Assert.Equal(0.4, await M4DataSupport.ScalarAsync<double>(host,
            "SELECT price_per_page FROM order_files WHERE id=$t", c => c.Parameters.AddWithValue("$t", taskId)), 6);
        _ = device;
    }

    [Fact]
    public async Task Submit_order_color_nup_fields_flow_through_detail_price_list_printer_and_pull()
    {
        await using var host = await M4DataSupport.StartAsync(_root);
        var user = await M4DataSupport.LicensedUserTokenAsync(host, "TEST-M4-SUBMIT-USER");
        var device = await M4DataSupport.IssueDeviceAsync(host, "TEST-M4-PRINTER", "print", "admin");
        var submit = await M4DataSupport.SendAsync(host, HttpMethod.Post, "/api/submit_order", new JsonObject
        {
            ["client"] = "wechat",
            ["duplex"] = "on",
            ["remark"] = "M4 submit",
            ["files"] = new JsonArray(
                new JsonObject
                {
                    ["file_name"] = "TEST-color.pdf", ["page_count"] = 8, ["copies"] = 1, ["duplex"] = "on",
                    ["color_mode"] = "COLOR", ["collate"] = "no", ["pages_per_sheet"] = "4",
                    ["ppt_options"] = new JsonObject { ["slides"] = new JsonArray(1, 2), ["handout"] = true },
                },
                new JsonObject
                {
                    ["file_name"] = "TEST-bw.pdf", ["page_count"] = 5, ["copies"] = 2, ["duplex"] = "on",
                    ["color_mode"] = "bw", ["collate"] = 1, ["pages_per_sheet"] = 2,
                    ["ppt_options"] = "{\"notes\":false}",
                }),
        }, bearer: user);
        M4DataSupport.Ok(submit);
        var orderId = submit.Body["order_id"]!.GetValue<long>();
        var orderNo = submit.Body["order_number"]!.GetValue<string>();
        Assert.Equal(1.6, submit.Body["total_price"]!.GetValue<double>(), 6);
        Assert.Equal(8, submit.Body["total_page_count"]!.GetValue<int>());
        Assert.Equal(5, submit.Body["total_sheet_count"]!.GetValue<int>());
        Assert.True(submit.Body["has_color"]!.GetValue<bool>());
        Assert.False(submit.Body["price_pending"]!.GetValue<bool>());

        var files = submit.Body["files"]!.AsArray();
        var f0 = files[0]!.AsObject();
        Assert.Equal("color", f0["color_mode"]!.GetValue<string>());
        Assert.False(f0["collate"]!.GetValue<bool>());
        Assert.False(f0["is_collated"]!.GetValue<bool>());
        Assert.Equal(4, f0["pages_per_sheet"]!.GetValue<int>());
        Assert.True(f0["has_color"]!.GetValue<bool>());
        Assert.False(f0["price_pending"]!.GetValue<bool>());
        Assert.Equal("{\"slides\":[1,2],\"handout\":true}", f0["ppt_options_json"]!.GetValue<string>());
        Assert.True(f0["ppt_options"]!["handout"]!.GetValue<bool>());
        Assert.Equal(2, f0["effective_pages"]!.GetValue<int>());
        Assert.Equal(1, f0["sheets"]!.GetValue<int>());
        Assert.Equal(2, f0["total_pages"]!.GetValue<int>());
        Assert.Equal(1, f0["total_sheets"]!.GetValue<int>());
        Assert.Equal(0.6, f0["total_price"]!.GetValue<double>(), 6);
        Assert.Equal(2, f0["color_pages"]!.GetValue<int>());
        Assert.Equal(1, f0["color_sheets"]!.GetValue<int>());
        var f1 = files[1]!.AsObject();
        Assert.Equal("bw", f1["color_mode"]!.GetValue<string>());
        Assert.True(f1["collate"]!.GetValue<bool>());
        Assert.True(f1["is_collated"]!.GetValue<bool>());
        Assert.Equal(2, f1["pages_per_sheet"]!.GetValue<int>());
        Assert.False(f1["has_color"]!.GetValue<bool>());
        Assert.Equal("{\"notes\":false}", f1["ppt_options_json"]!.GetValue<string>());
        Assert.False(f1["ppt_options"]!["notes"]!.GetValue<bool>());
        Assert.Equal(3, f1["effective_pages"]!.GetValue<int>());
        Assert.Equal(2, f1["sheets"]!.GetValue<int>());
        Assert.Equal(6, f1["total_pages"]!.GetValue<int>());
        Assert.Equal(4, f1["total_sheets"]!.GetValue<int>());
        Assert.Equal(1.0, f1["total_price"]!.GetValue<double>(), 6);
        Assert.Equal(6, f1["bw_pages"]!.GetValue<int>());
        Assert.Equal(4, f1["bw_sheets"]!.GetValue<int>());

        var ofRows = await M4DataSupport.SendAsync(host, HttpMethod.Get, $"/api/order/{orderId}", bearer: user);
        M4DataSupport.Ok(ofRows);
        var detail = ofRows.Body["order"]!.AsObject();
        Assert.Equal(8, detail["total_page_count"]!.GetValue<int>());
        Assert.Equal(5, detail["total_sheet_count"]!.GetValue<int>());
        Assert.True(detail["has_color"]!.GetValue<bool>());
        Assert.False(detail["price_pending"]!.GetValue<bool>());
        Assert.Equal(0.6, detail["files"]![0]!["total_price"]!.GetValue<double>(), 6);
        Assert.Equal("color", detail["files"]![0]!["color_mode"]!.GetValue<string>());
        Assert.Equal("bw", detail["files"]![1]!["color_mode"]!.GetValue<string>());

        var price = await M4DataSupport.SendAsync(host, HttpMethod.Get, $"/api/order_price/{orderId}", bearer: user);
        M4DataSupport.Ok(price);
        Assert.Equal(1.6, price.Body["total_price"]!.GetValue<double>(), 6);
        Assert.Equal(8, price.Body["total_page_count"]!.GetValue<int>());
        Assert.Equal(5, price.Body["total_sheet_count"]!.GetValue<int>());
        Assert.True(price.Body["has_color"]!.GetValue<bool>());
        var pf0 = price.Body["files"]![0]!.AsObject();
        var pf1 = price.Body["files"]![1]!.AsObject();
        Assert.Equal(0.6, pf0["per_copy_price"]!.GetValue<double>(), 6);
        Assert.Equal(0.5, pf1["per_copy_price"]!.GetValue<double>(), 6);
        Assert.Equal("color", pf0["color_mode"]!.GetValue<string>());
        Assert.Equal(4, pf0["pages_per_sheet"]!.GetValue<int>());
        Assert.False(pf0["collate"]!.GetValue<bool>());
        Assert.True(pf0["ppt_options"]!["handout"]!.GetValue<bool>());
        Assert.Equal("{\"slides\":[1,2],\"handout\":true}", pf0["ppt_options_json"]!.GetValue<string>());
        Assert.Equal(2, pf1["pages_per_sheet"]!.GetValue<int>());
        Assert.True(pf1["collate"]!.GetValue<bool>());
        Assert.Equal(1, price.Body["files"]![1]!["calc_dup_sheets"]!.GetValue<int>());

        var listed = await M4DataSupport.SendAsync(host, HttpMethod.Get, "/api/orders?page=1&per_page=10", bearer: user);
        M4DataSupport.Ok(listed);
        var row = listed.Body["orders"]![0]!.AsObject();
        Assert.Equal(8, row["total_pages"]!.GetValue<int>());
        Assert.Equal(5, row["total_sheets"]!.GetValue<int>());
        Assert.Equal(8, row["total_page_count"]!.GetValue<int>());
        Assert.Equal(5, row["total_sheet_count"]!.GetValue<int>());
        Assert.True(row["has_color"]!.GetValue<bool>());
        Assert.False(row["price_pending"]!.GetValue<bool>());
        Assert.Equal(2, row["files"]!.AsArray().Count);
        Assert.Equal("color", row["files"]![0]!["color_mode"]!.GetValue<string>());
        Assert.Equal(4, row["files"]![0]!["pages_per_sheet"]!.GetValue<int>());

        var pricePage = await M4DataSupport.SendAsync(host, HttpMethod.Get, "/api/printer/orders?limit=10",
            printerToken: device, clientId: "TEST-M4-PRINTER");
        M4DataSupport.Ok(pricePage);
        var pOrder = pricePage.Body["orders"]!.AsArray()
            .Select(n => n!.AsObject()).Single(o => o["order_number"]!.GetValue<string>() == orderNo);
        Assert.True(pOrder["has_color"]!.GetValue<bool>());
        Assert.False(pOrder["price_pending"]!.GetValue<bool>());
        Assert.Equal(8, pOrder["total_page_count"]!.GetValue<int>());
        Assert.Equal(5, pOrder["total_sheet_count"]!.GetValue<int>());
        Assert.Equal(2, pOrder["file_count"]!.GetValue<int>());
        var prow0 = pOrder["files"]![0]!.AsObject();
        Assert.Equal("color", prow0["color_mode"]!.GetValue<string>());
        Assert.Equal(4, prow0["pages_per_sheet"]!.GetValue<int>());
        Assert.False(prow0["collate"]!.GetValue<bool>());
        Assert.False(prow0["is_collated"]!.GetValue<bool>());
        Assert.True(prow0["ppt_options"]!["handout"]!.GetValue<bool>());
        Assert.Equal("{\"slides\":[1,2],\"handout\":true}", prow0["ppt_options_json"]!.GetValue<string>());
        Assert.Equal(2, prow0["effective_pages"]!.GetValue<int>());
        Assert.Equal(1, prow0["sheets"]!.GetValue<int>());
        Assert.Equal(2, prow0["total_pages"]!.GetValue<int>());
        Assert.Equal(0.6, prow0["total_price"]!.GetValue<double>(), 6);

        var pp = await M4DataSupport.ScalarAsync<double>(host,
            "SELECT price_per_page FROM order_files WHERE id=(SELECT MIN(id) FROM order_files WHERE order_id=$o)",
            c => c.Parameters.AddWithValue("$o", orderId));
        Assert.Equal(0.6, pp, 6);
        var pp2 = await M4DataSupport.ScalarAsync<double>(host,
            "SELECT price_per_page FROM order_files WHERE id=(SELECT MAX(id) FROM order_files WHERE order_id=$o)",
            c => c.Parameters.AddWithValue("$o", orderId));
        Assert.Equal(0.3, pp2, 6);

        var claim = await M4DataSupport.SendAsync(host, HttpMethod.Post, "/api/printer/claim",
            new JsonObject { ["client_id"] = "TEST-M4-PRINTER", ["device_name"] = "M4 Printer" },
            printerToken: device, clientId: "TEST-M4-PRINTER");
        M4DataSupport.Ok(claim);
        var pull = await M4DataSupport.SendAsync(host, HttpMethod.Get,
            "/api/pull_queued_orders?client_id=TEST-M4-PRINTER&sched_proto=3", printerToken: device, clientId: "TEST-M4-PRINTER");
        M4DataSupport.Ok(pull);
        var item = pull.Body["orders"]![0]!.AsObject();
        Assert.Equal("color", item["color_mode"]!.GetValue<string>());
        Assert.False(item["collate"]!.GetValue<bool>());
        Assert.False(item["is_collated"]!.GetValue<bool>());
        Assert.Equal(4, item["pages_per_sheet"]!.GetValue<int>());
        Assert.True(item["ppt_options"]!["handout"]!.GetValue<bool>());
        Assert.Equal("{\"slides\":[1,2],\"handout\":true}", item["ppt_options_json"]!.GetValue<string>());
        var opts = item["options"]!.AsObject();
        Assert.Equal("color", opts["color_mode"]!.GetValue<string>());
        Assert.False(opts["collate"]!.GetValue<bool>());
        Assert.False(opts["is_collated"]!.GetValue<bool>());
        Assert.Equal(4, opts["pages_per_sheet"]!.GetValue<int>());
        Assert.True(opts["ppt_options"]!["handout"]!.GetValue<bool>());
        Assert.Equal("{\"slides\":[1,2],\"handout\":true}", opts["ppt_options_json"]!.GetValue<string>());
    }

    [Fact]
    public async Task Local_orders_store_fields_and_revenue_aggregates_color_and_bw()
    {
        await using var host = await M4DataSupport.StartAsync(_root);
        var printToken = await M4DataSupport.IssueDeviceAsync(host, "TEST-M4-LOCAL", "print");
        var adminDevice = await M4DataSupport.IssueDeviceAsync(host, "TEST-M4-ADMINR", "print", "admin");

        var local = await M4DataSupport.SendAsync(host, HttpMethod.Post, "/api/local_orders", new JsonObject
        {
            ["order_number"] = "HN20261229-9901", ["status"] = "sent", ["created_at"] = "2026-12-29 10:00:00",
            ["total_price"] = 1.60, ["owner_name"] = "MemberA", ["is_admin_print"] = false,
            ["files"] = new JsonArray(
                new JsonObject
                {
                    ["file_name"] = "poster.pdf", ["copies"] = 1, ["page_count"] = 4, ["cost"] = 1.20,
                    ["duplex"] = "on", ["page_range"] = "", ["color_mode"] = "color",
                    ["collate"] = true, ["pages_per_sheet"] = 1,
                },
                new JsonObject
                {
                    ["file_name"] = "notes.pdf", ["copies"] = 1, ["page_count"] = 2, ["cost"] = 0.40,
                    ["duplex"] = "on", ["page_range"] = "", ["color_mode"] = "bw",
                    ["collate"] = false, ["pages_per_sheet"] = 1,
                }),
        }, printerToken: printToken, clientId: "TEST-M4-LOCAL");
        M4DataSupport.Ok(local);
        Assert.Equal(1.6, local.Body["total_price"]!.GetValue<double>(), 6);
        Assert.Equal(6, local.Body["page_count"]!.GetValue<int>());
        Assert.Equal(3, local.Body["total_sheets"]!.GetValue<int>());

        var orderId = local.Body["order_id"]!.GetValue<long>();
        var parentPrice = await M4DataSupport.ScalarAsync<double>(host,
            "SELECT total_price FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", orderId));
        Assert.Equal(1.6, parentPrice, 6);
        // 通过台账/详情不可读本地单，这里直接查库确认字段与保存金额（不重算）。
        await using (var conn = await host.Factory.OpenAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT color_mode, \"collate\", pages_per_sheet, ppt_options, total_price FROM order_files WHERE order_id=$o ORDER BY id";
            cmd.Parameters.AddWithValue("$o", orderId);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal("color", r.GetString(0));
            Assert.Equal(1, r.GetInt32(1));
            Assert.Equal(1, r.GetInt32(2));
            Assert.Equal("{}", r.GetString(3));
            Assert.Equal(1.20, r.GetDouble(4), 6);
            Assert.True(await r.ReadAsync());
            Assert.Equal("bw", r.GetString(0));
            Assert.Equal(0, r.GetInt32(1));
            Assert.Equal(1, r.GetInt32(2));
            Assert.Equal("{}", r.GetString(3));
            Assert.Equal(0.40, r.GetDouble(4), 6);
        }

        var revenue = await M4DataSupport.SendAsync(host, HttpMethod.Get,
            "/api/admin/statistics/revenue?start_date=2026-12-29&end_date=2026-12-29", printerToken: adminDevice);
        M4DataSupport.Ok(revenue);
        var data = revenue.Body["data"]!.AsObject();
        var summary = data["revenue_summary"]!.AsObject();
        Assert.Equal(4, summary["color_pages"]!.GetValue<int>());
        Assert.Equal(2, summary["color_sheets"]!.GetValue<int>());
        Assert.Equal(1.20, summary["color_revenue"]!.GetValue<double>(), 6);
        Assert.Equal(2, summary["bw_pages"]!.GetValue<int>());
        Assert.Equal(1, summary["bw_sheets"]!.GetValue<int>());
        var rOrders = data["orders"]!.AsArray();
        Assert.Single(rOrders);
        var ro = rOrders[0]!.AsObject();
        Assert.True(ro["has_color"]!.GetValue<bool>());
        Assert.Equal("color", ro["color_mode"]!.GetValue<string>());
        Assert.True(ro["collate"]!.GetValue<bool>());
        Assert.Equal(1, ro["pages_per_sheet"]!.GetValue<int>());
        Assert.NotNull(ro["ppt_options"]);
        Assert.False(ro["price_pending"]!.GetValue<bool>());
        Assert.Equal(4, ro["color_pages"]!.GetValue<int>());
        Assert.Equal(2, ro["color_sheets"]!.GetValue<int>());
        Assert.Equal(2, ro["bw_pages"]!.GetValue<int>());
        Assert.Equal(1, ro["bw_sheets"]!.GetValue<int>());
        Assert.Equal("color", ro["files"]![0]!["color_mode"]!.GetValue<string>());
        Assert.True(ro["files"]![0]!["collate"]!.GetValue<bool>());
        Assert.True(ro["files"]![0]!["is_collated"]!.GetValue<bool>());
        Assert.Equal("{}", ro["files"]![0]!["ppt_options_json"]!.GetValue<string>());
        Assert.NotNull(ro["files"]![0]!["ppt_options"]);
        Assert.Equal(2, ro["files"]![0]!["total_sheets"]!.GetValue<int>());
        Assert.Equal("双面", ro["files"]![0]!["duplex_label"]!.GetValue<string>());
        Assert.Equal(4, ro["files"]![0]!["raw_page_count"]!.GetValue<int>());
        Assert.Equal(1.20, ro["files"]![0]!["calc_price"]!.GetValue<double>(), 6);
        Assert.False(ro["files"]![0]!["is_free"]!.GetValue<bool>());
        Assert.Equal("bw", ro["files"]![1]!["color_mode"]!.GetValue<string>());
        Assert.False(ro["files"]![1]!["collate"]!.GetValue<bool>());
        Assert.False(ro["files"]![1]!["is_collated"]!.GetValue<bool>());
        Assert.Equal(1, ro["files"]![1]!["total_sheets"]!.GetValue<int>());

        // 本地 N-up 单：保存金额仍取 payload，仅统计/返回用新口径。
        var localNup = await M4DataSupport.SendAsync(host, HttpMethod.Post, "/api/local_orders", new JsonObject
        {
            ["order_number"] = "HN-M4-LOCAL-NUP", ["status"] = "sent", ["created_at"] = "2026-12-29 11:00:00",
            ["total_price"] = 9.99, ["owner_name"] = "MemberA", ["is_admin_print"] = false,
            ["files"] = new JsonArray(new JsonObject
            {
                ["file_name"] = "nup.pdf", ["copies"] = 1, ["page_count"] = 8, ["cost"] = 3.00,
                ["duplex"] = "on", ["page_range"] = "", ["color_mode"] = "color", ["collate"] = false,
                ["pages_per_sheet"] = 4, ["ppt_options"] = new JsonObject { ["handout"] = 1 },
            }),
        }, printerToken: printToken, clientId: "TEST-M4-LOCAL");
        M4DataSupport.Ok(localNup);
        Assert.Equal(9.99, localNup.Body["total_price"]!.GetValue<double>(), 6);
        Assert.Equal(2, localNup.Body["page_count"]!.GetValue<int>());
        Assert.Equal(1, localNup.Body["total_sheets"]!.GetValue<int>());
        var nupId = localNup.Body["order_id"]!.GetValue<long>();
        var nupSaved = await M4DataSupport.ScalarAsync<double>(host,
            "SELECT total_price FROM order_files WHERE order_id=$o", c => c.Parameters.AddWithValue("$o", nupId));
        Assert.Equal(3.00, nupSaved, 6);
        var nupFields = await M4DataSupport.ScalarAsync<string>(host,
            "SELECT color_mode || '|' || \"collate\" || '|' || pages_per_sheet || '|' || ppt_options FROM order_files WHERE order_id=$o",
            c => c.Parameters.AddWithValue("$o", nupId));
        Assert.Equal("color|0|4|{\"handout\":1}", nupFields);

        // 历史已 sent 重复上报仍幂等跳过，来源/金额不动。
        var repeat = await M4DataSupport.SendAsync(host, HttpMethod.Post, "/api/local_orders", new JsonObject
        {
            ["order_number"] = "HN20261229-9901", ["status"] = "sent", ["total_price"] = 0.01,
            ["files"] = new JsonArray(new JsonObject { ["file_name"] = "x.pdf", ["page_count"] = 1 }),
        }, printerToken: printToken, clientId: "TEST-M4-LOCAL");
        M4DataSupport.Ok(repeat);
        Assert.Equal("订单已存在，跳过同步", repeat.Body["message"]!.GetValue<string>());
        var still = await M4DataSupport.ScalarAsync<double>(host,
            "SELECT total_price FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", orderId));
        Assert.Equal(1.6, still, 6);
    }

    [Fact]
    public async Task Publisher_orders_write_fields_and_list_returns_file_details_and_totals()
    {
        await using var host = await M4DataSupport.StartAsync(_root);
        var device = await M4DataSupport.IssueDeviceAsync(host, "TEST-M4-PUB", "print", "admin");
        await M4DataSupport.ExecSqlAsync(host, """
            INSERT INTO devices(client_id, device_name, first_seen, last_seen, owner_name)
            VALUES('TEST-M4-PUB','Pub Dev','2026-12-29 10:00:00','2026-12-29 10:00:00','TEST-PUB-OWNER')
            ON CONFLICT(client_id) DO UPDATE SET owner_name='TEST-PUB-OWNER'
            """);
        var create = await M4DataSupport.SendAsync(host, HttpMethod.Post, "/api/publisher/orders", new JsonObject
        {
            ["schedule_mode"] = "now",
            ["client_request_id"] = "TEST-M4-PUB-REQ",
            ["remark"] = "M4 publisher",
            ["files"] = new JsonArray(
                new JsonObject
                {
                    ["file_name"] = "TEST-pub.pdf", ["page_count"] = 8, ["copies"] = 1, ["duplex"] = "on",
                    ["color_mode"] = "color", ["collate"] = false, ["pages_per_sheet"] = 4,
                    ["ppt_options"] = new JsonObject { ["handout"] = 2 },
                },
                new JsonObject
                {
                    ["file_name"] = "TEST-pub2.pdf", ["page_count"] = 2, ["copies"] = 1, ["duplex"] = "off",
                    ["color_mode"] = "grayscale", ["collate"] = true, ["pages_per_sheet"] = 1,
                },
                new JsonObject
                {
                    ["file_name"] = "TEST-pub.docx", ["page_count"] = 2, ["copies"] = 1, ["duplex"] = "off",
                    ["color_mode"] = "bw", ["collate"] = true, ["pages_per_sheet"] = 1,
                }),
        }, printerToken: device, clientId: "TEST-M4-PUB");
        M4DataSupport.Ok(create);
        Assert.Equal(1.4, create.Body["total_price"]!.GetValue<double>(), 6);
        Assert.Equal(6, create.Body["total_page_count"]!.GetValue<int>());
        Assert.Equal(5, create.Body["total_sheet_count"]!.GetValue<int>());

        var orderId = create.Body["order_id"]!.GetValue<long>();
        var orderNo = create.Body["order_number"]!.GetValue<string>();
        await using (var conn = await host.Factory.OpenAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT color_mode, \"collate\", pages_per_sheet, ppt_options, total_price, price_per_page FROM order_files WHERE order_id=$o ORDER BY id";
            cmd.Parameters.AddWithValue("$o", orderId);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal("color", r.GetString(0));
            Assert.Equal(0, r.GetInt32(1));
            Assert.Equal(4, r.GetInt32(2));
            Assert.Equal("{\"handout\":2}", r.GetString(3));
            Assert.Equal(0.6, r.GetDouble(4), 6);
            Assert.Equal(0.6, r.GetDouble(5), 6);
            Assert.True(await r.ReadAsync());
            Assert.Equal("grayscale", r.GetString(0));
            Assert.Equal(1, r.GetInt32(1));
            Assert.Equal(0.4, r.GetDouble(4), 6);
            Assert.True(await r.ReadAsync());
            Assert.Equal("bw", r.GetString(0));
            Assert.Equal(0.4, r.GetDouble(4), 6);
        }

        var listed = await M4DataSupport.SendAsync(host, HttpMethod.Get, "/api/publisher/orders",
            printerToken: device, clientId: "TEST-M4-PUB");
        M4DataSupport.Ok(listed);
        var order = listed.Body["orders"]!.AsArray().Select(n => n!.AsObject())
            .Single(o => o["order_number"]!.GetValue<string>() == orderNo);
        Assert.Equal(6, order["total_page_count"]!.GetValue<int>());
        Assert.Equal(5, order["total_sheet_count"]!.GetValue<int>());
        Assert.True(order["has_color"]!.GetValue<bool>());
        Assert.True(order["price_pending"]!.GetValue<bool>());
        Assert.Equal(3, order["files"]!.AsArray().Count);
        var f0 = order["files"]![0]!.AsObject();
        Assert.Equal("color", f0["color_mode"]!.GetValue<string>());
        Assert.False(f0["collate"]!.GetValue<bool>());
        Assert.False(f0["is_collated"]!.GetValue<bool>());
        Assert.Equal(4, f0["pages_per_sheet"]!.GetValue<int>());
        Assert.Equal(2, f0["ppt_options"]!["handout"]!.GetValue<int>());
        Assert.Equal("{\"handout\":2}", f0["ppt_options_json"]!.GetValue<string>());
        Assert.Equal(8, f0["page_count"]!.GetValue<int>());
        Assert.Equal(8, f0["raw_page_count"]!.GetValue<int>());
        Assert.Equal(0.6, f0["total_price"]!.GetValue<double>(), 6);
        Assert.False(f0["price_pending"]!.GetValue<bool>());
        Assert.True(f0["has_color"]!.GetValue<bool>());
        Assert.Equal(2, f0["effective_pages"]!.GetValue<int>());
        Assert.Equal(1, f0["sheets"]!.GetValue<int>());
        Assert.Equal(2, f0["total_pages"]!.GetValue<int>());
        Assert.Equal(1, f0["total_sheets"]!.GetValue<int>());
        Assert.NotNull(f0["id"]);
        Assert.NotNull(f0["file_id"]);
        Assert.NotNull(f0["status"]);
        Assert.NotNull(f0["duplex"]);
        Assert.NotNull(f0["page_range"]);
        var f2 = order["files"]![2]!.AsObject();
        Assert.Equal("bw", f2["color_mode"]!.GetValue<string>());
        Assert.True(f2["price_pending"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Apply_page_count_result_recalculates_subtasks_parent_and_forces_single_page_duplex_off()
    {
        await using var host = await M4DataSupport.StartAsync(_root);
        var user = await M4DataSupport.LicensedUserTokenAsync(host, "TEST-M4-PAGECOUNT-USER");
        await M4DataSupport.ExecSqlAsync(host, """
            INSERT INTO files(id, original_name, saved_name, path, size, created_at, page_count, page_count_verified, md5, openid)
            VALUES('TEST-M4-FILE-A','TEST-doc.docx','TEST-doc.docx','uploads/TEST-doc.docx',10,'2026-12-29 10:00:00',6,1,'TEST-MD5', 'TEST-M4-PAGECOUNT-USER')
            """);
        var submit = await M4DataSupport.SendAsync(host, HttpMethod.Post, "/api/submit_order", new JsonObject
        {
            ["client"] = "wechat",
            ["delivery_enabled"] = true,
            ["delivery_percentage"] = 10,
            ["cover_page"] = 1,
            ["files"] = new JsonArray(new JsonObject
            {
                ["file_id"] = "TEST-M4-FILE-A", ["copies"] = 2, ["duplex"] = "on",
                ["color_mode"] = "color", ["pages_per_sheet"] = 4, ["page_range"] = "", ["simplex_pages"] = "",
            }),
        }, bearer: user);
        M4DataSupport.Ok(submit);
        var orderId = submit.Body["order_id"]!.GetValue<long>();
        var service = host.App.Services.GetRequiredService<OrderLifecycleService>();

        var bad0 = await service.ApplyPageCountResultAsync("TEST-M4-FILE-A", 0);
        Assert.Equal(400, bad0.Status);
        var badLarge = await service.ApplyPageCountResultAsync("TEST-M4-FILE-A", 1_000_001);
        Assert.Equal(400, badLarge.Status);
        var badMissing = await service.ApplyPageCountResultAsync("TEST-M4-NOT-EXIST", 3);
        Assert.Equal(404, badMissing.Status);
        var badEmpty = await service.ApplyPageCountResultAsync("", 3);
        Assert.Equal(400, badEmpty.Status);

        var r8 = await service.ApplyPageCountResultAsync("TEST-M4-FILE-A", 8);
        Assert.Equal(200, r8.Status);
        Assert.True(r8.Body["success"]!.GetValue<bool>());
        Assert.Equal(1, r8.Body["updated_tasks"]!.GetValue<int>());
        Assert.Equal(1, r8.Body["updated_orders"]!.GetValue<int>());
        Assert.Equal(8, r8.Body["page_count"]!.GetValue<int>());
        Assert.Equal("TEST-M4-FILE-A", r8.Body["file_id"]!.GetValue<string>());
        var child8 = await M4DataSupport.SendAsync(host, HttpMethod.Get, $"/api/order/{orderId}", bearer: user);
        Assert.Equal(8, child8.Body["files"]![0]!["page_count"]!.GetValue<int>());
        Assert.Equal(1.2, child8.Body["files"]![0]!["total_price"]!.GetValue<double>(), 6);
        Assert.Equal(4, child8.Body["order"]!["page_count"]!.GetValue<int>());
        Assert.Equal(1.42, child8.Body["total_price"]!.GetValue<double>(), 6);
        Assert.Equal("queued", child8.Body["order"]!["status"]!.GetValue<string>());
        var f8 = await M4DataSupport.ScalarAsync<int>(host,
            "SELECT page_count FROM files WHERE id='TEST-M4-FILE-A'");
        Assert.Equal(8, f8);
        var ver8 = await M4DataSupport.ScalarAsync<int>(host,
            "SELECT page_count_verified FROM files WHERE id='TEST-M4-FILE-A'");
        Assert.Equal(1, ver8);

        var r1 = await service.ApplyPageCountResultAsync("TEST-M4-FILE-A", 1);
        Assert.Equal(200, r1.Status);
        Assert.Equal(1, r1.Body["updated_tasks"]!.GetValue<int>());
        Assert.Equal(1, r1.Body["updated_orders"]!.GetValue<int>());
        var child1 = await M4DataSupport.SendAsync(host, HttpMethod.Get, $"/api/order/{orderId}", bearer: user);
        var c1 = child1.Body["files"]![0]!.AsObject();
        Assert.Equal("off", c1["duplex"]!.GetValue<string>());
        Assert.Equal(1, c1["page_count"]!.GetValue<int>());
        Assert.Equal(0.8, c1["total_price"]!.GetValue<double>(), 6);
        Assert.True(c1["page_count_verified"]!.GetValue<bool>());
        Assert.Equal(2, child1.Body["order"]!["page_count"]!.GetValue<int>());
        Assert.Equal(0.98, child1.Body["total_price"]!.GetValue<double>(), 6);
        var file1 = await M4DataSupport.ScalarAsync<int>(host, "SELECT page_count FROM files WHERE id='TEST-M4-FILE-A'");
        Assert.Equal(1, file1);

        // 终态子任务不参与回溯重算，其父单也不动。
        await M4DataSupport.ExecSqlAsync(host, """
            INSERT INTO orders(file,copies,status,created_at,openid,order_number,total_price,page_count)
                VALUES('TEST-old.docx',1,'sent','2026-12-29 11:00:00','TEST-M4-PAGECOUNT-USER','HN-M4-TERM',5.0,4);
            INSERT INTO order_files(order_id,file_id,file_name,copies,page_count,price_per_page,total_price,status,created_at,duplex,color_mode,pages_per_sheet,"collate",ppt_options,page_count_verified)
                VALUES((SELECT id FROM orders WHERE order_number='HN-M4-TERM'),'TEST-M4-FILE-A','TEST-old.docx',1,4,0.4,1.6,'sent','2026-12-29 11:00:00','on','color',1,1,'{}',1);
            """);
        var r4 = await service.ApplyPageCountResultAsync("TEST-M4-FILE-A", 4);
        Assert.Equal(200, r4.Status);
        Assert.Equal(1, r4.Body["updated_tasks"]!.GetValue<int>());
        Assert.Equal(1, r4.Body["updated_orders"]!.GetValue<int>());
        var activeAfter = await M4DataSupport.SendAsync(host, HttpMethod.Get, $"/api/order/{orderId}", bearer: user);
        Assert.Equal(4, activeAfter.Body["files"]![0]!["page_count"]!.GetValue<int>());
        Assert.Equal(0.8, activeAfter.Body["files"]![0]!["total_price"]!.GetValue<double>(), 6);
        Assert.Equal(2, activeAfter.Body["order"]!["page_count"]!.GetValue<int>());
        Assert.Equal(0.98, activeAfter.Body["total_price"]!.GetValue<double>(), 6);
        var termTotal = await M4DataSupport.ScalarAsync<double>(host,
            "SELECT total_price FROM orders WHERE order_number='HN-M4-TERM'");
        Assert.Equal(5.0, termTotal, 6);
        var termPages = await M4DataSupport.ScalarAsync<int>(host,
            "SELECT page_count FROM orders WHERE order_number='HN-M4-TERM'");
        Assert.Equal(4, termPages);
        var termChild = await M4DataSupport.ScalarAsync<int>(host,
            "SELECT page_count FROM order_files WHERE order_id=(SELECT id FROM orders WHERE order_number='HN-M4-TERM')");
        Assert.Equal(4, termChild);
        var termChildPrice = await M4DataSupport.ScalarAsync<double>(host,
            "SELECT total_price FROM order_files WHERE order_id=(SELECT id FROM orders WHERE order_number='HN-M4-TERM')");
        Assert.Equal(1.6, termChildPrice, 6);
    }

    [Fact]
    public async Task Recent_orders_supports_search_filters_paging_summary_files_and_fixable()
    {
        await using var host = await M4DataSupport.StartAsync(_root);
        var admin = await M4DataSupport.LoginAsync(host, "TEST-ADMIN-A");
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
        var todayTs = now.ToString("yyyy-MM-dd 10:00:00");
        var oldTs = now.AddDays(-40).ToString("yyyy-MM-dd 09:00:00");
        await M4DataSupport.ExecSqlAsync(host, $$"""
            INSERT INTO users(openid,nickname,updated_at,role) VALUES('TEST-M4-LEDGER-USER','客户小红','{{todayTs}}','user')
                ON CONFLICT(openid) DO UPDATE SET nickname='客户小红';
            INSERT INTO orders(file,copies,status,created_at,openid,order_number,page_count,total_price,source,owner_name,remark,is_admin_print)
                VALUES('毕业论文.pdf',2,'sent','{{todayTs}}','TEST-M4-LEDGER-USER','HN-M4-LEDGER-01',10,4.0,'wechat','占位 owner','请装订',0);
            INSERT INTO order_files(order_id,file_name,copies,page_count,total_price,status,created_at,duplex,color_mode,pages_per_sheet,"collate",ppt_options)
                VALUES((SELECT id FROM orders WHERE order_number='HN-M4-LEDGER-01'),'毕业论文.pdf',2,10,4.0,'sent','{{todayTs}}','on','color',1,0,'{"handout":1}');
            INSERT INTO orders(file,copies,status,created_at,openid,order_number,page_count,total_price,source,owner_name,is_admin_print)
                VALUES('简历.docx',1,'failed','{{todayTs}}','local','HN-M4-LEDGER-02',2,0.6,'local','成员B',0);
            INSERT INTO order_files(order_id,file_name,copies,page_count,total_price,status,created_at,duplex,reject_reason)
                VALUES((SELECT id FROM orders WHERE order_number='HN-M4-LEDGER-02'),'简历.docx',1,2,0.6,'failed','{{todayTs}}','off','缺纸中断');
            INSERT INTO orders(file,copies,status,created_at,openid,order_number,page_count,total_price,source,is_admin_print)
                VALUES('讲义.pdf',1,'printing','{{oldTs}}','TEST-M4-LEDGER-USER','HN-M4-LEDGER-03',4,0.8,'wechat',0);
            INSERT INTO order_files(order_id,file_name,copies,page_count,total_price,status,created_at,duplex)
                VALUES((SELECT id FROM orders WHERE order_number='HN-M4-LEDGER-03'),'讲义.pdf',1,4,0.8,'printing','{{oldTs}}','on');
            """);

        var paged = await M4DataSupport.SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders?page=1&per_page=20", bearer: admin);
        M4DataSupport.Ok(paged);
        Assert.Equal(3L, paged.Body["total"]!.GetValue<long>());
        Assert.Equal(3L, paged.Body["all_total"]!.GetValue<long>());
        Assert.Equal(1, paged.Body["page"]!.GetValue<int>());
        Assert.Equal(20, paged.Body["per_page"]!.GetValue<int>());
        Assert.Equal(1, paged.Body["total_pages"]!.GetValue<int>());
        Assert.False(paged.Body["has_more"]!.GetValue<bool>());
        var summary = paged.Body["summary"]!.AsObject();
        Assert.Equal(3L, summary["total_orders"]!.GetValue<long>());
        Assert.Equal(4.0, summary["revenue_sum"]!.GetValue<double>(), 6);
        Assert.Equal(1, summary["abnormal_count"]!.GetValue<int>());
        Assert.Equal(1, summary["active_count"]!.GetValue<int>());
        var byNo = paged.Body["orders"]!.AsArray().Select(n => n!.AsObject())
            .ToDictionary(o => o["order_number"]!.GetValue<string>(), o => o);
        var o1 = byNo["HN-M4-LEDGER-01"];
        Assert.Equal("客户小红", o1["owner"]!.GetValue<string>());
        Assert.Equal("占位 owner", o1["owner_name"]!.GetValue<string>());
        Assert.Equal("客***", o1["owner_masked"]!.GetValue<string>());
        Assert.Equal("TEST-M4-LEDGER-USER", o1["openid"]!.GetValue<string>());
        Assert.Equal("sent", o1["status"]!.GetValue<string>());
        Assert.True(o1["fixable"]!.GetValue<bool>());
        Assert.Equal(20, o1["page_count"]!.GetValue<int>());
        Assert.Equal(10, o1["sheet_count"]!.GetValue<int>());
        Assert.Equal(10, o1["total_sheets"]!.GetValue<int>());
        Assert.Equal(10, o1["total_sheet_count"]!.GetValue<int>());
        Assert.Equal(4.0, o1["total_price"]!.GetValue<double>(), 6);
        Assert.False(o1["price_pending"]!.GetValue<bool>());
        Assert.Equal("请装订", o1["remark"]!.GetValue<string>());
        Assert.Equal("—", o1["received_label"]!.GetValue<string>());
        var o1f = o1["files"]![0]!.AsObject();
        Assert.Equal("毕业论文.pdf", o1f["file_name"]!.GetValue<string>());
        Assert.Equal(4.0, o1f["total_price"]!.GetValue<double>(), 6);
        Assert.Equal("color", o1f["color_mode"]!.GetValue<string>());
        Assert.False(o1f["collate"]!.GetValue<bool>());
        Assert.False(o1f["is_collated"]!.GetValue<bool>());
        Assert.Equal(1, o1f["pages_per_sheet"]!.GetValue<int>());
        Assert.Equal(1, o1f["ppt_options"]!["handout"]!.GetValue<int>());
        Assert.Equal("{\"handout\":1}", o1f["ppt_options_json"]!.GetValue<string>());
        Assert.True(o1f["has_color"]!.GetValue<bool>());
        Assert.False(o1f["price_pending"]!.GetValue<bool>());
        Assert.Equal(10, o1f["raw_page_count"]!.GetValue<int>());
        Assert.Equal(10, o1f["page_count"]!.GetValue<int>());
        Assert.Equal(20, o1f["total_pages"]!.GetValue<int>());
        Assert.Equal(10, o1f["total_sheets"]!.GetValue<int>());
        Assert.Equal("双面", o1f["duplex_label"]!.GetValue<string>());
        Assert.Equal(6.0, o1f["calc_price"]!.GetValue<double>(), 6);
        Assert.Equal("缺纸中断", byNo["HN-M4-LEDGER-02"]["files"]![0]!["reject_reason"]!.GetValue<string>());
        Assert.True(byNo["HN-M4-LEDGER-02"]["fixable"]!.GetValue<bool>());
        Assert.False(byNo["HN-M4-LEDGER-03"]["fixable"]!.GetValue<bool>());
        Assert.Equal("printing", byNo["HN-M4-LEDGER-03"]["status"]!.GetValue<string>());
        Assert.Equal("成员B", byNo["HN-M4-LEDGER-02"]["owner"]!.GetValue<string>());
        Assert.Equal("缺纸中断", byNo["HN-M4-LEDGER-02"]["status_reason"]!.GetValue<string>());

        async Task<JsonArray> QueryAsync(string query)
        {
            var r = await M4DataSupport.SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders?page=1&per_page=20&" + query, bearer: admin);
            M4DataSupport.Ok(r);
            return r.Body["orders"]!.AsArray();
        }
        static string[] Numbers(JsonArray arr) => arr.Select(n => n!["order_number"]!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "HN-M4-LEDGER-02" }, Numbers(await QueryAsync("source=local")));
        Assert.Equal(new[] { "HN-M4-LEDGER-01", "HN-M4-LEDGER-03" }, Numbers(await QueryAsync("source=cloud")).OrderBy(x => x).ToArray());
        Assert.Equal(new[] { "HN-M4-LEDGER-02" }, Numbers(await QueryAsync("status=abnormal")));
        Assert.Equal(new[] { "HN-M4-LEDGER-03" }, Numbers(await QueryAsync("status=active")));
        Assert.Equal(new[] { "HN-M4-LEDGER-01" }, Numbers(await QueryAsync("status=sent")));
        Assert.Equal(new[] { "HN-M4-LEDGER-01" }, Numbers(await QueryAsync("status=completed")));
        Assert.Equal(3, (await QueryAsync("status=all")).Count);
        Assert.Equal(2, (await QueryAsync("date=today")).Count);
        Assert.Equal(2, (await QueryAsync("date=7d")).Count);
        Assert.Equal(2, (await QueryAsync("date=30d")).Count);
        Assert.Equal(2, (await QueryAsync("date=month")).Count);
        Assert.Equal(new[] { "HN-M4-LEDGER-01" }, Numbers(await QueryAsync("q=" + Uri.EscapeDataString("装订"))));
        Assert.Equal(new[] { "HN-M4-LEDGER-02" }, Numbers(await QueryAsync("q=" + Uri.EscapeDataString("简历"))));
        Assert.Equal(new[] { "HN-M4-LEDGER-01", "HN-M4-LEDGER-03" }, Numbers(await QueryAsync("q=" + Uri.EscapeDataString("小红"))).OrderBy(x => x).ToArray());
        Assert.Equal(new[] { "HN-M4-LEDGER-03" }, Numbers(await QueryAsync("q=HN-M4-LEDGER-03")));
        Assert.Equal(new[] { "HN-M4-LEDGER-02" }, Numbers(await QueryAsync("q=" + Uri.EscapeDataString("成员B"))));
        var page2 = await M4DataSupport.SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders?page=2&per_page=10", bearer: admin);
        M4DataSupport.Ok(page2);
        Assert.Empty(page2.Body["orders"]!.AsArray());
        Assert.Equal(1, page2.Body["total_pages"]!.GetValue<int>());
        Assert.False(page2.Body["has_more"]!.GetValue<bool>());
        M4DataSupport.Fail(await M4DataSupport.SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders?page=0", bearer: admin), HttpStatusCode.BadRequest);
        M4DataSupport.Fail(await M4DataSupport.SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders?per_page=15", bearer: admin), HttpStatusCode.BadRequest);
        M4DataSupport.Fail(await M4DataSupport.SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders?limit=101", bearer: admin), HttpStatusCode.BadRequest);
        var legacy = await M4DataSupport.SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders", bearer: admin);
        M4DataSupport.Ok(legacy);
        Assert.Equal(10, legacy.Body["limit"]!.GetValue<int>());
        Assert.Equal(3, legacy.Body["orders"]!.AsArray().Count);
        Assert.Equal(3L, legacy.Body["total"]!.GetValue<long>());
    }
}
