using System.Diagnostics;

namespace Hn.Documents.External;

/// <summary>
/// LibreOffice 无头模式转换（P1-03，对齐 Python converter._convert_office_via_libreoffice）：
/// 每次调用创建独立临时输出目录 + 独立 <c>-env:UserInstallation=…/profile</c>（并发同名文件/已打开的用户
/// LibreOffice 实例不互相干扰）、HOME 指向本次临时目录、超时 60s 起每 MB +5s 上限 600s、
/// 不论成功失败都在 finally 清理临时目录（含 profile）；失败绝不覆盖已有输出文件。
/// </summary>
public static class LibreOfficeConverter
{
    public const int MinTimeoutSeconds = 60;
    public const int MaxTimeoutSeconds = 600;
    public const double SecondsPerMb = 5.0;

    public static int ComputeTimeoutSeconds(long fileSizeBytes)
    {
        var mb = Math.Max(0, fileSizeBytes) / (1024.0 * 1024.0);
        return Math.Min(MaxTimeoutSeconds, Math.Max(MinTimeoutSeconds, (int)Math.Min(MaxTimeoutSeconds, mb * SecondsPerMb)));
    }

    public static async Task<ExternalConversionResult> ConvertAsync(
        string filePath,
        string outputPdfPath,
        IExternalProcessRunner? runner = null,
        string? executablePath = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return Fail("DOCUMENT_NOT_FOUND", $"要转换的文件不存在：{filePath}", outputPdfPath, stopwatch);
        }

        if (string.IsNullOrWhiteSpace(outputPdfPath))
        {
            return Fail("BAD_OUTPUT", "输出 PDF 路径不能为空", outputPdfPath ?? string.Empty, stopwatch);
        }

        var inputFull = Path.GetFullPath(filePath);
        var outputFull = Path.GetFullPath(outputPdfPath);
        if (string.Equals(inputFull, outputFull, StringComparison.OrdinalIgnoreCase))
        {
            return Fail("BAD_OUTPUT", "输出路径不能与输入文件相同", outputPdfPath, stopwatch);
        }

        var executable = executablePath ?? ExternalToolLocator.FindLibreOffice();
        if (string.IsNullOrWhiteSpace(executable))
        {
            return Fail(
                "TOOL_NOT_FOUND",
                "未找到 LibreOffice。请安装 LibreOffice 来转换 Office 文档。\n下载地址: https://www.libreoffice.org/download/",
                outputPdfPath,
                stopwatch);
        }

        var timeoutSeconds = ComputeTimeoutSeconds(new FileInfo(inputFull).Length);
        var workDir = Path.Combine(Path.GetTempPath(), "hn_lo_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var profileDir = Path.Combine(workDir, "profile");
        Directory.CreateDirectory(profileDir);
        var profileUri = new Uri(Path.GetFullPath(profileDir), UriKind.Absolute).AbsoluteUri;
        string? strippedTemp = null;
        try
        {
            var conversionInput = inputFull;
            if (string.Equals(Path.GetExtension(inputFull), ".docx", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var strip = DocxExternalReferenceStripper.StripExternalReferences(inputFull);
                    if (strip.CreatedTemp)
                    {
                        strippedTemp = strip.Path;
                        conversionInput = strip.Path;
                    }
                }
                catch (DocumentConversionException exception)
                {
                    return Fail("DOCX_INVALID", exception.Message, outputPdfPath, stopwatch, exception);
                }

                // ② 字体名列表修复：在①副本上继续修，中间副本立即删除；修复失败按当前副本继续（加固不拦打印）。
                try
                {
                    var repair = DocxFontNameRepairer.Repair(conversionInput);
                    if (repair.CreatedTemp)
                    {
                        var previous = strippedTemp;
                        strippedTemp = repair.Path;
                        conversionInput = repair.Path;
                        if (previous is not null)
                        {
                            try
                            {
                                if (File.Exists(previous)) File.Delete(previous);
                            }
                            catch (Exception)
                            {
                                // 中间副本清理失败不影响转换
                            }
                        }
                    }
                }
                catch (DocumentConversionException)
                {
                    // 与 Python _prepare_office_src 同口径：字体修复是加固，失败不拦打印
                }
            }

            var spec = new ExternalProcessSpec(
                executable,
                new[]
                {
                    "--headless",
                    "--convert-to", "pdf",
                    "--outdir", workDir,
                    "--norestore",
                    "--nologo",
                    "--nodefault",
                    "--nolockcheck",
                    "--nofirststartwizard",
                    "-env:UserInstallation=" + profileUri,
                    conversionInput,
                },
                TimeoutMs: timeoutSeconds * 1000,
                Environment: new Dictionary<string, string> { ["HOME"] = workDir });
            ExternalProcessResult result;
            try
            {
                result = await (runner ?? new SystemExternalProcessRunner()).RunAsync(spec, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return Fail("CONVERT_FAILED", $"运行 LibreOffice 失败: {exception.Message}", outputPdfPath, stopwatch, exception);
            }

            if (!result.Started)
            {
                return Fail("TOOL_NOT_FOUND", $"LibreOffice 可执行文件未找到: {executable} ({result.StartError})", outputPdfPath, stopwatch);
            }

            if (result.Cancelled)
            {
                return Fail("CANCELLED", "LibreOffice 转换已取消", outputPdfPath, stopwatch);
            }

            if (result.TimedOut)
            {
                return Fail("TIMEOUT", $"LibreOffice 转换超时（{timeoutSeconds} 秒）", outputPdfPath, stopwatch);
            }

            if (result.ExitCode != 0)
            {
                return Fail("CONVERT_FAILED", $"LibreOffice 转换失败 (rc={result.ExitCode}): {TrimTail(result.StdErr, 300)}", outputPdfPath, stopwatch);
            }

            var baseName = Path.GetFileNameWithoutExtension(conversionInput);
            var generated = Path.Combine(workDir, baseName + ".pdf");
            if (!File.Exists(generated))
            {
                return Fail("CONVERT_FAILED", $"LibreOffice 未生成预期的 PDF: {generated}", outputPdfPath, stopwatch);
            }

            if (!PdfProductValidator.LooksLikePdf(generated))
            {
                return Fail(
                    "CONVERT_FAILED",
                    $"LibreOffice 产物无效（空文件或非 PDF），已丢弃: {generated}",
                    outputPdfPath,
                    stopwatch);
            }

            try
            {
                var outputDir = Path.GetDirectoryName(outputFull);
                if (!string.IsNullOrEmpty(outputDir))
                {
                    Directory.CreateDirectory(outputDir);
                }

                File.Copy(generated, outputFull, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Fail("WRITE_FAILED", $"写入输出 PDF 失败: {exception.Message}", outputPdfPath, stopwatch, exception);
            }

            stopwatch.Stop();
            return new ExternalConversionResult(true, null, outputFull, ElapsedMs: stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            if (strippedTemp is not null)
            {
                try
                {
                    if (File.Exists(strippedTemp)) File.Delete(strippedTemp);
                }
                catch (Exception)
                {
                    // 脱敏副本清理失败不影响转换结论
                }
            }

            TryDeleteDirectory(workDir);
        }
    }

    private static ExternalConversionResult Fail(string code, string error, string outputPath, Stopwatch stopwatch, Exception? failure = null)
    {
        stopwatch.Stop();
        return new ExternalConversionResult(false, error, outputPath, code, failure, stopwatch.ElapsedMilliseconds);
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
