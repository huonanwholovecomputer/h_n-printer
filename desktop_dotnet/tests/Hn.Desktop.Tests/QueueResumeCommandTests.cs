using System.IO;
using System.Text.Json;
using Hn.Desktop.Diagnostics;
using Hn.Persistence;

namespace Hn.Desktop.Tests;

public class QueueResumeCommandTests
{
    private static string TempConfig(string prefix, out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "print_config.json");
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
    public void Busy_print_file_queues_to_config_and_operator_go_resumes_and_removes_batch()
    {
        using var fixtures = PdfFixtures.Create();
        var config = TempConfig("hn-queue-busy-", out var dir);
        try
        {
            File.WriteAllText(config, "{\"keep_marker\":{\"a\":1}}");
            var lockPath = Path.Combine(dir, "print-active.lock");

            using (var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            using (var writer = new StringWriter())
            {
                var code = PrintFileCommand.Run(
                    new[]
                    {
                        "--print-file", fixtures.OnePagePath,
                        "--printer", "HP LaserJet 1020",
                        "--duplex", "off",
                        "--copies", "1",
                        "--printer-backend", "record-only",
                        "--queue-config", config,
                    },
                    writer,
                    new StringReader(string.Empty));
                var output = writer.ToString();
                Assert.Equal(0, code);
                Assert.Contains("PRINT QUEUED backend=queue printAttempted=False printer=\"HP LaserJet 1020\"", output);
                Assert.Contains("pdf=\"one.pdf\"", output);
                Assert.Contains("queueId=1 resume=True reason=busy", output);
                Assert.DoesNotContain("PRINT START", output);
                Assert.DoesNotContain("PRINT OK", output);
            }

            var queued = PrintQueueStore.Read(config);
            Assert.True(queued.Exists && queued.Readable);
            var batch = Assert.Single(queued.Items);
            Assert.Equal(1, batch.Id);
            Assert.True(batch.Resume);
            var job = Assert.IsType<JsonElement>(Assert.Single(batch.Jobs));
            Assert.Equal(Path.GetFullPath(fixtures.OnePagePath), job.GetProperty("file_path").GetString());
            Assert.Equal("off", job.GetProperty("duplex").GetString());
            Assert.Equal(string.Empty, job.GetProperty("remedy_pending").GetString());
            using (var raw = JsonDocument.Parse(File.ReadAllText(config)))
            {
                Assert.Equal(1, raw.RootElement.GetProperty("keep_marker").GetProperty("a").GetInt32());
                Assert.Equal(JsonValueKind.Array, raw.RootElement.GetProperty("print_queue").ValueKind);
            }

            using (var writer = new StringWriter())
            {
                var code = QueueResumeCommand.Run(
                    new[] { "--queue-resume", config, "--printer-backend", "record-only" },
                    writer,
                    new StringReader("not-go\ngo\n"));
                var output = writer.ToString();
                Assert.Equal(0, code);
                Assert.Contains("QUEUE STATE config=", output);
                Assert.Contains("items=1 exists=True readable=True", output);
                Assert.Contains("QUEUE ITEM id=1 resume=True canResume=True jobs=1", output);
                Assert.Contains("QUEUE JOB batch=1 index=0 display=\"one.pdf\"", output);
                Assert.Contains("resumable=True remedyPending=\"\"", output);
                Assert.Contains("QUEUE WAITING OPERATOR batchId=1 jobs=1", output);
                Assert.Contains("只有 go 才继续（不自动续打）", output);
                Assert.Contains("PRINT OK backend=record-only printAttempted=False mode=simplex", output);
                Assert.Contains("QUEUE RESUMED batchId=1 jobs=1 removed=True remaining=0", output);
                var waitAt = output.IndexOf("QUEUE WAITING OPERATOR", StringComparison.Ordinal);
                var printAt = output.IndexOf("PRINT START", StringComparison.Ordinal);
                Assert.True(waitAt >= 0 && printAt > waitAt, output);
            }

            Assert.Equal(0, PrintQueueStore.Read(config).Count);
            using (var raw = JsonDocument.Parse(File.ReadAllText(config)))
            {
                Assert.Equal(1, raw.RootElement.GetProperty("keep_marker").GetProperty("a").GetInt32());
            }
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Resume_on_eof_or_non_go_never_prints_and_leaves_queue_untouched()
    {
        using var fixtures = PdfFixtures.Create();
        var config = TempConfig("hn-queue-defer-", out var dir);
        try
        {
            PrintQueueStore.Enqueue(config, new QueuedPrintBatch
            {
                Tab = "local",
                Created = 1766232000.0,
                Resume = true,
                Jobs = new List<JsonElement>
                {
                    JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                    {
                        ["file_path"] = Path.GetFullPath(fixtures.OnePagePath),
                        ["display_name"] = "one.pdf",
                        ["duplex"] = "off",
                        ["remedy_pending"] = string.Empty,
                    }),
                },
            });

            using (var writer = new StringWriter())
            {
                var code = QueueResumeCommand.Run(
                    new[] { "--queue-resume", config },
                    writer,
                    new StringReader(string.Empty));
                var output = writer.ToString();
                Assert.Equal(0, code);
                Assert.Contains("QUEUE WAITING OPERATOR batchId=1 jobs=1", output);
                Assert.Contains("QUEUE RESUME DEFERRED batchId=1 items=1 printed=0 reason=eof", output);
                Assert.DoesNotContain("PRINT START", output);
                Assert.DoesNotContain("PRINT OK", output);
            }

            Assert.Equal(1, PrintQueueStore.Read(config).Count);

            using (var writer = new StringWriter())
            {
                var code = QueueResumeCommand.Run(
                    new[] { "--queue-resume", config },
                    writer,
                    new StringReader("nope\n"));
                var output = writer.ToString();
                Assert.Equal(0, code);
                Assert.Contains("收到 'nope'，只有 go 才继续（不自动续打）", output);
                Assert.Contains("reason=eof", output);
                Assert.DoesNotContain("PRINT START", output);
            }

            Assert.Equal(1, PrintQueueStore.Read(config).Count);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Blocked_remedy_and_missing_path_batches_are_not_eligible_resume_targets()
    {
        using var fixtures = PdfFixtures.Create();
        var config = TempConfig("hn-queue-blocked-", out var dir);
        try
        {
            PrintQueueStore.Enqueue(config, new QueuedPrintBatch
            {
                Tab = "local",
                Created = 1.0,
                Resume = true,
                Jobs = new List<JsonElement>
                {
                    JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                    {
                        ["file_path"] = Path.GetFullPath(fixtures.OnePagePath),
                        ["display_name"] = "remedy.pdf",
                        ["duplex"] = "off",
                        ["remedy_pending"] = "RID-BLOCKED",
                    }),
                },
            });
            PrintQueueStore.Enqueue(config, new QueuedPrintBatch
            {
                Tab = "local",
                Created = 2.0,
                Resume = true,
                Jobs = new List<JsonElement>
                {
                    JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                    {
                        ["display_name"] = "missing-path.pdf",
                        ["duplex"] = "off",
                    }),
                },
            });

            using var writer = new StringWriter();
            var code = QueueResumeCommand.Run(
                new[] { "--queue-resume", config, "--printer-backend", "record-only" },
                writer,
                new StringReader("go\n"));
            var output = writer.ToString();
            Assert.Equal(0, code);
            Assert.Contains("QUEUE ITEM id=1 resume=True canResume=False jobs=1", output);
            Assert.Contains("QUEUE ITEM id=2 resume=True canResume=False jobs=1", output);
            Assert.Contains("remedyPending=\"RID-BLOCKED\"", output);
            Assert.Contains("QUEUE RESUME NONE eligible=0", output);
            Assert.DoesNotContain("QUEUE WAITING OPERATOR", output);
            Assert.DoesNotContain("PRINT START", output);
            Assert.DoesNotContain("PRINT OK", output);
            Assert.Equal(2, PrintQueueStore.Read(config).Count);
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
