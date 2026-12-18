using System.Diagnostics;
using System.Text;
using Hn.Documents.Html;

namespace Hn.Documents.External;

/// <summary>
/// Markdown → HTML → PDF（P1-03）：纯 C# <see cref="MarkdownRenderer"/> 渲染常用子集，再走
/// <see cref="WkhtmltopdfConverter"/> 安全闸门与外部进程管线（A4/12mm/禁 JS/90s/产物校验）。
/// 含 LaTeX 数学公式时明确返回 <c>MARKDOWN_MATH_UNSUPPORTED</c>（C# KaTeX/无头浏览器路径尚未实现），绝不把公式原样误印。
/// </summary>
public static class MarkdownToPdfConverter
{
    public static async Task<ExternalConversionResult> ConvertAsync(
        string markdown,
        string outputPdfPath,
        string? baseDirectory = null,
        IExternalProcessRunner? runner = null,
        string? executablePath = null,
        CancellationToken cancellationToken = default)
    {
        if (MarkdownRenderer.ContainsMath(markdown))
        {
            return new ExternalConversionResult(
                false,
                "Markdown 含 LaTeX 数学公式：C# 版 KaTeX/无头浏览器渲染路径尚未实现，已拒绝转换以免公式被原样误印。请改用 Python 版或等待 P1-03 公式路径完成。",
                outputPdfPath,
                "MARKDOWN_MATH_UNSUPPORTED");
        }

        var html = MarkdownRenderer.Render(markdown);
        return await WkhtmltopdfConverter.ConvertHtmlAsync(html, outputPdfPath, baseDirectory, runner, executablePath, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ExternalConversionResult> ConvertFileAsync(
        string markdownPath,
        string outputPdfPath,
        IExternalProcessRunner? runner = null,
        string? executablePath = null,
        CancellationToken cancellationToken = default)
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

        return await ConvertAsync(text, outputPdfPath, Path.GetDirectoryName(full) ?? ".", runner, executablePath, cancellationToken).ConfigureAwait(false);
    }
}
