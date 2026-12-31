using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Persistence.Tests;

public class M2DefaultTaskOptionsTests
{
    private static string TempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static DefaultTaskOptions NormalizeOne(string key, string rawJson)
    {
        var source = new JsonObject();
        var node = JsonNode.Parse(rawJson);
        if (node is null)
        {
            source[key] = null;
        }
        else
        {
            source[key] = node;
        }

        return DefaultTaskOptions.Normalize(source);
    }

    [Fact]
    public void Defaults_and_known_keys_include_color_collate_and_nup()
    {
        Assert.Equal("grayscale", DefaultTaskOptions.Default.ColorMode);
        Assert.True(DefaultTaskOptions.Default.Collate);
        Assert.Equal(1, DefaultTaskOptions.Default.PagesPerSheet);

        var json = DefaultTaskOptions.Default.ToJsonObject();
        Assert.Equal(32, json.Count);
        Assert.Equal("grayscale", json["color_mode"]!.GetValue<string>());
        Assert.True(json["collate"]!.GetValue<bool>());
        Assert.Equal(1, json["pages_per_sheet"]!.GetValue<int>());

        Assert.Equal(32, DefaultTaskOptionsWriter.KnownKeys.Count);
        Assert.Contains("color_mode", DefaultTaskOptionsWriter.KnownKeys);
        Assert.Contains("collate", DefaultTaskOptionsWriter.KnownKeys);
        Assert.Contains("pages_per_sheet", DefaultTaskOptionsWriter.KnownKeys);
    }

    [Theory]
    [InlineData("\"color\"", "color")]
    [InlineData("\" COLOR \"", "color")]
    [InlineData("\"bw\"", "bw")]
    [InlineData("\" BW \"", "bw")]
    [InlineData("\"grayscale\"", "grayscale")]
    [InlineData("\"mono\"", "grayscale")]
    [InlineData("\"gray\"", "grayscale")]
    [InlineData("\"grey\"", "grayscale")]
    [InlineData("\"auto\"", "grayscale")]
    [InlineData("\"\"", "grayscale")]
    [InlineData("\"invalid\"", "grayscale")]
    [InlineData("1", "grayscale")]
    [InlineData("true", "grayscale")]
    [InlineData("null", "grayscale")]
    public void Normalize_color_mode_matches_python_aliases_and_fallbacks(string rawJson, string expected)
    {
        Assert.Equal(expected, NormalizeOne("color_mode", rawJson).ColorMode);
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("true", true)]
    [InlineData("0", false)]
    [InlineData("1", true)]
    [InlineData("null", true)]
    [InlineData("\"false\"", true)]
    [InlineData("2", true)]
    public void Normalize_collate_uses_bool_or_default(string rawJson, bool expected)
    {
        Assert.Equal(expected, NormalizeOne("collate", rawJson).Collate);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("2", 2)]
    [InlineData("4", 4)]
    [InlineData("4.9", 4)]
    [InlineData("8", 8)]
    [InlineData("16", 16)]
    [InlineData("\" 8 \"", 8)]
    [InlineData("\"16\"", 16)]
    [InlineData("3", 1)]
    [InlineData("\"6.0\"", 1)]
    [InlineData("\"bad\"", 1)]
    [InlineData("true", 1)]
    [InlineData("null", 1)]
    public void Normalize_pages_per_sheet_matches_python_nup_choices(string rawJson, int expected)
    {
        Assert.Equal(expected, NormalizeOne("pages_per_sheet", rawJson).PagesPerSheet);
    }

    [Fact]
    public void Normalize_partial_source_keeps_defaults_and_reads_new_fields()
    {
        var source = (JsonObject)JsonNode.Parse("""
        {
          "duplex": "off",
          "color_mode": " COLOR ",
          "collate": 0,
          "pages_per_sheet": "8",
          "paper": "a4"
        }
        """)!;
        var options = DefaultTaskOptions.Normalize(source);
        Assert.Equal("off", options.Duplex);
        Assert.Equal("color", options.ColorMode);
        Assert.False(options.Collate);
        Assert.Equal(8, options.PagesPerSheet);
        Assert.Equal("A4", options.Paper);
        Assert.Equal(DefaultTaskOptions.Default.Scale, options.Scale);

        var partial = DefaultTaskOptions.Normalize((JsonObject)JsonNode.Parse("{\"duplex\":\"off\"}")!);
        Assert.Equal("grayscale", partial.ColorMode);
        Assert.True(partial.Collate);
        Assert.Equal(1, partial.PagesPerSheet);
    }

    [Fact]
    public void Writer_writes_only_dirty_new_keys_and_preserves_other_raw_and_unknown_values()
    {
        var dir = TempDir("hn-m2-task-dirty-");
        try
        {
            var path = Path.Combine(dir, "print_config.json");
            const string raw = """
            {
              "root_unknown": {"x": 1},
              "default_task_options": {
                "duplex": "off",
                "color_mode": "color",
                "collate": false,
                "pages_per_sheet": 4,
                "unknown_future": {"keep": [1, 2, 3]}
              }
            }
            """;
            File.WriteAllText(path, raw, new UTF8Encoding(false));
            var doc = PrintConfigStore.Read(path);
            var options = DefaultTaskOptions.Read(doc);
            Assert.Equal("off", options.Duplex);
            Assert.Equal("color", options.ColorMode);
            Assert.False(options.Collate);
            Assert.Equal(4, options.PagesPerSheet);

            var edited = options with { Duplex = "on", ColorMode = "bw", Collate = true, PagesPerSheet = 8 };

            // 只写点名的已知键；color_mode / duplex 与未知键保持原文
            var written = DefaultTaskOptionsWriter.ApplyTo(
                doc, edited, new[] { "collate", "pages_per_sheet", "not_a_setting" });
            Assert.Equal(new[] { "collate", "pages_per_sheet" }, written);
            using (var after = JsonDocument.Parse(doc.Root.ToJsonString()))
            {
                var to = after.RootElement.GetProperty("default_task_options");
                Assert.True(to.GetProperty("collate").GetBoolean());
                Assert.Equal(8, to.GetProperty("pages_per_sheet").GetInt32());
                Assert.Equal("color", to.GetProperty("color_mode").GetString());
                Assert.Equal("off", to.GetProperty("duplex").GetString());
                Assert.Equal(3, to.GetProperty("unknown_future").GetProperty("keep")[2].GetInt32());
                Assert.Equal(1, after.RootElement.GetProperty("root_unknown").GetProperty("x").GetInt32());
            }

            // 再点 color_mode：只覆盖该键，其它保持
            var written2 = DefaultTaskOptionsWriter.ApplyTo(doc, edited, new[] { "color_mode", "collate" });
            Assert.Equal(new[] { "color_mode", "collate" }, written2);
            using (var after = JsonDocument.Parse(doc.Root.ToJsonString()))
            {
                var to = after.RootElement.GetProperty("default_task_options");
                Assert.Equal("bw", to.GetProperty("color_mode").GetString());
                Assert.True(to.GetProperty("collate").GetBoolean());
                Assert.Equal("off", to.GetProperty("duplex").GetString());
            }

            // 空 dirty / 仅未知键：不创建 default_task_options
            var emptyPath = Path.Combine(dir, "empty.json");
            File.WriteAllText(emptyPath, "{}", new UTF8Encoding(false));
            var emptyDoc = PrintConfigStore.Read(emptyPath);
            var emptyOptions = DefaultTaskOptions.Read(emptyDoc);
            Assert.Empty(DefaultTaskOptionsWriter.ApplyTo(emptyDoc, emptyOptions, Array.Empty<string>()));
            Assert.Empty(DefaultTaskOptionsWriter.ApplyTo(emptyDoc, emptyOptions, new[] { "future_only" }));
            Assert.False(emptyDoc.Root.ContainsKey("default_task_options"));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void New_options_roundtrip_through_config_store_and_full_dirty_write_includes_them()
    {
        var dir = TempDir("hn-m2-task-roundtrip-");
        try
        {
            var path = Path.Combine(dir, "print_config.json");
            var doc = PrintConfigStore.Read(path);
            var edited = DefaultTaskOptions.Default with
            {
                ColorMode = "color",
                Collate = false,
                PagesPerSheet = 16,
                Duplex = "off",
            };

            Assert.True(DefaultTaskOptionsWriter.ApplyTo(doc, edited, dirty: true));
            using (var json = JsonDocument.Parse(doc.Root.ToJsonString()))
            {
                var to = json.RootElement.GetProperty("default_task_options");
                Assert.Equal(32, to.EnumerateObject().Count());
                Assert.Equal("color", to.GetProperty("color_mode").GetString());
                Assert.False(to.GetProperty("collate").GetBoolean());
                Assert.Equal(16, to.GetProperty("pages_per_sheet").GetInt32());
            }

            PrintConfigStore.Save(path, doc);
            var reloaded = DefaultTaskOptions.Read(PrintConfigStore.Read(path));
            Assert.Equal(edited, reloaded);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Invalid_legacy_new_fields_stay_raw_when_not_dirty()
    {
        var dir = TempDir("hn-m2-task-legacy-");
        try
        {
            var path = Path.Combine(dir, "print_config.json");
            File.WriteAllText(path, """
            {"default_task_options":{"color_mode":123,"collate":"false","pages_per_sheet":3}}
            """, new UTF8Encoding(false));
            var doc = PrintConfigStore.Read(path);
            var options = DefaultTaskOptions.Read(doc);
            Assert.Equal("grayscale", options.ColorMode);
            Assert.True(options.Collate);
            Assert.Equal(1, options.PagesPerSheet);

            DefaultTaskOptionsWriter.ApplyTo(doc, options, Array.Empty<string>());
            using (var after = JsonDocument.Parse(doc.Root.ToJsonString()))
            {
                var to = after.RootElement.GetProperty("default_task_options");
                Assert.Equal(JsonValueKind.Number, to.GetProperty("color_mode").ValueKind);
                Assert.Equal("false", to.GetProperty("collate").GetString());
                Assert.Equal(3, to.GetProperty("pages_per_sheet").GetInt32());
            }

            DefaultTaskOptionsWriter.ApplyTo(doc, options, new[] { "color_mode", "collate", "pages_per_sheet" });
            using (var after = JsonDocument.Parse(doc.Root.ToJsonString()))
            {
                var to = after.RootElement.GetProperty("default_task_options");
                Assert.Equal("grayscale", to.GetProperty("color_mode").GetString());
                Assert.True(to.GetProperty("collate").GetBoolean());
                Assert.Equal(1, to.GetProperty("pages_per_sheet").GetInt32());
            }
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
