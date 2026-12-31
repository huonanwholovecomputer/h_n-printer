using System.Text.Json.Nodes;
using Hn.Core.Presentation;

namespace Hn.Core.Tests.Presentation;

public class PptOptionsTests
{
    [Fact]
    public void Default_options_match_python_defaults()
    {
        var d = PptLayoutOptions.Default;
        Assert.Equal("slides", d.Layout);
        Assert.Equal(4, d.SlidesPerPage);
        Assert.Equal("horizontal", d.HandoutOrder);
        Assert.Equal("auto", d.HandoutOrientation);
        Assert.False(d.FrameSlides);
        Assert.False(d.PrintHidden);
        Assert.Equal(new[] { "slides", "handouts", "notes", "outline" }, PptOptions.Layouts);
        Assert.Equal(new[] { 1, 2, 3, 4, 6, 9 }, PptOptions.SlidesPerPageChoices);
        Assert.Equal(new[] { "horizontal", "vertical" }, PptOptions.HandoutOrders);
        Assert.Equal(new[] { "auto", "portrait", "landscape" }, PptOptions.HandoutOrientations);
    }

    [Fact]
    public void Normalize_clamps_invalid_fields_and_trims_enums()
    {
        var raw = new PptLayoutOptions
        {
            Layout = "  HANDOUTS ",
            SlidesPerPage = 5,
            HandoutOrder = "diagonal",
            HandoutOrientation = "sideways",
            FrameSlides = true,
            PrintHidden = true,
        };
        var norm = PptOptions.Normalize(raw);
        Assert.Equal("handouts", norm.Layout);
        Assert.Equal(4, norm.SlidesPerPage);
        Assert.Equal("horizontal", norm.HandoutOrder);
        Assert.Equal("auto", norm.HandoutOrientation);
        Assert.True(norm.FrameSlides);
        Assert.True(norm.PrintHidden);
        Assert.Equal(PptLayoutOptions.Default, PptOptions.Normalize(null));
    }

    [Fact]
    public void ToJson_has_exactly_six_snake_case_keys()
    {
        var json = PptOptions.ToJson(PptOptions.Normalize(new PptLayoutOptions
        {
            Layout = "handouts",
            SlidesPerPage = 6,
            HandoutOrder = "vertical",
            HandoutOrientation = "landscape",
            FrameSlides = true,
            PrintHidden = true,
        }));
        Assert.Equal(6, json.Count);
        Assert.Equal("handouts", json["layout"]!.GetValue<string>());
        Assert.Equal(6, json["slides_per_page"]!.GetValue<int>());
        Assert.Equal("vertical", json["handout_order"]!.GetValue<string>());
        Assert.Equal("landscape", json["handout_orientation"]!.GetValue<string>());
        Assert.True(json["frame_slides"]!.GetValue<bool>());
        Assert.True(json["print_hidden"]!.GetValue<bool>());
        Assert.Equal(new[]
        {
            "layout", "slides_per_page", "handout_order", "handout_orientation", "frame_slides", "print_hidden",
        }, json.Select(kv => kv.Key));
    }

    [Fact]
    public void FromJson_object_null_empty_and_nonempty()
    {
        Assert.Null(PptOptions.FromJson((JsonObject?)null));
        Assert.Null(PptOptions.FromJson(new JsonObject()));

        var parsed = PptOptions.FromJson(new JsonObject
        {
            ["layout"] = "handouts",
            ["slides_per_page"] = 6,
            ["handout_order"] = "vertical",
            ["bogus"] = 1,
        });
        Assert.NotNull(parsed);
        Assert.Equal("handouts", parsed!.Layout);
        Assert.Equal(6, parsed.SlidesPerPage);
        Assert.Equal("vertical", parsed.HandoutOrder);
        Assert.Equal("auto", parsed.HandoutOrientation);
        Assert.False(parsed.FrameSlides);
        Assert.False(parsed.PrintHidden);
    }

    [Theory]
    [InlineData("weird", "slides")]
    [InlineData("", "slides")]
    [InlineData(null, "slides")]
    [InlineData(123, "slides")]
    [InlineData(false, "slides")]
    [InlineData(" NOTES ", "notes")]
    public void FromJson_layout_tolerates_bad_values(object? value, string expected)
    {
        var raw = new JsonObject();
        if (value is not null)
        {
            raw["layout"] = JsonValue.Create(value);
        }
        else
        {
            raw["layout"] = null;
        }

        var parsed = PptOptions.FromJson(raw)!;
        Assert.Equal(expected, parsed.Layout);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(4, 4)]
    [InlineData(6, 6)]
    [InlineData(9, 9)]
    [InlineData(5, 4)]
    [InlineData(7, 4)]
    [InlineData(0, 4)]
    [InlineData(-1, 4)]
    [InlineData(4.9, 4)]
    [InlineData(" 6 ", 6)]
    [InlineData("+2", 2)]
    [InlineData("4.0", 4)]
    [InlineData("abc", 4)]
    [InlineData(true, 1)]
    [InlineData(false, 4)]
    [InlineData(null, 4)]
    public void FromJson_slides_per_page_matches_python_int_semantics(object? raw, int expected)
    {
        var obj = new JsonObject();
        if (raw is int i) obj["slides_per_page"] = i;
        else if (raw is double d) obj["slides_per_page"] = d;
        else if (raw is string s) obj["slides_per_page"] = s;
        else if (raw is bool b) obj["slides_per_page"] = b;
        else obj["slides_per_page"] = null;

        Assert.Equal(expected, PptOptions.FromJson(obj)!.SlidesPerPage);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(2, true)]
    [InlineData("true", true)]
    [InlineData(" TRUE ", true)]
    [InlineData("yes", true)]
    [InlineData("on", true)]
    [InlineData("1", true)]
    [InlineData("是", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("no", false)]
    [InlineData("off", false)]
    [InlineData("否", false)]
    [InlineData("", false)]
    [InlineData("garbage", false)]
    [InlineData(null, false)]
    public void FromJson_bool_string_coercion(object? raw, bool expected)
    {
        var obj = new JsonObject
        {
            ["frame_slides"] = raw is null ? null : JsonValue.Create(raw),
            ["print_hidden"] = raw is null ? null : JsonValue.Create(raw),
        };
        var parsed = PptOptions.FromJson(obj)!;
        Assert.Equal(expected, parsed.FrameSlides);
        Assert.Equal(expected, parsed.PrintHidden);
    }

    [Fact]
    public void FromJson_ignores_unknown_keys_and_bad_handout_enums()
    {
        var parsed = PptOptions.FromJson(new JsonObject
        {
            ["layout"] = "handouts",
            ["handout_order"] = "diagonal",
            ["handout_orientation"] = "upside-down",
            ["frame_slides"] = "yes",
            ["print_hidden"] = "off",
            ["bogus"] = new JsonObject { ["nested"] = 1 },
        })!;
        Assert.Equal("handouts", parsed.Layout);
        Assert.Equal("horizontal", parsed.HandoutOrder);
        Assert.Equal("auto", parsed.HandoutOrientation);
        Assert.True(parsed.FrameSlides);
        Assert.False(parsed.PrintHidden);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"slides\"")]
    [InlineData("{not json")]
    public void FromJson_string_empty_or_invalid_returns_default(string? json)
    {
        Assert.Equal(PptLayoutOptions.Default, PptOptions.FromJson(json));
    }

    [Fact]
    public void FromJson_string_parses_partial_and_ignores_unknown_keys()
    {
        var parsed = PptOptions.FromJson("{\"layout\":\"handouts\",\"slides_per_page\":\"6\",\"bogus\":1}");
        Assert.Equal("handouts", parsed.Layout);
        Assert.Equal(6, parsed.SlidesPerPage);
        Assert.Equal("horizontal", parsed.HandoutOrder);
    }

    [Fact]
    public void Effective_json_is_sparse_per_layout()
    {
        Assert.Equal(
            "{\"layout\":\"slides\",\"frame_slides\":false,\"print_hidden\":false}",
            PptOptions.ToEffectiveJson(null).ToJsonString());
        Assert.Equal(
            "{\"layout\":\"outline\"}",
            PptOptions.ToEffectiveJson(new PptLayoutOptions { Layout = "outline", FrameSlides = true }).ToJsonString());
        Assert.Equal(
            "{\"layout\":\"handouts\",\"slides_per_page\":4,\"handout_order\":\"horizontal\",\"frame_slides\":false,\"print_hidden\":false}",
            PptOptions.ToEffectiveJson(new PptLayoutOptions { Layout = "handouts" }).ToJsonString());
        Assert.Equal(
            "{\"layout\":\"handouts\",\"slides_per_page\":4,\"handout_order\":\"horizontal\",\"handout_orientation\":\"portrait\",\"frame_slides\":false,\"print_hidden\":false}",
            PptOptions.ToEffectiveJson(new PptLayoutOptions
            {
                Layout = "handouts",
                HandoutOrientation = "portrait",
            }).ToJsonString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    public void Signature_default_is_empty(string? json)
    {
        Assert.Equal(string.Empty, PptOptions.Signature(PptOptions.FromJson(json)));
        Assert.Equal(string.Empty, PptOptions.Signature(PptOptions.Normalize(null)));
        Assert.Equal(string.Empty, PptOptions.Signature(new PptLayoutOptions()));
        Assert.Equal(string.Empty, PptOptions.Signature(PptOptions.FromJson("{\"layout\":\"slides\",\"slides_per_page\":9,\"handout_order\":\"vertical\"}")));
    }

    [Theory]
    [InlineData("{\"layout\":\"handouts\",\"slides_per_page\":4}", "8367d9e3")]
    [InlineData("{\"layout\":\"handouts\",\"slides_per_page\":6}", "2dcf1ef7")]
    [InlineData("{\"layout\":\"handouts\",\"slides_per_page\":4,\"handout_order\":\"vertical\"}", "1dafaa0a")]
    [InlineData("{\"layout\":\"notes\"}", "70b6d1d0")]
    [InlineData("{\"layout\":\"outline\"}", "54bd923b")]
    [InlineData("{\"frame_slides\":true}", "ed704659")]
    [InlineData("{\"print_hidden\":true}", "576589b4")]
    [InlineData("{\"layout\":\"handouts\",\"slides_per_page\":2,\"handout_orientation\":\"portrait\"}", "87c1724d")]
    [InlineData("{\"layout\":\"handouts\",\"slides_per_page\":2,\"handout_orientation\":\"landscape\"}", "1c66bebd")]
    [InlineData("{\"layout\":\"notes\",\"handout_orientation\":\"landscape\"}", "362230f7")]
    [InlineData("{\"layout\":\"handouts\",\"slides_per_page\":4,\"handout_order\":\"vertical\",\"frame_slides\":true,\"print_hidden\":true}", "792795c9")]
    public void Signature_hashes_match_python_reference(string json, string expected)
    {
        Assert.Equal(expected, PptOptions.Signature(PptOptions.FromJson(json)));
    }

    [Fact]
    public void Signature_distinguishes_handout_counts_order_and_layouts()
    {
        var h4 = PptOptions.Signature(new PptLayoutOptions { Layout = "handouts", SlidesPerPage = 4 });
        var h6 = PptOptions.Signature(new PptLayoutOptions { Layout = "handouts", SlidesPerPage = 6 });
        var h4v = PptOptions.Signature(new PptLayoutOptions { Layout = "handouts", SlidesPerPage = 4, HandoutOrder = "vertical" });
        Assert.NotEqual(h4, h6);
        Assert.NotEqual(h4, h4v);

        // outline 不看 frame_slides / print_hidden，notes 也忽略 slides_per_page/order。
        Assert.Equal(
            PptOptions.Signature(new PptLayoutOptions { Layout = "outline" }),
            PptOptions.Signature(new PptLayoutOptions { Layout = "outline", FrameSlides = true, PrintHidden = true }));
        Assert.Equal(
            PptOptions.Signature(new PptLayoutOptions { Layout = "notes" }),
            PptOptions.Signature(new PptLayoutOptions { Layout = "notes", SlidesPerPage = 9, HandoutOrder = "vertical" }));
    }

    [Fact]
    public void CacheKey_matches_python_examples()
    {
        Assert.Equal("", PptOptions.CacheKey("", "", "powerpoint", null));
        Assert.Equal("", PptOptions.CacheKey("   ", "landscape", "wps", null));
        Assert.Equal("abc_pptpp", PptOptions.CacheKey("abc", "", "powerpoint", null));
        Assert.Equal("abc_pptwps", PptOptions.CacheKey("abc", "", "wps", new PptLayoutOptions()));
        Assert.Equal("abc_landscape_pptlo", PptOptions.CacheKey("abc", "landscape", "libreoffice", null));
        Assert.Equal("abc_portrait_pptpp", PptOptions.CacheKey("abc", "portrait", "powerpoint", null));
        Assert.Equal("abc_pptpp", PptOptions.CacheKey("abc", "auto", "powerpoint", null));
        Assert.Equal("abc_landscape_pptpp_o8367d9e3",
            PptOptions.CacheKey("abc", "landscape", "powerpoint", new PptLayoutOptions { Layout = "handouts", SlidesPerPage = 4 }));
        Assert.Equal("abc_landscape_pptpp_o2dcf1ef7",
            PptOptions.CacheKey("abc", "landscape", "powerpoint", new PptLayoutOptions { Layout = "handouts", SlidesPerPage = 6 }));
        Assert.Equal("abc_pptpp", PptOptions.CacheKey(" abc ", "", "powerpoint", null));
        // 未知引擎不加 tag；slides 下 spp/order 不进签名。
        Assert.Equal("abc_o8367d9e3", PptOptions.CacheKey("abc", "", "unknown",
            new PptLayoutOptions { Layout = "handouts", SlidesPerPage = 4 }));
        Assert.Equal("abc", PptOptions.CacheKey("abc", "", "", new PptLayoutOptions())!);
        Assert.Equal("abc_pptpp",
            PptOptions.CacheKey("abc", "", "powerpoint", new PptLayoutOptions { Layout = "slides", SlidesPerPage = 9, HandoutOrder = "vertical" }));
    }

    [Fact]
    public void Describe_matches_python_examples()
    {
        Assert.Equal("默认（每页 1 张幻灯片）", PptOptions.Describe(null));
        Assert.Equal("幻灯片（每页 1 张）", PptOptions.Describe(new PptLayoutOptions()));
        Assert.Equal("讲义（每页多张） / 每页 4 张 / 水平",
            PptOptions.Describe(new PptLayoutOptions { Layout = "handouts", SlidesPerPage = 4 }));
        Assert.Equal("讲义（每页多张） / 每页 4 张 / 水平 / 幻灯片加框",
            PptOptions.Describe(new PptLayoutOptions { Layout = "handouts", SlidesPerPage = 4, FrameSlides = true }));
        Assert.Equal("备注页 / 横向 / 幻灯片加框",
            PptOptions.Describe(new PptLayoutOptions { Layout = "notes", HandoutOrientation = "landscape", FrameSlides = true }));
        Assert.Equal("大纲 / 纵向",
            PptOptions.Describe(new PptLayoutOptions { Layout = "outline", HandoutOrientation = "portrait" }));
        Assert.Equal("大纲", PptOptions.Describe(new PptLayoutOptions { Layout = "outline", FrameSlides = true }));
    }

    [Theory]
    [InlineData(".ppt", true)]
    [InlineData(".PPTX", true)]
    [InlineData(".dps", true)]
    [InlineData(".odp", true)]
    [InlineData("deck.pptx", true)]
    [InlineData("  C:\\dir\\My Deck.PPT  ", true)]
    [InlineData("dir/deck.odp", true)]
    [InlineData(".pptx", true)]
    [InlineData("pptx", false)]
    [InlineData("deck.xlsx", false)]
    [InlineData("deck.pdf", false)]
    [InlineData("deck", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    [InlineData("definitely.ppt.txt", false)]
    public void IsPresentation_matches_extensions(string? path, bool expected)
    {
        Assert.Equal(expected, PptOptions.IsPresentation(path));
    }

    [Theory]
    [InlineData("powerpoint", "Microsoft PowerPoint")]
    [InlineData("wps", "WPS 演示")]
    [InlineData("libreoffice", "LibreOffice")]
    [InlineData("mystery", "mystery")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void EngineLabel_matches_python(string? engine, string expected)
    {
        Assert.Equal(expected, PptOptions.EngineLabel(engine));
    }
}
