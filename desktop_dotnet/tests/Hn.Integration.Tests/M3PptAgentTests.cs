using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Agent;

namespace Hn.Integration.Tests;

public class M3PptAgentTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-m3-agent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string MakeFile(string dir, string name, string content = "TEST")
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content, Encoding.UTF8);
        return path;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private static async Task<JsonObject> CallAsync(AgentOpsService service, string op, JsonObject parameters)
    {
        var result = await service.Handlers()[op](parameters, CancellationToken.None);
        return (JsonObject)result!;
    }

    private static async Task<string> ErrorCodeAsync(AgentOpsService service, string op, JsonObject parameters)
    {
        try
        {
            await CallAsync(service, op, parameters);
            return "ok";
        }
        catch (AgentOpException exception)
        {
            return exception.Code;
        }
    }

    private static JsonObject Full(string layout, int spp, string order = "horizontal",
        string orientation = "auto", bool frame = false, bool hidden = false) => new()
    {
        ["layout"] = layout,
        ["slides_per_page"] = spp,
        ["handout_order"] = order,
        ["handout_orientation"] = orientation,
        ["frame_slides"] = frame,
        ["print_hidden"] = hidden,
    };

    private static void AssertFull(JsonNode? node, string layout, int spp, string order = "horizontal",
        string orientation = "auto", bool frame = false, bool hidden = false)
    {
        var obj = Assert.IsType<JsonObject>(node);
        Assert.Equal(6, obj.Count);
        Assert.Equal(layout, obj["layout"]!.GetValue<string>());
        Assert.Equal(spp, obj["slides_per_page"]!.GetValue<int>());
        Assert.Equal(order, obj["handout_order"]!.GetValue<string>());
        Assert.Equal(orientation, obj["handout_orientation"]!.GetValue<string>());
        Assert.Equal(frame, obj["frame_slides"]!.GetValue<bool>());
        Assert.Equal(hidden, obj["print_hidden"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Agent_ppt_options_accept_update_clear_validate_and_reject_non_ppt()
    {
        var dir = TempDir();
        try
        {
            var pptx = MakeFile(dir, "TEST-deck.pptx");
            var ppt = MakeFile(dir, "TEST-old.ppt");
            var dps = MakeFile(dir, "TEST-wps.dps");
            var odp = MakeFile(dir, "TEST-odp.odp");
            var pdf = MakeFile(dir, "TEST-doc.pdf", "%PDF-1.4\n%%EOF");
            var badPpt = MakeFile(dir, "TEST-bad.pptx");
            var service = new AgentOpsService();

            // 4 个演示文稿扩展名都被允许，且一次带上完整 6 键会被归一化。
            var added = await CallAsync(service, "files.add", new JsonObject
            {
                ["paths"] = new JsonArray(pptx, ppt, dps, odp),
                ["options"] = new JsonObject
                {
                    ["ppt_options"] = new JsonObject
                    {
                        ["layout"] = "handouts",
                        ["slides_per_page"] = 6,
                        ["handout_order"] = "vertical",
                        ["handout_orientation"] = "portrait",
                        ["frame_slides"] = true,
                        ["print_hidden"] = true,
                    },
                },
            });
            Assert.Equal(4, added["added"]!.GetValue<int>());
            var jobs = added["jobs"]!.AsArray();
            Assert.Equal(4, jobs.Count);
            foreach (var job in jobs)
            {
                AssertFull(job!["ppt_options"], "handouts", 6, "vertical", "portrait", true, true);
                AssertFull(job["ppt_print_options"], "handouts", 6, "vertical", "portrait", true, true);
            }

            // 更新只写指定键，但存储的覆盖归一为完整 6 键（_coerce_ppt_options）。
            var updated = await CallAsync(service, "files.update", new JsonObject
            {
                ["tab"] = "1", ["index"] = 0,
                ["ppt_options"] = new JsonObject { ["layout"] = "notes" },
            });
            AssertFull(updated["ppt_options"], "notes", 4);
            AssertFull(updated["ppt_print_options"], "notes", 4);

            // 空 {} 清空覆盖，回到全局默认（此处 ConfigPath 为空 ⇒ 内置默认）。
            var cleared = await CallAsync(service, "files.update", new JsonObject
            {
                ["tab"] = "1", ["index"] = 0,
                ["ppt_options"] = new JsonObject(),
            });
            Assert.Empty(Assert.IsType<JsonObject>(cleared["ppt_options"]));
            AssertFull(cleared["ppt_print_options"], "slides", 4);

            var detail = await CallAsync(service, "tabs.get", new JsonObject { ["tab"] = "1" });
            Assert.Empty(Assert.IsType<JsonObject>(detail["jobs"]![0]!["ppt_options"]));
            AssertFull(detail["jobs"]![0]!["ppt_print_options"], "slides", 4);

            // 拒绝：未知键、非法枚举/张数/布尔类型/非对象。
            var invalidPayloads = new (string Name, JsonNode? Value)[]
            {
                ("unknown-key", new JsonObject { ["bogus"] = 1 }),
                ("bad-layout", new JsonObject { ["layout"] = "poster" }),
                ("bad-spp", new JsonObject { ["slides_per_page"] = 5 }),
                ("bad-spp-type", new JsonObject { ["slides_per_page"] = "abc" }),
                ("bad-order", new JsonObject { ["handout_order"] = "up" }),
                ("bad-orientation", new JsonObject { ["handout_orientation"] = "sideways" }),
                ("string-bool-frame", new JsonObject { ["frame_slides"] = "yes" }),
                ("int-bool-hidden", new JsonObject { ["print_hidden"] = 0 }),
                ("not-object-string", JsonValue.Create("handouts")),
                ("not-object-array", new JsonArray("slides")),
            };
            foreach (var (name, value) in invalidPayloads)
            {
                var updateBad = await ErrorCodeAsync(service, "files.update", new JsonObject
                {
                    ["tab"] = "1", ["index"] = 0, ["ppt_options"] = value?.DeepClone(),
                });
                Assert.True(updateBad == "invalid", $"{name}: {updateBad}");

                var addBad = await ErrorCodeAsync(service, "files.add", new JsonObject
                {
                    ["paths"] = new JsonArray(badPpt),
                    ["options"] = new JsonObject { ["ppt_options"] = value?.DeepClone() },
                });
                Assert.True(addBad == "invalid", $"{name}: {addBad}");
            }

            // 失败后文件/任务状态都未被改动（badPpt 仍不在列表，index 0 仍为空覆盖）。
            var afterBad = await CallAsync(service, "tabs.get", new JsonObject { ["tab"] = "1" });
            Assert.Equal(4, afterBad["jobs"]!.AsArray().Count);
            Assert.Empty(Assert.IsType<JsonObject>(afterBad["jobs"]![0]!["ppt_options"]));

            // 非演示文稿给 ppt_options（即使 {}）一律 invalid。
            Assert.Equal("invalid", await ErrorCodeAsync(service, "files.add", new JsonObject
            {
                ["paths"] = new JsonArray(pdf),
                ["options"] = new JsonObject { ["ppt_options"] = new JsonObject() },
            }));
            var pdfAdded = await CallAsync(service, "files.add", new JsonObject { ["paths"] = new JsonArray(pdf) });
            Assert.Equal(1, pdfAdded["added"]!.GetValue<int>());
            var pdfIndex = 4;
            Assert.Equal("invalid", await ErrorCodeAsync(service, "files.update", new JsonObject
            {
                ["tab"] = "1", ["index"] = pdfIndex,
                ["ppt_options"] = new JsonObject { ["layout"] = "handouts" },
            }));
            Assert.Equal("invalid", await ErrorCodeAsync(service, "files.update", new JsonObject
            {
                ["tab"] = "1", ["index"] = pdfIndex,
                ["ppt_options"] = new JsonObject(),
            }));

            // 合法写入 .odp 也生效。
            var odpUpdated = await CallAsync(service, "files.update", new JsonObject
            {
                ["tab"] = "1", ["index"] = 3,
                ["ppt_options"] = new JsonObject
                {
                    ["layout"] = "handouts", ["slides_per_page"] = 9,
                    ["handout_order"] = "vertical", ["frame_slides"] = true,
                },
            });
            AssertFull(odpUpdated["ppt_options"], "handouts", 9, "vertical", frame: true);
            Assert.True(odpUpdated["ppt_options"]!["frame_slides"]!.GetValue<bool>());
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Agent_ppt_brief_resolves_global_config_and_host_roundtrips_ppt_options()
    {
        var dir = TempDir();
        try
        {
            var pptx = MakeFile(dir, "TEST-host-deck.pptx");
            var ppt2 = MakeFile(dir, "TEST-host-deck2.ppt");
            var configPath = Path.Combine(dir, "print_config.json");
            File.WriteAllText(configPath, """
            {
              "default_task_options": {
                "ppt_layout": "handouts",
                "ppt_slides_per_page": 2,
                "ppt_handout_order": "vertical",
                "ppt_handout_orientation": "landscape",
                "ppt_frame_slides": true,
                "ppt_print_hidden": false
              }
            }
            """, new UTF8Encoding(false));

            var hostJobs = new List<AgentHostJob>
            {
                new() { Path = pptx, Name = "TEST-host-deck.pptx", PptOptions = new JsonObject() },
                new()
                {
                    Path = ppt2, Name = "TEST-host-deck2.ppt",
                    PptOptions = Full("notes", 4, "horizontal", "auto", false, true),
                },
            };
            List<AgentHostJob> captured = new();
            var service = new AgentOpsService(new AgentOpsOptions
            {
                ConfigPath = configPath,
                ReadHostJobs = _ => hostJobs,
                ApplyHostJobsAsync = (_, jobs, _) =>
                {
                    captured = jobs.ToList();
                    hostJobs = jobs.ToList();
                    return Task.CompletedTask;
                },
            });

            var tabs = await CallAsync(service, "tabs.get", new JsonObject { ["tab"] = "1" });
            var job0 = tabs["jobs"]![0]!;
            var job1 = tabs["jobs"]![1]!;
            Assert.Empty(Assert.IsType<JsonObject>(job0["ppt_options"]));
            // 无任务级覆盖 ⇒ ppt_print_options 来自 ConfigPath 的全局默认。
            AssertFull(job0["ppt_print_options"], "handouts", 2, "vertical", "landscape", true, false);
            AssertFull(job1["ppt_options"], "notes", 4, "horizontal", "auto", false, true);
            AssertFull(job1["ppt_print_options"], "notes", 4, "horizontal", "auto", false, true);

            // host snapshot 原样带出 PptOptions。
            Assert.Equal(2, captured.Count);
            Assert.Empty(Assert.IsType<JsonObject>(captured[0].PptOptions));
            AssertFull(captured[1].PptOptions, "notes", 4, "horizontal", "auto", false, true);

            // 更新带覆盖 ⇒ host 回写归一后的完整 6 键。
            var updated = await CallAsync(service, "files.update", new JsonObject
            {
                ["tab"] = "1", ["index"] = 0,
                ["ppt_options"] = new JsonObject { ["frame_slides"] = true },
            });
            AssertFull(updated["ppt_options"], "slides", 4, frame: true);
            AssertFull(updated["ppt_print_options"], "slides", 4, frame: true);
            AssertFull(captured[0].PptOptions, "slides", 4, frame: true);

            // 清空 ⇒ host 收到 {}，JobBrief 的 ppt_print_options 回到全局默认。
            var cleared = await CallAsync(service, "files.update", new JsonObject
            {
                ["tab"] = "1", ["index"] = 0,
                ["ppt_options"] = new JsonObject(),
            });
            Assert.Empty(Assert.IsType<JsonObject>(cleared["ppt_options"]));
            AssertFull(cleared["ppt_print_options"], "handouts", 2, "vertical", "landscape", true, false);
            Assert.Empty(Assert.IsType<JsonObject>(captured[0].PptOptions));

            // ConfigPath 不存在 ⇒ 回落到 DefaultTaskOptions.Default。
            var fallback = new AgentOpsService(new AgentOpsOptions
            {
                ConfigPath = Path.Combine(dir, "missing.json"),
                ReadHostJobs = _ => new[] { new AgentHostJob { Path = pptx, Name = "TEST-host-deck.pptx" } },
            });
            var fallbackTabs = await CallAsync(fallback, "tabs.get", new JsonObject { ["tab"] = "1" });
            AssertFull(fallbackTabs["jobs"]![0]!["ppt_print_options"], "slides", 4);

            // 非法配置文件同样回落默认，不抛错。
            var brokenConfig = Path.Combine(dir, "broken.json");
            File.WriteAllText(brokenConfig, "{not-json", new UTF8Encoding(false));
            var broken = new AgentOpsService(new AgentOpsOptions
            {
                ConfigPath = brokenConfig,
                ReadHostJobs = _ => new[] { new AgentHostJob { Path = pptx, Name = "TEST-host-deck.pptx" } },
            });
            var brokenTabs = await CallAsync(broken, "tabs.get", new JsonObject { ["tab"] = "1" });
            AssertFull(brokenTabs["jobs"]![0]!["ppt_print_options"], "slides", 4);
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
