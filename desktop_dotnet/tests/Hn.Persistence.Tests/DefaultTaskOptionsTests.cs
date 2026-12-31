using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Persistence.Tests;

public class DefaultTaskOptionsTests
{
    private static PrintConfigDocument ReadDoc(string dir, string json, out string path)
    {
        Directory.CreateDirectory(dir);
        path = Path.Combine(dir, "print_config.json");
        File.WriteAllText(path, json, new UTF8Encoding(false));
        return PrintConfigStore.Read(path);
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

    [Fact]
    public void Missing_or_non_object_uses_all_26_python_defaults()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-task-defaults-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "missing.json"), "{}", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, "bad.json"), "{\"default_task_options\":\"bad\"}", new UTF8Encoding(false));
            foreach (var name in new[] { "missing.json", "bad.json" })
            {
                var doc = PrintConfigStore.Read(Path.Combine(dir, name));
                var options = DefaultTaskOptions.Read(doc);
                Assert.Equal(DefaultTaskOptions.Default, options);
                var json = options.ToJsonObject();
                Assert.Equal(32, json.Count);
                Assert.Equal("on", json["duplex"]!.GetValue<string>());
                Assert.Equal("", json["duplex_mode"]!.GetValue<string>());
                Assert.Equal("grayscale", json["color_mode"]!.GetValue<string>());
                Assert.True(json["collate"]!.GetValue<bool>());
                Assert.Equal(1, json["pages_per_sheet"]!.GetValue<int>());
                Assert.Equal("A4", json["paper"]!.GetValue<string>());
                Assert.Equal("portrait", json["orientation"]!.GetValue<string>());
                Assert.Equal(1.0, json["margin_top_cm"]!.GetValue<double>());
                Assert.True(json["center_h"]!.GetValue<bool>());
                Assert.False(json["center_v"]!.GetValue<bool>());
                Assert.Equal("cols", json["fit"]!.GetValue<string>());
                Assert.Equal(100, json["scale"]!.GetValue<int>());
                Assert.Equal("active", json["print_range"]!.GetValue<string>());
                Assert.Equal(0, json["dpi"]!.GetValue<int>());
                Assert.True(json["blank_tail"]!.GetValue<bool>());
                Assert.Equal("auto", json["md_engine"]!.GetValue<string>());
            }
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Normalize_fills_partial_and_clamps_like_python()
    {
        var source = (JsonObject)JsonNode.Parse("""
        {
          "duplex": "off",
          "paper": " letter ",
          "margin_top_cm": 99,
          "margin_left_cm": -5,
          "header_cm": "bad",
          "center_h": 0,
          "fit": "zoom",
          "scale": 500.9,
          "selection": " A1:B2 , D5:E9 ! Sheet1!A1:C3 ",
          "worksheet": "  明细表  ",
          "dpi": 300.9,
          "simplex_enabled": 1,
          "md_engine": "latex"
        }
        """)!;
        var options = DefaultTaskOptions.Normalize(source);
        Assert.Equal("off", options.Duplex);
        Assert.Equal("", options.DuplexMode);
        Assert.Equal("Letter", options.Paper);
        Assert.Equal(20.0, options.MarginTopCm, precision: 9);
        Assert.Equal(0.0, options.MarginLeftCm, precision: 9);
        Assert.Equal(0.0, options.HeaderCm, precision: 9);
        Assert.False(options.CenterH);
        Assert.Equal("cols", options.Fit);
        Assert.Equal(400, options.Scale);
        Assert.Equal("A1:B2,D5:E9!Sheet1!A1:C3", options.Selection);
        Assert.Equal("明细表", options.Worksheet);
        Assert.Equal(300, options.Dpi);
        Assert.True(options.SimplexEnabled);
        Assert.Equal("auto", options.MdEngine);
        Assert.Equal(DefaultTaskOptions.Default.MarginBottomCm, options.MarginBottomCm);
        Assert.Equal(DefaultTaskOptions.Default.BlankTail, options.BlankTail);
    }

    [Fact]
    public void Writer_skips_when_not_dirty_and_preserves_unknown_nested_and_root_fields_when_dirty()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-task-writer-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string raw = """
            {
              "paper_size": "A4",
              "root_unknown": { "x": 1 },
              "default_task_options": {
                "duplex": "off",
                "scale": 125,
                "unknown_future": { "keep": [1, 2, 3] }
              }
            }
            """;
            var doc = ReadDoc(dir, raw, out var path);
            var options = DefaultTaskOptions.Read(doc);
            Assert.Equal("off", options.Duplex);
            Assert.Equal(125, options.Scale);
            Assert.Equal("cols", options.Fit);

            var edited = options with
            {
                Fit = "sheet",
                Scale = 130,
                Selection = "A1:B2,D5:E9",
                Worksheet = "明细",
                SimplexPages = "1,16-23",
            };

            Assert.False(DefaultTaskOptionsWriter.ApplyTo(doc, edited, dirty: false));
            using (var unchanged = JsonDocument.Parse(doc.Root.ToJsonString()))
            {
                var r = unchanged.RootElement;
                Assert.Equal("off", r.GetProperty("default_task_options").GetProperty("duplex").GetString());
                Assert.Equal(125, r.GetProperty("default_task_options").GetProperty("scale").GetInt32());
                Assert.False(r.GetProperty("default_task_options").TryGetProperty("fit", out _));
            }

            Assert.True(DefaultTaskOptionsWriter.ApplyTo(doc, edited, dirty: true));
            using (var after = JsonDocument.Parse(doc.Root.ToJsonString()))
            {
                var r = after.RootElement;
                var to = r.GetProperty("default_task_options");
                Assert.Equal("sheet", to.GetProperty("fit").GetString());
                Assert.Equal(130, to.GetProperty("scale").GetInt32());
                Assert.Equal("A1:B2,D5:E9", to.GetProperty("selection").GetString());
                Assert.Equal("明细", to.GetProperty("worksheet").GetString());
                Assert.Equal("1,16-23", to.GetProperty("simplex_pages").GetString());
                Assert.Equal("off", to.GetProperty("duplex").GetString());
                Assert.Equal(2, to.GetProperty("unknown_future").GetProperty("keep")[1].GetInt32());
                Assert.Equal(1, r.GetProperty("root_unknown").GetProperty("x").GetInt32());
                Assert.Equal("A4", r.GetProperty("paper_size").GetString());
            }

            // 再次 Read：归一快照与 edited 一致
            Assert.Equal(edited, DefaultTaskOptions.Read(doc));
            var backup = PrintConfigStore.Save(path, doc);
            Assert.NotNull(backup);
            Assert.Equal(raw, File.ReadAllText(backup!, Encoding.UTF8));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Writer_per_key_only_overwrites_dirty_keys_and_keeps_gray_or_invalid_raw_values()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-task-dirtykeys-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string raw = """
            {
              "paper_size": "A4",
              "root_unknown": { "x": 1 },
              "default_task_options": {
                "duplex": "off",
                "fit": "zoom",
                "scale": 500,
                "selection": "  A1:B2 , D5:E9  ",
                "unknown_future": { "keep": [1, 2] }
              }
            }
            """;
            var doc = ReadDoc(dir, raw, out _);
            var options = DefaultTaskOptions.Read(doc);
            Assert.Equal("cols", options.Fit);
            Assert.Equal(400, options.Scale);
            var edited = options with { Fit = "none", Scale = 120, Worksheet = "明细" };
            var written = DefaultTaskOptionsWriter.ApplyTo(doc, edited, new[] { "fit", "scale", "worksheet", "not_a_setting" });
            Assert.Equal(new[] { "fit", "scale", "worksheet" }, written);

            using (var after = JsonDocument.Parse(doc.Root.ToJsonString()))
            {
                var r = after.RootElement;
                var to = r.GetProperty("default_task_options");
                Assert.Equal("none", to.GetProperty("fit").GetString());
                Assert.Equal(120, to.GetProperty("scale").GetInt32());
                Assert.Equal("明细", to.GetProperty("worksheet").GetString());
                // 未点名的旧/坏/未归一原文与未知嵌套键原样保留
                Assert.Equal("off", to.GetProperty("duplex").GetString());
                Assert.Equal("  A1:B2 , D5:E9  ", to.GetProperty("selection").GetString());
                Assert.False(to.TryGetProperty("dpi", out _));
                Assert.Equal(2, to.GetProperty("unknown_future").GetProperty("keep")[1].GetInt32());
                Assert.Equal(1, r.GetProperty("root_unknown").GetProperty("x").GetInt32());
            }

            // 空 dirty / 仅未知键：不写、不创建缺失的 default_task_options
            var emptyDoc = ReadDoc(Path.Combine(dir, "empty"), "{}", out _);
            var emptyOptions = DefaultTaskOptions.Read(emptyDoc);
            Assert.Empty(DefaultTaskOptionsWriter.ApplyTo(emptyDoc, emptyOptions, Array.Empty<string>()));
            Assert.Empty(DefaultTaskOptionsWriter.ApplyTo(emptyDoc, emptyOptions, new[] { "unknown_key" }));
            Assert.False(emptyDoc.Root.ContainsKey("default_task_options"));
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
