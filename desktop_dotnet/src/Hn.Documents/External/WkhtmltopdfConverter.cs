using System.Diagnostics;
using System.Text;
using Hn.Documents.Html;

namespace Hn.Documents.External;

/// <summary>
/// HTML(内容) → PDF（wkhtmltopdf 直接子进程 + 90s 超时，P1-03，对齐 Python _convert_html_to_pdf）：
///   · 先过 HtmlSafety 安全闸门（危险语法拒绝/本地图片内联/远程引用剥离）；
///   · 固定禁用 JavaScript 与本地文件访问（不传 --enable-local-file-access），A4、12mm 页边距；
///   · 临时 HTML/输出目录独享并在成功失败后清理；外部失败/超时返回可读错误，绝不覆盖已有输出。
/// </summary>
public static class WkhtmltopdfConverter
{
    public const int TimeoutSeconds = 90;

    public static async Task<ExternalConversionResult> ConvertHtmlAsync(
        string html,
        string outputPdfPath,
        string? baseDirectory = null,
        IExternalProcessRunner? runner = null,
        string? executablePath = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(outputPdfPath))
        {
            return Fail("BAD_OUTPUT", "输出 PDF 路径不能为空", outputPdfPath ?? string.Empty, 0, 0, stopwatch);
        }

        string inlined;
        string cleaned;
        int removedRemote;
        try
        {
            HtmlSafety.ScanUnsafeHtml(html);
            inlined = HtmlSafety.InlineLocalImages(html ?? string.Empty, string.IsNullOrWhiteSpace(baseDirectory) ? "." : baseDirectory);
            (cleaned, removedRemote) = HtmlSafety.StripRemoteRefs(inlined);
        }
        catch (DocumentConversionException exception)
        {
            return Fail(exception.Code, exception.Message, outputPdfPath, 0, 0, stopwatch, exception);
        }

        var executable = executablePath ?? ExternalToolLocator.FindWkhtmltopdf();
        if (string.IsNullOrWhiteSpace(executable))
        {
            return Fail(
                "TOOL_NOT_FOUND",
                "未找到 wkhtmltopdf。请安装后加入 PATH。\n下载地址: https://wkhtmltopdf.org/downloads.html",
                outputPdfPath,
                0,
                removedRemote,
                stopwatch);
        }

        var workDir = Path.Combine(Path.GetTempPath(), "hn_wk_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var tempHtml = Path.Combine(workDir, "_md_" + Guid.NewGuid().ToString("N") + ".html");
        var tempOutput = Path.Combine(workDir, "output.pdf");
        try
        {
            await File.WriteAllTextAsync(tempHtml, cleaned, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            var spec = new ExternalProcessSpec(
                executable,
                new[]
                {
                    "--page-size", "A4",
                    "--encoding", "UTF-8",
                    "--disable-javascript",
                    "--no-outline",
                    "--margin-top", "12mm",
                    "--margin-bottom", "12mm",
                    "--margin-left", "12mm",
                    "--margin-right", "12mm",
                    tempHtml,
                    tempOutput,
                },
                TimeoutMs: TimeoutSeconds * 1000);
            ExternalProcessResult result;
            try
            {
                result = await (runner ?? new SystemExternalProcessRunner()).RunAsync(spec, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return Fail("CONVERT_FAILED", $"运行 wkhtmltopdf 失败: {exception.Message}", outputPdfPath, 0, removedRemote, stopwatch, exception);
            }

            if (!result.Started)
            {
                return Fail("TOOL_NOT_FOUND", $"wkhtmltopdf 可执行文件未找到: {executable} ({result.StartError})", outputPdfPath, 0, removedRemote, stopwatch);
            }

            if (result.Cancelled)
            {
                return Fail("CANCELLED", "wkhtmltopdf 转换已取消", outputPdfPath, 0, removedRemote, stopwatch);
            }

            if (result.TimedOut)
            {
                return Fail(
                    "TIMEOUT",
                    $"wkhtmltopdf 转换超时（{TimeoutSeconds} 秒），已中止（文档过大或远程图片下载过慢）",
                    outputPdfPath,
                    0,
                    removedRemote,
                    stopwatch);
            }

            if (result.ExitCode != 0)
            {
                return Fail(
                    "CONVERT_FAILED",
                    $"wkhtmltopdf 转换失败 (rc={result.ExitCode}): {TrimTail(result.StdErr, 300)}",
                    outputPdfPath,
                    0,
                    removedRemote,
                    stopwatch);
            }

            if (!File.Exists(tempOutput))
            {
                return Fail("CONVERT_FAILED", $"wkhtmltopdf 未生成 PDF: {tempOutput}", outputPdfPath, 0, removedRemote, stopwatch);
            }

            if (!PdfProductValidator.LooksLikePdf(tempOutput))
            {
                return Fail(
                    "CONVERT_FAILED",
                    $"wkhtmltopdf 产物无效（空文件或非 PDF），已丢弃: {tempOutput}",
                    outputPdfPath,
                    0,
                    removedRemote,
                    stopwatch);
            }

            var outputFull = Path.GetFullPath(outputPdfPath);
            try
            {
                var outputDir = Path.GetDirectoryName(outputFull);
                if (!string.IsNullOrEmpty(outputDir))
                {
                    Directory.CreateDirectory(outputDir);
                }

                File.Copy(tempOutput, outputFull, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Fail("WRITE_FAILED", $"写入输出 PDF 失败: {exception.Message}", outputPdfPath, 0, removedRemote, stopwatch, exception);
            }

            stopwatch.Stop();
            return new ExternalConversionResult(true, null, outputFull, ElapsedMs: stopwatch.ElapsedMilliseconds, RemovedRemoteRefs: removedRemote);
        }
        finally
        {
            TryDeleteDirectory(workDir);
        }
    }

    private static ExternalConversionResult Fail(
        string code, string error, string outputPath, int _, int removedRemote, Stopwatch stopwatch, Exception? failure = null)
    {
        stopwatch.Stop();
        return new ExternalConversionResult(false, error, outputPath, code, failure, stopwatch.ElapsedMilliseconds, removedRemote);
    }

    private static string TrimTail(string text, int max) =>
        string.IsNullOrEmpty(text) || text.Length <= max ? (text ?? string.Empty) : text[^max..];

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception)
        {
            // 清理失败不影响转换结论
        }
    }
}
