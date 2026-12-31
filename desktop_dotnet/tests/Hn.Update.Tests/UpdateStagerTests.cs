using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Update.Tests;

public class UpdateStagerTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-stager-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private static ValidatedUpdateManifest ManifestFor(byte[] bytes, string url = "https://hn-space.cn/updates/h_n_printer_setup_9.9.9.exe")
    {
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return new ValidatedUpdateManifest("9.9.9", url, "sha256", hash, "ed25519", "TEST-SIG", "notes",
            new JsonObject { ["version"] = "9.9.9", ["url"] = url, ["sha256"] = hash });
    }

    [Fact]
    public void StageFile_verifies_moves_to_ready_and_rechecks_staged_hash()
    {
        var dir = TempDir();
        try
        {
            var root = Path.Combine(dir, "updates");
            var data = Encoding.UTF8.GetBytes("TEST-INSTALLER-READY");
            var manifest = ManifestFor(data);
            var downloaded = Path.Combine(dir, "download.part");
            File.WriteAllBytes(downloaded, data);

            var staged = UpdateStager.StageFile(downloaded, manifest, root);
            var expected = Path.Combine(root, "ready", "h_n_printer_setup_9.9.9.exe");
            Assert.Equal(expected, staged);
            Assert.Equal(data, File.ReadAllBytes(staged));
            Assert.False(File.Exists(downloaded));
            Assert.True(Directory.Exists(Path.Combine(root, "previous")));
            Assert.True(UpdateManifestValidator.VerifyFileHash(staged, "sha256", manifest.ExpectedHash));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void StageFile_archives_previous_ready_exe_into_previous_and_preserves_existing_rollback_packages()
    {
        var dir = TempDir();
        try
        {
            var root = Path.Combine(dir, "updates");
            var ready = Path.Combine(root, "ready");
            var previous = Path.Combine(root, "previous");
            Directory.CreateDirectory(ready);
            Directory.CreateDirectory(previous);
            File.WriteAllText(Path.Combine(ready, "old-setup.exe"), "TEST-OLD-SETUP");
            File.WriteAllText(Path.Combine(ready, "note.txt"), "keep");
            File.WriteAllText(Path.Combine(previous, "older-setup.exe"), "TEST-OLDER");

            var data = Encoding.UTF8.GetBytes("TEST-NEW-SETUP");
            var manifest = ManifestFor(data);
            var downloaded = Path.Combine(dir, "new.exe");
            File.WriteAllBytes(downloaded, data);
            var staged = UpdateStager.StageFile(downloaded, manifest, root);

            Assert.True(File.Exists(staged));
            Assert.False(File.Exists(Path.Combine(ready, "old-setup.exe")));
            Assert.True(File.Exists(Path.Combine(previous, "old-setup.exe")));
            Assert.Equal("TEST-OLD-SETUP", File.ReadAllText(Path.Combine(previous, "old-setup.exe")));
            // 旧的回滚包不得被删除或覆盖：previous 里原有 older-setup.exe 继续保留。
            Assert.True(File.Exists(Path.Combine(previous, "older-setup.exe")));
            Assert.Equal("TEST-OLDER", File.ReadAllText(Path.Combine(previous, "older-setup.exe")));
            Assert.True(File.Exists(Path.Combine(ready, "note.txt")));
            Assert.Equal(
                new[] { "old-setup.exe", "older-setup.exe" },
                Directory.GetFiles(previous).Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray());
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void StageFile_never_overwrites_existing_previous_backup_when_names_collide()
    {
        var dir = TempDir();
        try
        {
            var root = Path.Combine(dir, "updates");
            var ready = Path.Combine(root, "ready");
            var previous = Path.Combine(root, "previous");
            Directory.CreateDirectory(ready);
            Directory.CreateDirectory(previous);
            File.WriteAllText(Path.Combine(previous, "old-setup.exe"), "TEST-PREV-BACKUP");
            File.WriteAllText(Path.Combine(ready, "old-setup.exe"), "TEST-READY-OLD");

            var data = Encoding.UTF8.GetBytes("TEST-NEW-SETUP");
            var manifest = ManifestFor(data);
            var downloaded = Path.Combine(dir, "new.exe");
            File.WriteAllBytes(downloaded, data);
            var staged = UpdateStager.StageFile(downloaded, manifest, root);

            Assert.Equal(data, File.ReadAllBytes(staged));
            Assert.Equal("TEST-PREV-BACKUP", File.ReadAllText(Path.Combine(previous, "old-setup.exe")));
            Assert.Equal("TEST-READY-OLD", File.ReadAllText(Path.Combine(previous, "old-setup-2.exe")));
            Assert.False(File.Exists(Path.Combine(ready, "old-setup.exe")));
            Assert.Equal(
                new[] { "old-setup-2.exe", "old-setup.exe" },
                Directory.GetFiles(previous).Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray());
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void StageFile_prunes_previous_to_latest_three_and_never_deletes_just_archived_previous()
    {
        var dir = TempDir();
        try
        {
            var root = Path.Combine(dir, "updates");
            var ready = Path.Combine(root, "ready");
            var previous = Path.Combine(root, "previous");
            Directory.CreateDirectory(ready);
            Directory.CreateDirectory(previous);
            var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (var i = 1; i <= 5; i++)
            {
                var path = Path.Combine(previous, $"rollback-{i}.exe");
                File.WriteAllText(path, $"TEST-ROLLBACK-{i}");
                File.SetLastWriteTimeUtc(path, baseTime.AddDays(i));
            }

            // 本次 ready 里的旧包时间故意最老（模拟拷贝保留旧 mtime）：也绝不能淘汰本次刚归档的包。
            var readyOld = Path.Combine(ready, "just-archived.exe");
            File.WriteAllText(readyOld, "TEST-JUST-ARCHIVED");
            File.SetLastWriteTimeUtc(readyOld, baseTime.AddDays(-30));

            var data = Encoding.UTF8.GetBytes("TEST-NEW-SETUP");
            var manifest = ManifestFor(data);
            var downloaded = Path.Combine(dir, "new.exe");
            File.WriteAllBytes(downloaded, data);
            UpdateStager.StageFile(downloaded, manifest, root);

            var names = Directory.GetFiles(previous, "*.exe")
                .Select(Path.GetFileName)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            Assert.Equal(3, names.Length);
            // 最近写入的两份旧包 + 本次刚归档的包保留；最老的 rollback-1/2/3 被淘汰。
            Assert.Contains("just-archived.exe", names);
            Assert.Contains("rollback-4.exe", names);
            Assert.Contains("rollback-5.exe", names);
            Assert.Equal("TEST-JUST-ARCHIVED", File.ReadAllText(Path.Combine(previous, "just-archived.exe")));
            Assert.False(File.Exists(Path.Combine(previous, "rollback-1.exe")));
            Assert.False(File.Exists(Path.Combine(previous, "rollback-2.exe")));
            Assert.False(File.Exists(Path.Combine(previous, "rollback-3.exe")));
            Assert.True(File.Exists(Path.Combine(root, "ready", "h_n_printer_setup_9.9.9.exe")));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void StageFile_archives_same_named_ready_package_before_replacing_with_new_version()
    {
        var dir = TempDir();
        try
        {
            var root = Path.Combine(dir, "updates");
            var ready = Path.Combine(root, "ready");
            Directory.CreateDirectory(ready);
            File.WriteAllText(Path.Combine(ready, "h_n_printer_setup_9.9.9.exe"), "TEST-OLD-SAME-NAME");

            var data = Encoding.UTF8.GetBytes("TEST-NEW-SAME-NAME");
            var manifest = ManifestFor(data);
            var downloaded = Path.Combine(dir, "download.part");
            File.WriteAllBytes(downloaded, data);
            var staged = UpdateStager.StageFile(downloaded, manifest, root);

            Assert.Equal(data, File.ReadAllBytes(staged));
            var previous = Path.Combine(root, "previous");
            Assert.True(File.Exists(Path.Combine(previous, "h_n_printer_setup_9.9.9.exe")));
            Assert.Equal("TEST-OLD-SAME-NAME", File.ReadAllText(Path.Combine(previous, "h_n_printer_setup_9.9.9.exe")));
            Assert.Equal("TEST-NEW-SAME-NAME", File.ReadAllText(staged));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void StageFile_rejects_hash_mismatch_and_missing_source_without_touching_ready()
    {
        var dir = TempDir();
        try
        {
            var root = Path.Combine(dir, "updates");
            var data = Encoding.UTF8.GetBytes("TEST-EXPECTED");
            var manifest = ManifestFor(data);
            var tampered = Path.Combine(dir, "tampered.exe");
            File.WriteAllBytes(tampered, Encoding.UTF8.GetBytes("TEST-TAMPERED"));
            var error = Assert.Throws<UpdateManifestException>(() => UpdateStager.StageFile(tampered, manifest, root));
            Assert.Contains("哈希校验失败", error.Message);
            Assert.True(File.Exists(tampered));
            Assert.False(Directory.Exists(Path.Combine(root, "ready")));

            var missing = Assert.Throws<UpdateManifestException>(() => UpdateStager.StageFile(Path.Combine(dir, "missing.exe"), manifest, root));
            Assert.Contains("不存在", missing.Message);
            var noUrl = manifest with { Url = null };
            Assert.Throws<UpdateManifestException>(() => UpdateStager.StageFile(tampered, noUrl, root));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void InferInstallerFileName_sanitizes_traversal_queries_and_falls_back()
    {
        Assert.Equal("h_n_printer_setup_9.9.9.exe", UpdateStager.InferInstallerFileName("https://hn-space.cn/updates/h_n_printer_setup_9.9.9.exe"));
        Assert.Equal("evil_name.exe", UpdateStager.InferInstallerFileName("https://hn-space.cn/updates/..%2Fevil%3Fname.exe?x=1"));
        Assert.Equal("TEST_file_1.exe", UpdateStager.InferInstallerFileName("https://hn-space.cn/updates/TEST file 1.exe"));
        Assert.Equal("h_n_printer_setup.exe", UpdateStager.InferInstallerFileName("https://hn-space.cn/updates/"));
        Assert.Equal("h_n_printer_setup.exe", UpdateStager.InferInstallerFileName(""));
        Assert.Equal("h_n_printer_setup.exe", UpdateStager.InferInstallerFileName("https://hn-space.cn/updates/.."));
        Assert.DoesNotContain("/", UpdateStager.InferInstallerFileName("https://hn-space.cn/%2e%2e%2f%2e%2e%2fevil.exe"));
        Assert.DoesNotContain("\\", UpdateStager.InferInstallerFileName("https://hn-space.cn/%5c%5cevil.exe"));
    }

    [Fact]
    public void Rollback_note_and_update_command_contain_paths_version_and_silent_switches_without_executing()
    {
        var dir = TempDir();
        try
        {
            var setup = Path.Combine(dir, "updates", "ready", "h_n_printer_setup_9.9.9.exe");
            var notePath = UpdateStager.WriteRollbackNote(Path.Combine(dir, "updates"), "9.9.8", "9.9.9", setup,
                @"C:\Program Files\h_n printer", new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.FromHours(8)));
            Assert.Equal(Path.Combine(dir, "updates", "update_rollback_note.txt"), notePath);
            var note = File.ReadAllText(notePath, Encoding.UTF8);
            Assert.Contains("2026-12-21 12:00:00", note);
            Assert.Contains("从版本：9.9.8  →  目标版本：9.9.9", note);
            Assert.Contains(setup, note);
            Assert.Contains(Path.Combine(dir, "updates", "previous"), note);
            Assert.Contains("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-", note);
            Assert.Contains(@"/DIR=""C:\Program Files\h_n printer""", note);
            Assert.Contains("请勿删除或覆盖", note);

            const string targetDir = @"C:\Program Files\h_n printer";
            var oldExe = Path.Combine(targetDir, "HN打印工具.exe");
            var desktopExe = Path.Combine(targetDir, "Hn.Desktop.exe");
            var cmd = UpdateStager.BuildUpdateCommand(setup, oldExe);
            Assert.Contains("@echo off", cmd);
            Assert.Contains("chcp 65001 >nul", cmd);
            Assert.Contains("tasklist /FI \"IMAGENAME eq HN打印工具.exe\"", cmd);
            Assert.Contains(":wait", cmd);
            Assert.Contains("timeout /t 1 /nobreak >nul", cmd);
            // H-5：安装器必须等待完成（/wait）并检查退出码；成功后自动重启（优先 Hn.Desktop.exe，旧 exe 兜底）。
            Assert.Contains($"start \"\" /wait \"%SETUP%\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /DIR=\"{targetDir}\"", cmd);
            Assert.DoesNotContain("start \"\" \"%SETUP%\"", cmd);
            Assert.Contains("if errorlevel 1 goto install_failed", cmd);
            Assert.Contains(":install_failed", cmd);
            Assert.Contains(":restart", cmd);
            Assert.Contains($"if exist \"{desktopExe}\" (start \"\" \"{desktopExe}\") else (start \"\" \"{oldExe}\")", cmd);
            // 失败说明 + 回滚提示：写 INSTALL_FAILED.txt、提示 previous 与 update_rollback_note.txt 并打开说明。
            Assert.Contains("更新安装失败", cmd);
            Assert.Contains("INSTALL_FAILED.txt", cmd);
            Assert.Contains("update_rollback_note.txt", cmd);
            Assert.Contains("回滚", cmd);
            Assert.Contains("notepad", cmd);
            Assert.Contains("%PREVIOUS%", cmd);
            Assert.True(cmd.IndexOf(":wait", StringComparison.Ordinal) < cmd.IndexOf("start \"\" /wait", StringComparison.Ordinal));
            Assert.True(cmd.IndexOf("start \"\" /wait", StringComparison.Ordinal) < cmd.IndexOf(":install_failed", StringComparison.Ordinal));
            Assert.True(cmd.IndexOf(":install_failed", StringComparison.Ordinal) < cmd.IndexOf(":restart", StringComparison.Ordinal));
            Assert.True(cmd.IndexOf(":restart", StringComparison.Ordinal) < cmd.IndexOf("exit /b 0", StringComparison.Ordinal));
            // previous\ 只提示不删除不搬移：保留上一版回滚包。
            Assert.DoesNotContain("del /q", cmd, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("move /y", cmd, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("previous\\*.exe", cmd, StringComparison.OrdinalIgnoreCase);

            // exePath 本身就是 Hn.Desktop.exe 时直接启动，不再重复 if exist 分支。
            var sameCmd = UpdateStager.BuildUpdateCommand(setup, desktopExe);
            Assert.Contains($"start \"\" \"{desktopExe}\"", sameCmd);
            Assert.DoesNotContain($"if exist \"{desktopExe}\"", sameCmd);

            Assert.Empty(Directory.GetFiles(dir, "*.cmd"));
            Assert.Throws<ArgumentException>(() => UpdateStager.BuildUpdateCommand(" ", "x.exe"));
            Assert.Throws<ArgumentException>(() => UpdateStager.BuildUpdateCommand("x.exe", " "));
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
