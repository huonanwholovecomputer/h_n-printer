using System.Diagnostics;
using System.Text.Json.Nodes;
using Hn.Core.Presentation;
using Hn.Documents.External;

namespace Hn.Documents.Presentation;

/// <summary>
/// 演示文稿导出管线（PptPrinter 内部实现）：
///   · 预检 → 源 MD5 + 缓存查找（仅可用引擎顺序，只命中带引擎+版式签名的 key）→
///     临时副本 → 逐引擎尝试（PowerPoint COM / WPS 演示 COM / LibreOffice）→ 产物校验 →
///     原子写最终输出 → 只按实际成功引擎写缓存；
///   · 失败不覆盖既有输出；取消立即停止；每轮清理尝试文件与临时副本。
/// </summary>
internal static class PptExportPipeline
{
    internal static async Task<PptExportResult> ExportAsync(
        PptPrinterBackend backend,
        string inputPath,
        string outputPdfPath,
        PptLayoutOptions? options,
        bool fromCloud,
        bool allowCloudCom,
        string? preferredEngine,
        string? cacheDirectory,
        string imageOrientation,
        string? libreOfficePath,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var normalized = PptOptions.Normalize(options);
        var layoutRequested = normalized.Layout;
        var outputFull = string.IsNullOrWhiteSpace(outputPdfPath) ? string.Empty : SafeFullPath(outputPdfPath);

        if (!string.IsNullOrWhiteSpace(inputPath) && Directory.Exists(inputPath))
        {
            return PptExportResult.Fail(
                PptErrorCodes.BadInput,
                $"输入路径是目录而不是文件：{inputPath}",
                outputFull,
                "none",
                layoutRequested);
        }

        var validation = PptSourceValidator.Check(inputPath);
        if (!validation.Ok)
        {
            return PptExportResult.Fail(
                validation.Code ?? PptErrorCodes.InvalidFormat,
                validation.Error ?? "演示文稿预检失败",
                outputFull,
                "none",
                layoutRequested);
        }

        if (string.IsNullOrWhiteSpace(outputPdfPath))
        {
            return PptExportResult.Fail(PptErrorCodes.BadOutput, "输出 PDF 路径不能为空", string.Empty, "none", layoutRequested);
        }

        var inputFull = Path.GetFullPath(inputPath);
        outputFull = Path.GetFullPath(outputPdfPath);
        if (string.Equals(inputFull, outputFull, StringComparison.OrdinalIgnoreCase))
        {
            return PptExportResult.Fail(PptErrorCodes.BadOutput, "输出路径不能与输入文件相同", outputFull, "none", layoutRequested);
        }

        var extension = Path.GetExtension(inputFull).ToLowerInvariant();
        var authorEngine = PptPrinter.AuthorEngine(inputFull);
        var orientationKey = NormalizeOrientationKey(imageOrientation);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var availability = ResolveAvailability(backend, libreOfficePath);
            var engineOrder = PptPrinter.BuildEngineOrder(extension, preferredEngine, fromCloud, allowCloudCom);
            var availableOrder = engineOrder.Where(engine => availability.IsAvailable(engine)).ToList();

            // ---- 缓存查找（只命中当前可用引擎顺序中的 keyed 文件，绝不看裸 md5）----
            PptConversionCache? cache = null;
            string? sourceMd5 = null;
            if (!string.IsNullOrWhiteSpace(cacheDirectory))
            {
                cache = new PptConversionCache(cacheDirectory);
                try
                {
                    sourceMd5 = PptConversionCache.ComputeMd5(inputFull);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    sourceMd5 = null;
                }
            }

            if (cache is not null && !string.IsNullOrEmpty(sourceMd5) && availableOrder.Count > 0)
            {
                PptCacheHit? hit = null;
                try
                {
                    hit = cache.FindCached(sourceMd5, orientationKey, normalized, availableOrder);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException)
                {
                    // 缓存读取失败按未命中处理，不阻塞转换。
                    hit = null;
                }

                if (hit is not null)
                {
                    var copyError = TryStageOutput(hit.PdfPath, outputFull);
                    if (copyError is not null)
                    {
                        stopwatch.Stop();
                        return PptExportResult.Fail(
                            PptErrorCodes.WriteFailed,
                            $"写入输出 PDF 失败：{copyError}",
                            outputFull,
                            "none",
                            layoutRequested,
                            elapsedSeconds: stopwatch.Elapsed.TotalSeconds);
                    }

                    stopwatch.Stop();
                    return new PptExportResult(
                        Ok: true,
                        Error: null,
                        Code: null,
                        Engine: hit.Engine,
                        Layout: hit.Metadata.Layout,
                        PdfPath: outputFull,
                        Warning: hit.Metadata.Warning,
                        OptionsHonored: hit.Metadata.OptionsHonored,
                        CacheHit: true,
                        Fallback: hit.Engine == PptOptions.EngineLibreOffice,
                        SlideCount: hit.Metadata.SlideCount,
                        ElapsedSeconds: stopwatch.Elapsed.TotalSeconds,
                        OptionsApplied: null,
                        Hardened: null,
                        Failure: null,
                        AuthorEngine: authorEngine);
                }
            }

            if (availableOrder.Count == 0)
            {
                stopwatch.Stop();
                var message = "没有可用的演示文稿转换引擎：Microsoft PowerPoint / WPS 演示 / LibreOffice 都没找到。\n" +
                              "请安装 Microsoft PowerPoint 或 WPS Office（推荐，版式与用户预览一致），或安装 LibreOffice 作为兜底。";
                if (fromCloud && !allowCloudCom)
                {
                    message += "\n云端来源已禁用 PowerPoint/WPS COM，仅允许 LibreOffice。";
                }

                return PptExportResult.Fail(
                    PptErrorCodes.NoEngineAvailable,
                    message,
                    outputFull,
                    "none",
                    layoutRequested,
                    elapsedSeconds: stopwatch.Elapsed.TotalSeconds);
            }

            var attemptDir = Path.Combine(Path.GetTempPath(), "hn_ppt_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(attemptDir);
            var tempSource = Path.Combine(attemptDir, "source" + extension);
            var failures = new List<string>();
            try
            {
                // 只读源：所有引擎只接触临时副本；源文件字节不变。
                File.Copy(inputFull, tempSource, overwrite: true);
                TryStripMotw(tempSource);

                var engineIndex = 0;
                foreach (var engine in availableOrder)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var attemptPdf = Path.Combine(attemptDir, $"attempt_{engineIndex}.pdf");
                    engineIndex++;

                    if (engine == PptOptions.EngineLibreOffice)
                    {
                        var loPath = ResolveLibreOfficePath(backend, libreOfficePath);
                        ExternalConversionResult lo;
                        try
                        {
                            lo = await LibreOfficeConverter.ConvertAsync(
                                tempSource,
                                attemptPdf,
                                backend.ExternalRunner,
                                loPath,
                                cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception exception)
                        {
                            failures.Add($"LibreOffice：{exception.Message}");
                            TryDelete(attemptPdf);
                            continue;
                        }

                        if (string.Equals(lo.Code, "CANCELLED", StringComparison.Ordinal))
                        {
                            TryDelete(attemptPdf);
                            stopwatch.Stop();
                            return CancelledResult(outputFull, layoutRequested, stopwatch.Elapsed.TotalSeconds);
                        }

                        if (!lo.Ok)
                        {
                            failures.Add($"LibreOffice：{lo.Error ?? "转换失败"}");
                            TryDelete(attemptPdf);
                            continue;
                        }

                        if (!PdfProductValidator.LooksLikePdf(attemptPdf))
                        {
                            failures.Add("LibreOffice：产物无效（空文件或非 PDF），已丢弃");
                            TryDelete(attemptPdf);
                            continue;
                        }

                        var applied = BuildLibreOfficeApplied(normalized);
                        var honored = applied.Count == 0 || applied.Values.All(value => value);
                        var warning = honored ? null : BuildLibreOfficeWarning(options, inputFull);

                        var writeError = TryStageOutput(attemptPdf, outputFull);
                        if (writeError is not null)
                        {
                            stopwatch.Stop();
                            return PptExportResult.Fail(
                                PptErrorCodes.WriteFailed,
                                $"写入输出 PDF 失败：{writeError}",
                                outputFull,
                                PptOptions.EngineLibreOffice,
                                PptOptions.LayoutSlides,
                                elapsedSeconds: stopwatch.Elapsed.TotalSeconds);
                        }

                        StoreCache(
                            cache,
                            sourceMd5,
                            orientationKey,
                            engine,
                            PptOptions.LayoutSlides,
                            normalized,
                            options,
                            honored,
                            warning,
                            slideCount: 0,
                            attemptPdf);

                        stopwatch.Stop();
                        return new PptExportResult(
                            Ok: true,
                            Error: null,
                            Code: null,
                            Engine: PptOptions.EngineLibreOffice,
                            Layout: PptOptions.LayoutSlides,
                            PdfPath: outputFull,
                            Warning: warning,
                            OptionsHonored: honored,
                            CacheHit: false,
                            Fallback: true,
                            SlideCount: 0,
                            ElapsedSeconds: stopwatch.Elapsed.TotalSeconds,
                            OptionsApplied: applied,
                            Hardened: null,
                            Failure: null,
                            AuthorEngine: authorEngine);
                    }

                    // PowerPoint / WPS 演示 COM
                    var comRunner = backend.ComRunner ?? new OutOfProcessPresentationComRunner();
                    var timeout = backend.ComTimeout ?? TimeSpan.FromSeconds(120);
                    PptComRunResult com;
                    try
                    {
                        com = comRunner.Run(
                            engine,
                            ProgIdFor(engine),
                            tempSource,
                            attemptPdf,
                            normalized,
                            fromCloud && allowCloudCom,
                            timeout,
                            cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        com = new PptComRunResult(
                            false,
                            $"{PptOptions.EngineLabel(engine)} COM 转换异常：{exception.Message}",
                            PptErrorCodes.ComFailed);
                    }

                    if (com.Cancelled)
                    {
                        TryDelete(attemptPdf);
                        stopwatch.Stop();
                        return CancelledResult(outputFull, layoutRequested, stopwatch.Elapsed.TotalSeconds);
                    }

                    if (com.TimedOut)
                    {
                        failures.Add($"{PptOptions.EngineLabel(engine)}：{com.Error ?? "超时"}");
                        TryDelete(attemptPdf);
                        continue;
                    }

                    if (!com.Ok)
                    {
                        failures.Add($"{PptOptions.EngineLabel(engine)}：{com.Error ?? "转换失败"}");
                        TryDelete(attemptPdf);
                        continue;
                    }

                    if (!PdfProductValidator.LooksLikePdf(attemptPdf))
                    {
                        failures.Add($"{PptOptions.EngineLabel(engine)}：产物无效（空文件或非 PDF），已丢弃");
                        TryDelete(attemptPdf);
                        continue;
                    }

                    var comApplied = com.OptionsApplied;
                    var comHonored = comApplied is null || comApplied.Count == 0 || comApplied.Values.All(value => value);
                    var comWarning = com.Warning;
                    if (!comHonored && string.IsNullOrWhiteSpace(comWarning))
                    {
                        comWarning = BuildPartialOptionsWarning(engine, comApplied);
                    }

                    var actualLayout = com.Layout ?? normalized.Layout;
                    var comWriteError = TryStageOutput(attemptPdf, outputFull);
                    if (comWriteError is not null)
                    {
                        stopwatch.Stop();
                        return PptExportResult.Fail(
                            PptErrorCodes.WriteFailed,
                            $"写入输出 PDF 失败：{comWriteError}",
                            outputFull,
                            engine,
                            actualLayout,
                            elapsedSeconds: stopwatch.Elapsed.TotalSeconds);
                    }

                    StoreCache(
                        cache,
                        sourceMd5,
                        orientationKey,
                        engine,
                        actualLayout,
                        normalized,
                        options,
                        comHonored,
                        comWarning,
                        com.SlideCount,
                        attemptPdf);

                    stopwatch.Stop();
                    return new PptExportResult(
                        Ok: true,
                        Error: null,
                        Code: null,
                        Engine: engine,
                        Layout: actualLayout,
                        PdfPath: outputFull,
                        Warning: comWarning,
                        OptionsHonored: comHonored,
                        CacheHit: false,
                        Fallback: false,
                        SlideCount: com.SlideCount,
                        ElapsedSeconds: stopwatch.Elapsed.TotalSeconds,
                        OptionsApplied: comApplied,
                        Hardened: com.Hardened,
                        Failure: null,
                        AuthorEngine: authorEngine);
                }

                stopwatch.Stop();
                var summary = "演示文稿转 PDF 失败（已依次尝试 PowerPoint / WPS 演示 / LibreOffice）：\n"
                              + string.Join("\n", failures.Select(failure => "  · " + failure));
                return PptExportResult.Fail(
                    PptErrorCodes.AllEnginesFailed,
                    summary,
                    outputFull,
                    "none",
                    layoutRequested,
                    elapsedSeconds: stopwatch.Elapsed.TotalSeconds);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(attemptDir))
                    {
                        Directory.Delete(attemptDir, recursive: true);
                    }
                }
                catch (Exception)
                {
                    // 清理失败不影响转换结论
                }
            }
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return CancelledResult(outputFull, layoutRequested, stopwatch.Elapsed.TotalSeconds);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            stopwatch.Stop();
            return PptExportResult.Fail(
                PptErrorCodes.ConvertFailed,
                $"演示文稿转换失败：{exception.Message}",
                outputFull,
                "none",
                layoutRequested,
                failure: exception,
                elapsedSeconds: stopwatch.Elapsed.TotalSeconds);
        }
    }

    private static PptEngineAvailability ResolveAvailability(PptPrinterBackend backend, string? libreOfficePath)
    {
        if (backend.Probe is not null)
        {
            return backend.Probe();
        }

        if (backend.ProbeWithLibreOfficePath is not null)
        {
            return backend.ProbeWithLibreOfficePath(libreOfficePath);
        }

        return string.IsNullOrWhiteSpace(libreOfficePath)
            ? PptPrinter.GetAvailability()
            : PptPrinter.ProbeWithLibreOfficePath(libreOfficePath);
    }

    private static string? ResolveLibreOfficePath(PptPrinterBackend backend, string? explicitPath)
    {
        if (backend.LibreOfficeLocator is not null)
        {
            return backend.LibreOfficeLocator(explicitPath);
        }

        return ExternalToolLocator.FindLibreOffice(explicitPath);
    }

    private static string ProgIdFor(string engine) =>
        engine == PptOptions.EnginePowerPoint ? "PowerPoint.Application" : "KWPP.Application";

    private static string NormalizeOrientationKey(string? imageOrientation)
    {
        var text = (imageOrientation ?? string.Empty).Trim().ToLowerInvariant();
        return text is PptOptions.OrientationLandscape or PptOptions.OrientationPortrait ? text : PptOptions.OrientationAuto;
    }

    private static Dictionary<string, bool> BuildLibreOfficeApplied(PptLayoutOptions normalized)
    {
        // 对齐 Python _export_with_libreoffice：有效键与默认口径逐项比较（默认值才算生效）。
        var effective = PptOptions.ToEffectiveJson(normalized);
        var baseline = PptOptions.ToEffectiveJson(null);
        var applied = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var pair in effective)
        {
            var matches = baseline.TryGetPropertyValue(pair.Key, out var baseValue)
                          && JsonNode.DeepEquals(pair.Value, baseValue);
            applied[pair.Key] = matches;
        }

        return applied;
    }

    private static string BuildLibreOfficeWarning(PptLayoutOptions? options, string inputFull)
    {
        var describe = PptOptions.Describe(options);
        return "LibreOffice 兜底只支持整页幻灯片：演示文稿版式/讲义设置未生效，本次按每页 1 张幻灯片导出" +
               $"（{describe}）。若必须按此版式出纸，请安装 Microsoft PowerPoint 或 WPS Office。 ({Path.GetFileName(inputFull)})";
    }

    private static string BuildPartialOptionsWarning(string engine, IReadOnlyDictionary<string, bool>? applied)
    {
        var failed = applied?.Where(pair => !pair.Value).Select(pair => pair.Key).ToList() ?? new List<string>();
        var detail = failed.Count > 0 ? string.Join("、", failed) : "该引擎不支持所选版式";
        return $"演示文稿版式未全部生效（{PptOptions.EngineLabel(engine)}）：{detail}";
    }

    private static void StoreCache(
        PptConversionCache? cache,
        string? sourceMd5,
        string orientationKey,
        string engine,
        string layout,
        PptLayoutOptions normalized,
        PptLayoutOptions? originalOptions,
        bool optionsHonored,
        string? warning,
        int slideCount,
        string attemptPdf)
    {
        if (cache is null || string.IsNullOrEmpty(sourceMd5))
        {
            return;
        }

        var key = PptOptions.CacheKey(sourceMd5, orientationKey, engine, normalized);
        if (key.Length == 0 || string.Equals(key, sourceMd5, StringComparison.Ordinal))
        {
            // 只写带引擎 tag 的 PPT key，绝不写裸 md5。
            return;
        }

        var metadata = new PptCacheMetadata
        {
            Engine = engine,
            Layout = layout,
            SourceMd5 = sourceMd5,
            ImageOrientation = orientationKey,
            OptionsSignature = PptOptions.Signature(normalized),
            OptionsJson = PptOptions.ToJson(normalized).ToJsonString(),
            OptionsHonored = optionsHonored,
            Warning = warning,
            SlideCount = slideCount,
            Fallback = engine == PptOptions.EngineLibreOffice,
            CreatedUtc = DateTimeOffset.UtcNow,
        };
        try
        {
            cache.Store(key, attemptPdf, metadata);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            // 缓存写失败不使已成功的转换失败，也不破坏已有缓存。
        }
    }

    private static string? TryStageOutput(string sourcePdfPath, string outputFull)
    {
        var staging = outputFull + ".hn_stage_" + Guid.NewGuid().ToString("N");
        try
        {
            var directory = Path.GetDirectoryName(outputFull);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.Copy(sourcePdfPath, staging, overwrite: true);
            File.Move(staging, outputFull, overwrite: true);
            staging = string.Empty;
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return exception.Message;
        }
        finally
        {
            if (staging.Length > 0)
            {
                try
                {
                    if (File.Exists(staging))
                    {
                        File.Delete(staging);
                    }
                }
                catch (Exception)
                {
                }
            }
        }
    }

    private static void TryStripMotw(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var streamPath = path + ":Zone.Identifier";
            if (File.Exists(streamPath))
            {
                File.Delete(streamPath);
            }
        }
        catch (Exception)
        {
            // 去除 MOTW 失败可忽略
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
        }
    }

    private static PptExportResult CancelledResult(string outputFull, string layout, double elapsedSeconds) =>
        PptExportResult.Fail(
            PptErrorCodes.Cancelled,
            "演示文稿转换已取消",
            outputFull,
            "none",
            layout,
            elapsedSeconds: elapsedSeconds);

    private static string SafeFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}
