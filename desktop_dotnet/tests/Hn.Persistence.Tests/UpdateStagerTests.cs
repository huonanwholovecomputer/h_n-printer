using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Persistence.Tests;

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
    public void StageFile_archives_previous_ready_exe_into_previous_and_keeps_only_latest()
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
            Assert.False(File.Exists(Path.Combine(previous, "older-setup.exe")));
            Assert.True(File.Exists(Path.Combine(ready, "note.txt")));
            Assert.Equal(new[] { "old-setup.exe" }, Directory.GetFiles(previous).Select(Path.GetFileName).ToArray());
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

            var cmd = UpdateStager.BuildUpdateCommand(setup, @"C:\Program Files\h_n printer\hn-desktop.exe");
            Assert.Contains("@echo off", cmd);
            Assert.Contains("tasklist /FI \"IMAGENAME eq hn-desktop.exe\"", cmd);
            Assert.Contains(":wait", cmd);
            Assert.Contains("timeout /t 1 /nobreak >nul", cmd);
            Assert.Contains("start \"\" \"%SETUP%\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /DIR=\"C:\\Program Files\\h_n printer\"", cmd);
            Assert.Contains("exit /b %errorlevel%", cmd);
            Assert.Empty(Directory.GetFiles(dir, "*.cmd"));
            Assert.Throws<ArgumentException>(() => UpdateStager.BuildUpdateCommand(" ", "x.exe"));
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
