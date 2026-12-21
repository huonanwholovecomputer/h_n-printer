using System.Diagnostics;
using System.Text;
using Hn.Documents.Html;

namespace Hn.Documents.External;

/// <summary>
/// 内容 HTML → PDF（无头 Edge/Chrome，P1-03/Markdown 公式路径）：
///   · 先过同一道 HtmlSafety 闸门（危险语法拒绝 / 本地图片 data: 内联 / 远程引用剥离）；
///   · math=true：仅注入随程序分发、离线的 KaTeX CSS/JS + auto-render 脚本，并允许脚本执行；
///   · math=false：注入严格 CSP（default-src 'none'; script-src 'none'；img/font 仅 data:），顾客 HTML/脚本一律不执行；
///     不使用 --blink-settings=scriptEnabled=false（Edge 实测会 rc=0 但不产出 PDF）；
///   · 新临时 profile + 临时 HTML/PDF 目录，150s 超时杀进程树、取消/失败清理，产物须为可用的 %PDF 且失败不覆盖旧输出。
/// </summary>
public static class HeadlessBrowserConverter
{
    public const int TimeoutSeconds = 150;

    private const string MathPageCss = """
        @page { size: A4; margin: 12mm 12mm; }
        html, body { -webkit-print-color-adjust: exact; print-color-adjust: exact; }
        .katex-display { margin: 0.55em 0; }
        .katex { font-size: 1.02em; }
        """;

    private const string MathRenderJs =
        "renderMathInElement(document.body,{delimiters:["
        + "{left:'$$',right:'$$',display:true},"
        + "{left:'\\\\[',right:'\\\\]',display:true},"
        + "{left:'$',right:'$',display:false},"
        + "{left:'\\\\(',right:'\\\\)',display:false}],"
        + "throwOnError:false,strict:false,trust:false});";

    public static async Task<ExternalConversionResult> ConvertHtmlAsync(
        string html,
        string outputPdfPath,
        bool math = false,
        string? baseDirectory = null,
        IExternalProcessRunner? runner = null,
        string? executablePath = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(outputPdfPath))
        {
            return Fail("BAD_OUTPUT", "输出 PDF 路径不能为空", outputPdfPath ?? string.Empty, 0, stopwatch);
        }

        string cleaned;
        int removedRemote;
        try
        {
            HtmlSafety.ScanUnsafeHtml(html);
            var inlined = HtmlSafety.InlineLocalImages(html ?? string.Empty, string.IsNullOrWhiteSpace(baseDirectory) ? "." : baseDirectory);
            (cleaned, removedRemote) = HtmlSafety.StripRemoteRefs(inlined);
        }
        catch (DocumentConversionException exception)
        {
            return Fail(exception.Code, exception.Message, outputPdfPath, 0, stopwatch, exception);
        }

        if (math)
        {
            if (!KaTeXAssets.TryGet(out var katexCss, out var katexJs, out var katexAuto, out var assetError))
            {
                return Fail("KATEX_ASSET_MISSING", assetError, outputPdfPath, removedRemote, stopwatch);
            }

            cleaned = InjectBeforeClosingTag(cleaned, "head", $"<style>{katexCss}</style><style>{MathPageCss}</style>", prependIfMissing: true);
            cleaned = InjectBeforeClosingTag(
                cleaned,
                "body",
                $"<script>{katexJs}</script><script>{katexAuto}</script><script>{MathRenderJs}</script>",
                prependIfMissing: false);
        }
        else
        {
            const string csp = "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:; script-src 'none'\">";
            cleaned = InjectBeforeClosingTag(cleaned, "head", csp, prependIfMissing: true);
        }

        // 显式路径直接交给运行器（不存在时由 Started=false 给出可读错误），便于诊断/注入；
        // 未显式指定才走 Edge→Chrome 自动定位。
        var executable = !string.IsNullOrWhiteSpace(executablePath)
            ? executablePath
            : ExternalToolLocator.FindHeadlessBrowser();
        if (string.IsNullOrWhiteSpace(executable))
        {
            return Fail(
                "BROWSER_NOT_FOUND",
                "未找到可用的无头浏览器（Microsoft Edge / Google Chrome）。可安装 Edge/Chrome 或设置 HN_PRINT_BROWSER 指向浏览器可执行文件。",
                outputPdfPath,
                removedRemote,
                stopwatch);
        }

        var workDir = Path.Combine(Path.GetTempPath(), "hn_br_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var tempHtml = Path.Combine(workDir, "page.html");
        var tempProfile = Path.Combine(workDir, "profile");
        Directory.CreateDirectory(tempProfile);
        var tempOutput = Path.Combine(workDir, "output.pdf");
        try
        {
            await File.WriteAllTextAsync(tempHtml, cleaned, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            var arguments = new List<string>
            {
                "--headless=new",
                "--disable-gpu",
                "--no-first-run",
                "--no-default-browser-check",
                "--disable-extensions",
                "--mute-audio",
                "--hide-scrollbars",
                "--virtual-time-budget=15000",
                "--user-data-dir=" + tempProfile,
                "--no-pdf-header-footer",
                "--print-to-pdf-no-header",
            };
            arguments.Add("--print-to-pdf=" + tempOutput);
            arguments.Add(new Uri(tempHtml).AbsoluteUri);
            var spec = new ExternalProcessSpec(executable, arguments, TimeoutMs: TimeoutSeconds * 1000);
            ExternalProcessResult result;
            try
            {
                result = await (runner ?? new SystemExternalProcessRunner()).RunAsync(spec, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return Fail("CONVERT_FAILED", $"运行无头浏览器失败: {exception.Message}", outputPdfPath, removedRemote, stopwatch, exception);
            }

            if (!result.Started)
            {
                return Fail(
                    "BROWSER_NOT_FOUND",
                    $"无头浏览器未启动: {executable} ({result.StartError})",
                    outputPdfPath,
                    removedRemote,
                    stopwatch);
            }

            if (result.Cancelled)
            {
                return Fail("CANCELLED", "无头浏览器转换已取消", outputPdfPath, removedRemote, stopwatch);
            }

            if (result.TimedOut)
            {
                return Fail(
                    "TIMEOUT",
                    $"无头浏览器渲染超时（{TimeoutSeconds} 秒），已中止并清理进程树",
                    outputPdfPath,
                    removedRemote,
                    stopwatch);
            }

            if (result.ExitCode != 0)
            {
                return Fail(
                    "CONVERT_FAILED",
                    $"无头浏览器渲染失败 (rc={result.ExitCode}): {TrimTail(result.StdErr, 300)}",
                    outputPdfPath,
                    removedRemote,
                    stopwatch);
            }

            if (!File.Exists(tempOutput) || !PdfProductValidator.LooksLikePdf(tempOutput))
            {
                return Fail(
                    "CONVERT_FAILED",
                    $"无头浏览器没有产出可用的 PDF（产物为空或不是 PDF）: {tempOutput}",
                    outputPdfPath,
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
                return Fail("WRITE_FAILED", $"写入输出 PDF 失败: {exception.Message}", outputPdfPath, removedRemote, stopwatch, exception);
            }

            stopwatch.Stop();
            return new ExternalConversionResult(
                true,
                null,
                outputFull,
                ElapsedMs: stopwatch.ElapsedMilliseconds,
                RemovedRemoteRefs: removedRemote,
                Engine: math ? "browser-katex" : "browser");
        }
        finally
        {
            TryDeleteDirectory(workDir);
        }
    }

    private static string InjectBeforeClosingTag(string html, string tag, string injection, bool prependIfMissing)
    {
        var marker = "</" + tag + ">";
        var index = html.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            return html.Insert(index, injection);
        }

        return prependIfMissing ? injection + html : html + injection;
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
