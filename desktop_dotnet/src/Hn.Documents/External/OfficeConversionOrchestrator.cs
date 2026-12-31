namespace Hn.Documents.External;

/// <summary>
/// Office 来源策略（S1-04 预留）：FromCloud=云端顾客文件，默认禁止 Word/WPS COM（只走无宏的 LibreOffice）；
/// 仅管理员上传显式 AllowCloudCom=true 才允许 COM 链路。当前 COM 引擎尚未实现，策略已透传并可供后续 COM 引擎门控。
/// </summary>
public sealed record OfficeConversionOptions(bool FromCloud = false, bool AllowCloudCom = false)
{
    public bool ComEnginesAllowed => !FromCloud || AllowCloudCom;

    /// <summary>Excel 表格版式（传给 Excel/WPS 表格 COM 引擎；LibreOffice 降级不使用）。</summary>
    public Hn.Documents.Conversion.XlsxLayoutOptions? XlsxLayout { get; init; }

    /// <summary>用户/任务显式指定的转换引擎（空/auto=按默认；word/wps/libreoffice/excel/wps-excel）。</summary>
    public string? PreferredEngine { get; init; }

    /// <summary>是否按扩展名提升对应引擎优先级（.wps→wps、.et→wps-excel；CreateDefault 默认开启，显式传引擎列表时默认关闭以尊重调用方顺序）。</summary>
    public bool PromoteExtensionEngines { get; init; }
}

/// <summary>Office 转换引擎抽象（P1-03 降级链）：Word/WPS COM out-of-proc 适配器待实现，当前提供 LibreOfficeEngine。</summary>
public interface IOfficeConversionEngine
{
    string Name { get; }

    bool IsComEngine => false;
    bool IsSpreadsheetComEngine => false;

    Task<ExternalConversionResult> ConvertAsync(string inputPath, string outputPdfPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// 带来源标记的重载（编排器传入 FromCloud）。默认转发到三参签名，兼容既有引擎/测试假实现；
    /// COM 引擎覆写该重载把来源传给 runner，云端无法落实 AutomationSecurity=3 时 fail-closed。
    /// </summary>
    Task<ExternalConversionResult> ConvertAsync(string inputPath, string outputPdfPath, CancellationToken cancellationToken, bool fromCloud)
        => ConvertAsync(inputPath, outputPdfPath, cancellationToken);
}

/// <summary>LibreOffice 无头引擎（包装 <see cref="LibreOfficeConverter"/>，可配置显式可执行路径）。</summary>
public sealed class LibreOfficeEngine : IOfficeConversionEngine
{
    private readonly IExternalProcessRunner? _runner;

    public LibreOfficeEngine(string? executablePath = null, IExternalProcessRunner? runner = null)
    {
        ExecutablePath = executablePath;
        _runner = runner;
    }

    public string Name => "libreoffice";

    public string? ExecutablePath { get; }

    public Task<ExternalConversionResult> ConvertAsync(string inputPath, string outputPdfPath, CancellationToken cancellationToken = default) =>
        LibreOfficeConverter.ConvertAsync(inputPath, outputPdfPath, _runner, ExecutablePath, cancellationToken);
}

/// <summary>
/// Office 转换降级编排（P1-03，对齐 Python _convert_office_to_pdf 的 Word→WPS→LibreOffice 链骨架）：
///   · 每引擎写独立临时尝试文件，产物必须通过 <see cref="PdfProductValidator.LooksLikePdf"/> 才算成功；
///   · 引擎失败/超时/崩溃/产物为空或非 PDF → 删除残次临时文件，记录原因，继续下一引擎；
///   · 只有校验通过才原子覆盖目标输出；全部失败保留既有目标文件不变，并返回汇总可读错误；
///   · 取消立即停止不继续降级；每轮结束清理所有临时尝试文件。
/// 说明：默认工厂仅 LibreOffice；HN_OFFICE_COM=1 追加 COM；所有引擎共用 .docx 外链剥离/字体修复前置副本。
/// COM 扩展名白名单：Word/WPS 文字只接 .doc/.docx/.wps/.rtf；Excel/WPS 表格只接 .xls/.xlsx/.xlsm/.xlsb/.et；
/// .ppt/.pptx/.ods 及其他一律跳过 COM 直走 LibreOffice。
/// </summary>
public sealed class OfficeConversionOrchestrator
{
    private readonly IReadOnlyList<IOfficeConversionEngine> _engines;

    public OfficeConversionOrchestrator(IEnumerable<IOfficeConversionEngine> engines, OfficeConversionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(engines);
        _engines = engines.Where(engine => engine is not null).ToList();
        Options = options ?? new OfficeConversionOptions();
    }

    public IReadOnlyList<IOfficeConversionEngine> Engines => _engines;
    public OfficeConversionOptions Options { get; }

    public static OfficeConversionOrchestrator CreateDefault(
        string? libreOfficePath = null,
        IExternalProcessRunner? runner = null,
        OfficeConversionOptions? options = null)
    {
        var effectiveOptions = (options ?? new OfficeConversionOptions()) with { PromoteExtensionEngines = true };
        var engines = new List<IOfficeConversionEngine>();
        var preferred = NormalizeEngineName(effectiveOptions.PreferredEngine);
        var comEnabled = string.Equals(Environment.GetEnvironmentVariable("HN_OFFICE_COM"), "1", StringComparison.Ordinal);

        if (preferred == "libreoffice")
        {
            engines.Add(new LibreOfficeEngine(libreOfficePath, runner));
            return new OfficeConversionOrchestrator(engines, effectiveOptions);
        }

        if (preferred is "word" or "wps")
        {
            if (preferred == "wps")
            {
                engines.Add(new ComOfficeEngine("wps", "KWps.Application"));
                engines.Add(new ComOfficeEngine("word", "Word.Application"));
            }
            else
            {
                engines.Add(new ComOfficeEngine("word", "Word.Application"));
                engines.Add(new ComOfficeEngine("wps", "KWps.Application"));
            }

            if (comEnabled || options?.XlsxLayout is not null)
            {
                engines.Add(new ComOfficeEngine("excel", "Excel.Application", spreadsheet: true, xlsxLayout: options?.XlsxLayout));
                engines.Add(new ComOfficeEngine("wps-excel", "KET.Application", spreadsheet: true, xlsxLayout: options?.XlsxLayout));
            }
        }
        else if (preferred is "excel" or "wps-excel")
        {
            if (preferred == "wps-excel")
            {
                engines.Add(new ComOfficeEngine("wps-excel", "KET.Application", spreadsheet: true, xlsxLayout: options?.XlsxLayout));
                engines.Add(new ComOfficeEngine("excel", "Excel.Application", spreadsheet: true, xlsxLayout: options?.XlsxLayout));
            }
            else
            {
                engines.Add(new ComOfficeEngine("excel", "Excel.Application", spreadsheet: true, xlsxLayout: options?.XlsxLayout));
                engines.Add(new ComOfficeEngine("wps-excel", "KET.Application", spreadsheet: true, xlsxLayout: options?.XlsxLayout));
            }
        }
        else if (comEnabled)
        {
            engines.Add(new ComOfficeEngine("word", "Word.Application"));
            engines.Add(new ComOfficeEngine("wps", "KWps.Application"));
            engines.Add(new ComOfficeEngine("excel", "Excel.Application", spreadsheet: true, xlsxLayout: options?.XlsxLayout));
            engines.Add(new ComOfficeEngine("wps-excel", "KET.Application", spreadsheet: true, xlsxLayout: options?.XlsxLayout));
        }
        else if (options?.XlsxLayout is not null)
        {
            // 用户显式应用了「表格版式」：优先交给已安装的 Excel/WPS 表格 COM，在导出前写入 PageSetup；
            // 只新增表格引擎（不改变 Word 的 COM 显式开关策略）；都没有安装时仍由 LibreOffice 兜底转换。
            engines.Add(new ComOfficeEngine("excel", "Excel.Application", spreadsheet: true, xlsxLayout: options.XlsxLayout));
            engines.Add(new ComOfficeEngine("wps-excel", "KET.Application", spreadsheet: true, xlsxLayout: options.XlsxLayout));
        }

        engines.Add(new LibreOfficeEngine(libreOfficePath, runner));
        return new OfficeConversionOrchestrator(engines, effectiveOptions);
    }

    private static string NormalizeEngineName(string? raw)
    {
        var text = (raw ?? "").Trim().ToLowerInvariant();
        return text switch
        {
            "word" or "msword" => "word",
            "wps" or "kwps" => "wps",
            "excel" or "msexcel" => "excel",
            "wps-excel" or "et" or "ket" => "wps-excel",
            "libreoffice" or "soffice" => "libreoffice",
            _ => "",
        };
    }

    /// <summary>按扩展名调整尝试顺序：.wps 优先 wps、.et 优先 wps-excel（仅当 PromoteExtensionEngines=true 且未显式指定 word/excel）。</summary>
    private IReadOnlyList<IOfficeConversionEngine> OrderEnginesForExtension(string extension)
    {
        if (!Options.PromoteExtensionEngines) return _engines;
        var preferred = NormalizeEngineName(Options.PreferredEngine);
        if (extension.Equals(".wps", StringComparison.OrdinalIgnoreCase) && preferred != "word")
        {
            return PromoteEngine(_engines, "wps");
        }

        if (extension.Equals(".et", StringComparison.OrdinalIgnoreCase) && preferred != "excel")
        {
            return PromoteEngine(_engines, "wps-excel");
        }

        return _engines;
    }

    private static IReadOnlyList<IOfficeConversionEngine> PromoteEngine(IReadOnlyList<IOfficeConversionEngine> engines, string engineName)
    {
        var targetIndex = -1;
        for (var i = 0; i < engines.Count; i++)
        {
            if (string.Equals(engines[i].Name, engineName, StringComparison.OrdinalIgnoreCase))
            {
                targetIndex = i;
                break;
            }
        }

        if (targetIndex <= 0) return engines;
        var ordered = new List<IOfficeConversionEngine>(engines.Count) { engines[targetIndex] };
        for (var i = 0; i < engines.Count; i++)
        {
            if (i != targetIndex) ordered.Add(engines[i]);
        }

        return ordered;
    }

    public async Task<ExternalConversionResult> ConvertAsync(
        string inputPath,
        string outputPdfPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            return new ExternalConversionResult(false, $"要转换的 Office 文件不存在：{inputPath}", outputPdfPath, "DOCUMENT_NOT_FOUND");
        }

        if (string.IsNullOrWhiteSpace(outputPdfPath))
        {
            return new ExternalConversionResult(false, "输出 PDF 路径不能为空", outputPdfPath ?? string.Empty, "BAD_OUTPUT");
        }

        if (_engines.Count == 0)
        {
            return new ExternalConversionResult(false, "没有可用的 Office 转换引擎", outputPdfPath, "NO_ENGINE_AVAILABLE");
        }

        var inputFull = Path.GetFullPath(inputPath);
        var outputFull = Path.GetFullPath(outputPdfPath);
        if (string.Equals(inputFull, outputFull, StringComparison.OrdinalIgnoreCase))
        {
            return new ExternalConversionResult(false, "输出路径不能与输入文件相同", outputPdfPath, "BAD_OUTPUT");
        }

        var attemptDir = Path.Combine(Path.GetTempPath(), "hn_office_chain_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(attemptDir);
        var conversionInput = inputFull;
        string? preparedTemp = null;
        var failures = new List<string>();
        try
        {
            if (string.Equals(Path.GetExtension(inputFull), ".docx", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var prepared = DocxOfficePreprocessor.Prepare(inputFull);
                    conversionInput = prepared.Path;
                    preparedTemp = prepared.TempPath;
                }
                catch (DocumentConversionException exception)
                {
                    return new ExternalConversionResult(false, exception.Message, outputFull, "DOCX_INVALID", exception);
                }
            }

            var orderedEngines = OrderEnginesForExtension(Path.GetExtension(inputFull));
            for (var index = 0; index < orderedEngines.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var engine = orderedEngines[index];
                if (engine.IsComEngine && !Options.ComEnginesAllowed)
                {
                    failures.Add($"{engine.Name}：云端来源禁止 COM 引擎（S1-04）");
                    continue;
                }

                if (engine.IsComEngine)
                {
                    var extension = Path.GetExtension(inputPath);
                    var spreadsheetTarget = extension.Equals(".xls", StringComparison.OrdinalIgnoreCase)
                        || extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
                        || extension.Equals(".xlsm", StringComparison.OrdinalIgnoreCase)
                        || extension.Equals(".xlsb", StringComparison.OrdinalIgnoreCase)
                        || extension.Equals(".et", StringComparison.OrdinalIgnoreCase);
                    var wordTarget = extension.Equals(".doc", StringComparison.OrdinalIgnoreCase)
                        || extension.Equals(".docx", StringComparison.OrdinalIgnoreCase)
                        || extension.Equals(".wps", StringComparison.OrdinalIgnoreCase)
                        || extension.Equals(".rtf", StringComparison.OrdinalIgnoreCase);
                    if (engine.IsSpreadsheetComEngine ? !spreadsheetTarget : !wordTarget)
                    {
                        failures.Add($"{engine.Name}：扩展名 {extension} 不走该 COM 引擎");
                        continue;
                    }
                }

                var attemptPdf = Path.Combine(attemptDir, $"attempt_{index}.pdf");
                ExternalConversionResult result;
                try
                {
                    result = await engine.ConvertAsync(conversionInput, attemptPdf, cancellationToken, Options.FromCloud).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    failures.Add($"{engine.Name} 异常：{exception.Message}");
                    TryDelete(attemptPdf);
                    continue;
                }

                if (string.Equals(result.Code, "CANCELLED", StringComparison.Ordinal))
                {
                    TryDelete(attemptPdf);
                    return new ExternalConversionResult(false, $"{engine.Name} 转换已取消", outputFull, "CANCELLED", result.Failure);
                }

                if (!result.Ok)
                {
                    failures.Add($"{engine.Name}：{result.Error ?? "转换失败"}");
                    TryDelete(attemptPdf);
                    continue;
                }

                if (!PdfProductValidator.LooksLikePdf(attemptPdf))
                {
                    failures.Add($"{engine.Name}：产物无效（空文件或非 PDF），已丢弃");
                    TryDelete(attemptPdf);
                    continue;
                }

                var staging = outputFull + ".hn_stage_" + Guid.NewGuid().ToString("N");
                try
                {
                    var dir = Path.GetDirectoryName(outputFull);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    // 跨卷（临时目录 C: → 输出 D:）先落到目标同目录临时文件，再同卷原子覆盖已有输出。
                    File.Copy(attemptPdf, staging, overwrite: true);
                    File.Move(staging, outputFull, overwrite: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    TryDelete(staging);
                    TryDelete(attemptPdf);
                    return new ExternalConversionResult(false, $"写入输出 PDF 失败：{exception.Message}", outputFull, "WRITE_FAILED", exception);
                }

                return new ExternalConversionResult(true, null, outputFull, ElapsedMs: result.ElapsedMs, Engine: engine.Name);
            }

            var summary = "所有 Office 转换引擎均失败，既有输出文件未改动：" + string.Join("；", failures);
            return new ExternalConversionResult(false, summary, outputFull, "ALL_ENGINES_FAILED");
        }
        catch (OperationCanceledException exception)
        {
            return new ExternalConversionResult(false, "Office 转换已取消", outputFull, "CANCELLED", exception);
        }
        finally
        {
            DocxOfficePreprocessor.Cleanup(preparedTemp);
            try
            {
                if (Directory.Exists(attemptDir))
                {
                    Directory.Delete(attemptDir, recursive: true);
                }
            }
            catch (Exception)
            {
                // 清理失败不影响结论
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // 清理失败继续降级
        }
    }
}
