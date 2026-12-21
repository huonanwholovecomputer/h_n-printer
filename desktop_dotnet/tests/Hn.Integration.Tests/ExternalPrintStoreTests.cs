using System.IO;
using System.Text.Json.Nodes;
using Hn.PrintWatch;

namespace Hn.Integration.Tests;

public class ExternalPrintStoreTests
{
    private static string TempLedger()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-ledger-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "external_prints.json");
    }

    private static void Cleanup(string path)
    {
        try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch (IOException) { }
    }

    private static ExternalPrintRecord Rec(string printer = "TEST-Printer", int job = 1, string detected = "2026-12-21 10:00:00", long submitted = 100, int pages = 5, string duplex = "on") =>
        ExternalPrintRules.Normalize(new ExternalPrintRecord
        {
            Printer = printer, JobId = job, DetectedAt = detected, Submitted = submitted, Pages = pages, Duplex = duplex,
            Document = "TEST-文档.docx", User = "TEST-User", Copies = 1, Status = "new",
        });

    [Fact]
    public void Add_is_idempotent_by_key_persists_snake_case_json_and_enforces_max_entries()
    {
        var path = TempLedger();
        try
        {
            var store = new ExternalPrintStore(path);
            Assert.Empty(store.Load());
            Assert.True(store.Add(Rec()));
            Assert.False(store.Add(Rec()));
            Assert.True(store.Add(Rec(job: 2, detected: "2026-12-21 10:00:01", submitted: 101)));
            Assert.Equal(2, store.Count);
            var reloaded = new ExternalPrintStore(path);
            Assert.Equal(2, reloaded.Count);
            Assert.True(reloaded.Has("TEST-Printer", 1));
            Assert.True(reloaded.Has("TEST-Printer", 1, 100));
            Assert.False(reloaded.Has("TEST-Printer", 1, 999));
            Assert.True(File.Exists(path));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonArray;
            Assert.NotNull(root);
            Assert.Equal(2, root!.Count);
            Assert.Equal("TEST-文档.docx", root[0]!["document"]!.GetValue<string>());
            Assert.Equal("on", root[0]!["duplex"]!.GetValue<string>());
            Assert.True(root[0]!.AsObject().ContainsKey("simplex_pages"));

            var capPath = TempLedger();
            try
            {
                var rows = new JsonArray();
                for (var i = 0; i < ExternalPrintStore.MaxEntries + 5; i++)
                {
                    rows.Add(ExternalPrintStore.ToJson(Rec(job: i + 1, detected: "2026-12-21 10:00:00", submitted: 1000 + i)));
                }

                File.WriteAllText(capPath, rows.ToJsonString());
                var capStore = new ExternalPrintStore(capPath);
                Assert.Equal(ExternalPrintStore.MaxEntries, capStore.Count);
                Assert.Equal(6, capStore.Load()[0].JobId);
                Assert.True(capStore.Add(Rec(job: 9999, submitted: 9999)));
                Assert.Equal(ExternalPrintStore.MaxEntries, new ExternalPrintStore(capPath).Count);
                Assert.Equal(7, new ExternalPrintStore(capPath).Load()[0].JobId);
            }
            finally
            {
                Cleanup(capPath);
            }
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void Update_and_manual_mutations_preserve_monitor_and_manual_fields_and_normalize_single_page_duplex()
    {
        var path = TempLedger();
        try
        {
            var store = new ExternalPrintStore(path);
            store.Add(Rec());
            Assert.True(store.Update(Rec(pages: 1, duplex: "on") with { Document = "TEST-updated" }));
            Assert.Equal("off", store.Load()[0].Duplex);
            Assert.Equal("TEST-updated", store.Load()[0].Document);
            Assert.False(store.Update(Rec(job: 999)));

            var pages = store.SetPages(0, 3);
            Assert.NotNull(pages);
            Assert.Equal(3, pages!.Pages);
            Assert.Equal("confirmed", pages.PagesSource);
            Assert.Null(store.SetPages(99, 4));

            Assert.Throws<ArgumentException>(() => store.SetStatus(0, "bogus"));
            var confirmed = store.SetStatus(0, "confirmed");
            Assert.Equal("confirmed", confirmed!.Status);

            Assert.Throws<ArgumentException>(() => store.SetManualStatus(0, "bogus"));
            var manual = store.SetManualStatus(0, "sent", " TEST-操作员 ", "2026-12-21 11:00:00");
            Assert.Equal("sent", manual!.ManualStatus);
            Assert.Equal("TEST-操作员", manual.ManualStatusBy);
            Assert.Equal("confirmed", manual.Status);

            Assert.Throws<ArgumentException>(() => store.SetManualMeta(0, "x", "bad"));
            Assert.Null(store.SetManualMeta(0));
            var meta = store.SetManualMeta(0, "  " + new string('名', 40) + "  ", "self");
            Assert.Equal(32, meta!.ManualOwner.Length);
            Assert.Equal("self", meta.ManualType);
            Assert.Equal("confirmed", new ExternalPrintStore(path).Load()[0].Status);
            Assert.Equal("sent", new ExternalPrintStore(path).Load()[0].ManualStatus);
            Assert.Equal("self", new ExternalPrintStore(path).Load()[0].ManualType);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void Corrupt_file_is_backed_up_as_corrupt_and_wrapped_or_dirty_rows_are_tolerated_and_deduped()
    {
        var path = TempLedger();
        try
        {
            File.WriteAllText(path, "{broken-json");
            var store = new ExternalPrintStore(path);
            Assert.Empty(store.Load());
            Assert.True(File.Exists(path + ".corrupt"));
            Assert.Equal("{broken-json", File.ReadAllText(path + ".corrupt"));
            Assert.True(store.Add(Rec()));
            Assert.Equal(1, store.Count);

            var wrapped = Path.Combine(Path.GetDirectoryName(path)!, "wrapped.json");
            var duplicated = JsonNode.Parse(ExternalPrintStore.ToJson(Rec()).ToJsonString())!.AsObject();
            var second = duplicated.DeepClone().AsObject();
            second["document"] = "TEST-second-dup";
            var dirty = new JsonObject { ["job_id"] = "not-a-number-ok", ["pages"] = "2", ["duplex"] = "ON" };
            var root = new JsonObject { ["items"] = new JsonArray(duplicated, second, dirty, "bad-row", 42) };
            File.WriteAllText(wrapped, root.ToJsonString());
            var wrappedStore = new ExternalPrintStore(wrapped);
            var loaded = wrappedStore.Load();
            Assert.Equal(2, loaded.Count);
            Assert.Equal("TEST-文档.docx", loaded[0].Document);

            var nonList = Path.Combine(Path.GetDirectoryName(path)!, "nonlist.json");
            File.WriteAllText(nonList, "{\"items\":42}");
            Assert.Empty(new ExternalPrintStore(nonList).Load());
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void Has_distinguishes_spooler_restart_identity_with_submitted_and_known_keys_include_it()
    {
        var path = TempLedger();
        try
        {
            var store = new ExternalPrintStore(path);
            store.Add(Rec(job: 12, detected: "2026-12-20 08:00:00", submitted: 0));
            store.Add(Rec(job: 12, detected: "2026-12-21 09:00:00", submitted: 1000));
            Assert.Equal(2, store.Count);
            Assert.True(store.Has("TEST-Printer", 12, 0));
            Assert.True(store.Has("TEST-Printer", 12, 1000));
            Assert.True(store.Has("TEST-Printer", 12));
            Assert.False(store.Has("TEST-Printer", 12, 999));
            Assert.False(store.Has("Other-Printer", 12));
            var keys = store.KnownJobKeys();
            Assert.Contains(("TEST-Printer", 12, 0L), keys);
            Assert.Contains(("TEST-Printer", 12, 1000L), keys);
            Assert.Equal(2, keys.Count);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void Clear_and_save_are_atomic_utf8_without_tmp_and_force_reload_re_reflects_disk()
    {
        var path = TempLedger();
        try
        {
            var store = new ExternalPrintStore(path);
            store.Add(Rec());
            store.Clear();
            Assert.Empty(store.Load());
            Assert.True(File.Exists(path));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
            Assert.Empty(new ExternalPrintStore(path).Load());
            Assert.Empty(JsonNode.Parse(File.ReadAllText(path))!.AsArray());

            File.WriteAllText(path, "[" + ExternalPrintStore.ToJson(Rec(job: 5, submitted: 500)).ToJsonString() + "]");
            Assert.Empty(store.Load(force: false));
            var reloaded = store.Load(force: true);
            Assert.Single(reloaded);
            Assert.Equal(5, reloaded[0].JobId);
            Assert.Equal("TEST-文档.docx", JsonNode.Parse(File.ReadAllText(path))![0]!["document"]!.GetValue<string>());
            store.Save();
            Assert.Contains("TEST-文档.docx", File.ReadAllText(path));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
            Assert.Throws<ArgumentException>(() => new ExternalPrintStore(" "));
        }
        finally
        {
            Cleanup(path);
        }
    }
}
