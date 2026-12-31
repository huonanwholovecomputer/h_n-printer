using System.IO;
using System.Text;
using System.Text.Json;

namespace Hn.Persistence.Tests;

public class M2WorkspaceStateTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-m2-workspace-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void Old_workspace_without_new_fields_loads_with_python_defaults()
    {
        var dir = TempDir();
        try
        {
            File.WriteAllText(WorkspaceStateStore.PathForDataDirectory(dir), """
            {
              "version": 1,
              "selected_printer": "Queue A",
              "global_dpi": 300,
              "stack_mode": true,
              "auto_popup_print_list": false,
              "active_tab_index": 0,
              "tabs": [
                {
                  "title": "T1",
                  "order_number": "HN-1",
                  "files": [
                    {
                      "path": "a.pdf",
                      "staged_path": "staged.pdf",
                      "copies": "2",
                      "duplex": "on",
                      "duplex_mode": "long-edge",
                      "page_range": "1-3",
                      "simplex_pages": "1",
                      "engine": "pdf",
                      "dpi": 300,
                      "image_orientation": "auto",
                      "md_engine": "auto",
                      "xlsx_options_json": "{\"a\":1}",
                      "blank_tail_exclude": true,
                      "bundle_id": "b1",
                      "remedy_pending": "",
                      "page_count": 3,
                      "landscape_pages": [2]
                    }
                  ]
                }
              ]
            }
            """, new UTF8Encoding(false));

            var state = WorkspaceStateStore.Load(dir);
            Assert.NotNull(state);
            Assert.Equal("Queue A", state!.SelectedPrinter);
            Assert.Equal(300, state.GlobalDpi);
            Assert.True(state.StackMode);
            Assert.False(state.AutoPopupPrintList);
            var file = Assert.Single(Assert.Single(state.Tabs).Files);
            Assert.Equal("grayscale", file.ColorMode);
            Assert.True(file.Collate);
            Assert.Equal(1, file.PagesPerSheet);
            Assert.Equal("a.pdf", file.Path);
            Assert.Equal("2", file.CopiesText);
            Assert.Equal("on", file.Duplex);
            Assert.Equal("long-edge", file.DuplexMode);
            Assert.Equal("1-3", file.PageRange);
            Assert.Equal("1", file.SimplexPages);
            Assert.Equal("pdf", file.Engine);
            Assert.Equal(300, file.Dpi);
            Assert.Equal("{\"a\":1}", file.XlsxOptionsJson);
            Assert.True(file.BlankTailExclude);
            Assert.Equal("b1", file.BundleId);
            Assert.Equal(3, file.PageCount);
            Assert.Equal(new[] { 2 }, file.LandscapePages);

            // 保存后补齐新键，仍兼容旧字段
            WorkspaceStateStore.Save(dir, state);
            using (var saved = JsonDocument.Parse(
                       File.ReadAllText(WorkspaceStateStore.PathForDataDirectory(dir), Encoding.UTF8)))
            {
                var savedFile = saved.RootElement.GetProperty("tabs")[0].GetProperty("files")[0];
                Assert.Equal("grayscale", savedFile.GetProperty("color_mode").GetString());
                Assert.True(savedFile.GetProperty("collate").GetBoolean());
                Assert.Equal(1, savedFile.GetProperty("pages_per_sheet").GetInt32());
                Assert.Equal("2", savedFile.GetProperty("copies").GetString());
            }

            var reloaded = WorkspaceStateStore.Load(dir);
            Assert.Equal("grayscale", reloaded!.Tabs[0].Files[0].ColorMode);
            Assert.True(reloaded.Tabs[0].Files[0].Collate);
            Assert.Equal(1, reloaded.Tabs[0].Files[0].PagesPerSheet);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void New_workspace_fields_roundtrip_with_python_json_names()
    {
        var dir = TempDir();
        try
        {
            var state = new SavedWorkspaceState
            {
                SelectedPrinter = "Queue B",
                Tabs = new List<SavedWorkspaceTab>
                {
                    new()
                    {
                        Title = "T",
                        Files = new List<SavedWorkspaceFile>
                        {
                            new()
                            {
                                Path = "color.pdf",
                                ColorMode = "color",
                                Collate = false,
                                PagesPerSheet = 8,
                            },
                            new()
                            {
                                Path = "bw.pdf",
                                ColorMode = "bw",
                                Collate = true,
                                PagesPerSheet = 2,
                            },
                        },
                    },
                },
            };
            WorkspaceStateStore.Save(dir, state);
            var json = File.ReadAllText(WorkspaceStateStore.PathForDataDirectory(dir), Encoding.UTF8);
            Assert.Contains("\"color_mode\": \"color\"", json);
            Assert.Contains("\"collate\": false", json);
            Assert.Contains("\"pages_per_sheet\": 8", json);

            var loaded = WorkspaceStateStore.Load(dir);
            Assert.NotNull(loaded);
            var files = loaded!.Tabs[0].Files;
            Assert.Equal(2, files.Count);
            Assert.Equal("color", files[0].ColorMode);
            Assert.False(files[0].Collate);
            Assert.Equal(8, files[0].PagesPerSheet);
            Assert.Equal("bw", files[1].ColorMode);
            Assert.True(files[1].Collate);
            Assert.Equal(2, files[1].PagesPerSheet);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Load_normalizes_explicit_bad_color_and_nup_values()
    {
        var dir = TempDir();
        try
        {
            File.WriteAllText(WorkspaceStateStore.PathForDataDirectory(dir), """
            {
              "tabs": [
                {
                  "title": "T",
                  "files": [
                    {"path": "a.pdf", "color_mode": " COLOR ", "collate": false, "pages_per_sheet": 3},
                    {"path": "b.pdf", "color_mode": "grey", "pages_per_sheet": 16},
                    {"path": "c.pdf", "color_mode": null, "pages_per_sheet": 0}
                  ]
                }
              ]
            }
            """, new UTF8Encoding(false));

            var loaded = WorkspaceStateStore.Load(dir);
            Assert.NotNull(loaded);
            var files = loaded!.Tabs[0].Files;
            Assert.Equal("color", files[0].ColorMode);
            Assert.False(files[0].Collate);
            Assert.Equal(1, files[0].PagesPerSheet);
            Assert.Equal("grayscale", files[1].ColorMode);
            Assert.True(files[1].Collate);
            Assert.Equal(16, files[1].PagesPerSheet);
            Assert.Equal("grayscale", files[2].ColorMode);
            Assert.Equal(1, files[2].PagesPerSheet);
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
