using System.Diagnostics;
using System.Text;
using Hn.Documents.Html;

namespace Hn.Documents.External;

/// <summary>
/// Markdown → HTML → PDF（P1-03）：纯 C# <see cref="MarkdownRenderer"/> 渲染常用子集，再走
/// <see cref="WkhtmltopdfConverter"/> 安全闸门与外部进程管线（A4/12mm/禁 JS/90s/产物校验）。
/// 引擎选择对齐 Python <c>_convert_markdown_to_pdf</c>：
///   · auto：含公式走无头 Edge/Chrome + 本地 KaTeX；无公式走 wkhtmltopdf；
///   · wkhtmltopdf：始终 wkhtmltopdf；browser：始终无头浏览器；pandoc：Pandoc 自包含 HTML→wkhtmltopdf；
///   · 浏览器失败时回落 wkhtmltopdf（按 Python 口径，公式保留原始 LaTeX 文字）；pandoc 失败回落 auto；未知值按 auto。
/// </summary>
public static class MarkdownToPdfConverter
{
    public static async Task<ExternalConversionResult> ConvertAsync(
        string markdown,
        string outputPdfPath,
        string? baseDirectory = null,
        IExternalProcessRunner? runner = null,
        string? executablePath = null,
        CancellationToken cancellationToken = default,
        string? markdownEngine = null,
        string? browserPath = null,
        string? pandocPath = null,
        string? title = null)
    {
        var engine = (markdownEngine ?? "auto").Trim().ToLowerInvariant();
        if (engine is not ("auto" or "wkhtmltopdf" or "browser" or "pandoc"))
        {
            engine = "auto";
        }

        var hasMath = MarkdownRenderer.ContainsMath(markdown);
        if (engine == "pandoc")
        {
            var pandoc = await PandocMarkdownConverter.ConvertAsync(
                markdown,
                outputPdfPath,
                baseDirectory,
                runner,
                pandocPath,
                executablePath,
                title,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (pandoc.Ok || pandoc.Code == "CANCELLED")
            {
                return pandoc;
            }

            engine = "auto";
        }

        var html = MarkdownRenderer.Render(markdown);
        if (engine == "wkhtmltopdf" || (engine == "auto" && !hasMath))
        {
            return await WkhtmltopdfConverter.ConvertHtmlAsync(html, outputPdfPath, baseDirectory, runner, executablePath, cancellationToken).ConfigureAwait(false);
        }

        var browser = await HeadlessBrowserConverter.ConvertHtmlAsync(
            html,
            outputPdfPath,
            math: hasMath,
            baseDirectory,
            runner,
            browserPath,
            cancellationToken).ConfigureAwait(false);
        if (browser.Ok || browser.Code == "CANCELLED")
        {
            return browser;
        }

        // 对齐 Python：浏览器缺失/失败/超时后回落 wkhtmltopdf（公式按原始 LaTeX 文本打印）。
        return await WkhtmltopdfConverter.ConvertHtmlAsync(html, outputPdfPath, baseDirectory, runner, executablePath, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ExternalConversionResult> ConvertFileAsync(
        string markdownPath,
        string outputPdfPath,
        IExternalProcessRunner? runner = null,
        string? executablePath = null,
        CancellationToken cancellationToken = default,
        string? markdownEngine = null,
        string? browserPath = null,
        string? pandocPath = null)
    {
        var stopwatch = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(markdownPath) || !File.Exists(markdownPath))
        {
            return new ExternalConversionResult(false, $"要转换的 Markdown 文件不存在：{markdownPath}", outputPdfPath, "DOCUMENT_NOT_FOUND", ElapsedMs: stopwatch.ElapsedMilliseconds);
        }

        var full = Path.GetFullPath(markdownPath);
        string text;
        try
        {
            text = await File.ReadAllTextAsync(full, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new ExternalConversionResult(false, $"读取 Markdown 文件失败：{exception.Message}", outputPdfPath, "READ_FAILED", exception, stopwatch.ElapsedMilliseconds);
        }

        return await ConvertAsync(
            text,
            outputPdfPath,
            Path.GetDirectoryName(full) ?? ".",
            runner,
            executablePath,
            cancellationToken,
            markdownEngine,
            browserPath,
            pandocPath,
            Path.GetFileNameWithoutExtension(full)).ConfigureAwait(false);
    }
}
