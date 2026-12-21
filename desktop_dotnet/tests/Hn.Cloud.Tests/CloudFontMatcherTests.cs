using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudFontMatcherTests
{
    private static JsonObject Catalog(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Alias_family_full_name_ps_name_map_to_available_fonts_and_dedupe_by_key()
    {
        var catalog = Catalog("""
        {"fonts":[
          {"id":"f1","family":"思源黑体","full_name":"思源黑体 Regular","ps_name":"SourceHanSansSC-Regular","aliases":["Source Han Sans SC"],"status":"available"}
        ],"wants":[]}
        """);
        var matches = CloudFontMatcher.Match(new[] { "Source Han Sans SC", " 思源黑体 ", "思源黑体", "", null, "思源黑体 Regular" }, catalog);
        Assert.Equal(3, matches.Count);
        Assert.Equal("Source Han Sans SC", matches[0].Raw);
        Assert.Equal("available", matches[0].Status);
        Assert.True(matches[0].Installable);
        Assert.Equal("f1", matches[0].Font!["id"]!.GetValue<string>());
        Assert.Equal("名字对得上，可一键安装", matches[0].Reason);
        Assert.Equal("sourcehansanssc", matches[0].Key);
        Assert.Equal("思源黑体", matches[1].Key);
        Assert.Equal("f1", matches[1].Font!["id"]!.GetValue<string>());
        Assert.Equal("f1", matches[2].Font!["id"]!.GetValue<string>());
        Assert.Equal("思源黑体regular", matches[2].Key);
    }

    [Fact]
    public void Candidates_and_status_rank_pick_best_font_and_subset_or_mismatch_are_never_installable()
    {
        var catalog = Catalog("""
        {"fonts":[
          {"id":"subset1","family":"Times New Roman","aliases":["timesnewromanps"],"status":"subset"},
          {"id":"good1","family":"Times New Roman","ps_name":"TimesNewRoman","status":"available"},
          {"id":"sub2","family":"Mystery Subset","ps_name":"MysterySubset-Bold","status":"subset","glyphs":12},
          {"id":"subzero","family":"Zero Glyph","ps_name":"ZeroGlyph","status":"subset","glyphs":0},
          {"id":"mis1","family":"Bitstream Vera Sans","aliases":["ArialMT"],"status":"mismatch"}
        ],"wants":[]}
        """);
        var matches = CloudFontMatcher.Match(new[] { "TimesNewRomanPS-BoldMT", "MysterySubset-Bold", "ZeroGlyph", "ArialMT", "NoSuchFont" }, catalog);
        Assert.Equal(5, matches.Count);
        Assert.Equal("available", matches[0].Status);
        Assert.Equal("good1", matches[0].Font!["id"]!.GetValue<string>());

        Assert.Equal("subset", matches[1].Status);
        Assert.Equal("sub2", matches[1].Font!["id"]!.GetValue<string>());
        Assert.False(matches[1].Installable);
        Assert.Contains("只有 12 个字形", matches[1].Reason);

        Assert.Equal("subset", matches[2].Status);
        Assert.False(matches[2].Installable);
        Assert.Equal("只有子集，装了可能仍缺字", matches[2].Reason);

        Assert.Equal("mismatch", matches[3].Status);
        Assert.False(matches[3].Installable);
        Assert.Equal("名字对不上（实为 Bitstream Vera Sans），装上也救不了", matches[3].Reason);

        Assert.Equal("missing", matches[4].Status);
        Assert.Null(matches[4].Font);
        Assert.False(matches[4].Installable);
        Assert.Equal("云端还没有", matches[4].Reason);
    }

    [Fact]
    public void Wants_fallback_resolves_available_by_font_id_and_handles_exempt_unfixable_and_reported_missing()
    {
        var catalog = Catalog("""
        {"fonts":[
          {"id":"font-9","family":"Custom Font","status":"available"}
        ],"wants":[
          {"key":"customfont","status":"available","font_id":"font-9"},
          {"key":"aptos","status":"exempt"},
          {"key":"brokenfont","status":"unfixable"},
          {"key":"pendingfont","status":"missing"},
          {"key":"danglingfont","status":"available","font_id":"gone"}
        ]}
        """);
        var matches = CloudFontMatcher.Match(new[] { "CustomFont", "Aptos", "BrokenFont", "PendingFont", "DanglingFont" }, catalog);
        Assert.Equal(5, matches.Count);

        Assert.Equal("available", matches[0].Status);
        Assert.True(matches[0].Installable);
        Assert.Equal("font-9", matches[0].Font!["id"]!.GetValue<string>());

        Assert.Equal("exempt", matches[1].Status);
        Assert.False(matches[1].Installable);
        Assert.Null(matches[1].Font);
        Assert.Equal("Word 云字体，不需要安装", matches[1].Reason);

        Assert.Equal("unfixable", matches[2].Status);
        Assert.False(matches[2].Installable);
        Assert.Equal("云端标记为无法修复", matches[2].Reason);

        Assert.Equal("missing", matches[3].Status);
        Assert.Contains("已上报", matches[3].Reason);
        Assert.Equal("missing", matches[4].Status);
        Assert.Equal("云端还没有，已上报（等别的设备装上）", matches[4].Reason);
    }

    [Fact]
    public void Aliases_may_be_json_string_and_ok_status_is_available_while_bad_catalogs_are_tolerated()
    {
        var catalog = Catalog("""
        {"fonts":[
          {"id":"f-json","family":"旧名字体","aliases":"[\"Old Alias\"]","status":"ok"}
        ],"wants":[]}
        """);
        var matches = CloudFontMatcher.Match(new[] { "Old Alias" }, catalog);
        var hit = Assert.Single(matches);
        Assert.Equal("available", hit.Status);
        Assert.True(hit.Installable);
        Assert.Equal("f-json", hit.Font!["id"]!.GetValue<string>());

        Assert.Empty(CloudFontMatcher.Match(Array.Empty<string?>(), catalog));
        Assert.Empty(CloudFontMatcher.Match(null, catalog));
        var empty = CloudFontMatcher.Match(new[] { "黑体" }, null);
        var missing = Assert.Single(empty);
        Assert.Equal("missing", missing.Status);
        Assert.Equal("云端还没有", missing.Reason);
        Assert.Empty(CloudFontMatcher.Match(new[] { " ", "" }, null));
    }

    [Fact]
    public void Equal_rank_keeps_first_font_and_raw_is_trimmed_while_key_is_normalized()
    {
        var catalog = Catalog("""
        {"fonts":[
          {"id":"first","family":"Same Font","status":"available"},
          {"id":"second","family":"Same Font","status":"available"}
        ],"wants":[]}
        """);
        var matches = CloudFontMatcher.Match(new[] { "  Same   Font  ", "samefont", "SAME FONT" }, catalog);
        var hit = Assert.Single(matches);
        Assert.Equal("Same   Font", hit.Raw);
        Assert.Equal("samefont", hit.Key);
        Assert.Equal("first", hit.Font!["id"]!.GetValue<string>());
    }
}
