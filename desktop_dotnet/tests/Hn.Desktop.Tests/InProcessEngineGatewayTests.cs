using System.Globalization;
using System.IO;
using System.Text.Json;
using Hn.Core;
using Hn.Core.Duplex;
using Hn.Desktop.Engine;
using Hn.Engine.Client;

namespace Hn.Desktop.Tests;

/// <summary>P1-01b：7 个只读 op 的进程内实现（不 spawn Python）契约/映射测试。</summary>
public class InProcessEngineGatewayTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-desktop-gateway-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task Ping_reports_all_seven_ops_and_current_process()
    {
        using var gateway = EngineGateway.CreateDefault();
        var ping = await gateway.PingAsync();
        Assert.Equal("hn-csharp", ping.Engine);
        Assert.Equal(4, ping.ApiVersion);
        Assert.Equal(Environment.ProcessId, ping.Pid);
        Assert.Equal(
            new[] { "ping", "plan.duplex", "sheets.count", "price.calc", "pdf.inspect", "stack.inspect", "queue.inspect" },
            ping.Ops);
    }

    [Fact]
    public async Task Plan_duplex_matches_core_shape_and_slot_mapping()
    {
        using var gateway = EngineGateway.CreateDefault();
        var result = await gateway.PlanAsync(new PlanDuplexRequest
        {
            Files = new List<PlanFileSpec>
            {
                new() { Label = "five.pdf", Pages = new List<int> { 1, 2, 3, 4, 5 }, Duplex = true },
            },
            Copies = 1,
            First = "odd",
            ReverseSecond = true,
            SecondRotate180 = true,
        });

        Assert.Equal(3, result.SheetCount);
        Assert.Equal(3, result.Sheets.Count);
        Assert.Equal((1, 2), (result.Sheets[0].A, result.Sheets[0].B));
        Assert.Equal((3, 4), (result.Sheets[1].A, result.Sheets[1].B));
        Assert.Equal(5, result.Sheets[2].A);
        Assert.Null(result.Sheets[2].B);
        Assert.All(result.Sheets, s => Assert.True(s.Rot));
        Assert.Equal(new[] { 1, 3, 5 }, result.FirstPass.Select(s => s.Page ?? -1));
        Assert.Equal(new int?[] { null, 4, 2 }, result.SecondPass.Select(s => s.Page));
        Assert.Equal(new[] { 2, 1, 0 }, result.SecondPass.Select(s => s.Sheet));
        Assert.Equal(0, result.BlankSlotsFirst);
        Assert.Equal(1, result.BlankSlotsSecond);
        Assert.Null(result.FilePlans);

        // 与 Core 直接调用逐字段一致（映射不另算）。
        var core = ManualDuplexPlanner.PlanPasses(
            new[] { new FilePlan("five.pdf", new[] { 1, 2, 3, 4, 5 }, true) }, 1, "odd", true, true);
        Assert.Equal(core.SheetCount, result.SheetCount);
        Assert.Equal(core.FirstPass.Select(s => s.Page), result.FirstPass.Select(s => s.Page));
        Assert.Equal(core.SecondPass.Select(s => s.Page), result.SecondPass.Select(s => s.Page));
    }

    [Fact]
    public async Task From_pages_returns_file_plans_and_single_page_simplex_charge()
    {
        using var gateway = EngineGateway.CreateDefault();
        var pages = Enumerable.Range(1, 31).ToList();
        var result = await gateway.PlanAsync(new PlanDuplexRequest
        {
            FromPages = new FromPagesSpec
            {
                Label = "cover31.pdf",
                Pages = pages,
                Duplex = true,
                SimplexPages = new List<int> { 1 },
                SecondRotate = true,
            },
            Copies = 1,
            First = "odd",
            ReverseSecond = true,
            SecondRotate180 = true,
        });
        Assert.NotNull(result.FilePlans);
        Assert.True(result.FilePlans!.Count > 1);
        Assert.Equal(pages, result.FilePlans.SelectMany(p => p.Pages));
        Assert.Equal(16, result.SheetCount);
        Assert.Equal(ManualDuplexPlanner.CountSheets(pages, new[] { 1 }), result.SheetCount);
        Assert.Equal(result.SheetCount, result.Sheets.Count);
    }

    [Fact]
    public async Task Invalid_arguments_map_to_bad_request_not_crash()
    {
        using var gateway = EngineGateway.CreateDefault();
        var both = await Assert.ThrowsAsync<EngineException>(() => gateway.PlanAsync(new PlanDuplexRequest
        {
            FromPages = new FromPagesSpec { Label = "a", Pages = new List<int> { 1, 2 } },
            Files = new List<PlanFileSpec> { new() { Label = "b", Pages = new List<int> { 1 } } },
        }));
        Assert.Equal(EngineErrorCode.BadRequest, both.Code);
        Assert.Contains("args.files", both.Message);

        var first = await Assert.ThrowsAsync<EngineException>(() => gateway.PlanAsync(new PlanDuplexRequest
        {
            Files = new List<PlanFileSpec>(),
            First = "sideways",
        }));
        Assert.Equal(EngineErrorCode.BadRequest, first.Code);
        Assert.Contains("args.first", first.Message);

        var zeroPage = await Assert.ThrowsAsync<EngineException>(() => gateway.PlanAsync(new PlanDuplexRequest
        {
            Files = new List<PlanFileSpec> { new() { Label = "bad", Pages = new List<int> { 0 } } },
        }));
        Assert.Equal(EngineErrorCode.BadRequest, zeroPage.Code);
        Assert.Contains("1-based", zeroPage.Message);
    }

    [Fact]
    public async Task Sheets_count_and_price_calc_match_core()
    {
        using var gateway = EngineGateway.CreateDefault();
        var sheets = await gateway.CountSheetsAsync(new SheetsCountRequest
        {
            Pages = new List<int> { 1, 2, 3, 4, 5 },
            SimplexPages = new List<int> { 1 },
        });
        Assert.Equal(3, sheets.SheetCount);
        Assert.Equal(2, sheets.DuplexSheets);
        Assert.Equal(1, sheets.SingleSheets);

        var price = await gateway.CalcPriceAsync(new PriceRequest
        {
            PageCount = 5,
            Copies = 2,
            Duplex = "on",
            SimplexPrice = 0.2,
            DuplexPrice = 0.3,
            PageRange = "",
            SimplexPages = new List<int>(),
        });
        Assert.Equal(1.6, price.Cost, 6);
        Assert.Equal("(2张×0.30+1张×0.20)×2份", price.Formula);

        var simplex = await gateway.CalcPriceAsync(new PriceRequest
        {
            PageCount = 5, Copies = 1, Duplex = "off", SimplexPrice = 0.2, DuplexPrice = 0.3,
            PageRange = "", SimplexPages = new List<int>(),
        });
        Assert.Equal(1.0, simplex.Cost, 6);
        Assert.Equal("5张×0.20", simplex.Formula);

        var bad = await Assert.ThrowsAsync<EngineException>(() => gateway.CalcPriceAsync(new PriceRequest { PageCount = 1, Duplex = "double" }));
        Assert.Equal(EngineErrorCode.BadRequest, bad.Code);
    }

    private static string WriteManifest(string batchDir, string json)
    {
        Directory.CreateDirectory(batchDir);
        File.WriteAllText(Path.Combine(batchDir, "stack.json"), json);
        return batchDir;
    }

    [Fact]
    public async Task Stack_inspect_reads_manifest_with_taken_and_second_pages()
    {
        var root = TempDir();
        try
        {
            var manifest = """
            {
              "version": 2, "batch_id": "batch_test", "created_at": "",
              "printer": "", "capacity": 40, "warn_after_sec": 600,
              "rotate": true, "first": "odd", "reverse_second": true,
              "tainted": false, "taint_reason": "", "pass2_inflight": {},
              "entries": [
                { "seq": 1, "title": "单1", "order_number": "HN1", "state": "pass1_done",
                  "page_count": 4, "sheet_count": 2, "original_sheet_count": 2,
                  "rotate": true, "created_at": "2026-12-12 13:00:00", "first": "odd",
                  "file_plans": [ { "label": "a.pdf", "pages": [1, 2, 3, 4], "duplex": true } ],
                  "taken_plans": [] },
                { "seq": 2, "title": "单2", "order_number": "", "state": "pass1_done",
                  "page_count": 3, "sheet_count": 0, "original_sheet_count": 3,
                  "rotate": true, "created_at": "2026-12-12 13:01:00", "first": "odd",
                  "file_plans": [ { "label": "b.pdf", "pages": [1, 2, 3], "duplex": false } ],
                  "taken_plans": [0] }
              ]
            }
            """;
            WriteManifest(Path.Combine(root, "batch_test"), manifest);
            using var gateway = EngineGateway.CreateDefault();
            var result = await gateway.InspectStackAsync(root);
            Assert.True(result.HasBatch);
            Assert.Equal("batch_test", result.BatchId);
            Assert.Equal(40, result.Capacity);
            Assert.Equal(600, result.WarnAfterSec);
            Assert.Equal(2, result.EntryCount);
            Assert.Equal(2, result.TotalSheets);
            Assert.Equal(2, result.PresentSheetCount);
            Assert.Equal(5, result.OriginalSheetCount);
            Assert.Equal(3, result.TakenSheetCount);
            Assert.Equal(38, result.Remaining);
            Assert.False(result.Tainted);

            var e1 = result.Entries[0];
            Assert.Equal("HN1", e1.OrderNumber);
            Assert.Equal(new[] { 4, 2 }, e1.FilePlans[0].SecondPages.Select(p => p ?? -1));
            Assert.False(e1.FilePlans[0].Taken);
            Assert.False(e1.FilePlans[0].SecondBlank);
            Assert.Null(e1.FilePlans[0].SecondRotate);

            var e2 = result.Entries[1];
            Assert.Equal(new[] { 0 }, e2.TakenPlans);
            Assert.True(e2.FilePlans[0].Taken);
            Assert.True(e2.FilePlans[0].SecondBlank);
            Assert.All(e2.FilePlans[0].SecondPages, p => Assert.Null(p));
            Assert.Equal(0, e2.PresentSheets);
            Assert.Equal(3, e2.OriginalSheets);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Stack_inspect_marks_mismatched_or_bad_taken_manifest_tainted()
    {
        var root = TempDir();
        try
        {
            const string manifest = """
            {
              "capacity": 40, "warn_after_sec": 600, "rotate": true, "first": "odd",
              "entries": [
                { "seq": 7, "sheet_count": 3, "original_sheet_count": 3, "state": "pass1_done",
                  "file_plans": [ { "label": "a.pdf", "pages": [1, 2, 3, 4], "duplex": true } ],
                  "taken_plans": [0, 99] }
              ]
            }
            """;
            WriteManifest(Path.Combine(root, "b1"), manifest);
            using var gateway = EngineGateway.CreateDefault();
            var result = await gateway.InspectStackAsync(root);
            Assert.True(result.HasBatch);
            Assert.True(result.Tainted);
            Assert.Contains("非法/越界项", result.TaintReason);
            Assert.Contains("纸张数与页序不一致", result.TaintReason);
            Assert.Equal(new[] { 0 }, result.Entries[0].TakenPlans);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Stack_inspect_missing_root_is_empty_defaults_without_creating_directory()
    {
        var root = Path.Combine(Path.GetTempPath(), "hn-missing-stack-" + Guid.NewGuid().ToString("N"));
        using var gateway = EngineGateway.CreateDefault();
        var result = await gateway.InspectStackAsync(root);
        Assert.False(result.HasBatch);
        Assert.Equal(90, result.Capacity);
        Assert.Equal(1800, result.WarnAfterSec);
        Assert.Equal(90, result.Remaining);
        Assert.Empty(result.Entries);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task Queue_inspect_sorts_filters_and_truncates_like_engine()
    {
        var root = TempDir();
        try
        {
            var path = Path.Combine(root, "print_config.json");
            var queue = new List<object>();
            for (var i = 1; i <= 205; i++)
            {
                queue.Add(new
                {
                    id = 206 - i,
                    tab = $"tab-{i}",
                    created = i,
                    resume = i % 2 == 0,
                    jobs = new[]
                    {
                        new { display_name = $"f{i}.pdf", page_count = i, copies = 1, page_range = "", duplex = "on" },
                    },
                });
            }

            queue.Add(new { id = 1, tab = "empty", jobs = Array.Empty<object>() });
            queue.Add(new
            {
                id = 0, tab = "nil-resume", created = 0.0, resume = (bool?)null,
                jobs = new[]
                {
                    new { display_name = "", file_path = "C:\\x\\fallback.pdf", page_count = -2, copies = -1, duplex = "" },
                },
            });
            File.WriteAllText(path, JsonSerializer.Serialize(new { duplex_stack_mode = true, print_queue = queue }));

            using var gateway = EngineGateway.CreateDefault();
            var result = await gateway.InspectQueueAsync(path);
            Assert.True(result.Exists);
            Assert.True(result.Readable);
            Assert.Null(result.Error);
            Assert.True(result.StackMode);
            Assert.Equal(206, result.Count);
            Assert.True(result.Truncated);
            Assert.Equal(200, result.Items.Count);
            Assert.True(result.HasQueue);
            Assert.Equal(0, result.Items[0].Id);
            Assert.Equal(0.0, result.Items[0].Created);
            Assert.False(result.Items[0].Resume);
            Assert.Equal("fallback.pdf", result.Items[0].Jobs[0].Label);
            Assert.Equal(0, result.Items[0].Jobs[0].PageCount);
            Assert.Equal(1, result.Items[0].Jobs[0].Copies);
            Assert.Equal("on", result.Items[0].Jobs[0].Duplex);
            Assert.Equal(1, result.Items[1].Id);
            Assert.Equal(205.0, result.Items[1].Created);
            Assert.False(result.Items[1].Resume);
            Assert.True(result.Items[1].Id < result.Items[2].Id || result.Items[1].Created < result.Items[2].Created);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Queue_inspect_missing_bad_json_and_relative_path_behave()
    {
        var root = TempDir();
        try
        {
            using var gateway = EngineGateway.CreateDefault();
            var missing = await gateway.InspectQueueAsync(Path.Combine(root, "absent.json"));
            Assert.False(missing.Exists);
            Assert.False(missing.Readable);
            Assert.False(missing.HasQueue);

            var badPath = Path.Combine(root, "bad.json");
            File.WriteAllText(badPath, "{ not json");
            var bad = await gateway.InspectQueueAsync(badPath);
            Assert.True(bad.Exists);
            Assert.False(bad.Readable);
            Assert.NotNull(bad.Error);

            var notObject = Path.Combine(root, "array.json");
            File.WriteAllText(notObject, "[1,2,3]");
            var array = await gateway.InspectQueueAsync(notObject);
            Assert.True(array.Readable);
            Assert.Equal("config root is not an object", array.Error);

            var ex = await Assert.ThrowsAsync<EngineException>(() => gateway.InspectQueueAsync("relative.json"));
            Assert.Equal(EngineErrorCode.BadRequest, ex.Code);
            Assert.Contains("args.configPath", ex.Message);

            var stackEx = await Assert.ThrowsAsync<EngineException>(() => gateway.InspectStackAsync("relative-root"));
            Assert.Equal(EngineErrorCode.BadRequest, stackEx.Code);
            Assert.Contains("args.storeRoot", stackEx.Message);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Pdf_inspect_via_gateway_maps_items_and_codes()
    {
        using var gateway = EngineGateway.CreateDefault();
        var result = await gateway.InspectPdfAsync(new[] { Fixture("mixed_sizes.pdf"), Path.Combine(Path.GetTempPath(), "nope-" + Guid.NewGuid().ToString("N") + ".pdf") });
        Assert.Equal(2, result.Items.Count);
        Assert.Equal(3, result.Items[0].Pages);
        Assert.Equal(new[] { 2 }, result.Items[0].LandscapePages);
        Assert.Null(result.Items[0].Error);
        Assert.Equal("NOT_FOUND", result.Items[1].Error?.Code);

        var cached = await gateway.InspectPdfAsync(new[] { Fixture("mixed_sizes.pdf") });
        Assert.Equal(3, cached.Items[0].Pages);
        Assert.True(gateway.InspectCacheHits >= 1);
        Assert.True(gateway.InspectCacheCount >= 1);
        gateway.ClearInspectCache();
        Assert.Equal(0, gateway.InspectCacheCount);
    }

    [Fact]
    public async Task Fault_injected_gateway_surfaces_engine_not_found_without_hanging()
    {
        using var gateway = EngineGateway.CreateForMissingEngineForTest();
        var plan = await Assert.ThrowsAsync<EngineException>(() => gateway.PlanAsync(new PlanDuplexRequest()));
        Assert.Equal(EngineErrorCode.EngineNotFound, plan.Code);
        var ping = await Assert.ThrowsAsync<EngineException>(() => gateway.PingAsync());
        Assert.Equal(EngineErrorCode.EngineNotFound, ping.Code);
    }
}
