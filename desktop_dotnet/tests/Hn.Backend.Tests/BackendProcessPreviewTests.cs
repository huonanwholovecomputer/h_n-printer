using System.Diagnostics;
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

/// <summary>P4-G2：ProcessPreviewConverter 假可执行桩测试（超时杀树、崩溃/缺失清理、并发锁排队、Markdown 安全渲染、pdftoppm 参数、DI 接线）。</summary>
public class BackendProcessPreviewTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-preview-tests-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] JpegBytes = BuildJpeg();
    public BackendProcessPreviewTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private static byte[] BuildJpeg() { var b = new byte[96]; b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF; b[3] = 0xE0; for (var i = 4; i < b.Length; i++) b[i] = (byte)(i % 251); return b; }

    private sealed class FakePdfRenderer : IPdfPageRenderer
    {
        private readonly object _gate = new();
        public int Calls;
        public string? LastPdfPath;
        public byte[]? LastPdfBytes;
        public async Task<PdfPageRenderResult?> RenderJpegPageAsync(string pdfPath, int pageNumber, int maxPixels, CancellationToken cancellationToken = default)
        {
            var bytes = await File.ReadAllBytesAsync(pdfPath, cancellationToken);
            lock (_gate) { Calls++; LastPdfPath = pdfPath; LastPdfBytes = bytes; }
            return new PdfPageRenderResult(JpegBytes, 1);
        }
    }

    private string WriteStub(string name, string body)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, body.Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(false));
        return path;
    }

    private static ProcessPreviewConverter MakeConverter(string tempRoot, string? sofficePath, MemoryBudgetGate gate, CrossProcessConversionLock? locks, IPdfPageRenderer renderer, int timeoutSeconds = 5, int queueWaitSeconds = 5, int maxPixels = 512, long mdMax = 256 * 1024)
    {
        var options = new BackendOptions
        {
            PreviewTempDirectory = tempRoot, PreviewSofficePath = sofficePath ?? "", PreviewOfficeTimeoutSeconds = timeoutSeconds,
            PreviewQueueWaitSeconds = queueWaitSeconds, PreviewPdfTimeoutSeconds = timeoutSeconds, PreviewMaxOutputPixels = maxPixels,
            PreviewMemoryBytes = 64L * 1024 * 1024, PreviewMarkdownMaxBytes = mdMax,
        };
        return new ProcessPreviewConverter(options, gate, locks ?? new CrossProcessConversionLock(Path.Combine(tempRoot, "..", "locks-" + Guid.NewGuid().ToString("N"))), renderer, NullLogger<ProcessPreviewConverter>.Instance);
    }

    private string TempRootFor(string name) { var d = Path.Combine(_root, name); Directory.CreateDirectory(d); return d; }

    private static void AssertEmptyDir(string dir)
    {
        var entries = Directory.Exists(dir) ? Directory.GetFileSystemEntries(dir) : Array.Empty<string>();
        Assert.True(entries.Length == 0, "临时目录残留（泄漏）: " + string.Join(" | ", entries));
    }
    private static async Task<string[]> ReadLogLinesAsync(string logPath, int minLines = 1, int waitMs = 2000)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (File.Exists(logPath))
            {
                try
                {
                    var lines = (await File.ReadAllTextAsync(logPath)).Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length >= minLines) return lines.Select(l => l.TrimEnd()).ToArray();
                }
                catch (IOException) { }
            }
            if (sw.ElapsedMilliseconds > waitMs) return File.Exists(logPath) ? (await File.ReadAllLinesAsync(logPath)).Select(l => l.TrimEnd()).ToArray() : Array.Empty<string>();
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task Office_timeout_kills_process_tree_cleans_temp_and_releases_gate_and_lock()
    {
        if (!OperatingSystem.IsWindows()) return; // 假可执行桩用 .cmd（本机 Windows）
        var tempRoot = TempRootFor("timeout-temp");
        var work = Path.Combine(_root, "timeout-stubs"); Directory.CreateDirectory(work);
        var started = Path.Combine(work, "child-started.marker"); var alive = Path.Combine(work, "child-alive.marker"); var log = Path.Combine(work, "hang.log");
        var child = WriteStub("timeout-stubs/child.cmd", $"""
            @echo off
            echo started>"{started}"
            ping -n 3 127.0.0.1 >nul
            echo alive>"{alive}"
            """);
        var hang = WriteStub("timeout-stubs/hang.cmd", $"""
            @echo off
            echo START>>"{log}"
            start "" /b "{child}"
            ping -n 30 127.0.0.1 >nul
            echo END>>"{log}"
            exit /b 0
            """);
        var src = Path.Combine(work, "TEST-timeout.docx"); await File.WriteAllBytesAsync(src, Encoding.UTF8.GetBytes("TEST-docx"));
        var gate = new MemoryBudgetGate(128L * 1024 * 1024, maxConcurrent: 1);
        var lockDir = Path.Combine(_root, "timeout-locks");
        var locks = new CrossProcessConversionLock(lockDir);
        var renderer = new FakePdfRenderer();
        var converter = MakeConverter(tempRoot, hang, gate, locks, renderer, timeoutSeconds: 1);
        var sw = Stopwatch.StartNew();
        var result = await converter.RenderAsync(src, ".docx", 1);
        sw.Stop();
        Assert.Null(result);
        Assert.InRange(sw.ElapsedMilliseconds, 500, 8000);
        Assert.Equal(0, renderer.Calls);
        AssertEmptyDir(tempRoot);
        Assert.Equal(0, gate.Active); Assert.Equal(0, gate.ReservedBytes);
        Assert.True(File.Exists(locks.LockFilePath(ProcessPreviewConverter.PreviewLockKey)));
        Assert.Contains("START", await ReadLogLinesAsync(log)); Assert.DoesNotContain("END", await ReadLogLinesAsync(log));
        // 孙进程已启动（证明 start 生效）且被整棵进程树杀死（不会在 2 秒后写 alive）。
        await Task.Delay(150);
        Assert.True(File.Exists(started), "假 soffice 的孙进程未启动，超时杀树测试无效");
        await Task.Delay(2300);
        Assert.False(File.Exists(alive), "超时后孙进程仍存活并写入了 marker（未杀整棵进程树）");
    }

    [Fact]
    public async Task Office_crash_missing_executable_and_success_stub_leave_zero_temp_leak()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tempRoot = TempRootFor("cases-temp");
        var work = Path.Combine(_root, "cases-stubs"); Directory.CreateDirectory(work);
        var src = Path.Combine(work, "TEST-case.docx"); await File.WriteAllBytesAsync(src, Encoding.UTF8.GetBytes("TEST-docx"));
        var gate = new MemoryBudgetGate(128L * 1024 * 1024, maxConcurrent: 1);
        var renderer = new FakePdfRenderer();

        var crash = WriteStub("cases-stubs/crash.cmd", "@echo off\r\nexit /b 7\r\n");
        var crashConv = MakeConverter(tempRoot, crash, gate, null, renderer);
        Assert.Null(await crashConv.RenderAsync(src, ".docx", 1));
        Assert.Equal(0, renderer.Calls);
        AssertEmptyDir(tempRoot);
        Assert.Equal(0, gate.Active);

        var missingConv = MakeConverter(tempRoot, Path.Combine(work, "no-such-soffice.exe"), gate, null, renderer);
        Assert.Null(await missingConv.RenderAsync(src, ".docx", 1));
        AssertEmptyDir(tempRoot);
        Assert.Equal(0, gate.Active);

        var pdfFixture = Path.Combine(work, "fixture.pdf");
        await File.WriteAllTextAsync(pdfFixture, "%PDF-1.4\nTEST-OFFICE-OUT\n%%EOF\n");
        var success = WriteStub("cases-stubs/ok.cmd", $"""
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
            copy /y "{pdfFixture}" "%OUT%\out.pdf" >nul
            exit /b 0
            """);
        var okConv = MakeConverter(tempRoot, success, gate, null, renderer);
        var ok = await okConv.RenderAsync(src, ".docx", 1);
        Assert.NotNull(ok);
        Assert.Equal("jpeg", ok!.Format);
        Assert.Equal(JpegBytes, ok.Bytes);
        Assert.Equal(1, renderer.Calls);
        Assert.Equal(1, ok.TotalPages);
        // 传给渲染器的中间 PDF 在临时目录里且带正确内容，渲染结束后临时目录清空。
        Assert.Contains("%PDF-1.4", Encoding.Latin1.GetString(renderer.LastPdfBytes!));
        AssertEmptyDir(tempRoot);
        Assert.Equal(0, gate.Active); Assert.Equal(0, gate.ReservedBytes);
        // Markdown 之外未知扩展名直接 null，不启进程。
        Assert.Null(await okConv.RenderAsync(src, ".exe", 1));
        AssertEmptyDir(tempRoot);
    }

    [Fact]
    public async Task Concurrent_office_conversions_queue_through_cross_process_lock_and_serialize_stub_executions()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tempRoot = TempRootFor("queue-temp");
        var work = Path.Combine(_root, "queue-stubs"); Directory.CreateDirectory(work);
        var log = Path.Combine(work, "events.log");
        var slow = WriteStub("queue-stubs/slow.cmd", $"""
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
            echo START>>"{log}"
            ping -n 3 127.0.0.1 >nul
            if not exist "%OUT%" mkdir "%OUT%"
            copy /y "%INPUT%" "%OUT%\out.pdf" >nul
            echo END>>"{log}"
            exit /b 0
            """);
        var srcA = Path.Combine(work, "TEST-a.docx"); var srcB = Path.Combine(work, "TEST-b.docx");
        await File.WriteAllBytesAsync(srcA, Encoding.UTF8.GetBytes("TEST-A")); await File.WriteAllBytesAsync(srcB, Encoding.UTF8.GetBytes("TEST-B"));
        // MaxConcurrent=2 让内存闸门不拦，仍须靠 CrossProcessConversionLock 串行（两个独立 converter 共享锁目录）。
        var gate = new MemoryBudgetGate(256L * 1024 * 1024, maxConcurrent: 2);
        var lockDir = Path.Combine(_root, "queue-locks");
        var locks = new CrossProcessConversionLock(lockDir);
        var rendererA = new FakePdfRenderer(); var rendererB = new FakePdfRenderer();
        var convA = MakeConverter(tempRoot, slow, gate, locks, rendererA, timeoutSeconds: 8, queueWaitSeconds: 10);
        var convB = MakeConverter(tempRoot, slow, gate, locks, rendererB, timeoutSeconds: 8, queueWaitSeconds: 10);
        var results = await Task.WhenAll(convA.RenderAsync(srcA, ".docx", 1), convB.RenderAsync(srcB, ".docx", 1));
        Assert.All(results, r => Assert.NotNull(r));
        Assert.Equal(2, rendererA.Calls + rendererB.Calls);
        var lines = await ReadLogLinesAsync(log, minLines: 4, waitMs: 4000);
        Assert.Equal(new[] { "START", "END", "START", "END" }, lines.ToArray());
        AssertEmptyDir(tempRoot);
        Assert.Equal(0, gate.Active); Assert.Equal(0, gate.ReservedBytes);
        Assert.True(File.Exists(locks.LockFilePath(ProcessPreviewConverter.PreviewLockKey)));
    }

    [Fact]
    public async Task Markdown_renders_in_process_safely_rejects_unsafe_patterns_and_never_runs_external_programs()
    {
        var tempRoot = TempRootFor("md-temp");
        var work = Path.Combine(_root, "md-stubs"); Directory.CreateDirectory(work);
        var marker = Path.Combine(work, "should-not-run.marker");
        var explode = WriteStub("md-stubs/explode.cmd", $"""
            @echo off
            echo ran>"{marker}"
            exit /b 9
            """);
        var renderer = new FakePdfRenderer();
        var gate = new MemoryBudgetGate(128L * 1024 * 1024, maxConcurrent: 1);
        var converter = MakeConverter(tempRoot, explode, gate, null, renderer, timeoutSeconds: 2);
        var safe = Path.Combine(work, "TEST-safe.md");
        await File.WriteAllTextAsync(safe, "# 标题 Heading\n\nHello **world** and [link](https://example.test/a)\n\n`code`\n- item\n| a | b |\n|---|---|\n| 1 | 2 |\n");
        var page = await converter.RenderAsync(safe, ".md", 1);
        Assert.NotNull(page);
        Assert.Equal(JpegBytes, page!.Bytes);
        Assert.Equal(1, renderer.Calls);
        var pdf = Encoding.Latin1.GetString(renderer.LastPdfBytes!);
        Assert.StartsWith("%PDF-1.4", pdf);
        Assert.Contains("Hello world and link \\(https://example.test/a\\)", pdf);
        Assert.Contains("%%EOF", pdf);
        Assert.False(File.Exists(marker), "Markdown 路径不得启动任何外部程序");
        AssertEmptyDir(tempRoot);
        Assert.Equal(0, gate.Active);
        Assert.Null(await converter.RenderAsync(safe, ".md", 2));
        Assert.Equal(1, renderer.Calls);

        var unsafeTexts = new[]
        {
            "<script>alert(1)</script>", "<img src=x onerror=alert(1)>", "<iframe src=\"https://example.test\"></iframe>",
            "<object data=x></object>", "<embed src=x>", "[x](file:///C:/TEST-secret)", "data:text/html,<b>x</b>", @"\\server\share\x",
        };
        var callsBefore = renderer.Calls;
        foreach (var text in unsafeTexts)
        {
            var p = Path.Combine(work, "TEST-unsafe.md");
            await File.WriteAllTextAsync(p, text);
            Assert.Null(await converter.RenderAsync(p, ".md", 1));
        }
        Assert.Equal(callsBefore, renderer.Calls);
        Assert.False(File.Exists(marker), "危险 Markdown 不得被交给外部程序");
        AssertEmptyDir(tempRoot);
        // 超限文件/非法 UTF-8 安全返回 null，不产外部执行。
        var big = Path.Combine(work, "TEST-big.md"); await File.WriteAllTextAsync(big, new string('A', 400 * 1024));
        var smallLimit = MakeConverter(tempRoot, explode, gate, null, renderer, mdMax: 1024);
        Assert.Null(await smallLimit.RenderAsync(big, ".md", 1));
        var invalid = Path.Combine(work, "TEST-invalid.md"); await File.WriteAllBytesAsync(invalid, new byte[] { 0xFF, 0xFE, 0xFD });
        Assert.Null(await converter.RenderAsync(invalid, ".md", 1));
        Assert.False(File.Exists(marker));
        AssertEmptyDir(tempRoot);
    }

    [Fact]
    public async Task Default_pdftoppm_renderer_uses_fixed_arguments_writes_jpeg_and_cleans_temp()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tempRoot = TempRootFor("pdf-temp");
        var work = Path.Combine(_root, "pdf-stubs"); Directory.CreateDirectory(work);
        var log = Path.Combine(work, "args.log");
        var fixture = Path.Combine(work, "fixture.jpg"); await File.WriteAllBytesAsync(fixture, JpegBytes);
        var stub = WriteStub("pdf-stubs/fake-pdftoppm.cmd", $"""
            @echo off
            setlocal
            set "LAST="
            :loop
            if "%~1"=="" goto done
            >>"{log}" echo(%~1
            set "LAST=%~1"
            shift
            goto loop
            :done
            copy /y "{fixture}" "%LAST%.jpg" >nul
            exit /b 0
            """);
        var pdf = Path.Combine(work, "TEST-input.pdf");
        await File.WriteAllBytesAsync(pdf, Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj<</Type/Page>>endobj\n2 0 obj<</Type/Page>>endobj\n%%EOF\n"));
        var options = new BackendOptions { PreviewTempDirectory = tempRoot, PreviewPdftoppmPath = stub, PreviewPdfTimeoutSeconds = 5, PreviewMaxOutputPixels = 512 };
        var renderer = new PdftoppmPdfRenderer(options, NullLogger<PdftoppmPdfRenderer>.Instance);
        var rendered = await renderer.RenderJpegPageAsync(pdf, 1, 512);
        Assert.NotNull(rendered);
        Assert.Equal(JpegBytes, rendered!.Bytes);
        Assert.Equal(2, rendered.TotalPages);
        AssertEmptyDir(tempRoot);
        var args = await ReadLogLinesAsync(log, 8);
        Assert.Equal(new[] { "-f", "1", "-l", "1", "-scale-to", "512", "-jpeg", "-singlefile", pdf }, args[..^1]);
        AssertEmptyDir(tempRoot);
        // 配置指向不存在的可执行文件 → null（不伪造图片）
        var missing = new PdftoppmPdfRenderer(new BackendOptions { PreviewTempDirectory = tempRoot, PreviewPdftoppmPath = Path.Combine(work, "missing-pdftoppm.exe") }, NullLogger<PdftoppmPdfRenderer>.Instance);
        Assert.Null(await missing.RenderJpegPageAsync(pdf, 1, 512));
        AssertEmptyDir(tempRoot);
    }

    [Fact]
    public async Task Backend_application_default_preview_uses_injected_pdf_renderer_and_caches_page()
    {
        var root = Path.Combine(_root, "host"); Directory.CreateDirectory(root);
        var tempRoot = TempRootFor("host-temp"); Directory.CreateDirectory(tempRoot);
        var renderer = new FakePdfRenderer();
        var options = new BackendOptions
        {
            DatabasePath = Path.Combine(root, "backend.db"), ConversionLockDirectory = Path.Combine(root, "locks"),
            PricingPath = Path.Combine(root, "pricing.json"), RetentionConfigPath = Path.Combine(root, "retention_config.json"),
            AvatarDirectory = Path.Combine(root, "avatars"), UploadDirectory = Path.Combine(root, "uploads"), FontDirectory = Path.Combine(root, "fonts"),
            PublicBaseUrl = "https://cloud.example.test", LoginTokenSecret = "TEST-LOGIN-SECRET-NOT-REAL-0123456789",
            SuperAdminOpenId = "TEST-SUPER-OPENID", AdminOpenIds = new[] { "TEST-ADMIN-A" }, LegacyPrinterToken = "TEST-LEGACY-PRINTER-TOKEN",
            WeChatAppId = "TEST-WX-APPID", WeChatAppSecret = "TEST-WX-SECRET-NOT-REAL", SchedulerEnabled = false, PreviewTempDirectory = tempRoot,
        };
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options, new FakeWeChat(), pdfPageRenderer: renderer);
        await using (app)
        {
            await app.StartAsync();
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
            using var http = new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(20) };
            Assert.IsType<ProcessPreviewConverter>(app.Services.GetRequiredService<IPreviewConverter>());
            var login = await http.PostAsync("/api/login", new StringContent(new JsonObject { ["code"] = "TEST-CODE-TEST-ADMIN-A" }.ToJsonString(), Encoding.UTF8, "application/json"));
            var bearer = JsonNode.Parse(await login.Content.ReadAsStringAsync())!["token"]!.GetValue<string>();
            using var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.4 TEST-G2-PREVIEW"));
            file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(file, "file", "TEST-g2.pdf");
            using var upReq = new HttpRequestMessage(HttpMethod.Post, "/api/upload") { Content = form };
            upReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var upRes = await http.SendAsync(upReq);
            var upBody = JsonNode.Parse(await upRes.Content.ReadAsStringAsync())!;
            Assert.True(upBody["success"]?.GetValue<bool>() == true, upBody.ToJsonString());
            var fileId = upBody["file_id"]!.GetValue<string>();
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/file_preview/" + fileId + "?token=" + Uri.EscapeDataString(bearer));
            using var res = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("image/jpeg", res.Content.Headers.ContentType!.MediaType);
            Assert.Equal(JpegBytes, await res.Content.ReadAsByteArrayAsync());
            Assert.Equal(1, renderer.Calls);
            using var req2 = new HttpRequestMessage(HttpMethod.Get, "/api/file_preview/" + fileId + "/info");
            req2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var res2 = await http.SendAsync(req2);
            Assert.Equal(HttpStatusCode.OK, res2.StatusCode);
            Assert.Equal(1, renderer.Calls); // 缓存命中
            var gate = app.Services.GetRequiredService<MemoryBudgetGate>();
            Assert.Equal(0, gate.Active); Assert.Equal(0, gate.ReservedBytes);
            AssertEmptyDir(tempRoot);
        }
    }

    [Fact]
    public async Task Direct_jpeg_and_webp_preview_page1_only_and_reject_bad_magic()
    {
        var tempRoot = TempRootFor("direct-image-temp");
        var gate = new MemoryBudgetGate(128L * 1024 * 1024, maxConcurrent: 1);
        var locks = new CrossProcessConversionLock(Path.Combine(_root, "direct-image-locks"));
        var renderer = new FakePdfRenderer();
        var converter = MakeConverter(tempRoot, null, gate, locks, renderer);
        var jpegPath = Path.Combine(_root, "direct-photo.JPG");
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4 };
        await File.WriteAllBytesAsync(jpegPath, jpeg);
        var okJpeg = await converter.RenderAsync(jpegPath, ".jpg", 1);
        Assert.NotNull(okJpeg);
        Assert.Equal("jpeg", okJpeg!.Format);
        Assert.Equal(1, okJpeg.TotalPages);
        Assert.Equal(jpeg, okJpeg.Bytes);
        Assert.Null(await converter.RenderAsync(jpegPath, ".jpg", 2)); // 图片仅第 1 页

        var webpPath = Path.Combine(_root, "direct-photo.webp");
        var webp = new byte[20];
        "RIFF"u8.ToArray().CopyTo(webp, 0);
        "WEBP"u8.ToArray().CopyTo(webp, 8);
        await File.WriteAllBytesAsync(webpPath, webp);
        var okWebp = await converter.RenderAsync(webpPath, ".webp", 1);
        Assert.NotNull(okWebp);
        Assert.Equal("webp", okWebp!.Format);
        Assert.Equal(webp, okWebp.Bytes);

        var badPath = Path.Combine(_root, "fake.jpg");
        await File.WriteAllBytesAsync(badPath, Encoding.UTF8.GetBytes("RIFFxxxxWAVE"));
        Assert.Null(await converter.RenderAsync(badPath, ".jpg", 1));
        var fakeWebp = Path.Combine(_root, "fake.webp");
        await File.WriteAllBytesAsync(fakeWebp, Encoding.UTF8.GetBytes("RIFFxxxxWAVE"));
        Assert.Null(await converter.RenderAsync(fakeWebp, ".webp", 1));
        Assert.Equal(0, renderer.Calls);
        Assert.Equal(0, gate.Active);
        Assert.True(File.Exists(locks.LockFilePath(ProcessPreviewConverter.PreviewLockKey)));
    }

    private sealed class FakeWeChat : IWeChatSessionClient
    {
        public Task<WeChatSessionResult> ExchangeAsync(string code, string appId, string appSecret, CancellationToken cancellationToken = default)
            => Task.FromResult(WeChatSessionResult.Success(code.StartsWith("TEST-CODE-", StringComparison.Ordinal) ? code["TEST-CODE-".Length..] : "wx-" + code));
    }
}
