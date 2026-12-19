using System.IO;
using Hn.Desktop.Diagnostics;
using Hn.Persistence;

namespace Hn.Desktop.Tests;

public class RemedyReprintCommandTests
{
    [Fact]
    public void Reprint_rebuilds_only_pass_two_from_pending_record_and_resolves_it()
    {
        using var fixtures = PdfFixtures.Create();
        var dir = Path.Combine(Path.GetTempPath(), "hn-remedy-reprint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var skipWriter = new StringWriter();
            var skipCode = PrintFileCommand.Run(
                new[]
                {
                    "--print-file", fixtures.SevenPagePath,
                    "--printer", "HP LaserJet 1020",
                    "--printer-backend", "record-only",
                    "--duplex", "manual",
                    "--skip-after-pass1",
                    "--state-dir", dir,
                },
                skipWriter,
                new StringReader(string.Empty));
            Assert.Equal(0, skipCode);
            Assert.Contains("PRINT SKIPPED", skipWriter.ToString());

            var ledger = DuplexRemedyLedger.ForConfigDirectory(dir);
            var pending = Assert.Single(ledger.Load());
            Assert.Equal(DuplexRemedyLedger.StatePending, pending.State);
            var snapshot = pending.Pdf;
            Assert.NotEqual(Path.GetFullPath(fixtures.SevenPagePath), snapshot);
            Assert.StartsWith(Path.Combine(dir, DuplexRemedyLedger.PdfDirectoryName), snapshot, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(snapshot));

            using var writer = new StringWriter();
            var code = RemedyReprintCommand.Run(
                new[]
                {
                    "--reprint-remedy", dir,
                    "--remedy-id", pending.Id,
                    "--printer-backend", "record-only",
                },
                writer);
            var output = writer.ToString();
            Assert.Equal(0, code);
            Assert.Contains($"REPRINT START backend=record-only printAttempted=False record={pending.Id} stage=pass1_done", output);
            Assert.Contains("sides=4", output);
            Assert.Contains("pages=空白 6 4 2", output);
            Assert.Contains("rotations=180,180,180,180", output);
            Assert.Contains("REPRINT OK backend=record-only printAttempted=False record=", output);
            Assert.Contains("state=resolved", output);

            Assert.Empty(ledger.Load());
            var done = Assert.Single(ledger.Load(includeDone: true));
            Assert.Equal(DuplexRemedyLedger.StateResolved, done.State);
            Assert.False(File.Exists(snapshot), "resolved record's snapshot should be cleaned up");
            Assert.True(File.Exists(fixtures.SevenPagePath), "resolving must never delete the operator's source PDF");

            using var againWriter = new StringWriter();
            var again = RemedyReprintCommand.Run(
                new[] { "--reprint-remedy", dir, "--remedy-id", pending.Id, "--printer-backend", "record-only" },
                againWriter);
            Assert.Equal(1, again);
            Assert.Contains("REPRINT FAILED code=INVALID_STATE", againWriter.ToString());
            Assert.DoesNotContain("REPRINT START", againWriter.ToString());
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
    public void Reprint_reports_missing_record_and_usage_errors_without_printing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-remedy-reprint-missing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var writer = new StringWriter();
            var missing = RemedyReprintCommand.Run(
                new[] { "--reprint-remedy", dir, "--remedy-id", "does-not-exist", "--printer-backend", "record-only" },
                writer);
            Assert.Equal(1, missing);
            Assert.Contains("REPRINT FAILED code=NOT_FOUND", writer.ToString());
            Assert.DoesNotContain("REPRINT START", writer.ToString());

            using var usageWriter = new StringWriter();
            var usage = RemedyReprintCommand.Run(new[] { "--reprint-remedy", dir }, usageWriter);
            Assert.Equal(2, usage);
            Assert.Contains("用法：--reprint-remedy", usageWriter.ToString());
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
