using System.Diagnostics;
using System.Text;
using Hn.Documents.Html;

namespace Hn.Documents.External;

/// <summary>
/// Markdown → Pandoc 自包含 HTML → wkhtmltopdf → PDF（P1-03，对齐 Python <c>_convert_md_via_pandoc</c>）：
///   · pandoc 参数固定：-t html5 --standalone --metadata title=... -o output.html；
///     **不传** --embed-resources / --resource-path（Y11：否则 pandoc 会自行抓取远程资源/内嵌外部文件绕过安全管线），
///     生成的 HTML 统一过 <see cref="WkhtmltopdfConverter"/> 的 HtmlSafety（远程引用剥离 + 源目录内本地图片内联）；
///   · 临时 input.md / output.html 全部清理，pandoc 90 秒超时杀进程树；
///   · pandoc 产物注入统一页面 CSS 后必须重新过 HtmlSafety（危险语法拒绝/本地图片内联/远程引用剥离）再走 wkhtmltopdf；
///   · pandoc 缺失/失败时由上层回落 auto 引擎。
/// </summary>
public static class PandocMarkdownConverter
{
    public const int PandocTimeoutSeconds = 90;

    public static async Task<ExternalConversionResult> ConvertAsync(
        string markdown,
        string outputPdfPath,
        string? baseDirectory = null,
        IExternalProcessRunner? runner = null,
        string? pandocPath = null,
        string? wkhtmltopdfPath = null,
        string? title = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(outputPdfPath))
        {
            return Fail("BAD_OUTPUT", "输出 PDF 路径不能为空", outputPdfPath ?? string.Empty, 0, stopwatch);
        }

        var executable = ExternalToolLocator.FindPandoc(pandocPath);
        if (string.IsNullOrWhiteSpace(executable))
        {
            return Fail("PANDOC_NOT_FOUND", "未安装 Pandoc（请安装后加入 PATH，或改用其它引擎）", outputPdfPath, 0, stopwatch);
        }

        var sourceDir = string.IsNullOrWhiteSpace(baseDirectory) ? "." : baseDirectory;
        var workDir = Path.Combine(Path.GetTempPath(), "hn_pd_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            var inputMd = Path.Combine(workDir, "input.md");
            var outputHtml = Path.Combine(workDir, "output.html");
            await File.WriteAllTextAsync(inputMd, markdown ?? string.Empty, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            var spec = new ExternalProcessSpec(
                executable,
                new[]
                {
                    inputMd,
                    "-t", "html5",
                    "--standalone",
                    "--metadata", "title=" + (string.IsNullOrWhiteSpace(title) ? "document" : title),
                    "-o", outputHtml,
                },
                TimeoutMs: PandocTimeoutSeconds * 1000);
            ExternalProcessResult result;
            try
            {
                result = await (runner ?? new SystemExternalProcessRunner()).RunAsync(spec, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return Fail("CONVERT_FAILED", $"运行 pandoc 失败: {exception.Message}", outputPdfPath, 0, stopwatch, exception);
            }

            if (!result.Started)
            {
                return Fail("PANDOC_NOT_FOUND", $"pandoc 可执行文件未找到: {executable} ({result.StartError})", outputPdfPath, 0, stopwatch);
            }

            if (result.Cancelled)
            {
                return Fail("CANCELLED", "pandoc 转换已取消", outputPdfPath, 0, stopwatch);
            }

            if (result.TimedOut)
            {
                return Fail("TIMEOUT", $"pandoc 转换超时（{PandocTimeoutSeconds} 秒），已中止并清理进程树", outputPdfPath, 0, stopwatch);
            }

            if (result.ExitCode != 0)
            {
                return Fail(
                    "CONVERT_FAILED",
                    $"pandoc 转换失败 (rc={result.ExitCode}): {TrimTail(result.StdErr, 300)}",
                    outputPdfPath,
                    0,
                    stopwatch);
            }

            if (!File.Exists(outputHtml))
            {
                return Fail("CONVERT_FAILED", $"pandoc 未生成 HTML: {outputHtml}", outputPdfPath, 0, stopwatch);
            }

            var html = await File.ReadAllTextAsync(outputHtml, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            var style = "<style>" + MarkdownRenderer.PageCss + "</style>";
            var headClose = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
            html = headClose >= 0 ? html.Insert(headClose, style) : style + html;
            var final = await WkhtmltopdfConverter.ConvertHtmlAsync(html, outputPdfPath, sourceDir, runner, wkhtmltopdfPath, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            return final.Ok
                ? final with { Engine = "pandoc", ElapsedMs = stopwatch.ElapsedMilliseconds }
                : final with { ElapsedMs = stopwatch.ElapsedMilliseconds };
        }
        finally
        {
            TryDeleteDirectory(workDir);
        }
    }

    private static ExternalConversionResult Fail(
        string code,
        string error,
        string outputPath,
        int removedRemote,
        Stopwatch stopwatch,
        Exception? failure = null)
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
