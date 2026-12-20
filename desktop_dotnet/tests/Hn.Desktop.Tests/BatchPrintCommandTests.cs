using System.IO;
using System.Text.Json;
using Hn.Desktop.Diagnostics;

namespace Hn.Desktop.Tests;

public class BatchPrintCommandTests
{
    private static string WriteManifest(string dir, object manifest)
    {
        var path = Path.Combine(dir, "manifest.json");
        File.WriteAllText(path, JsonSerializer.Serialize(manifest));
        return path;
    }

    [Fact]
    public void Blank_split_prints_simplex_blocks_first_and_deducts_tray_after_pickup()
    {
        using var fixtures = PdfFixtures.Create();
        var dir = Path.Combine(Path.GetTempPath(), "hn-batch-split-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 清单故意把双面文件放前面：拆单后单面块必须置顶（PlanBlocks）。
            var manifest = WriteManifest(dir, new
            {
                interactive = true,
                printer = "HP LaserJet 1020",
                files = new object[]
                {
                    new { label = "duplex4", pdf = fixtures.SevenPagePath, pages = new[] { 1, 2, 3, 4 }, duplex = true },
                    new { label = "simplex5", pdf = fixtures.SevenPagePath, pages = new[] { 1, 2, 3, 4, 5 }, duplex = false },
                },
            });
            var ledger = Path.Combine(dir, "tray.json");
            File.WriteAllText(ledger, "{\"sheets\":12,\"note\":\"keep\"}");

            using var writer = new StringWriter();
            using var reader = new StringReader("go\ngo\n");
            var code = BatchPrintCommand.Run(
                new[]
                {
                    "--print-batch", manifest,
                    "--printer-backend", "record-only",
                    "--tray-ledger", ledger,
                },
                writer,
                reader);
            var output = writer.ToString();

            Assert.Equal(0, code);
            Assert.Contains("BATCH START backend=record-only printAttempted=False interactive=True", output);
            Assert.Contains("split=True blocks=2", output);
            Assert.Contains("percent=71.4", output);

            var simplexAt = output.IndexOf("BATCH BLOCK index=1 kind=simplex labels=\"simplex5\"", StringComparison.Ordinal);
            var manualAt = output.IndexOf("BATCH BLOCK index=2 kind=manual labels=\"duplex4\"", StringComparison.Ordinal);
            var pickupAt = output.IndexOf("BATCH PICKUP WAIT sheets=5", StringComparison.Ordinal);
            var deductAt = output.IndexOf("BATCH TRAY DEDUCT deducted=5 before=12 after=7", StringComparison.Ordinal);
            Assert.True(simplexAt >= 0 && manualAt > simplexAt, output);
            Assert.True(pickupAt > simplexAt && pickupAt < manualAt, output);
            Assert.True(deductAt > pickupAt && deductAt < manualAt, output);
            Assert.Contains("PRINT OK backend=record-only printAttempted=False mode=simplex printer=\"HP LaserJet 1020\" block=1 labels=\"simplex5\" sides=5 sheets=5", output);
            Assert.Contains("PRINT PASS1 OK sides=2 sheets=2 pass1Pages=[1,3]", output);
            Assert.Contains("sides=4 sheets=2 pass1Sides=2 pass2Sides=2", output);
            Assert.Contains("BATCH OK backend=record-only printAttempted=False printer=\"HP LaserJet 1020\" blocks=2 sides=9 sheets=7 split=True", output);

            using var doc = JsonDocument.Parse(File.ReadAllText(ledger));
            Assert.Equal(7, doc.RootElement.GetProperty("sheets").GetInt32());
            Assert.Equal(5, doc.RootElement.GetProperty("last_deducted").GetInt32());
            Assert.Equal("keep", doc.RootElement.GetProperty("note").GetString());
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
    public void Non_interactive_keeps_original_order_without_split_or_tray_deduction()
    {
        using var fixtures = PdfFixtures.Create();
        var dir = Path.Combine(Path.GetTempPath(), "hn-batch-nosplit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var manifest = WriteManifest(dir, new
            {
                interactive = false,
                files = new object[]
                {
                    new { label = "duplex4", pdf = fixtures.SevenPagePath, pages = new[] { 1, 2, 3, 4 }, duplex = true },
                    new { label = "simplex5", pdf = fixtures.SevenPagePath, pages = new[] { 1, 2, 3, 4, 5 }, duplex = false },
                },
            });
            var ledger = Path.Combine(dir, "tray.json");
            File.WriteAllText(ledger, "{\"sheets\":12}");

            using var writer = new StringWriter();
            using var reader = new StringReader("go\n");
            var code = BatchPrintCommand.Run(
                new[]
                {
                    "--print-batch", manifest,
                    "--printer-backend", "record-only",
                    "--tray-ledger", ledger,
                },
                writer,
                reader);
            var output = writer.ToString();

            Assert.Equal(0, code);
            Assert.Contains("interactive=False", output);
            Assert.Contains("splittable=True split=False blocks=2", output);
            Assert.Contains("BATCH BLOCK index=1 kind=manual labels=\"duplex4\"", output);
            Assert.Contains("BATCH BLOCK index=2 kind=simplex labels=\"simplex5\"", output);
            Assert.DoesNotContain("BATCH PICKUP", output);
            Assert.DoesNotContain("BATCH TRAY DEDUCT", output);
            Assert.Contains("BATCH OK backend=record-only printAttempted=False", output);
            Assert.Equal(12, JsonDocument.Parse(File.ReadAllText(ledger)).RootElement.GetProperty("sheets").GetInt32());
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
    public void Cli_no_interactive_overrides_manifest_and_copies_are_rejected_with_usage()
    {
        using var fixtures = PdfFixtures.Create();
        var dir = Path.Combine(Path.GetTempPath(), "hn-batch-usage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var manifest = WriteManifest(dir, new
            {
                interactive = true,
                files = new object[]
                {
                    new { label = "duplex4", pdf = fixtures.SevenPagePath, pages = new[] { 1, 2, 3, 4 }, duplex = true },
                    new { label = "simplex5", pdf = fixtures.SevenPagePath, pages = new[] { 1, 2, 3, 4, 5 }, duplex = false },
                },
            });
            using (var writer = new StringWriter())
            using (var reader = new StringReader("go\n"))
            {
                var code = BatchPrintCommand.Run(
                    new[] { "--print-batch", manifest, "--printer-backend", "record-only", "--no-interactive" },
                    writer,
                    reader);
                Assert.Equal(0, code);
                Assert.Contains("interactive=False", writer.ToString());
                Assert.Contains("split=False", writer.ToString());
                Assert.DoesNotContain("BATCH PICKUP", writer.ToString());
            }

            var badManifest = Path.Combine(dir, "bad.json");
            File.WriteAllText(badManifest, JsonSerializer.Serialize(new
            {
                files = new object[]
                {
                    new { label = "dup", pdf = fixtures.OnePagePath, pages = new[] { 1 }, duplex = false, copies = 2 },
                },
            }));
            using (var writer = new StringWriter())
            {
                var code = BatchPrintCommand.Run(
                    new[] { "--print-batch", badManifest, "--printer-backend", "record-only" },
                    writer,
                    new StringReader(string.Empty));
                Assert.Equal(2, code);
                Assert.Contains("copies=1", writer.ToString());
            }

            var missingManifest = Path.Combine(dir, "missing.json");
            File.WriteAllText(missingManifest, JsonSerializer.Serialize(new
            {
                files = new object[]
                {
                    new { label = "gone", pdf = Path.Combine(dir, "not-there.pdf"), pages = new[] { 1 }, duplex = false },
                },
            }));
            using (var writer = new StringWriter())
            {
                var code = BatchPrintCommand.Run(
                    new[] { "--print-batch", missingManifest, "--printer-backend", "record-only" },
                    writer,
                    new StringReader(string.Empty));
                Assert.Equal(1, code);
                Assert.Contains("PRINT FAILED code=BATCH_FAILED", writer.ToString());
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
}
