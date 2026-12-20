using System.IO;
using System.Text.Json;
using Hn.Desktop.Diagnostics;
using Hn.Persistence;

namespace Hn.Desktop.Tests;

public class StackPrintCommandTests
{
    private static string WriteManifest(string dir, object manifest)
    {
        var path = Path.Combine(dir, "stack-manifest.json");
        File.WriteAllText(path, JsonSerializer.Serialize(manifest));
        return path;
    }

    [Fact]
    public void Stack_record_only_runs_pass1_flip_pass2_then_take_and_reconciles()
    {
        using var fixtures = PdfFixtures.Create();
        var dir = Path.Combine(Path.GetTempPath(), "hn-stack-ok-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var manifest = WriteManifest(dir, new
            {
                printer = "HP LaserJet 1020",
                capacity = 30,
                state_dir = "stack-state",
                files = new object[]
                {
                    new { label = "two", title = "两页双面", pdf = fixtures.SevenPagePath, pages = new[] { 1, 2 }, duplex = true },
                    new { label = "three", title = "三页双面", pdf = fixtures.SevenPagePath, pages = new[] { 1, 2, 3 }, duplex = true },
                },
            });
            using var writer = new StringWriter();
            // 非 go 输入必须被忽略（不自动跳过）；只有两次显式 go 才走完翻面与取走。
            using var reader = new StringReader("no\ngo\nskip\ngo\n");
            var code = StackPrintCommand.Run(
                new[] { "--print-stack", manifest, "--printer-backend", "record-only" },
                writer,
                reader);
            var output = writer.ToString();

            Assert.True(code == 0, output);
            Assert.Contains("STACK START backend=record-only printAttempted=False printer=\"HP LaserJet 1020\" entries=2", output);
            Assert.Contains("STACK ENTRY seq=1 title=\"两页双面\" label=\"two\" pages=[1,2] duplex=True sheets=1 admitted=True", output);
            Assert.Contains("STACK ENTRY seq=2 title=\"三页双面\" label=\"three\" pages=[1,2,3] duplex=True sheets=2 admitted=True", output);
            Assert.Contains("STACK PASS1 OK backend=record-only printAttempted=False sides=3 sheets=3", output);
            Assert.Contains("completed=False", output);
            Assert.Contains("STACK STATE after_pass1 entries=2 pass1_done=2 secondPassCompleted=False active=2", output);
            Assert.Contains("STACK WAIT stage=stack-flip", output);
            Assert.Contains("只有 go 才继续", output);
            Assert.Contains("STACK PASS2 START sheets=3 sides=3 inflightActive=True", output);
            Assert.Contains("STACK PASS2 OK backend=record-only printAttempted=False sides=3 sheets=3", output);
            Assert.Contains("secondPassCompleted=True", output);
            Assert.Contains("STACK WAIT stage=stack-taken", output);
            Assert.Contains("STACK RECONCILE entries=2 active=2 originalSheets=3 presentSheets=3 takenSheets=0 secondPassEmpty=False secondPassCompleted=True", output);
            Assert.Contains("STACK COLLECT seq=1 title=\"两页双面\" sheets=1 taken=true", output);
            Assert.Contains("STACK COLLECT seq=2 title=\"三页双面\" sheets=2 taken=true", output);
            Assert.Contains("STACK CLEARED entries=2 sheets=3 presentSheets=0", output);
            Assert.Contains("STACK OK backend=record-only printAttempted=False printer=\"HP LaserJet 1020\" entries=2 sheets=3 sides=6 collected=3 pass2Completed=True", output);

            var stateDir = Path.Combine(dir, "stack-state");
            Assert.True(File.Exists(DuplexStackStore.ManifestPath(stateDir)));
            using (var clearedRaw = JsonDocument.Parse(File.ReadAllText(DuplexStackStore.ManifestPath(stateDir))))
            {
                Assert.Equal(0, clearedRaw.RootElement.GetProperty("entries").GetArrayLength());
            }

            Assert.Equal(3, DuplexStackStore.LoadManifestFile(Path.Combine(stateDir, "stack-after-pass2.json"))!.PresentSheetCount);
            var snapshot = DuplexStackStore.LoadManifestFile(Path.Combine(stateDir, "stack-after-pass2.json"));
            Assert.NotNull(snapshot);
            Assert.Equal(2, snapshot!.Count);
            Assert.All(snapshot.Entries, e =>
            {
                Assert.Equal(DuplexStack.StateDone, e.State);
            });
            Assert.Equal(new[] { 1, 2 }, snapshot.Entries.Select(e => e.SheetCount).ToArray());
            Assert.True(File.Exists(DuplexStackStore.ManifestPath(stateDir)));
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void Stack_refuses_busy_lock_and_existing_state_without_printing()
    {
        using var fixtures = PdfFixtures.Create();
        var dir = Path.Combine(Path.GetTempPath(), "hn-stack-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var manifest = WriteManifest(dir, new
            {
                state_dir = "stack-state",
                printer = "HP LaserJet 1020",
                files = new object[]
                {
                    new { label = "two", pdf = fixtures.SevenPagePath, pages = new[] { 1, 2 }, duplex = true },
                },
            });
            var stateDir = Path.Combine(dir, "stack-state");
            Directory.CreateDirectory(stateDir);

            using (var held = new FileStream(Path.Combine(stateDir, "print.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            using (var writer = new StringWriter())
            {
                var code = StackPrintCommand.Run(
                    new[] { "--print-stack", manifest, "--printer-backend", "record-only" },
                    writer,
                    new StringReader("go\ngo\n"));
                Assert.Equal(1, code);
                Assert.Contains("STACK FAILED code=STACK_BUSY", writer.ToString());
                Assert.DoesNotContain("STACK PASS1 START", writer.ToString());
                Assert.False(File.Exists(DuplexStackStore.ManifestPath(stateDir)));
            }

            File.Delete(Path.Combine(stateDir, "print.lock"));
            File.WriteAllText(DuplexStackStore.ManifestPath(stateDir), "{\"batch_id\":\"old\"}");
            using (var writer = new StringWriter())
            {
                var code = StackPrintCommand.Run(
                    new[] { "--print-stack", manifest, "--printer-backend", "record-only" },
                    writer,
                    new StringReader("go\ngo\n"));
                Assert.Equal(1, code);
                Assert.Contains("STACK FAILED code=STATE_EXISTS", writer.ToString());
                Assert.Contains("old", File.ReadAllText(DuplexStackStore.ManifestPath(stateDir)));
                Assert.DoesNotContain("STACK PASS1 START", writer.ToString());
            }
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void Stack_rejects_entry_over_capacity_before_printing()
    {
        using var fixtures = PdfFixtures.Create();
        var dir = Path.Combine(Path.GetTempPath(), "hn-stack-cap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var manifest = WriteManifest(dir, new
            {
                state_dir = "stack-state",
                capacity = 10,
                printer = "HP LaserJet 1020",
                files = new object[]
                {
                    new { label = "first", pdf = fixtures.SevenPagePath, pages = new[] { 1, 2, 3, 4, 5, 6, 7 }, duplex = true },
                    new { label = "second", pdf = fixtures.SevenPagePath, pages = new[] { 1, 2, 3, 4, 5, 6, 7 }, duplex = true },
                    new { label = "overflow", pdf = fixtures.SevenPagePath, pages = new[] { 1, 2, 3, 4, 5, 6, 7 }, duplex = true },
                },
            });
            using var writer = new StringWriter();
            var code = StackPrintCommand.Run(
                new[] { "--print-stack", manifest, "--printer-backend", "record-only" },
                writer,
                new StringReader("go\ngo\n"));
            var output = writer.ToString();
            Assert.Equal(1, code);
            Assert.Contains("STACK ENTRY seq=1", output);
            Assert.Contains("STACK ENTRY seq=2", output);
            Assert.Contains("STACK FAILED code=CAPACITY label=\"overflow\" sheets=4 reason=capacity", output);
            Assert.DoesNotContain("STACK PASS1 START", output);
            Assert.False(File.Exists(DuplexStackStore.ManifestPath(Path.Combine(dir, "stack-state"))));
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
