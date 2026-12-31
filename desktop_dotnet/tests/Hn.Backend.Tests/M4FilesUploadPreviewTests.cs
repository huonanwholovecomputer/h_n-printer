using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Files;
using Hn.Backend.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Hn.Backend.Tests;

/// <summary>M4：文件白名单/新格式上传魔数/待定字段 + 预览 Office 扩展 + admin/storage 空缩略图目录清理。</summary>
public class M4FilesUploadPreviewTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-m4-upload-" + Guid.NewGuid().ToString("N"));
    public M4FilesUploadPreviewTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeWeChat : IWeChatSessionClient
    {
        public Task<WeChatSessionResult> ExchangeAsync(string code, string appId, string appSecret, CancellationToken cancellationToken = default)
            => Task.FromResult(WeChatSessionResult.Success(code.StartsWith("TEST-CODE-", StringComparison.Ordinal) ? code["TEST-CODE-".Length..] : "wx-" + code));
    }

    private sealed class Host : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Http { get; init; }
        public required BackendOptions Options { get; init; }
        public required SqliteConnectionFactory Factory { get; init; }
        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            try { await App.StopAsync(); } catch (ObjectDisposedException) { }
            await App.DisposeAsync();
        }
    }

    private static BackendOptions BaseOptions(string root) => new()
    {
        DatabasePath = Path.Combine(root, "backend.db"), ConversionLockDirectory = Path.Combine(root, "locks"),
        PricingPath = Path.Combine(root, "pricing.json"), RetentionConfigPath = Path.Combine(root, "retention_config.json"),
        AvatarDirectory = Path.Combine(root, "avatars"), UploadDirectory = Path.Combine(root, "uploads-custom"), FontDirectory = Path.Combine(root, "fonts"),
        PublicBaseUrl = "https://cloud.example.test", LoginTokenSecret = "TEST-LOGIN-SECRET-NOT-REAL-0123456789",
        SuperAdminOpenId = "TEST-SUPER-OPENID", AdminOpenIds = new[] { "TEST-ADMIN-A", "TEST-ADMIN-B" },
        LegacyPrinterToken = "TEST-LEGACY-PRINTER-TOKEN", WeChatAppId = "TEST-WX-APPID", WeChatAppSecret = "TEST-WX-SECRET-NOT-REAL",
        SchedulerEnabled = false, UserQuotaBytes = 8L * 1024 * 1024, PublisherQuotaBytes = 8L * 1024 * 1024,
    };

    private async Task<Host> StartAsync(string sub)
    {
        var root = Path.Combine(_root, sub);
        Directory.CreateDirectory(root);
        var options = BaseOptions(root);
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options, new FakeWeChat());
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new Host
        {
            App = app, Http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) },
            Options = options, Factory = app.Services.GetRequiredService<SqliteConnectionFactory>(),
        };
    }

    private static JsonObject ParseJson(string text) => JsonNode.Parse(text) as JsonObject ?? new JsonObject();

    private static async Task<(HttpStatusCode Status, JsonObject Body, string Raw)> SendAsync(Host host, HttpMethod method, string path,
        JsonObject? body = null, string? bearer = null, HttpContent? content = null)
    {
        if (body is not null) content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await host.Http.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, ParseJson(raw), raw);
    }

    private static async Task<string> LoginAsync(Host host, string openId)
    {
        var (status, body, raw) = await SendAsync(host, HttpMethod.Post, "/api/login", new JsonObject { ["code"] = "TEST-CODE-" + openId });
        Assert.True(status == HttpStatusCode.OK, raw);
        Assert.True(body["success"]?.GetValue<bool>() == true, raw);
        return body["token"]!.GetValue<string>();
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body, string Raw)> UploadAsync(Host host, string bearer, string fileName,
        byte[] bytes, string? contentType = "application/octet-stream")
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        if (contentType is not null) file.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        form.Add(file, "file", fileName);
        return await SendAsync(host, HttpMethod.Post, "/api/upload", bearer: bearer, content: form);
    }

    private static byte[] OleBytes(int length = 72)
    {
        var data = new byte[length];
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(data, 0);
        for (var i = 8; i < length; i++) data[i] = (byte)(i % 251);
        return data;
    }

    private static byte[] ZipBytes(byte third, byte fourth)
    {
        var data = new byte[40];
        data[0] = (byte)'P'; data[1] = (byte)'K'; data[2] = third; data[3] = fourth;
        for (var i = 4; i < data.Length; i++) data[i] = (byte)(i % 251);
        return data;
    }

    [Fact]
    public async Task New_formats_upload_accepted_with_magic_mime_pending_fields_and_preview_flags()
    {
        Assert.Contains("wps", FileStorageService.AllowedExtensions);
        Assert.Contains("et", FileStorageService.AllowedExtensions);
        Assert.Contains("rtf", FileStorageService.AllowedExtensions);
        Assert.Contains("dps", FileStorageService.AllowedExtensions);
        Assert.Contains("odp", FileStorageService.AllowedExtensions);
        foreach (var original in new[] { "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "csv", "md", "jpg", "jpeg", "png", "bmp", "gif", "webp", "tiff", "tif" })
            Assert.Contains(original, FileStorageService.AllowedExtensions);
        Assert.Contains("html", FileStorageService.DangerousExtensions);
        Assert.Contains("svg", FileStorageService.DangerousExtensions);
        Assert.DoesNotContain("wps", FileStorageService.DangerousExtensions);
        foreach (var ext in new[] { "doc", "docx", "md", "txt", "csv", "xls", "xlsx", "wps", "et", "rtf", "ppt", "pptx", "dps", "odp" })
            Assert.Contains(ext, FileStorageService.PricePendingLocalExtensions);
        Assert.DoesNotContain("pdf", FileStorageService.PricePendingLocalExtensions);

        var host = await StartAsync("accept");
        await using var guard = host;
        var token = await LoginAsync(host, "TEST-ADMIN-A");
        var ole = OleBytes();
        var rtf = Encoding.ASCII.GetBytes(" \r\n\t{\\rtf1\\ansi TEST-RTF}");
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4\nTEST-UPLOAD\n");
        var zip = ZipBytes(0x03, 0x04);

        var cases = new (string Name, byte[] Bytes, string? ContentType, bool PricePending, bool HasPreview)[]
        {
            ("TEST-a.wps", ole, "application/octet-stream", true, true),
            ("TEST-b.et", ole, "application/octet-stream", true, true),
            ("TEST-c.dps", zip, "application/octet-stream", true, true),
            ("TEST-d.dps", ole, "application/octet-stream", true, true),
            ("TEST-e.odp", zip, "application/octet-stream", true, true),
            ("TEST-f.odp", ZipBytes(0x05, 0x06), "application/octet-stream", true, true),
            ("TEST-g.rtf", rtf, "application/msword", true, true),
            ("TEST-h.rtf", rtf, "application/rtf", true, true),
            ("TEST-i.rtf", rtf, "text/rtf", true, true),
            ("TEST-j.rtf", rtf, "application/octet-stream", true, true),
            ("TEST-k.rtf", rtf, null, true, true),
            ("TEST-price.txt", Encoding.UTF8.GetBytes("TEST pending text"), "application/octet-stream", true, false),
            ("TEST-legacy.pdf", new byte[700], "application/octet-stream", false, true),
        };
        foreach (var item in cases)
        {
            var (status, body, raw) = await UploadAsync(host, token, item.Name, item.Bytes, item.ContentType);
            Assert.True(status == HttpStatusCode.OK, $"{item.Name} -> {status} {raw}");
            Assert.True(body["success"]?.GetValue<bool>() == true, raw);
            Assert.Equal(0, body["page_count"]!.GetValue<int>());
            Assert.False(body["verified"]!.GetValue<bool>(), raw);
            Assert.True(body["pending_analysis"]!.GetValue<bool>(), raw);
            Assert.Equal(item.PricePending, body["price_pending"]!.GetValue<bool>());
            Assert.Equal((long)item.Bytes.Length, body["size"]!.GetValue<long>());
            var fileId = body["file_id"]!.GetValue<string>();
            var detail = await SendAsync(host, HttpMethod.Get, "/api/file_detail/" + fileId, bearer: token);
            Assert.True(detail.Status == HttpStatusCode.OK, detail.Raw);
            Assert.Equal(item.HasPreview, detail.Body["file"]!["has_preview"]!.GetValue<bool>());
        }

        var dir = host.Options.UploadDirectory;
        Assert.Equal(13, Directory.GetFiles(dir).Length);
        Assert.Empty(Directory.GetFiles(dir, "*.part"));
    }

    [Fact]
    public async Task Masqueraded_new_formats_templates_and_dangerous_types_are_rejected_without_leftovers()
    {
        var host = await StartAsync("reject");
        await using var guard = host;
        var token = await LoginAsync(host, "TEST-ADMIN-A");
        var ole = OleBytes();
        var zip = ZipBytes(0x03, 0x04);
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4\nTEST-FAKE\n");
        var plain = Encoding.ASCII.GetBytes("plain text, not a real office container");

        var masquerades = new (string Name, byte[] Bytes, string Expected)[]
        {
            ("TEST-fake.wps", pdf, "文件内容与扩展名不一致"),
            ("TEST-fake-text.wps", plain, "无法识别"),
            ("TEST-fake.et", zip, "文件内容与扩展名不一致"),
            ("TEST-fake.rtf", plain, "无法识别"),
            ("TEST-fake-pdf.rtf", pdf, "文件内容与扩展名不一致"),
            ("TEST-fake.odp", pdf, "文件内容与扩展名不一致"),
            ("TEST-fake-ole.odp", ole, "文件内容与扩展名不一致"),
            ("TEST-fake.dps", pdf, "文件内容与扩展名不一致"),
            ("TEST-fake-text.dps", plain, "无法识别"),
        };
        foreach (var item in masquerades)
        {
            var (status, body, raw) = await UploadAsync(host, token, item.Name, item.Bytes);
            Assert.True(status == HttpStatusCode.BadRequest, $"{item.Name} -> {status} {raw}");
            Assert.False(body["success"]?.GetValue<bool>() ?? false);
            Assert.Contains(item.Expected, body["message"]!.GetValue<string>());
        }

        foreach (var template in new[] { "TEST-t.wpt", "TEST-t.dot", "TEST-t.ett", "TEST-t.xlt" })
        {
            var (status, body, raw) = await UploadAsync(host, token, template, ole);
            Assert.True(status == HttpStatusCode.BadRequest, $"{template} -> {status} {raw}");
            Assert.False(body["success"]?.GetValue<bool>() ?? false);
            Assert.Contains("不支持", body["message"]!.GetValue<string>());
        }
        var html = await UploadAsync(host, token, "TEST-evil.html", Encoding.UTF8.GetBytes("<script>alert(1)</script>"));
        Assert.Equal(HttpStatusCode.BadRequest, html.Status);
        Assert.False(html.Body["success"]?.GetValue<bool>() ?? false);
        Assert.Contains("不支持", html.Body["message"]!.GetValue<string>());
        var dangerousMime = await UploadAsync(host, token, "TEST-mime.wps", ole, "text/html");
        Assert.Equal(HttpStatusCode.BadRequest, dangerousMime.Status);
        Assert.False(dangerousMime.Body["success"]?.GetValue<bool>() ?? false);
        Assert.Contains("不支持", dangerousMime.Body["message"]!.GetValue<string>());

        var uploadDir = host.Options.UploadDirectory;
        if (Directory.Exists(uploadDir))
            Assert.Empty(Directory.EnumerateFiles(uploadDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Preview_whitelist_includes_new_office_formats_and_et_uses_spreadsheet_filter()
    {
        foreach (var ext in new[] { ".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et", ".ppt", ".pptx", ".dps", ".odp" })
            Assert.True(ProcessPreviewConverter.IsOfficeExtension(ext), ext);
        Assert.True(ProcessPreviewConverter.IsOfficeExtension("WPS"));
        Assert.True(ProcessPreviewConverter.IsOfficeExtension("odp"));
        foreach (var ext in new[] { ".pdf", ".md", ".jpg", ".txt", ".exe", "", "   " })
            Assert.False(ProcessPreviewConverter.IsOfficeExtension(ext), ext);
        foreach (var ext in new[] { ".xls", ".xlsx", ".et", ".XLSX", "et" })
            Assert.True(ProcessPreviewConverter.UsesSinglePageSheetFilter(ext), ext);
        foreach (var ext in new[] { ".doc", ".docx", ".wps", ".rtf", ".ppt", ".pptx", ".dps", ".odp", ".pdf" })
            Assert.False(ProcessPreviewConverter.UsesSinglePageSheetFilter(ext), ext);
    }

    private sealed class FakePdfRenderer : IPdfPageRenderer
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<PdfPageRenderResult?> RenderJpegPageAsync(string pdfPath, int pageNumber, int maxPixels, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            var bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02, 0x03, 0x04 };
            return Task.FromResult<PdfPageRenderResult?>(new PdfPageRenderResult(bytes, 1));
        }
    }

    [Fact]
    public async Task New_office_extensions_route_through_soffice_and_clean_temp_dirs()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tempRoot = Path.Combine(_root, "preview-temp");
        var work = Path.Combine(_root, "preview-stubs");
        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(work);
        var fixture = Path.Combine(work, "fixture.pdf");
        await File.WriteAllTextAsync(fixture, "%PDF-1.4\nTEST-OFFICE-OUT\n%%EOF\n");
        var stub = Path.Combine(work, "fake-soffice.cmd");
        var script = $"""
            @echo off
            setlocal
            set "OUT="
            set "INPUT="
            :loop
            if "%~1"=="" goto done
            if "%~1"=="--outdir" (
              set "OUT=%~2"
              shift
              shift
              goto loop
            )
            set "INPUT=%~1"
            shift
            goto loop
            :done
            if not exist "%OUT%" mkdir "%OUT%"
            copy /y "{fixture}" "%OUT%\out.pdf" >nul
            exit /b 0
            """;
        await File.WriteAllTextAsync(stub, script.Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(false));
        var options = new BackendOptions
        {
            PreviewTempDirectory = tempRoot, PreviewSofficePath = stub, PreviewOfficeTimeoutSeconds = 5,
            PreviewQueueWaitSeconds = 5, PreviewPdfTimeoutSeconds = 5, PreviewMaxOutputPixels = 512,
            PreviewMemoryBytes = 64L * 1024 * 1024,
        };
        var gate = new MemoryBudgetGate(128L * 1024 * 1024, maxConcurrent: 1);
        var locks = new CrossProcessConversionLock(Path.Combine(_root, "preview-locks"));
        var renderer = new FakePdfRenderer();
        var converter = new ProcessPreviewConverter(options, gate, locks, renderer, NullLogger<ProcessPreviewConverter>.Instance);
        var extensions = new[] { ".wps", ".et", ".rtf", ".dps", ".odp" };
        foreach (var ext in extensions)
        {
            var source = Path.Combine(work, "TEST-source" + ext);
            await File.WriteAllBytesAsync(source, new byte[] { 1, 2, 3 });
            var page = await converter.RenderAsync(source, ext, 1);
            Assert.NotNull(page);
        }
        Assert.Equal(extensions.Length, renderer.Calls);
        Assert.Empty(Directory.Exists(tempRoot) ? Directory.GetFileSystemEntries(tempRoot) : Array.Empty<string>());
        Assert.Equal(0, gate.Active);
        Assert.Equal(0, gate.ReservedBytes);
    }

    [Fact]
    public async Task Admin_storage_cleanup_removes_empty_local_thumb_dirs_and_keeps_nonempty()
    {
        var host = await StartAsync("storage");
        await using var guard = host;
        var token = await LoginAsync(host, "TEST-ADMIN-A");
        var root = LocalThumbsGovernance.Root(host.Options);
        var emptyA = Path.Combine(root, "empty-order-a");
        var emptyB = Path.Combine(root, "empty-order-b");
        var nested = Path.Combine(emptyB, "nested-empty");
        var keep = Path.Combine(root, "keep-order");
        var sibling = Path.Combine(Path.GetDirectoryName(root)!, "local_thumbs_evil");
        Directory.CreateDirectory(emptyA);
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(keep);
        Directory.CreateDirectory(sibling);
        await File.WriteAllTextAsync(Path.Combine(keep, "p1.jpg"), "TEST-THUMB");
        await File.WriteAllTextAsync(Path.Combine(sibling, "keep.txt"), "TEST-OUTSIDE");

        var cleaned = await SendAsync(host, HttpMethod.Delete, "/api/admin/storage", new JsonObject { ["force"] = true }, token);
        Assert.True(cleaned.Status == HttpStatusCode.OK, cleaned.Raw);
        Assert.True(cleaned.Body["success"]!.GetValue<bool>(), cleaned.Raw);
        Assert.Equal(3, cleaned.Body["local_thumb_dirs_removed"]!.GetValue<int>());
        Assert.Equal(0, cleaned.Body["deleted_count"]!.GetValue<int>());
        Assert.False(Directory.Exists(emptyA));
        Assert.False(Directory.Exists(emptyB));
        Assert.False(Directory.Exists(nested));
        Assert.True(File.Exists(Path.Combine(keep, "p1.jpg")));
        Assert.True(File.Exists(Path.Combine(sibling, "keep.txt")));
    }
}
