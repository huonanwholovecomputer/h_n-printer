using Hn.Persistence;

namespace Hn.Persistence.Tests;

public class M3DuplexRemedyWriteFailureTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-remedy-write-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Resolve_abandon_update_save_fail_closed_and_keep_pending_record_and_pdf()
    {
        var dir = TempDir();
        try
        {
            var manifest = Path.Combine(dir, DuplexRemedyLedger.ManifestName);
            var ledger = new DuplexRemedyLedger(manifest, () => new DateTime(2026, 12, 30, 12, 0, 0));
            var pdfDir = Path.Combine(dir, DuplexRemedyLedger.PdfDirectoryName);
            Directory.CreateDirectory(pdfDir);
            var pdf = Path.Combine(pdfDir, "R1.pdf");
            File.WriteAllBytes(pdf, new byte[] { 1, 2, 3 });
            var record = DuplexRemedyLedger.MakeRecord(
                stage: DuplexRemedyLedger.StagePass1Done,
                reason: "TEST 半成品",
                printer: "TEST-Queue",
                pdf: pdf,
                now: new DateTime(2026, 12, 30, 12, 0, 0));
            record.Id = "R1";
            var added = ledger.Add(record);
            Assert.NotNull(added);

            // 允许读取、禁止替换/删除目标文件：模拟台账写盘失败（Save/Resolve/Abandon/Update 都必须失败关闭）。
            using (var readLock = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(ledger.Save(new[] { added! }));
                Assert.Null(ledger.Update("R1", r => r.LastError = "不应写入"));
                Assert.Null(ledger.Resolve("R1", "补打成功"));
                Assert.Null(ledger.Abandon("R1", "操作员作废"));

                var stillPending = ledger.Get("R1");
                Assert.NotNull(stillPending);
                Assert.Equal(DuplexRemedyLedger.StatePending, stillPending!.State);
                Assert.Equal("TEST 半成品", stillPending.Reason);
                Assert.True(File.Exists(pdf), "状态写回失败不得删除半成品 PDF 快照");
                Assert.Empty(Directory.GetFiles(dir, ".*.tmp"));
            }

            // 磁盘恢复后正常收尾，并删除快照 PDF。
            var resolved = ledger.Resolve("R1", "补打成功");
            Assert.NotNull(resolved);
            Assert.Equal(DuplexRemedyLedger.StateResolved, resolved!.State);
            Assert.False(File.Exists(pdf));

            // 写入目标被目录占用：Add/Save 明确返回失败而不是假成功。
            var brokenManifest = Path.Combine(dir, "broken_pending.json");
            Directory.CreateDirectory(brokenManifest);
            var broken = new DuplexRemedyLedger(brokenManifest);
            Assert.False(broken.Save(Array.Empty<DuplexRemedyRecord>()));
            Assert.Null(broken.Add(record));
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
