using System.IO;
using Hn.Desktop.Diagnostics;
using Hn.Persistence;
using Hn.Printing;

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

    [Fact]
    public void Manual_skip_with_state_dir_writes_pending_remedy_ledger_and_never_sends_pass_two()
    {
        using var fixtures = PdfFixtures.Create();
        var stateDir = Path.Combine(Path.GetTempPath(), "hn-printfile-remedy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDir);
        try
        {
            using var writer = new StringWriter();
            var code = PrintFileCommand.Run(
                new[]
                {
                    "--print-file", fixtures.SevenPagePath,
                    "--printer", "HP LaserJet 1020",
                    "--printer-backend", "record-only",
                    "--duplex", "manual",
                    "--skip-after-pass1",
                    "--state-dir", stateDir,
                },
                writer,
                new StringReader(string.Empty));
            var output = writer.ToString();
            Assert.Equal(0, code);
            Assert.Contains("PRINT STALLED id=", output);
            Assert.Contains("PRINT SKIPPED printAttempted=False mode=manual skipped=True reason=skip-after-pass1 remedyPending=", output);
            Assert.DoesNotContain("PRINT OK", output);
            Assert.DoesNotContain("PRINT GATE OPEN", output);

            var ledger = DuplexRemedyLedger.ForConfigDirectory(stateDir);
            Assert.True(File.Exists(ledger.ManifestPath));
            var record = Assert.Single(ledger.Load());
            Assert.Equal(DuplexRemedyLedger.StatePending, record.State);
            Assert.Equal(DuplexRemedyLedger.StagePass1Done, record.Stage);
            Assert.Equal("HP LaserJet 1020", record.Printer);
            Assert.Equal("A4", record.Paper);
            Assert.Equal(4, record.SheetCount);
            Assert.Equal(8, record.TotalSides);
            Assert.Equal("翻纸未确认/被跳过", record.Reason);
            var sourcePath = Path.GetFullPath(fixtures.SevenPagePath);
            Assert.NotEqual(sourcePath, record.Pdf);
            Assert.StartsWith(Path.Combine(stateDir, DuplexRemedyLedger.PdfDirectoryName), record.Pdf, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(record.Pdf), "ledger must own a snapshot PDF copy");
            Assert.True(File.Exists(sourcePath), "source PDF must never be taken over by the ledger");
            var filePlan = Assert.Single(record.FilePlans);
            Assert.Equal(Path.GetFileName(fixtures.SevenPagePath), filePlan.Label);
            Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7 }, filePlan.Pages.ToArray());
            Assert.True(filePlan.Duplex);
            Assert.Contains(record.Id, output);
        }
        finally
        {
            try
            {
                Directory.Delete(stateDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void Manual_success_with_state_dir_does_not_write_a_remedy_record()
    {
        using var fixtures = PdfFixtures.Create();
        var stateDir = Path.Combine(Path.GetTempPath(), "hn-printfile-remedy-ok-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDir);
        try
        {
            using var writer = new StringWriter();
            var code = PrintFileCommand.Run(
                new[]
                {
                    "--print-file", fixtures.SevenPagePath,
                    "--printer-backend", "record-only",
                    "--duplex", "manual",
                    "--state-dir", stateDir,
                },
                writer,
                new StringReader("go\n"));
            var output = writer.ToString();
            Assert.Equal(0, code);
            Assert.Contains("PRINT OK backend=record-only printAttempted=False mode=manual", output);
            Assert.DoesNotContain("PRINT STALLED", output);
            var ledger = DuplexRemedyLedger.ForConfigDirectory(stateDir);
            Assert.Empty(ledger.Load());
        }
        finally
        {
            try
            {
                Directory.Delete(stateDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void Auto_duplex_gate_requires_manual_confirmed_capable_queue()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-printfile-profiles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var noProfile = PrintFileCommand.CheckAutoDuplexCapability(
                PrintBackendKind.WinGdi, PrintSequenceMode.AutoDuplex, null, "TEST-QUEUE");
            Assert.NotNull(noProfile);
            Assert.Contains("未提供能力档案", noProfile);

            var manualOnlyPath = WriteProfiles(dir, "manual-only.json", autoDuplex: false, source: "manual");
            var manualOnly = PrintFileCommand.CheckAutoDuplexCapability(
                PrintBackendKind.WinGdi, PrintSequenceMode.AutoDuplex, manualOnlyPath, "TEST-QUEUE");
            Assert.NotNull(manualOnly);
            Assert.Contains("不支持自动双面", manualOnly);

            var probePath = WriteProfiles(dir, "probe.json", autoDuplex: true, source: "probe");
            var probe = PrintFileCommand.CheckAutoDuplexCapability(
                PrintBackendKind.WinGdi, PrintSequenceMode.AutoDuplex, probePath, "TEST-QUEUE");
            Assert.NotNull(probe);
            Assert.Contains("未人工盖章", probe);

            var manualAutoPath = WriteProfiles(dir, "manual-auto.json", autoDuplex: true, source: "manual");
            Assert.Null(PrintFileCommand.CheckAutoDuplexCapability(
                PrintBackendKind.WinGdi, PrintSequenceMode.AutoDuplex, manualAutoPath, "TEST-QUEUE"));
            Assert.Null(PrintFileCommand.CheckAutoDuplexCapability(
                PrintBackendKind.WinGdi, PrintSequenceMode.ManualDuplex, manualOnlyPath, "TEST-QUEUE"));
            Assert.Null(PrintFileCommand.CheckAutoDuplexCapability(
                PrintBackendKind.RecordOnly, PrintSequenceMode.AutoDuplex, manualOnlyPath, "TEST-QUEUE"));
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
    public void Real_auto_duplex_on_manual_only_profile_is_refused_before_starting_a_job()
    {
        using var fixtures = PdfFixtures.Create();
        var dir = Path.Combine(Path.GetTempPath(), "hn-printfile-profiles-run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var profilePath = WriteProfiles(dir, "manual-only.json", autoDuplex: false, source: "manual");
            using var writer = new StringWriter();
            var code = PrintFileCommand.Run(
                new[]
                {
                    "--print-file", fixtures.SevenPagePath,
                    "--printer", "TEST-QUEUE",
                    "--printer-backend", "win-gdi",
                    "--duplex", "auto",
                    "--profiles", profilePath,
                },
                writer,
                new StringReader(string.Empty));
            var output = writer.ToString();
            Assert.Equal(1, code);
            Assert.Contains("PRINT FAILED code=DUPLEX_UNSUPPORTED_MARKER printAttempted=False", output);
            Assert.Contains("不支持自动双面", output);
            Assert.DoesNotContain("PRINT START", output);
            Assert.DoesNotContain("PRINT DEVICE", output);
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
    public void Single_page_auto_request_is_degraded_to_simplex_before_the_capability_gate()
    {
        using var fixtures = PdfFixtures.Create();
        var dir = Path.Combine(Path.GetTempPath(), "hn-printfile-profiles-single-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var profilePath = WriteProfiles(dir, "manual-only.json", autoDuplex: false, source: "manual");
            using var writer = new StringWriter();
            var code = PrintFileCommand.Run(
                new[]
                {
                    "--print-file", fixtures.OnePagePath,
                    "--printer", "TEST-QUEUE",
                    "--printer-backend", "win-gdi",
                    "--duplex", "auto",
                    "--profiles", profilePath,
                },
                writer,
                new StringReader(string.Empty));
            var output = writer.ToString();
            Assert.NotEqual(0, code); // TEST-QUEUE 不存在：后端 CreateDC 失败，证明它已越过能力闸门进入作业路径
            Assert.Contains("PRINT START backend=win-gdi printAttempted=True mode=simplex", output);
            Assert.DoesNotContain("mode=auto", output);
            Assert.DoesNotContain("人工能力档案为不支持自动双面", output);
            Assert.DoesNotContain("PRINT DEVICE", output);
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
    public async Task Manual_operator_file_ignores_stale_trigger_and_continues_only_on_new_go()
    {
        using var fixtures = PdfFixtures.Create();
        var dir = Path.Combine(Path.GetTempPath(), "hn-printfile-opfile-go-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var opFile = Path.Combine(dir, "operator.txt");
        await File.WriteAllTextAsync(opFile, "s"); // 上一次遗留的跳过触发必须被清掉
        try
        {
            var producer = Task.Run(async () =>
            {
                await Task.Delay(500);
                await File.WriteAllTextAsync(opFile, "go");
            });
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            using var writer = new StringWriter();
            var code = PrintFileCommand.Run(
                new[]
                {
                    "--print-file", fixtures.SevenPagePath,
                    "--printer-backend", "record-only",
                    "--duplex", "manual",
                    "--operator-file", opFile,
                    "--state-dir", dir,
                },
                writer,
                new StringReader(string.Empty));
            stopwatch.Stop();
            await producer;
            var output = writer.ToString();
            Assert.Equal(0, code);
            Assert.True(stopwatch.ElapsedMilliseconds >= 400, $"stale trigger was not cleared (elapsed={stopwatch.ElapsedMilliseconds}ms)");
            Assert.Contains("PRINT WAITING OPERATOR", output);
            Assert.Contains("PRINT OK backend=record-only printAttempted=False mode=manual", output);
            Assert.Contains("pass1Sides=4 pass2Sides=4", output);
            Assert.DoesNotContain("PRINT SKIPPED", output);
            Assert.True(!File.Exists(opFile), "operator trigger file should be consumed");
            Assert.Empty(DuplexRemedyLedger.ForConfigDirectory(dir).Load());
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
    public async Task Manual_operator_file_s_skips_and_writes_pending_remedy_record()
    {
        using var fixtures = PdfFixtures.Create();
        var dir = Path.Combine(Path.GetTempPath(), "hn-printfile-opfile-skip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var opFile = Path.Combine(dir, "operator.txt");
        await File.WriteAllTextAsync(opFile, "go"); // 遗留的 go 不能被当成这次点击
        try
        {
            var producer = Task.Run(async () =>
            {
                await Task.Delay(400);
                await File.WriteAllTextAsync(opFile, "s");
            });
            using var writer = new StringWriter();
            var code = PrintFileCommand.Run(
                new[]
                {
                    "--print-file", fixtures.SevenPagePath,
                    "--printer", "HP LaserJet 1020",
                    "--printer-backend", "record-only",
                    "--duplex", "manual",
                    "--operator-file", opFile,
                    "--state-dir", dir,
                },
                writer,
                new StringReader(string.Empty));
            await producer;
            var output = writer.ToString();
            Assert.Equal(0, code);
            Assert.Contains("PRINT WAITING OPERATOR", output);
            Assert.Contains("PRINT SKIPPED printAttempted=False mode=manual skipped=True reason=operator_declined remedyPending=", output);
            Assert.DoesNotContain("PRINT OK", output);
            var record = Assert.Single(DuplexRemedyLedger.ForConfigDirectory(dir).Load());
            Assert.Equal(DuplexRemedyLedger.StatePending, record.State);
            Assert.Equal(4, record.SheetCount);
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

    private static string WriteProfiles(string dir, string fileName, bool autoDuplex, string source)
    {
        var path = Path.Combine(dir, fileName);
        PrinterProfileStore.WriteFile(path, new Dictionary<string, PrinterProfile>
        {
            ["TEST-QUEUE"] = new()
            {
                AutoDuplex = autoDuplex,
                CapabilitySource = source,
                ManualDuplex = !autoDuplex,
            },
        });
        return path;
    }
}
