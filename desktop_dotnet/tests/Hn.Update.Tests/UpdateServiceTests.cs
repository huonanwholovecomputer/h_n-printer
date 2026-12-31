using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Update.Tests;

public class UpdateServiceTests
{
    private const string PublicKey = "CIwAsHEcYc9fuYCc2fh9f5i6ZaXAtM5vo4XPcEJb1AM=";
    private const string ManifestJson = "{\"version\":\"9.10.0\",\"url\":\"https://hn-space.cn/updates/h_n_printer_setup_9.10.0.exe\",\"sha256\":\"ae3003de30ffcb30c079d801d437174939e0bbc76e146ca7957fb81906f51365\",\"notes\":\"TEST update notes\",\"sig_algo\":\"ed25519\",\"sig\":\"AfVRaZwa4AeBNtendST+lLX8R+yKaXhkeH4KXrSnvnG0XQEPGFf9XBCVnXPqYeTD36K4n0Emn/3msSHrkpDFCg==\"}";
    private static readonly byte[] Package = Encoding.UTF8.GetBytes("TEST-UPDATE-PACKAGE-9.10.0");

    private sealed class Handler : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Responses { get; } = new();
        public List<string> Urls { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            if (Responses.Count == 0) throw new InvalidOperationException("no scripted response");
            return Task.FromResult(Responses.Dequeue()(request));
        }
    }

    private static HttpResponseMessage Json(string text, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(text, Encoding.UTF8, "application/json") };

    private static string TempRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-updatesvc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void IsNewerVersion_compares_numeric_segments_with_suffix_and_empty_current()
    {
        Assert.True(UpdateService.IsNewerVersion("1.0.0", "1.0.1"));
        Assert.True(UpdateService.IsNewerVersion("9.9.9", "9.10.0"));
        Assert.True(UpdateService.IsNewerVersion("4.9.1", "v4.10.0-beta"));
        Assert.False(UpdateService.IsNewerVersion("9.10.0", "9.10.0"));
        Assert.False(UpdateService.IsNewerVersion("9.11.0", "9.10.9"));
        Assert.False(UpdateService.IsNewerVersion("1.0.0", "1.0.0-rc1"));
        Assert.True(UpdateService.IsNewerVersion("", "0.0.1"));
        Assert.True(UpdateService.IsNewerVersion(null, "1"));
        Assert.False(UpdateService.IsNewerVersion("1.0", null));
        Assert.True(UpdateService.IsNewerVersion("1.0", "1.0.0.1"));
    }

    [Fact]
    public async Task Check_then_prepare_downloads_verifies_stages_writes_rollback_note_and_metadata_without_command()
    {
        var root = TempRoot();
        try
        {
            var handler = new Handler();
            handler.Responses.Enqueue(_ => Json(ManifestJson));
            handler.Responses.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Package) });
            var service = new UpdateService(new HttpClient(handler), root, PublicKey, currentVersion: "9.9.0",
                clock: () => new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.FromHours(8)));

            var check = await service.CheckAsync();
            Assert.True(check.Success, check.Error);
            Assert.True(check.UpdateAvailable);
            Assert.Equal("9.9.0", check.CurrentVersion);
            Assert.Equal("9.10.0", check.LatestVersion);
            Assert.NotNull(check.Manifest);

            var prepared = await service.PrepareAsync(check.Manifest!, currentVersion: "9.9.0");
            Assert.True(prepared.Success, prepared.Error);
            Assert.Equal("9.10.0", prepared.Version);
            var expectedStaged = Path.Combine(root, "ready", "h_n_printer_setup_9.10.0.exe");
            Assert.Equal(expectedStaged, prepared.StagedPath);
            Assert.Equal(Package, await File.ReadAllBytesAsync(expectedStaged));
            Assert.NotNull(prepared.RollbackNotePath);
            var note = await File.ReadAllTextAsync(prepared.RollbackNotePath!);
            Assert.Contains("从版本：9.9.0", note);
            Assert.Contains("目标版本：9.10.0", note);
            Assert.Contains("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-", note);
            Assert.True(File.Exists(Path.Combine(root, "last_update.json")));
            var meta = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, "last_update.json")))!.AsObject();
            Assert.Equal("9.10.0", meta["version"]!.GetValue<string>());
            Assert.Equal(expectedStaged, meta["setup_path"]!.GetValue<string>());
            Assert.False(File.Exists(Path.Combine(root, "update.cmd")));
            Assert.False(File.Exists(Path.Combine(root, "downloads", "h_n_printer_setup_9.10.0.exe")));
            Assert.Empty(Directory.GetFiles(root, "*.part", SearchOption.AllDirectories));
            Assert.Equal(2, handler.Urls.Count);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task Prepare_reports_hash_mismatch_without_leaving_ready_or_temp_or_note()
    {
        var root = TempRoot();
        try
        {
            var handler = new Handler();
            handler.Responses.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Package) });
            var service = new UpdateService(new HttpClient(handler), root, PublicKey, currentVersion: "9.9.0");
            var manifest = new ValidatedUpdateManifest("9.10.0", "https://hn-space.cn/updates/h_n_printer_setup_9.10.0.exe",
                "sha256", new string('0', 64), null, null, null, new JsonObject { ["version"] = "9.10.0" });
            var result = await service.PrepareAsync(manifest);
            Assert.False(result.Success);
            Assert.Contains("哈希校验失败", result.Error);
            Assert.Null(result.StagedPath);
            Assert.False(File.Exists(Path.Combine(root, "ready", "h_n_printer_setup_9.10.0.exe")));
            Assert.False(File.Exists(Path.Combine(root, "downloads", "h_n_printer_setup_9.10.0.exe")));
            Assert.Empty(Directory.GetFiles(root, "*.part", SearchOption.AllDirectories));
            Assert.False(File.Exists(Path.Combine(root, "update_rollback_note.txt")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task Check_reports_not_available_for_same_version_and_failure_when_manifest_unavailable()
    {
        var root = TempRoot();
        try
        {
            var handler = new Handler();
            handler.Responses.Enqueue(_ => Json(ManifestJson));
            handler.Responses.Enqueue(_ => Json("error", HttpStatusCode.InternalServerError));
            handler.Responses.Enqueue(_ => Json("{\"version\":\"1.0\"}"));
            var service = new UpdateService(new HttpClient(handler), root, PublicKey, currentVersion: "9.10.0");

            var same = await service.CheckAsync();
            Assert.True(same.Success, same.Error);
            Assert.False(same.UpdateAvailable);
            Assert.NotNull(same.Manifest);

            var failed = await service.CheckAsync();
            Assert.False(failed.Success);
            Assert.Null(failed.Manifest);
            Assert.Contains("HTTP 500", failed.Error);

            var badManifest = await service.CheckAsync();
            Assert.False(badManifest.Success);
            Assert.False(badManifest.UpdateAvailable);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task Write_command_for_explicit_user_action_creates_cmd_only_when_called_and_never_executes()
    {
        var root = TempRoot();
        try
        {
            var handler = new Handler();
            var service = new UpdateService(new HttpClient(handler), root, PublicKey, currentVersion: "9.10.0");
            var setup = Path.Combine(root, "ready", "h_n_printer_setup_9.10.0.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(setup)!);
            await File.WriteAllBytesAsync(setup, Package);

            var missing = Assert.Throws<UpdateManifestException>(() =>
                service.WriteCommandForExplicitUserAction(Path.Combine(root, "missing.exe"), @"C:\Apps\hn-desktop.exe"));
            Assert.Contains("不存在", missing.Message);
            Assert.False(File.Exists(Path.Combine(root, "update.cmd")));

            var cmdPath = service.WriteCommandForExplicitUserAction(setup, @"C:\Apps\hn-desktop.exe");
            Assert.Equal(Path.Combine(root, "update.cmd"), cmdPath);
            Assert.True(File.Exists(cmdPath));
            var text = await File.ReadAllTextAsync(cmdPath);
            Assert.Contains("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-", text);
            Assert.Contains(setup, text);
            Assert.Contains("tasklist /FI \"IMAGENAME eq hn-desktop.exe\"", text);
            Assert.Contains($"start \"\" /wait \"%SETUP%\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /DIR=\"C:\\Program Files\\h_n printer\"", text);
            Assert.Contains("if errorlevel 1 goto install_failed", text);
            Assert.Contains("Hn.Desktop.exe", text);
            Assert.Contains("INSTALL_FAILED.txt", text);
            Assert.Contains("update_rollback_note.txt", text);
            Assert.Contains("请勿删除或覆盖", text);
            Assert.DoesNotContain("del /q", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("move /y", text, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(handler.Urls);
        }
        finally
        {
            Cleanup(root);
        }
    }
}
