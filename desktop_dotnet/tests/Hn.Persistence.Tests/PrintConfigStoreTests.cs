using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Persistence.Tests;

public class PrintConfigStoreTests
{
    private static string TempDir(string prefix, out string dir)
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
    public void Missing_config_reads_as_empty_document_and_first_save_creates_without_backup()
    {
        var path = TempDir("hn-printconfig-missing-", out var dir);
        try
        {
            var doc = PrintConfigStore.Read(path);
            Assert.False(doc.Exists);
            Assert.Empty(doc.Keys);
            Assert.Null(doc.PaperSize);

            doc.PaperSize = "A5";
            doc.ScaleMode = "fit";
            doc.ScalePercent = 100;
            doc.BlankSplitAsk = true;
            doc.BlankSplitThresholdManual = 0.4;
            doc.BigJobChunkThreshold = 60;
            doc.CloudEnabled = false;
            var backup = PrintConfigStore.Save(path, doc);

            Assert.Null(backup);
            Assert.True(doc.Exists);
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(PrintConfigStore.BackupPathFor(path)));
            var again = PrintConfigStore.Read(path);
            Assert.True(again.Exists);
            Assert.Equal("A5", again.PaperSize);
            Assert.Equal("fit", again.ScaleMode);
            Assert.Equal(100, again.ScalePercent);
            Assert.Equal(true, again.BlankSplitAsk);
            Assert.Equal(0.4, again.BlankSplitThresholdManual);
            Assert.Equal(60, again.BigJobChunkThreshold);
            Assert.Equal(false, again.CloudEnabled);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Save_preserves_unknown_root_and_nested_fields_and_creates_restorable_backup()
    {
        var path = TempDir("hn-printconfig-roundtrip-", out var dir);
        try
        {
            const string original = """
            {
              "paper_size": "A4",
              "blank_split_ask": true,
              "blank_split_threshold_manual": 0.4,
              "big_job_chunk_threshold": 60,
              "custom_top": { "deep": [1, { "x": "中文" }], "flag": true },
              "default_task_options": { "unknown_ui": { "pin": [1, 2] }, "paper": "A4" },
              "print_queue": [
                { "id": 1, "tab": "local", "resume": true, "unknown_batch": "keep",
                  "jobs": [ { "file_path": "x.pdf", "unknown_job": { "k": [1, 2] } } ] }
              ],
              "printer_profiles": {
                "HP LaserJet 1020": { "auto_duplex": false, "capability_source": "manual", "manual_duplex": true, "unknown_profile_field": { "n": 7 } }
              },
              "_future_v9": [1, 2, 3]
            }
            """;
            File.WriteAllText(path, original, new UTF8Encoding(false));

            var doc = PrintConfigStore.Read(path);
            Assert.True(doc.Exists);
            Assert.Equal("A4", doc.PaperSize);
            Assert.Equal(true, doc.BlankSplitAsk);
            Assert.Equal(0.4, doc.BlankSplitThresholdManual);
            doc.PaperSize = "A5";
            doc.BlankSplitThresholdManual = 0.5;
            doc.BigJobChunkThreshold = 80;
            doc.SetString("blank_split_ask", "false"); // 只改点名键；未知值类型原样保留，不在存储层擅自归一

            var backup = PrintConfigStore.Save(path, doc);
            Assert.Equal(PrintConfigStore.BackupPathFor(path), backup);
            Assert.NotNull(backup);
            Assert.True(File.Exists(backup));
            Assert.Equal(original, File.ReadAllText(backup!, Encoding.UTF8));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

            using var saved = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var root = saved.RootElement;
            Assert.Equal("A5", root.GetProperty("paper_size").GetString());
            Assert.Equal(0.5, root.GetProperty("blank_split_threshold_manual").GetDouble());
            Assert.Equal(80, root.GetProperty("big_job_chunk_threshold").GetInt32());
            Assert.Equal("false", root.GetProperty("blank_split_ask").GetString());
            Assert.Equal(JsonValueKind.True, root.GetProperty("custom_top").GetProperty("flag").ValueKind);
            Assert.Equal("中文", root.GetProperty("custom_top").GetProperty("deep")[1].GetProperty("x").GetString());
            Assert.Equal(1, root.GetProperty("default_task_options").GetProperty("unknown_ui").GetProperty("pin")[0].GetInt32());
            Assert.Equal("keep", root.GetProperty("print_queue")[0].GetProperty("unknown_batch").GetString());
            Assert.Equal(2, root.GetProperty("print_queue")[0].GetProperty("jobs")[0].GetProperty("unknown_job").GetProperty("k")[1].GetInt32());
            Assert.Equal(7, root.GetProperty("printer_profiles").GetProperty("HP LaserJet 1020").GetProperty("unknown_profile_field").GetProperty("n").GetInt32());
            Assert.Equal(3, root.GetProperty("_future_v9")[2].GetInt32());

            // 备份仍是旧版完整原文，可被 Read 解析
            var fromBackup = PrintConfigStore.Read(backup!);
            Assert.Equal("A4", fromBackup.PaperSize);

            // 回退：从 .bak 恢复后 live 回到原始配置
            PrintConfigStore.RestoreBackup(path);
            Assert.Equal(original, File.ReadAllText(path, Encoding.UTF8));
            var restored = PrintConfigStore.Read(path);
            Assert.Equal("A4", restored.PaperSize);
            Assert.True(restored.BlankSplitAsk);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Corrupt_or_non_object_config_is_rejected_without_overwriting()
    {
        var path = TempDir("hn-printconfig-corrupt-", out var dir);
        try
        {
            var corruptBytes = Encoding.UTF8.GetBytes("{\"paper_size\": \"A4\", bad");
            File.WriteAllBytes(path, corruptBytes);
            Assert.Throws<InvalidDataException>(() => PrintConfigStore.Read(path));
            Assert.Throws<InvalidDataException>(() => PrintConfigStore.Update(path, d => d.PaperSize = "A5"));
            Assert.Equal(corruptBytes, File.ReadAllBytes(path));
            Assert.False(File.Exists(PrintConfigStore.BackupPathFor(path)));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

            File.WriteAllText(path, "[1,2,3]", new UTF8Encoding(false));
            Assert.Throws<InvalidDataException>(() => PrintConfigStore.Read(path));
            Assert.Throws<InvalidDataException>(() => PrintConfigStore.Update(path, d => d.PaperSize = "A5"));
            Assert.Equal("[1,2,3]", File.ReadAllText(path, Encoding.UTF8));
            Assert.False(File.Exists(PrintConfigStore.BackupPathFor(path)));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Update_mutates_named_settings_and_restore_without_backup_throws()
    {
        var path = TempDir("hn-printconfig-update-", out var dir);
        try
        {
            var missingBackup = PrintConfigStore.BackupPathFor(path);
            Assert.Throws<FileNotFoundException>(() => PrintConfigStore.RestoreBackup(path));
            Assert.False(File.Exists(missingBackup));

            File.WriteAllText(path, "{\"paper_size\":\"A4\",\"custom_keep\":{\"v\":1}}", new UTF8Encoding(false));
            var updated = PrintConfigStore.Update(path, d =>
            {
                d.PaperSize = "A3";
                d.BigJobChunkPauseMs = 450;
                d.PrinterHealthGate = false;
            });
            Assert.Equal("A3", updated.PaperSize);
            Assert.Equal(450, updated.BigJobChunkPauseMs);
            Assert.Equal(false, updated.PrinterHealthGate);
            Assert.True(File.Exists(PrintConfigStore.BackupPathFor(path)));
            var saved = PrintConfigStore.Read(path);
            Assert.Equal(1, saved.GetNode("custom_keep")!["v"]!.GetValue<int>());
            Assert.Equal("A4", PrintConfigStore.Read(PrintConfigStore.BackupPathFor(path)).PaperSize);

            // mutate 抛异常时不得写盘/动备份
            var before = File.ReadAllBytes(path);
            var backupBefore = File.ReadAllBytes(PrintConfigStore.BackupPathFor(path));
            Assert.Throws<InvalidOperationException>(() => PrintConfigStore.Update(path, d =>
            {
                d.PaperSize = "A5";
                throw new InvalidOperationException("boom");
            }));
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Equal(backupBefore, File.ReadAllBytes(PrintConfigStore.BackupPathFor(path)));

            // createBackup=false 时不产生/不覆盖备份
            File.Delete(PrintConfigStore.BackupPathFor(path));
            PrintConfigStore.Update(path, d => d.PaperSize = "A5", createBackup: false);
            Assert.False(File.Exists(PrintConfigStore.BackupPathFor(path)));
            Assert.Equal("A5", PrintConfigStore.Read(path).PaperSize);
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
