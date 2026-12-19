using System.IO;
using Hn.Desktop.Diagnostics;

namespace Hn.Desktop.Tests;

public class PrintFileCommandTests
{
    [Fact]
    public void Backend_resolution_defaults_to_record_only_and_explicit_arg_beats_environment()
    {
        Assert.Equal(PrintBackendKind.RecordOnly, PrintFileCommand.ResolveBackendKind(null, null));
        Assert.Equal(PrintBackendKind.RecordOnly, PrintFileCommand.ResolveBackendKind(null, "record-only"));
        Assert.Equal(PrintBackendKind.WinGdi, PrintFileCommand.ResolveBackendKind(null, "win-gdi"));
        Assert.Equal(PrintBackendKind.WinGdi, PrintFileCommand.ResolveBackendKind("win-gdi", null));
        Assert.Equal(PrintBackendKind.WinGdi, PrintFileCommand.ResolveBackendKind("csharp", null));
        Assert.Equal(PrintBackendKind.RecordOnly, PrintFileCommand.ResolveBackendKind("record-only", "win-gdi"));
        Assert.Throws<FormatException>(() => PrintFileCommand.ResolveBackendKind("something-else", null));
    }

    [Fact]
    public void Record_only_simplex_run_reports_plan_and_never_touches_the_printer()
    {
        using var fixtures = PdfFixtures.Create();
        using var writer = new StringWriter();
        using var reader = new StringReader(string.Empty);
        var code = PrintFileCommand.Run(
            new[]
            {
                "--print-file", fixtures.OnePagePath,
                "--printer", "HP LaserJet 1020",
                "--printer-backend", "record-only",
                "--duplex", "off",
                "--copies", "2",
            },
            writer,
            reader);
        var output = writer.ToString();
        Assert.Equal(0, code);
        Assert.Contains("PRINT START backend=record-only printAttempted=False mode=simplex", output);
        Assert.Contains("PRINT OK backend=record-only printAttempted=False mode=simplex", output);
        Assert.Contains("sides=2 sheets=2 chunks=1", output);
        Assert.DoesNotContain("PRINT DEVICE", output);
    }

    [Fact]
    public void Record_only_manual_run_skips_on_eof_instead_of_auto_continuing()
    {
        using var fixtures = PdfFixtures.Create();
        using var writer = new StringWriter();
        using var reader = new StringReader(string.Empty);
        var code = PrintFileCommand.Run(
            new[]
            {
                "--print-file", fixtures.SevenPagePath,
                "--printer-backend", "record-only",
                "--duplex", "manual",
            },
            writer,
            reader);
        var output = writer.ToString();
        Assert.Equal(0, code);
        Assert.Contains("PRINT PASS1 OK sides=4 sheets=4", output);
        Assert.Contains("PRINT SKIPPED printAttempted=False mode=manual skipped=True reason=operator_declined", output);
        Assert.DoesNotContain("PRINT OK", output);
    }

    [Fact]
    public void Record_only_manual_run_only_goes_to_pass_two_after_explicit_go()
    {
        using var fixtures = PdfFixtures.Create();
        using var writer = new StringWriter();
        using var reader = new StringReader("go\n");
        var code = PrintFileCommand.Run(
            new[]
            {
                "--print-file", fixtures.SevenPagePath,
                "--printer-backend", "record-only",
                "--duplex", "manual",
            },
            writer,
            reader);
        var output = writer.ToString();
        Assert.Equal(0, code);
        Assert.Contains("PRINT PASS1 OK sides=4 sheets=4", output);
        Assert.Contains("PRINT GATE OPEN", output);
        Assert.Contains("PRINT OK backend=record-only printAttempted=False mode=manual", output);
        Assert.Contains("pass1Sides=4 pass2Sides=4", output);
    }

    [Fact]
    public void Record_only_manual_skip_after_pass1_never_prompts_or_sends_pass_two()
    {
        using var fixtures = PdfFixtures.Create();
        using var writer = new StringWriter();
        using var reader = new StringReader("go\n");
        var code = PrintFileCommand.Run(
            new[]
            {
                "--print-file", fixtures.SevenPagePath,
                "--printer-backend", "record-only",
                "--duplex", "manual",
                "--skip-after-pass1",
            },
            writer,
            reader);
        var output = writer.ToString();
        Assert.Equal(0, code);
        Assert.Contains("PRINT SKIPPED printAttempted=False mode=manual skipped=True reason=skip-after-pass1", output);
        Assert.DoesNotContain("PRINT GATE OPEN", output);
        Assert.DoesNotContain("PRINT OK", output);
    }

    [Fact]
    public void Explicit_real_backend_without_printer_name_is_a_usage_error()
    {
        using var fixtures = PdfFixtures.Create();
        using var writer = new StringWriter();
        var code = PrintFileCommand.Run(
            new[] { "--print-file", fixtures.OnePagePath, "--printer-backend", "win-gdi" },
            writer,
            new StringReader(string.Empty));
        Assert.Equal(2, code);
        Assert.Contains("必须同时给出 --printer", writer.ToString());
        Assert.DoesNotContain("PRINT START", writer.ToString());
    }

    [Fact]
    public void Unknown_duplex_mode_and_missing_file_fail_without_starting_a_job()
    {
        using var fixtures = PdfFixtures.Create();
        using var writer = new StringWriter();
        var badMode = PrintFileCommand.Run(
            new[] { "--print-file", fixtures.OnePagePath, "--duplex", "sideways", "--printer-backend", "record-only" },
            writer,
            new StringReader(string.Empty));
        Assert.Equal(2, badMode);
        Assert.Contains("--duplex 只能是 off/auto/manual", writer.ToString());

        var missing = PrintFileCommand.Run(
            new[] { "--print-file", Path.Combine(fixtures.DirectoryPath, "missing.pdf"), "--printer-backend", "record-only" },
            writer,
            new StringReader(string.Empty));
        Assert.Equal(1, missing);
        Assert.Contains("PRINT FAILED code=NOT_FOUND", writer.ToString());
    }
}
