using System.Text.Json.Nodes;
using Hn.PrintWatch;

namespace Hn.Integration.Tests;

public class ExternalPrintRulesTests
{
    [Fact]
    public void Normalize_enforces_single_page_hard_gate_and_whitelist_defaults()
    {
        var one = ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 1, Duplex = "on", Copies = 0, Color = 9, Status = "bogus", ManualStatus = "bogus", ManualType = "bogus", ManualOwner = "  张三  ", JobId = -5 });
        Assert.Equal("off", one.Duplex);
        Assert.Equal(1, one.Copies);
        Assert.Equal(ExternalPrintConstants.ColorUnknown, one.Color);
        Assert.Equal(ExternalPrintConstants.StatusNew, one.Status);
        Assert.Equal("", one.ManualStatus);
        Assert.Equal("", one.ManualType);
        Assert.Equal("张三", one.ManualOwner);
        Assert.Equal(0, one.JobId);

        var two = ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 2, Duplex = "ON", PagesSource = "auto", Color = ExternalPrintConstants.ColorColor, Status = "confirmed", ManualStatus = "sent", ManualType = "self" });
        Assert.Equal("on", two.Duplex);
        Assert.Equal("auto", two.PagesSource);
        Assert.Equal(ExternalPrintConstants.ColorColor, two.Color);
        Assert.Equal("confirmed", two.Status);
        Assert.Equal("sent", two.ManualStatus);
        Assert.Equal("self", two.ManualType);

        var unknown = ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 5, Duplex = "weird", PagesSource = "weird", Status = "sent" });
        Assert.Equal("", unknown.Duplex);
        Assert.Equal(ExternalPrintConstants.SourceUnknown, unknown.PagesSource);
        Assert.Equal(ExternalPrintConstants.StatusNew, unknown.Status);
    }

    [Fact]
    public void AmountFor_matches_single_and_duplex_paper_pricing_and_returns_null_when_ambiguous()
    {
        var simplex = ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 10, Duplex = "off", Copies = 1 });
        Assert.Equal(2.00, ExternalPrintRules.AmountFor(simplex, 0.20, 0.30));
        var duplex = ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 10, Duplex = "on", Copies = 1 });
        Assert.Equal(1.50, ExternalPrintRules.AmountFor(duplex, 0.20, 0.30));
        var odd = ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 5, Duplex = "on", Copies = 1 });
        Assert.Equal(0.80, ExternalPrintRules.AmountFor(odd, 0.20, 0.30));
        var copies = ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 3, Duplex = "on", Copies = 2 });
        Assert.Equal(1.00, ExternalPrintRules.AmountFor(copies, 0.20, 0.30));
        var singleOn = ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 1, Duplex = "on" });
        Assert.Equal("off", singleOn.Duplex);
        Assert.Equal(0.20, ExternalPrintRules.AmountFor(singleOn, 0.20, 0.30));

        Assert.Null(ExternalPrintRules.AmountFor(ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 0, Duplex = "on" }), 0.2, 0.3));
        Assert.Null(ExternalPrintRules.AmountFor(ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 5, Duplex = "" }), 0.2, 0.3));
        Assert.Null(ExternalPrintRules.AmountFor(null, 0.2, 0.3));
    }

    [Fact]
    public void Simplex_pages_are_charged_as_single_sided_sheets_with_ranges_and_dirty_tokens_ignored()
    {
        Assert.Equal(new HashSet<int> { 1, 3, 4, 5 }, ExternalPrintRules.ParseSimplexPages("1,3-5,3,99,x,5-3", 6));
        Assert.Equal(new HashSet<int>(), ExternalPrintRules.ParseSimplexPages("", 5));
        Assert.Equal(new HashSet<int>(), ExternalPrintRules.ParseSimplexPages("1", 0));

        var mixed = ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 5, Duplex = "on", SimplexPages = "1", Copies = 1 });
        Assert.Equal(0.80, ExternalPrintRules.AmountFor(mixed, 0.20, 0.30)); // 剩余 2,3 / 4,5 => 2 张双面
        var complex = ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 6, Duplex = "on", SimplexPages = "1,3-4", Copies = 1 });
        Assert.Equal(1.10, ExternalPrintRules.AmountFor(complex, 0.20, 0.30)); // 1 张双面 + 4 张单面
        var copies = ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 6, Duplex = "on", SimplexPages = "1,3-4", Copies = 2 });
        Assert.Equal(2.20, ExternalPrintRules.AmountFor(copies, 0.20, 0.30));
        var off = ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 6, Duplex = "off", SimplexPages = "1,3-4", Copies = 1 });
        Assert.Equal(1.20, ExternalPrintRules.AmountFor(off, 0.20, 0.30));
    }

    [Fact]
    public void AutoConfirmable_requires_pages_and_known_duplex_and_rounding_is_two_decimals()
    {
        Assert.True(ExternalPrintRules.AutoConfirmable(new ExternalPrintRecord { Pages = 2, Duplex = "on" }));
        // 对齐 print_watch.normalize_duplex：pages==1 只有 on→off；页数未知(0)与 duplex 未知保持 unknown，不猜
        Assert.Equal("off", ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 1, Duplex = "on" }).Duplex);
        Assert.True(ExternalPrintRules.AutoConfirmable(ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 1, Duplex = "on" })));
        Assert.Equal("", ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 1, Duplex = "" }).Duplex);
        Assert.Equal("on", ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 0, Duplex = "on" }).Duplex);
        Assert.False(ExternalPrintRules.AutoConfirmable(ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 1, Duplex = "" })));
        Assert.False(ExternalPrintRules.AutoConfirmable(new ExternalPrintRecord { Pages = 1, Duplex = "" }));
        Assert.False(ExternalPrintRules.AutoConfirmable(new ExternalPrintRecord { Pages = 2, Duplex = "" }));
        Assert.False(ExternalPrintRules.AutoConfirmable(new ExternalPrintRecord { Pages = 0, Duplex = "off" }));
        Assert.False(ExternalPrintRules.AutoConfirmable(null));

        var record = ExternalPrintRules.Normalize(new ExternalPrintRecord { Pages = 3, Duplex = "on" });
        Assert.Equal(0.65, ExternalPrintRules.AmountFor(record, 0.25, 0.40)); // 1 张双面 0.40 + 1 张单面 0.25
    }

    [Fact]
    public void TryFromJson_parses_fields_is_tolerant_and_normalizes_dirty_ledger_rows()
    {
        var valid = JsonNode.Parse("""
        {"job_id":"7","printer":"TEST-Printer","document":"TEST.docx","user":"TEST-User","pages":"3","pages_source":"confirmed","duplex":"on","simplex_pages":"2","color":2,"copies":"2","size_bytes":"12345","detected_at":"2026-12-21 10:00:00","submitted":1766282400,"printer_virtual":0,"status":"confirmed","manual_status":"sent","manual_status_by":"TEST","manual_status_at":"2026-12-21 10:01:00","manual_owner":" TEST ","manual_type":"receive","unknown_field":"kept-ignored"}
        """);
        var record = ExternalPrintRules.TryFromJson(valid);
        Assert.NotNull(record);
        Assert.Equal(7, record!.JobId);
        Assert.Equal("TEST-Printer", record.Printer);
        Assert.Equal(3, record.Pages);
        Assert.Equal("confirmed", record.PagesSource);
        Assert.Equal("on", record.Duplex);
        Assert.Equal("2", record.SimplexPages);
        Assert.Equal(2, record.Color);
        Assert.Equal(2, record.Copies);
        Assert.Equal(12345, record.SizeBytes);
        Assert.Equal(1766282400, record.Submitted);
        Assert.Equal("confirmed", record.Status);
        Assert.Equal("sent", record.ManualStatus);
        Assert.Equal("TEST", record.ManualOwner);
        Assert.Equal("receive", record.ManualType);

        var dirty = ExternalPrintRules.TryFromJson(JsonNode.Parse("{\"job_id\":-2,\"pages\":1,\"duplex\":\"on\",\"copies\":0,\"pages_source\":\"x\",\"color\":9,\"status\":\"x\",\"manual_status\":\"x\",\"manual_type\":\"x\"}"));
        Assert.NotNull(dirty);
        Assert.Equal(0, dirty!.JobId);
        Assert.Equal("off", dirty.Duplex);
        Assert.Equal(1, dirty.Copies);
        Assert.Equal(ExternalPrintConstants.SourceUnknown, dirty.PagesSource);
        Assert.Null(ExternalPrintRules.TryFromJson(JsonNode.Parse("[1,2]")));
        Assert.Null(ExternalPrintRules.TryFromJson(null));
    }
}
