using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Core.Presentation;

namespace Hn.Persistence.Tests;

public class M3PptTaskOptionsTests
{
    private static string TempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private static void AssertFullDefaults(JsonObject json)
    {
        Assert.Equal(6, json.Count);
        Assert.Equal("slides", json["layout"]!.GetValue<string>());
        Assert.Equal(4, json["slides_per_page"]!.GetValue<int>());
        Assert.Equal("horizontal", json["handout_order"]!.GetValue<string>());
        Assert.Equal("auto", json["handout_orientation"]!.GetValue<string>());
        Assert.False(json["frame_slides"]!.GetValue<bool>());
        Assert.False(json["print_hidden"]!.GetValue<bool>());
    }

    [Fact]
    public void Default_task_options_have_32_keys_and_ppt_defaults()
    {
        var d = DefaultTaskOptions.Default;
        Assert.Equal("slides", d.PptLayout);
        Assert.Equal(4, d.PptSlidesPerPage);
        Assert.Equal("horizontal", d.PptHandoutOrder);
        Assert.Equal("auto", d.PptHandoutOrientation);
        Assert.False(d.PptFrameSlides);
        Assert.False(d.PptPrintHidden);

        var json = d.ToJsonObject();
        Assert.Equal(32, json.Count);
        Assert.Equal("slides", json["ppt_layout"]!.GetValue<string>());
        Assert.Equal(4, json["ppt_slides_per_page"]!.GetValue<int>());
        Assert.Equal("horizontal", json["ppt_handout_order"]!.GetValue<string>());
        Assert.Equal("auto", json["ppt_handout_orientation"]!.GetValue<string>());
        Assert.False(json["ppt_frame_slides"]!.GetValue<bool>());
        Assert.False(json["ppt_print_hidden"]!.GetValue<bool>());
        Assert.Equal(32, DefaultTaskOptionsWriter.KnownKeys.Count);
        foreach (var key in new[]
                 {
                     "ppt_layout", "ppt_slides_per_page", "ppt_handout_order",
                     "ppt_handout_orientation", "ppt_frame_slides", "ppt_print_hidden",
                 })
        {
            Assert.Contains(key, DefaultTaskOptionsWriter.KnownKeys);
        }
    }

    [Fact]
    public void Normalize_ppt_fields_follow_python_choices_and_bool_rules()
    {
        var norm = DefaultTaskOptions.Normalize((JsonObject)JsonNode.Parse("""
        {
          "ppt_layout": "  HANDOUTS ",
          "ppt_slides_per_page": " 6 ",
          "ppt_handout_order": "VERTICAL",
          "ppt_handout_orientation": "Portrait",
          "ppt_frame_slides": 1,
          "ppt_print_hidden": true
        }
        """)!);
        Assert.Equal("handouts", norm.PptLayout);
        Assert.Equal(6, norm.PptSlidesPerPage);
        Assert.Equal("vertical", norm.PptHandoutOrder);
        Assert.Equal("portrait", norm.PptHandoutOrientation);
        Assert.True(norm.PptFrameSlides);
        Assert.True(norm.PptPrintHidden);

        var invalid = DefaultTaskOptions.Normalize((JsonObject)JsonNode.Parse("""
        {
          "ppt_layout": "poster",
          "ppt_slides_per_page": 5,
          "ppt_handout_order": "diagonal",
          "ppt_handout_orientation": "sideways",
          "ppt_frame_slides": "yes",
          "ppt_print_hidden": 2
        }
        """)!);
        Assert.Equal("slides", invalid.PptLayout);
        Assert.Equal(4, invalid.PptSlidesPerPage);
        Assert.Equal("horizontal", invalid.PptHandoutOrder);
        Assert.Equal("auto", invalid.PptHandoutOrientation);
        Assert.False(invalid.PptFrameSlides);
        Assert.False(invalid.PptPrintHidden);

        Assert.Equal(4, DefaultTaskOptions.Normalize((JsonObject)JsonNode.Parse("{\"ppt_slides_per_page\":4.9}")!).PptSlidesPerPage);
        Assert.Equal(4, DefaultTaskOptions.Normalize((JsonObject)JsonNode.Parse("{\"ppt_slides_per_page\":\"4.0\"}")!).PptSlidesPerPage);
        Assert.Equal(1, DefaultTaskOptions.Normalize((JsonObject)JsonNode.Parse("{\"ppt_slides_per_page\":true}")!).PptSlidesPerPage);
    }

    [Fact]
    public void Writer_roundtrips_ppt_keys_and_marks_only_dirty_key()
    {
        var dir = TempDir("hn-m3-ppt-task-");
        try
        {
            var path = Path.Combine(dir, "print_config.json");
            File.WriteAllText(path, "{\"default_task_options\":{\"ppt_layout\":\"poster\",\"unknown\":1}}", new UTF8Encoding(false));
            var doc = PrintConfigStore.Read(path);
            var read = DefaultTaskOptions.Read(doc);
            Assert.Equal("slides", read.PptLayout); // 非法值读回归一为默认

            var edited = read with
            {
                PptLayout = "notes",
                PptSlidesPerPage = 6,
                PptHandoutOrder = "vertical",
                PptHandoutOrientation = "landscape",
                PptFrameSlides = true,
                PptPrintHidden = true,
            };
            var written = DefaultTaskOptionsWriter.ApplyTo(doc, edited, new[] { "ppt_layout", "ppt_frame_slides" });
            Assert.Equal(new[] { "ppt_layout", "ppt_frame_slides" }, written);
            var to = doc.Root["default_task_options"]!.AsObject();
            Assert.Equal("notes", to["ppt_layout"]!.GetValue<string>());
            Assert.True(to["ppt_frame_slides"]!.GetValue<bool>());
            Assert.False(to.ContainsKey("ppt_slides_per_page"));
            Assert.Equal(1, to["unknown"]!.GetValue<int>());

            DefaultTaskOptionsWriter.ApplyTo(doc, edited, DefaultTaskOptionsWriter.KnownKeys);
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
    public void Normalize_override_json_empty_is_empty_and_nonempty_is_full_six_keys()
    {
        Assert.Empty(PptTaskOptions.NormalizeOverrideJson((JsonObject?)null));
        Assert.Empty(PptTaskOptions.NormalizeOverrideJson(new JsonObject()));
        Assert.Empty(PptTaskOptions.NormalizeOverrideJson((string?)null));
        Assert.Empty(PptTaskOptions.NormalizeOverrideJson(""));
        Assert.Empty(PptTaskOptions.NormalizeOverrideJson("   "));
        Assert.Empty(PptTaskOptions.NormalizeOverrideJson("{}"));
        Assert.Empty(PptTaskOptions.NormalizeOverrideJson("{bad json"));
        Assert.Empty(PptTaskOptions.NormalizeOverrideJson("[1,2]"));

        var full = PptTaskOptions.NormalizeOverrideJson(new JsonObject
        {
            ["layout"] = "handouts",
            ["slides_per_page"] = 6,
            ["bogus"] = 1,
        });
        Assert.Equal(6, full.Count);
        Assert.Equal("handouts", full["layout"]!.GetValue<string>());
        Assert.Equal(6, full["slides_per_page"]!.GetValue<int>());
        Assert.Equal("horizontal", full["handout_order"]!.GetValue<string>());
        Assert.Equal("auto", full["handout_orientation"]!.GetValue<string>());
        Assert.False(full["frame_slides"]!.GetValue<bool>());
        Assert.False(full["print_hidden"]!.GetValue<bool>());

        var fromString = PptTaskOptions.NormalizeOverrideJson("{\"layout\":\"notes\",\"frame_slides\":true}");
        Assert.Equal("notes", fromString["layout"]!.GetValue<string>());
        Assert.True(fromString["frame_slides"]!.GetValue<bool>());
        Assert.Equal(6, fromString.Count);

        // 非空但只有未知键：Python _coerce_ppt_options 仍归一成完整默认六键。
        AssertFullDefaults(PptTaskOptions.NormalizeOverrideJson("{\"bogus\":1}"));
        // 坏值回退默认。
        AssertFullDefaults(PptTaskOptions.NormalizeOverrideJson(
            "{\"layout\":\"weird\",\"slides_per_page\":7,\"handout_order\":\"up\",\"handout_orientation\":\"side\",\"frame_slides\":\"yes\",\"print_hidden\":2}"));
    }

    [Fact]
    public void Defaults_maps_global_default_task_options_to_full_six_engine_keys()
    {
        var global = DefaultTaskOptions.Default with
        {
            PptLayout = "handouts",
            PptSlidesPerPage = 2,
            PptHandoutOrder = "vertical",
            PptHandoutOrientation = "portrait",
            PptFrameSlides = true,
            PptPrintHidden = true,
        };
        var json = PptTaskOptions.Defaults(global);
        Assert.Equal(6, json.Count);
        Assert.Equal(new[]
        {
            "layout", "slides_per_page", "handout_order", "handout_orientation", "frame_slides", "print_hidden",
        }, json.Select(kv => kv.Key));
        Assert.Equal("handouts", json["layout"]!.GetValue<string>());
        Assert.Equal(2, json["slides_per_page"]!.GetValue<int>());
        Assert.Equal("vertical", json["handout_order"]!.GetValue<string>());
        Assert.Equal("portrait", json["handout_orientation"]!.GetValue<string>());
        Assert.True(json["frame_slides"]!.GetValue<bool>());
        Assert.True(json["print_hidden"]!.GetValue<bool>());
        Assert.Throws<ArgumentNullException>(() => PptTaskOptions.Defaults(null!));
    }

    [Fact]
    public void Resolve_returns_null_only_when_both_global_and_override_empty()
    {
        Assert.Null(PptTaskOptions.Resolve(null, (JsonObject?)null));
        Assert.Null(PptTaskOptions.Resolve(null, new JsonObject()));
        Assert.Null(PptTaskOptions.Resolve(null, (string?)null));
        Assert.Null(PptTaskOptions.Resolve(null, ""));
        Assert.Null(PptTaskOptions.Resolve(null, "   "));
        Assert.Null(PptTaskOptions.Resolve(null, "{}"));
        Assert.Null(PptTaskOptions.Resolve(null, "{bad"));
        Assert.Null(PptTaskOptions.Resolve(null, "[]"));
        Assert.Null(PptTaskOptions.ResolveOrNull(null, new JsonObject()));
        Assert.Null(PptTaskOptions.ResolveOrNull(null, "{}"));

        var handoutsFromObject = PptTaskOptions.Resolve(null, new JsonObject { ["layout"] = "handouts" })!;
        Assert.Equal(6, handoutsFromObject.Count);
        Assert.Equal("handouts", handoutsFromObject["layout"]!.GetValue<string>());
        Assert.Equal(4, handoutsFromObject["slides_per_page"]!.GetValue<int>());
        Assert.Equal("horizontal", handoutsFromObject["handout_order"]!.GetValue<string>());
        var handoutsFromString = PptTaskOptions.ResolveOrNull(null, "{\"layout\":\"handouts\"}")!;
        Assert.Equal("handouts", handoutsFromString["layout"]!.GetValue<string>());
        Assert.Equal(6, handoutsFromString.Count);
        // 非空但只有未知键：own 真值 ⇒ 不用 None，走完整默认六键。
        AssertFullDefaults(PptTaskOptions.ResolveOrNull(null, "{\"bogus\":1}")!);
    }

    [Fact]
    public void Resolve_uses_global_defaults_and_only_explicit_override_keys()
    {
        var global = DefaultTaskOptions.Default with
        {
            PptLayout = "handouts",
            PptSlidesPerPage = 2,
            PptHandoutOrder = "vertical",
            PptHandoutOrientation = "portrait",
            PptFrameSlides = false,
        };

        var noOwn = PptTaskOptions.Resolve(global, (string?)null)!;
        Assert.Equal("handouts", noOwn["layout"]!.GetValue<string>());
        Assert.Equal(2, noOwn["slides_per_page"]!.GetValue<int>());
        Assert.Equal("vertical", noOwn["handout_order"]!.GetValue<string>());
        Assert.Equal("portrait", noOwn["handout_orientation"]!.GetValue<string>());

        var emptyOwn = PptTaskOptions.Resolve(global, "{}")!;
        Assert.Equal(noOwn.ToJsonString(), emptyOwn.ToJsonString());
        Assert.Equal(noOwn.ToJsonString(), PptTaskOptions.Resolve(global, new JsonObject())!.ToJsonString());
        Assert.Equal(noOwn.ToJsonString(), PptTaskOptions.Resolve(global, "{bad json")!.ToJsonString());
        Assert.Equal(noOwn.ToJsonString(), PptTaskOptions.ResolveOrNull(global, "")!.ToJsonString());

        // 只覆盖 frame_slides：其余保留全局默认（不能被内置默认顶掉）。
        var partial = PptTaskOptions.Resolve(global, new JsonObject { ["frame_slides"] = true })!;
        Assert.Equal("handouts", partial["layout"]!.GetValue<string>());
        Assert.Equal(2, partial["slides_per_page"]!.GetValue<int>());
        Assert.Equal("vertical", partial["handout_order"]!.GetValue<string>());
        Assert.Equal("portrait", partial["handout_orientation"]!.GetValue<string>());
        Assert.True(partial["frame_slides"]!.GetValue<bool>());

        // 只覆盖 layout=slides：其余全局键仍保留。
        var layoutOnly = PptTaskOptions.Resolve(global, new JsonObject { ["layout"] = "slides" })!;
        Assert.Equal("slides", layoutOnly["layout"]!.GetValue<string>());
        Assert.Equal(2, layoutOnly["slides_per_page"]!.GetValue<int>());
        Assert.Equal("vertical", layoutOnly["handout_order"]!.GetValue<string>());

        // 覆盖的坏值回退内置默认，而不是顶掉成全局值。
        var badOverride = PptTaskOptions.Resolve(global, new JsonObject { ["slides_per_page"] = 5 })!;
        Assert.Equal(4, badOverride["slides_per_page"]!.GetValue<int>());

        // 字符串宽松输入：布尔字符串按 printer_config._bool_or_default 回退默认 false。
        var strOverride = PptTaskOptions.Resolve(global, "{\"frame_slides\":\"yes\"}")!;
        Assert.False(strOverride["frame_slides"]!.GetValue<bool>());
    }

    [Fact]
    public void H10_ppt_defaults_do_not_leak_into_xlsx_and_spreadsheet_keys_do_not_enter_ppt()
    {
        var global = DefaultTaskOptions.Default with
        {
            Paper = "Letter",
            Orientation = "landscape",
            Fit = "sheet",
            Worksheet = "数据",
            PptLayout = "handouts",
            PptSlidesPerPage = 6,
            PptFrameSlides = true,
        };

        // PPT 解析只含六个 PPT 键，不篡改全局任务参数中的表格版式。
        var resolved = PptTaskOptions.Resolve(global, new JsonObject { ["handout_order"] = "vertical" })!;
        Assert.Equal(new[]
        {
            "layout", "slides_per_page", "handout_order", "handout_orientation", "frame_slides", "print_hidden",
        }, resolved.Select(kv => kv.Key));
        Assert.Equal("handouts", resolved["layout"]!.GetValue<string>());
        Assert.Equal(6, resolved["slides_per_page"]!.GetValue<int>());
        Assert.Equal("vertical", resolved["handout_order"]!.GetValue<string>());
        Assert.True(resolved["frame_slides"]!.GetValue<bool>());
        Assert.False(resolved.ContainsKey("paper"));
        Assert.False(resolved.ContainsKey("orientation"));
        Assert.False(resolved.ContainsKey("worksheet"));

        // 表格用全局默认仍在，未被 PPT 覆盖污染。
        Assert.Equal("Letter", global.Paper);
        Assert.Equal("landscape", global.Orientation);
        Assert.Equal("sheet", global.Fit);
        Assert.Equal("数据", global.Worksheet);

        // 一个文件的 PPT own 覆盖不改另一个文件/表格的 own 对象。
        var xlsxOwn = new JsonObject { ["paper"] = "A3", ["orientation"] = "portrait" };
        var pptOwnA = new JsonObject { ["layout"] = "slides", ["slides_per_page"] = 9 };
        var pptOwnB = new JsonObject { ["layout"] = "outline" };
        var a = PptTaskOptions.Resolve(global, pptOwnA)!;
        var b = PptTaskOptions.Resolve(global, pptOwnB)!;
        Assert.Equal("slides", a["layout"]!.GetValue<string>());
        Assert.Equal(9, a["slides_per_page"]!.GetValue<int>());
        Assert.Equal("outline", b["layout"]!.GetValue<string>());
        Assert.Equal(6, b["slides_per_page"]!.GetValue<int>());
        Assert.True(b["frame_slides"]!.GetValue<bool>());
        Assert.Equal("A3", xlsxOwn["paper"]!.GetValue<string>());
        Assert.Equal("portrait", xlsxOwn["orientation"]!.GetValue<string>());
        Assert.Equal(2, xlsxOwn.Count);

        // PptTaskOptions 不读取/输出 xlsx 键：给 xlsx 键的 override 对 PPT 无影响（未知键忽略）。
        var ignoredXlsx = PptTaskOptions.Resolve(global, new JsonObject { ["paper"] = "A3" })!;
        Assert.Equal("handouts", ignoredXlsx["layout"]!.GetValue<string>());
        Assert.False(ignoredXlsx.ContainsKey("paper"));
    }
}

public class M3WorkspacePptOptionsTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-m3-workspace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Missing_ppt_options_json_loads_as_empty_object_string()
    {
        var dir = TempDir();
        try
        {
            File.WriteAllText(WorkspaceStateStore.PathForDataDirectory(dir), """
            {
              "version": 1,
              "tabs": [ { "title": "T", "files": [ { "path": "a.pptx", "xlsx_options_json": "{\"a\":1}" } ] } ]
            }
            """, new UTF8Encoding(false));
            var state = WorkspaceStateStore.Load(dir)!;
            var file = state.Tabs[0].Files[0];
            Assert.Equal("{}", file.PptOptionsJson);
            Assert.Equal("{\"a\":1}", file.XlsxOptionsJson);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Ppt_options_json_roundtrips_with_snake_case_property_name()
    {
        var dir = TempDir();
        try
        {
            var json = "{\"layout\":\"handouts\",\"slides_per_page\":6,\"handout_order\":\"vertical\",\"handout_orientation\":\"portrait\",\"frame_slides\":true,\"print_hidden\":true}";
            var state = new SavedWorkspaceState
            {
                Tabs = new List<SavedWorkspaceTab>
                {
                    new()
                    {
                        Title = "T",
                        Files = new List<SavedWorkspaceFile>
                        {
                            new() { Path = "deck.pptx", PptOptionsJson = json },
                            new() { Path = "other.pdf" },
                        },
                    },
                },
            };
            WorkspaceStateStore.Save(dir, state);
            var savedText = File.ReadAllText(WorkspaceStateStore.PathForDataDirectory(dir), Encoding.UTF8);
            Assert.Contains("\"ppt_options_json\":", savedText);
            using (var doc = JsonDocument.Parse(savedText))
            {
                var files = doc.RootElement.GetProperty("tabs")[0].GetProperty("files");
                Assert.Equal(json, files[0].GetProperty("ppt_options_json").GetString());
                Assert.Equal("{}", files[1].GetProperty("ppt_options_json").GetString());
            }

            var loaded = WorkspaceStateStore.Load(dir)!;
            Assert.Equal(json, loaded.Tabs[0].Files[0].PptOptionsJson);
            Assert.Equal("{}", loaded.Tabs[0].Files[1].PptOptionsJson);
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
