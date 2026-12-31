using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Hn.Backend.Runtime;
using Microsoft.Extensions.Logging;

namespace Hn.Backend.Files;

/// <summary>受控 PDF 页面光栅化抽象（默认 pdftoppm 进程；测试/部署可注入 PDFium 或假桩）。</summary>
public interface IPdfPageRenderer
{
    Task<PdfPageRenderResult?> RenderJpegPageAsync(string pdfPath, int pageNumber, int maxPixels, CancellationToken cancellationToken = default);
}

public sealed record PdfPageRenderResult(byte[] Bytes, int TotalPages);

/// <summary>
/// 真实预览转换器（P4-G2）：
///   · PDF：直接交给可注入原生渲染器（默认受控 pdftoppm；绝不伪造成功）；
///   · Office（doc/docx/xls/xlsx/ppt/pptx）：受控外部 soffice --headless --convert-to pdf；
///     独立临时目录 + 独立 UserInstallation profile + 严格超时 + Kill(entireProcessTree) + 清理；
///   · Markdown：纯进程内安全渲染（危险语法直接拒绝，不经过任何外部 office/HTML 引擎），
///     生成受限文本 PDF 后复用同一光栅化器；
///   · 统一受 MemoryBudgetGate（2 GB 预算/转换槽）与 CrossProcessConversionLock（跨进程互斥）约束；
///     排队超时、工具缺失、崩溃、超时都返回 null（调用方回 415/503），不抛未处理异常、不泄内容。
/// </summary>
public sealed class ProcessPreviewConverter : IPreviewConverter
{
    private static readonly HashSet<string> OfficeExts = new(StringComparer.Ordinal)
    { ".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et", ".ppt", ".pptx", ".dps", ".odp" };
    private static readonly HashSet<string> MarkdownExts = new(StringComparer.Ordinal) { ".md", ".markdown" };
    private static readonly HashSet<string> DirectImageExts = new(StringComparer.Ordinal) { ".jpg", ".jpeg", ".webp" };
    private static readonly (string Label, Regex Pattern)[] UnsafeMarkdown =
    {
        ("script", new Regex(@"<\s*script", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("iframe", new Regex(@"<\s*iframe", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("object", new Regex(@"<\s*object", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("embed", new Regex(@"<\s*embed", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("event", new Regex(@"\bon[a-z]+\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("data-html", new Regex(@"data\s*:\s*text/html", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("file-url", new Regex(@"\bfile\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("unc", new Regex(@"\\\\[A-Za-z0-9_.$-]+\\", RegexOptions.CultureInvariant)),
    };
    private static readonly Regex MarkdownLink = new(@"\[([^\]]+)\]\(\s*([^\s\)]+)(?:\s+[^\)]*)?\)", RegexOptions.CultureInvariant);
    private static readonly Regex MarkdownImage = new(@"!\[([^\]]*)\]\([^\)]*\)", RegexOptions.CultureInvariant);

    private readonly BackendOptions _options;
    private readonly MemoryBudgetGate _memory;
    private readonly CrossProcessConversionLock _locks;
    private readonly IPdfPageRenderer _pdf;
    private readonly ILogger<ProcessPreviewConverter> _logger;

    public ProcessPreviewConverter(BackendOptions options, MemoryBudgetGate memory, CrossProcessConversionLock locks, IPdfPageRenderer pdfRenderer, ILogger<ProcessPreviewConverter> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _locks = locks ?? throw new ArgumentNullException(nameof(locks));
        _pdf = pdfRenderer ?? throw new ArgumentNullException(nameof(pdfRenderer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>服务层（FilePreviewService）持有的全局预览转换锁 key；直接调用 RenderAsync 时内部使用同一把锁。</summary>
    public const string PreviewLockKey = "preview";

    /// <summary>是否走 Office/LibreOffice 预览分支（wps/et/rtf/dps/odp 与既有 Office 格式同一路径）。</summary>
    public static bool IsOfficeExtension(string? extension)
    {
        var ext = (extension ?? "").Trim().ToLowerInvariant();
        if (ext.Length == 0) return false;
        if (ext[0] != '.') ext = "." + ext;
        return OfficeExts.Contains(ext);
    }

    /// <summary>表格（xls/xlsx/et）预览首个过滤器用 SinglePageSheets 压成单页，其余 Office 用 pdf。</summary>
    public static bool UsesSinglePageSheetFilter(string? extension)
    {
        var ext = (extension ?? "").Trim().ToLowerInvariant();
        if (ext.Length > 0 && ext[0] != '.') ext = "." + ext;
        return ext is ".xls" or ".xlsx" or ".et";
    }

    private static string NormalizeExt(string sourcePath, string? extension)
    {
        var ext = (extension ?? "").Trim().ToLowerInvariant();
        if (ext.Length == 0) ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (ext.Length > 0 && ext[0] != '.') ext = "." + ext;
        return ext;
    }

    public async Task<PreviewPage?> RenderAsync(string sourcePath, string extension, int page, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return null;
        var ext = NormalizeExt(sourcePath, extension);
        var pageNo = Math.Max(1, page);
        try
        {
            return await WithResourcesAsync(token => RenderCoreAsync(sourcePath, ext, pageNo, token), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning("preview convert failed type={Type} ext={Ext}", exception.GetType().Name, ext);
            return null;
        }
    }

    /// <summary>
    /// 调用方（FilePreviewService）已持有 MemoryBudgetGate 租约与 PreviewLockKey 全局跨进程锁时使用：
    /// 不再重入同 key 锁、也不再二次扣内存预算，避免默认 1 槽下的自锁死锁。
    /// </summary>
    public async Task<PreviewPage?> RenderWithHeldResourcesAsync(string sourcePath, string extension, int page, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return null;
        var ext = NormalizeExt(sourcePath, extension);
        var pageNo = Math.Max(1, page);
        try
        {
            return await RenderCoreAsync(sourcePath, ext, pageNo, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning("preview convert failed type={Type} ext={Ext}", exception.GetType().Name, ext);
            return null;
        }
    }

    private Task<PreviewPage?> RenderCoreAsync(string sourcePath, string ext, int pageNo, CancellationToken token)
    {
        if (ext == ".pdf") return RenderPdfAsync(sourcePath, pageNo, token);
        if (OfficeExts.Contains(ext)) return RenderOfficeAsync(sourcePath, ext, pageNo, token);
        if (MarkdownExts.Contains(ext)) return RenderMarkdownAsync(sourcePath, pageNo, token);
        if (DirectImageExts.Contains(ext)) return RenderDirectImageAsync(sourcePath, ext, pageNo, token);
        return Task.FromResult<PreviewPage?>(null);
    }

    private async Task<PreviewPage?> RenderDirectImageAsync(string sourcePath, string ext, int pageNo, CancellationToken ct)
    {
        // 已上传的 JPEG/WebP 在 page==1 直接返回原字节预览，避免顾客照片被当成未知格式 415；
        // 仍受 FilePreviewService 的资源槽/预算/跨进程锁约束，超限或魔数不匹配一律 null。
        if (pageNo != 1) return null;
        var info = new FileInfo(sourcePath);
        if (!info.Exists || info.Length <= 0) return null;
        var maxBytes = Math.Min(Math.Max(1, _options.PreviewMemoryBytes), Math.Max(1, _options.MaxUploadBytes));
        if (info.Length > maxBytes || info.Length > int.MaxValue) return null;
        var bytes = await File.ReadAllBytesAsync(sourcePath, ct).ConfigureAwait(false);
        if (ext is ".jpg" or ".jpeg")
        {
            if (bytes.Length < 3 || bytes[0] != 0xFF || bytes[1] != 0xD8 || bytes[2] != 0xFF) return null;
            return new PreviewPage(bytes, "jpeg", 1);
        }
        if (bytes.Length >= 12
            && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return new PreviewPage(bytes, "webp", 1);
        return null;
    }

    private TimeSpan QueueWait => TimeSpan.FromSeconds(Math.Max(1, _options.PreviewQueueWaitSeconds));
    private string TempRoot => string.IsNullOrWhiteSpace(_options.PreviewTempDirectory) ? Path.GetTempPath() : _options.PreviewTempDirectory;
    private int MaxPixels => Math.Clamp(_options.PreviewMaxOutputPixels, 64, 4096);

    private async Task<T?> WithResourcesAsync<T>(Func<CancellationToken, Task<T?>> body, CancellationToken cancellationToken) where T : class
    {
        var wait = QueueWait;
        var sw = Stopwatch.StartNew();
        MemoryBudgetGate.MemoryBudgetLease? memoryLease = null;
        var wanted = Math.Min(Math.Max(0, _options.PreviewMemoryBytes), _memory.MaxBytes);
        while (memoryLease is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            memoryLease = _memory.TryAcquire(wanted);
            if (memoryLease is not null) break;
            if (sw.Elapsed >= wait) return null;
            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }
        try
        {
            var remaining = wait - sw.Elapsed;
            if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
            // 与 soffice/其它转换共享同一把跨进程锁；并发请求在有界等待内排队，超时返回 null。
            await using var fileLock = await _locks.TryAcquireAsync(PreviewLockKey, remaining, cancellationToken).ConfigureAwait(false);
            if (fileLock is null) return null;
            return await body(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            memoryLease.Dispose();
        }
    }

    private async Task<PreviewPage?> RenderPdfAsync(string sourcePath, int page, CancellationToken ct)
    {
        var rendered = await _pdf.RenderJpegPageAsync(sourcePath, page, MaxPixels, ct).ConfigureAwait(false);
        if (rendered is null || rendered.Bytes.Length == 0) return null;
        return new PreviewPage(rendered.Bytes, "jpeg", Math.Max(rendered.TotalPages, page));
    }

    private string? ResolveSoffice() => PreviewProcessRunner.FindExecutable(_options.PreviewSofficePath,
        new[] { "soffice", "libreoffice" },
        new[]
        {
            "/usr/bin/soffice", "/usr/bin/libreoffice", "/usr/lib/libreoffice/program/soffice", "/opt/libreoffice/program/soffice",
            @"C:\Program Files\LibreOffice\program\soffice.exe", @"C:\Program Files (x86)\LibreOffice\program\soffice.exe",
        });

    private async Task<PreviewPage?> RenderOfficeAsync(string sourcePath, string ext, int page, CancellationToken ct)
    {
        var exe = ResolveSoffice();
        if (exe is null)
        {
            _logger.LogInformation("preview office unavailable ext={Ext}", ext);
            return null;
        }
        var token = ct;
        {
            var root = CreateTempDir("hn-preview-office-");
            try
            {
                var input = Path.Combine(root, "input" + ext);
                File.Copy(sourcePath, input, overwrite: true);
                var profile = Path.Combine(root, "profile");
                Directory.CreateDirectory(profile);
                var timeout = TimeSpan.FromSeconds(Math.Max(1, _options.PreviewOfficeTimeoutSeconds));
                var filters = UsesSinglePageSheetFilter(ext)
                    ? new[] { "pdf:calc_pdf_Export:{\"SinglePageSheets\":{\"type\":\"boolean\",\"value\":\"true\"}}", "pdf" }
                    : new[] { "pdf" };
                string? pdfPath = null;
                for (var attempt = 0; attempt < filters.Length && pdfPath is null; attempt++)
                {
                    var outDir = Path.Combine(root, "out" + attempt.ToString(CultureInfo.InvariantCulture));
                    Directory.CreateDirectory(outDir);
                    var args = new List<string>
                    {
                        "--headless", "--norestore", "--invisible", "--nologo", "--nodefault", "--nolockcheck", "--nofirststartwizard",
                        "-env:UserInstallation=" + new Uri(profile).AbsoluteUri,
                        "--convert-to", filters[attempt], "--outdir", outDir, input,
                    };
                    var run = await PreviewProcessRunner.RunAsync(exe, args, root, timeout, token).ConfigureAwait(false);
                    if (run.TimedOut || run.Canceled)
                    {
                        _logger.LogWarning("preview office timeout timed_out={TimedOut} canceled={Canceled} ext={Ext}", run.TimedOut, run.Canceled, ext);
                        return null;
                    }
                    if (run.ExitCode == 0)
                    {
                        try
                        {
                            pdfPath = Directory.EnumerateFiles(outDir, "*.pdf", SearchOption.TopDirectoryOnly)
                                .Where(p => new FileInfo(p).Length > 0).OrderBy(p => p, StringComparer.Ordinal).FirstOrDefault();
                        }
                        catch (IOException) { pdfPath = null; }
                    }
                }
                if (pdfPath is null)
                {
                    _logger.LogWarning("preview office produced no pdf ext={Ext}", ext);
                    return null;
                }
                // 使用独立副本作 PDF 渲染，避免 soffice 进程残留句柄影响渲染/清理。
                var rendered = await _pdf.RenderJpegPageAsync(pdfPath, page, MaxPixels, token).ConfigureAwait(false);
                if (rendered is null || rendered.Bytes.Length == 0) return null;
                return new PreviewPage(rendered.Bytes, "jpeg", Math.Max(rendered.TotalPages, page));
            }
            finally
            {
                TryDeleteDirectory(root);
            }
        }
    }

    private async Task<PreviewPage?> RenderMarkdownAsync(string sourcePath, int page, CancellationToken ct)
    {
        var token = ct;
        {
            if (page != 1) return null;
            var bytes = await ReadBoundedAsync(sourcePath, Math.Max(1024, _options.PreviewMarkdownMaxBytes), token).ConfigureAwait(false);
            if (bytes is null) return null;
            string text;
            try { text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('\uFEFF'); }
            catch (DecoderFallbackException) { return null; }
            if (MatchesUnsafeMarkdown(text) is { } reason)
            {
                _logger.LogWarning("preview markdown rejected reason={Reason}", reason);
                return null;
            }
            var lines = LayoutMarkdown(text);
            var pdfBytes = BuildTextPdf(lines);
            var root = CreateTempDir("hn-preview-md-");
            try
            {
                var pdfPath = Path.Combine(root, "preview.pdf");
                await File.WriteAllBytesAsync(pdfPath, pdfBytes, token).ConfigureAwait(false);
                var rendered = await _pdf.RenderJpegPageAsync(pdfPath, 1, MaxPixels, token).ConfigureAwait(false);
                if (rendered is null || rendered.Bytes.Length == 0) return null;
                return new PreviewPage(rendered.Bytes, "jpeg", 1);
            }
            finally
            {
                TryDeleteDirectory(root);
            }
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(string path, long maxBytes, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (fs.Length > maxBytes) return null;
        var buffer = new byte[(int)fs.Length];
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await fs.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
            if (read == 0) break;
            offset += read;
        }
        return offset == buffer.Length ? buffer : buffer[..offset];
    }

    internal static string? MatchesUnsafeMarkdown(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        foreach (var (label, pattern) in UnsafeMarkdown)
            if (pattern.IsMatch(text)) return label;
        return null;
    }

    internal static List<string> LayoutMarkdown(string? markdown)
    {
        var result = new List<string>(64);
        var rawLines = (markdown ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (var raw in rawLines)
        {
            if (result.Count >= 56) break;
            var line = raw.Replace("\t", "    ").TrimEnd();
            if (Regex.IsMatch(line, @"^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)+\|?\s*$")) continue;
            line = Regex.Replace(line, @"^\s{0,3}#{1,6}\s+", "");
            line = Regex.Replace(line, @"^\s{0,3}>\s?", "  ");
            line = Regex.Replace(line, @"^(\s*)[-*+]\s+", "$1- ");
            line = MarkdownImage.Replace(line, "$1");
            line = MarkdownLink.Replace(line, "$1 ($2)");
            line = line.Replace("**", "").Replace("__", "").Replace("`", "");
            if (line.Contains('|')) line = Regex.Replace(line, @"\s*\|\s*", "  ").Trim();
            var sb = new StringBuilder(line.Length);
            foreach (var ch in line)
            {
                if (ch == ' ') sb.Append(' ');
                else if (ch >= 32 && ch <= 126) sb.Append(ch);
                else if (ch is '\u3000') sb.Append(' ');
                else sb.Append('?');
            }
            var clean = sb.ToString().TrimEnd();
            if (clean.Length == 0) { result.Add(""); continue; }
            const int wrap = 86;
            for (var start = 0; start < clean.Length && result.Count < 56; start += wrap)
            {
                var len = Math.Min(wrap, clean.Length - start);
                result.Add(clean.Substring(start, len));
            }
        }
        return result;
    }

    internal static byte[] BuildTextPdf(IReadOnlyList<string> lines)
    {
        var content = new StringBuilder("BT\n/F1 10 Tf\n50 792 Td\n13 TL\n");
        foreach (var raw in lines)
        {
            var line = raw ?? "";
            if (line.Length > 0)
            {
                content.Append('(');
                foreach (var ch in line)
                {
                    if (ch is '(' or ')' or '\\') content.Append('\\');
                    content.Append(ch);
                }
                content.Append(") Tj\n");
            }
            content.Append("T*\n");
        }
        content.Append("ET\n");
        var contentBytes = Encoding.ASCII.GetBytes(content.ToString());
        var objects = new Dictionary<int, byte[]>
        {
            [1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Encoding.ASCII.GetBytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>"),
            [4] = Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
            [5] = Encoding.ASCII.GetBytes("<< /Length " + contentBytes.Length.ToString(CultureInfo.InvariantCulture) + " >>\nstream\n" + content.ToString() + "endstream"),
        };
        using var ms = new MemoryStream();
        void WriteText(string s) { var b = Encoding.ASCII.GetBytes(s); ms.Write(b, 0, b.Length); }
        WriteText("%PDF-1.4\n");
        var offsets = new long[6];
        for (var id = 1; id <= 5; id++)
        {
            offsets[id] = ms.Position;
            WriteText(id.ToString(CultureInfo.InvariantCulture) + " 0 obj\n");
            ms.Write(objects[id], 0, objects[id].Length);
            WriteText("\nendobj\n");
        }
        var xref = ms.Position;
        WriteText("xref\n0 6\n0000000000 65535 f \n");
        for (var id = 1; id <= 5; id++)
            WriteText(offsets[id].ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        WriteText("trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n" + xref.ToString(CultureInfo.InvariantCulture) + "\n%%EOF\n");
        return ms.ToArray();
    }

    private string CreateTempDir(string prefix)
    {
        var root = TempRoot;
        Directory.CreateDirectory(root);
        var dir = Path.Combine(root, prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal static void TryDeleteDirectory(string dir)
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                if (!Directory.Exists(dir)) return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            Thread.Sleep(40);
        }
    }
}

/// <summary>默认 pdftoppm PDF→JPEG 渲染器：固定参数列表（无 shell）、严格超时杀进程树、独立临时目录清理。</summary>
public sealed class PdftoppmPdfRenderer : IPdfPageRenderer
{
    private static readonly Regex PdfPageObject = new(@"/Type\s*/Page(?![a-zA-Z])", RegexOptions.CultureInvariant);
    private readonly BackendOptions _options;
    private readonly ILogger<PdftoppmPdfRenderer> _logger;

    public PdftoppmPdfRenderer(BackendOptions options, ILogger<PdftoppmPdfRenderer> logger)
    {
        _options = options; _logger = logger;
    }

    public async Task<PdfPageRenderResult?> RenderJpegPageAsync(string pdfPath, int pageNumber, int maxPixels, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath) || pageNumber < 1) return null;
        var exe = PreviewProcessRunner.FindExecutable(_options.PreviewPdftoppmPath, new[] { "pdftoppm" }, new[] { "/usr/bin/pdftoppm", "/usr/local/bin/pdftoppm" });
        if (exe is null) { _logger.LogInformation("preview pdftoppm unavailable"); return null; }
        var root = Path.Combine(string.IsNullOrWhiteSpace(_options.PreviewTempDirectory) ? Path.GetTempPath() : _options.PreviewTempDirectory, "hn-preview-pdf-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var outBase = Path.Combine(root, "page");
            var args = new[]
            {
                "-f", pageNumber.ToString(CultureInfo.InvariantCulture), "-l", pageNumber.ToString(CultureInfo.InvariantCulture),
                "-scale-to", Math.Clamp(maxPixels, 64, 4096).ToString(CultureInfo.InvariantCulture),
                "-jpeg", "-singlefile", pdfPath, outBase,
            };
            var timeout = TimeSpan.FromSeconds(Math.Max(1, _options.PreviewPdfTimeoutSeconds));
            var run = await PreviewProcessRunner.RunAsync(exe, args, root, timeout, cancellationToken).ConfigureAwait(false);
            if (run.TimedOut || run.Canceled || run.ExitCode != 0) { _logger.LogWarning("preview pdftoppm failed exit={Exit} timeout={Timeout}", run.ExitCode, run.TimedOut); return null; }
            var jpg = outBase + ".jpg";
            if (!File.Exists(jpg))
            {
                try { jpg = Directory.EnumerateFiles(root, "*.jpg", SearchOption.TopDirectoryOnly).OrderBy(p => p, StringComparer.Ordinal).FirstOrDefault() ?? ""; }
                catch (IOException) { jpg = ""; }
            }
            if (jpg.Length == 0 || !File.Exists(jpg)) return null;
            var bytes = await File.ReadAllBytesAsync(jpg, cancellationToken).ConfigureAwait(false);
            if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8 || bytes[2] != 0xFF) return null;
            var total = CountPdfPages(pdfPath);
            return new PdfPageRenderResult(bytes, Math.Max(total, pageNumber));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning("preview pdftoppm error type={Type}", ex.GetType().Name);
            return null;
        }
        finally
        {
            ProcessPreviewConverter.TryDeleteDirectory(root);
        }
    }

    internal static int CountPdfPages(string pdfPath)
    {
        try
        {
            var info = new FileInfo(pdfPath);
            if (info.Length > 32L * 1024 * 1024) return 1;
            var bytes = File.ReadAllBytes(pdfPath);
            var text = Encoding.Latin1.GetString(bytes);
            var count = PdfPageObject.Matches(text).Count;
            return Math.Max(1, count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 1; }
    }
}

internal sealed record PreviewProcessRun(int ExitCode, bool TimedOut, bool Canceled);

internal static class PreviewProcessRunner
{
    public static string? FindExecutable(string? configured, IReadOnlyList<string> names, IReadOnlyList<string> fixedPaths)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var c = configured.Trim();
            return File.Exists(c) ? Path.GetFullPath(c) : null;
        }
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var dirs = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var name in names)
        {
            foreach (var dir in dirs)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), name);
                    if (File.Exists(candidate)) return candidate;
                    if (OperatingSystem.IsWindows() && File.Exists(candidate + ".exe")) return candidate + ".exe";
                }
                catch (ArgumentException) { }
            }
        }
        foreach (var fixedPath in fixedPaths) if (File.Exists(fixedPath)) return fixedPath;
        return null;
    }

    private static string QuoteCmdArg(string arg) => "\"" + (arg ?? "").Replace("\"", "\\\"") + "\"";

    public static async Task<PreviewProcessRun> RunAsync(string exe, IReadOnlyList<string> args, string workingDir, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = workingDir,
        };
        if (OperatingSystem.IsWindows() && (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            // 测试桩/包装脚本：经 cmd.exe 执行，参数仍由固定列表逐个加引号（无 shell 字符串拼接用户内容）。
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.Arguments = "/d /s /c \"\"" + exe + "\" " + string.Join(" ", args.Select(QuoteCmdArg)) + "\"";
        }
        else
        {
            psi.FileName = exe;
            foreach (var arg in args) psi.ArgumentList.Add(arg);
        }
        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) return new PreviewProcessRun(-1, false, false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new PreviewProcessRun(-1, false, false);
        }
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var exitTask = process.WaitForExitAsync(linked.Token);
        var delayTask = Task.Delay(timeout, ct);
        var completed = await Task.WhenAny(exitTask, delayTask).ConfigureAwait(false);
        var timedOut = false; var canceled = false;
        if (completed == delayTask)
        {
            if (ct.IsCancellationRequested) canceled = true; else timedOut = true;
            try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (TimeoutException) { } catch (InvalidOperationException) { }
            linked.Cancel();
            _ = stdoutTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = stderrTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return new PreviewProcessRun(-1, timedOut, canceled);
        }
        try { await exitTask.ConfigureAwait(false); } catch (OperationCanceledException) { canceled = true; }
        try { await Task.WhenAny(stderrTask, Task.Delay(500)).ConfigureAwait(false); } catch (OperationCanceledException) { }
        _ = stdoutTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return new PreviewProcessRun(timedOut || canceled ? -1 : process.ExitCode, timedOut, canceled);
    }
}
