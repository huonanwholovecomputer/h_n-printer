using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using Hn.Core.Interaction;
using Hn.Core.Pages;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;
using Hn.Printing.Capabilities;
using Hn.Printing.ManualDuplex;
using Hn.Raster;

namespace Hn.Desktop.Diagnostics;

/// <summary>--print-file 的后端选择；默认 RecordOnly，只有显式开关才允许真实出纸。</summary>
internal enum PrintBackendKind
{
    RecordOnly,
    WinGdi,
}

/// <summary>
/// <c>--print-file &lt;pdf&gt; --printer "&lt;队列名&gt;"</c>（Phase 2 P2-01 受控真机入口）：
///   · 默认 <c>record-only</c>，不调用任何打印 API；
///   · 只有显式 <c>--printer-backend win-gdi</c>（或别名 <c>csharp</c>）或环境变量
///     <c>HN_PRINT_BACKEND=win-gdi</c> 才走真实 GDI；显式参数优先于环境变量；
///   · <c>--duplex off|auto|manual</c>，默认 off（单面）；
///   · manual 模式：第 1 趟后等闸门放行，只有操作员在控制台输入 <c>go</c> 才进入第 2 趟
///     （<c>s</c>/EOF 一律按跳过处理，不会程序化自动继续）；可用 <c>--skip-after-pass1</c> 专门测跳过；
///   · 每个面现渲染（PDFium → 灰度/1bit 或 BGRA 非托管缓冲）→ 送 GDI → 立即释放，不持有跨页位图。
/// 退出码：0 成功/跳过；1 打印/渲染失败；2 用法错误。
/// </summary>
public static class PrintFileCommand
{
    private const string Usage =
        "用法：--print-file <pdf> [--printer <队列名>] [--duplex off|auto|manual] [--copies N] [--pages 1-3,5] "
        + "[--first odd|even] [--no-reverse-second] [--no-second-rotate] "
        + "[--printer-backend record-only|win-gdi] [--paper A4] [--orientation portrait|landscape] "
        + "[--color] [--no-split] [--chunk-sides N] [--chunk-threshold N] [--chunk-pause-ms N] "
        + "[--drain-timeout N] [--estimate 秒] [--gate-ratio 0..1] [--gate-extra 秒] [--flip-timeout 秒] "
        + "[--skip-after-pass1] [--operator-file <放行文件>] [--state-dir <补救台账目录>] [--profiles <printer_profiles.json>]";

    public static int Run(IReadOnlyList<string> args, TextWriter? output = null, TextReader? input = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        var writer = output ?? Console.Out;
        var reader = input ?? Console.In;
        var flagIndex = IndexOf(args, "--print-file");
        if (flagIndex < 0 || flagIndex + 1 >= args.Count)
        {
            writer.WriteLine(Usage);
            return 2;
        }

        var rawPdfPath = args[flagIndex + 1];
        if (string.IsNullOrWhiteSpace(rawPdfPath) || rawPdfPath.StartsWith("--", StringComparison.Ordinal))
        {
            writer.WriteLine(Usage);
            return 2;
        }

        var fullPath = Path.GetFullPath(rawPdfPath);
        if (!File.Exists(fullPath))
        {
            writer.WriteLine($"PRINT FAILED code=NOT_FOUND error=PDF 不存在：{fullPath}");
            return 1;
        }

        PrintSequencePlan plan;
        PrintSequenceOptions options;
        PrintBackendKind kind;
        int selectedPageCount;
        string? stateDir;
        string? operatorFile;
        try
        {
            var duplexText = (Value(args, "--duplex") ?? "off").Trim().ToLowerInvariant();
            var mode = duplexText switch
            {
                "off" or "simplex" or "none" => PrintSequenceMode.Simplex,
                "auto" or "auto-duplex" => PrintSequenceMode.AutoDuplex,
                "manual" or "manual-duplex" => PrintSequenceMode.ManualDuplex,
                _ => throw new FormatException($"--duplex 只能是 off/auto/manual，收到 '{duplexText}'"),
            };

            kind = ResolveBackendKind(
                Value(args, "--printer-backend"),
                Environment.GetEnvironmentVariable(WinGdiPrintBackend.BackendSwitchEnv));
            var printer = Value(args, "--printer");
            if (kind == PrintBackendKind.WinGdi && string.IsNullOrWhiteSpace(printer))
            {
                writer.WriteLine("PRINT USAGE: --printer-backend win-gdi 必须同时给出 --printer <队列名>");
                return 2;
            }

            var copies = ParseInt(Value(args, "--copies"), 1, "--copies");
            var first = (Value(args, "--first") ?? "odd").Trim().ToLowerInvariant();
            if (first is not ("odd" or "even"))
            {
                throw new FormatException($"--first 只能是 odd/even，收到 '{first}'");
            }

            int pageCount;
            using (var document = new PdfiumGrayDocument(fullPath))
            {
                pageCount = document.PageCount;
            }

            var pages = PageRange.SelectedPages(Value(args, "--pages"), pageCount);
            if (pages.Count == 0)
            {
                throw new FormatException($"页码范围 '{Value(args, "--pages")}' 未选中任何页（文档共 {pageCount} 页）");
            }

            selectedPageCount = pages.Count;
            stateDir = Value(args, "--state-dir");
            if (stateDir is not null && string.IsNullOrWhiteSpace(stateDir))
            {
                throw new FormatException("--state-dir 不能为空白");
            }

            operatorFile = Value(args, "--operator-file");
            if (operatorFile is not null && string.IsNullOrWhiteSpace(operatorFile))
            {
                throw new FormatException("--operator-file 不能为空白");
            }

            options = new PrintSequenceOptions
            {
                Label = Path.GetFileName(fullPath),
                Pages = pages,
                Copies = copies,
                Mode = mode,
                First = first,
                ReverseSecond = !HasFlag(args, "--no-reverse-second"),
                SecondRotate180 = !HasFlag(args, "--no-second-rotate"),
                PrinterName = string.IsNullOrWhiteSpace(printer) ? "record-only" : printer.Trim(),
            JobName = "HN|csharp print: " + Path.GetFileName(fullPath),
                Paper = Value(args, "--paper") ?? "A4",
                Orientation = Value(args, "--orientation") ?? "portrait",
                DuplexMode = Value(args, "--duplex-mode") ?? string.Empty,
                ColorMode = ResolveColorMode(args),
                Monochrome = ResolveColorMode(args) != Hn.Core.Printing.ColorModes.Color,
                SplitAllowed = HasFlag(args, "--no-split") ? false : null,
                ChunkSides = ParseInt(Value(args, "--chunk-sides"), 40, "--chunk-sides"),
                ChunkThreshold = ParseInt(Value(args, "--chunk-threshold"), 60, "--chunk-threshold"),
                ChunkPauseMs = ParseInt(Value(args, "--chunk-pause-ms"), 400, "--chunk-pause-ms"),
                DrainTimeoutSeconds = ParseInt(Value(args, "--drain-timeout"), 180, "--drain-timeout"),
            };
            plan = PrintSequencePlanner.Build(options);
            // 闸门看「生效模式」：1 页请求 auto/manual 已被硬规矩 1 降级为 simplex，不得再按 auto 拦下。
            var effectiveMode = plan.Mode switch
            {
                "auto" => PrintSequenceMode.AutoDuplex,
                "manual" => PrintSequenceMode.ManualDuplex,
                _ => PrintSequenceMode.Simplex,
            };
            var capabilityError = CheckAutoDuplexCapability(
                kind,
                effectiveMode,
                Value(args, "--profiles"),
                options.PrinterName);
            if (capabilityError is not null)
            {
                writer.WriteLine(
                    $"PRINT FAILED code={PrintErrorCodes.DuplexUnsupportedMarker} printAttempted=False mode={plan.Mode} "
                    + $"printer=\"{options.PrinterName}\" error={Clean(capabilityError)}");
                return 1;
            }
        }
        catch (FormatException exception)
        {
            writer.WriteLine("PRINT USAGE: " + exception.Message);
            writer.WriteLine(Usage);
            return 2;
        }
        catch (ArgumentException exception)
        {
            writer.WriteLine("PRINT USAGE: " + exception.Message);
            return 2;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            writer.WriteLine($"PRINT FAILED code=PRINT_FAILED error={Clean(exception.Message)}");
            return 1;
        }

        DeviceFrameSource? deviceFrames = null;
        FileStream? queueLock = null;
        var observedDpi = 0;
        try
        {
            // P2-02 规则 15：可选 --queue-config 接入忙时排队。打印期间对 config 同目录的
            // print-active.lock 持 FileShare.None 排他锁；拿不到锁（另一作业在飞）时绝不拒绝丢活，
            // 而是把本次请求作为一个 job 落盘进 print_config.json 的 print_queue（resume=true），
            // 不调用打印机，由操作员稍后 --queue-resume 显式放行续打。
            var queueConfig = Value(args, "--queue-config");
            if (queueConfig is not null)
            {
                if (string.IsNullOrWhiteSpace(queueConfig))
                {
                    writer.WriteLine("PRINT USAGE: --queue-config 不能为空白");
                    return 2;
                }

                queueLock = TryAcquirePrintQueueLock(queueConfig);
                if (queueLock is null)
                {
                    var queueId = EnqueueBusyPrint(
                        queueConfig,
                        fullPath,
                        options,
                        plan,
                        Value(args, "--pages"),
                        Value(args, "--profiles"));
                    writer.WriteLine(
                        $"PRINT QUEUED backend=queue printAttempted=False printer=\"{options.PrinterName}\" "
                        + $"pdf=\"{Path.GetFileName(fullPath)}\" config=\"{Path.GetFullPath(queueConfig)}\" "
                        + $"queueId={queueId} resume=True reason=busy");
                    writer.Flush();
                    return 0;
                }
            }

            using var backend = kind == PrintBackendKind.WinGdi
                ? (IPrintBackend)WinGdiPrintBackend.CreateReal()
                : new RecordOnlyBackend();

            RenderedPrintFrame? FrameProvider(PrintSide side)
            {
                if (side.BlankPlaceholder || kind != PrintBackendKind.WinGdi)
                {
                    return null;
                }

                if (backend is not WinGdiPrintBackend real)
                {
                    throw new PrintBackendException(PrintErrorCodes.RenderFailed, "真实渲染需要 WinGdi 后端");
                }

                deviceFrames ??= new DeviceFrameSource(real, fullPath, options.Monochrome, options.PrinterName, writer, options.ColorMode);
                var frame = deviceFrames.GetFrame(side);
                observedDpi = deviceFrames.Dpi;
                return frame;
            }

            var printAttempted = kind == PrintBackendKind.WinGdi;
            var backendName = printAttempted ? WinGdiPrintBackend.BackendSwitchValue : "record-only";
            Func<PrintSide, RenderedPrintFrame?>? frameProvider = printAttempted ? FrameProvider : null;
            writer.WriteLine(
                $"PRINT START backend={backendName} printAttempted={printAttempted} mode={plan.Mode} "
                + $"printer=\"{options.PrinterName}\" pdf=\"{Path.GetFileName(fullPath)}\" pages={selectedPageCount} "
                + $"copies={options.Copies} sides={plan.TotalSides} sheets={plan.Sheets} blanks={plan.BlankPlaceholders}");
            writer.Flush();

            DuplexRemedyOutcomeSink? remedySink = null;
            IManualDuplexOutcomeSink? outcomeSink = null;
            if (!string.IsNullOrWhiteSpace(stateDir))
            {
                var ledger = DuplexRemedyLedger.ForConfigDirectory(stateDir);
                remedySink = new DuplexRemedyOutcomeSink(
                    ledger,
                    outcome => BuildRemedyRecord(outcome, options, plan, fullPath, observedDpi, ledger),
                    (id, reason) =>
                    {
                        writer.WriteLine($"PRINT STALLED id={id} reason={reason}");
                        writer.Flush();
                    });
                outcomeSink = remedySink;
            }

            if (plan.SingleJob is not null)
            {
                using var worker = PrintWorker.ForSinglePass(backend, plan.SingleJob, plan.SingleSides!, frameProvider);
                var result = worker.Run();
                WaitForDrain(backend, plan.SingleJob, printAttempted, writer);
                writer.WriteLine(
                    $"PRINT OK backend={backendName} printAttempted={printAttempted} mode={plan.Mode} "
                    + $"printer=\"{options.PrinterName}\" sides={result.PagesSent} sheets={plan.Sheets} chunks={result.Chunks.Count} "
                    + $"drains={result.Drains.Count}");
                return 0;
            }

            var estimate = ParseDouble(Value(args, "--estimate"), 0.0, "--estimate");
            var gateRatioText = Value(args, "--gate-ratio");
            var gateRatio = gateRatioText is null ? (double?)null : ParseDouble(gateRatioText, 0.5, "--gate-ratio");
            var gateExtra = ParseDouble(Value(args, "--gate-extra"), 0.0, "--gate-extra");
            var flipTimeout = ParseInt(Value(args, "--flip-timeout"), FlipGate.DefaultFlipTimeoutSeconds, "--flip-timeout");
            var skipAfter = HasFlag(args, "--skip-after-pass1");
            if (gateRatio is < 0 or > 1 || double.IsNaN(gateRatio ?? 0.0))
            {
                throw new FormatException("--gate-ratio 必须在 [0,1] 之间");
            }

            var session = new ManualDuplexSession();
            var manualPlan = new ManualDuplexJobPlan(
                new ManualDuplexPassJob(plan.Pass1Job!, plan.Pass1Sides!),
                new ManualDuplexPassJob(plan.Pass2Job!, plan.Pass2Sides!),
                estimate,
                gateRatio,
                gateExtra,
                plan.Sheets,
                flipTimeout);
            using var manualWorker = PrintWorker.ForManualDuplex(backend, session, manualPlan, outcomeSink, frameProvider);
            if (!string.IsNullOrWhiteSpace(operatorFile))
            {
                var operatorPath = Path.GetFullPath(operatorFile);
                if (File.Exists(operatorPath))
                {
                    File.Delete(operatorPath); // 清掉上一次遗留的放行文件，防误触第 2 趟
                }
            }

            var pass1 = manualWorker.Run();
            writer.WriteLine(
                $"PRINT PASS1 OK sides={pass1.PagesSent} sheets={plan.Sheets} continueEnabled={session.ContinueEnabled} "
                + $"gateWaitSeconds={session.GateWaitSeconds:0.###} estimate={session.EstimateSeconds:0.###}");
            writer.Flush();

            if (skipAfter)
            {
                manualWorker.Skip();
                writer.WriteLine(
                    "PRINT SKIPPED printAttempted=" + printAttempted + " mode=manual skipped=True reason=skip-after-pass1 "
                    + $"remedyPending={remedySink?.LastRecordId ?? "-"}");
                return 0;
            }

            if (printAttempted)
            {
                var lastNotice = int.MinValue;
                while (!session.ContinueEnabled)
                {
                    var remaining = (int)Math.Ceiling(session.GateWaitSeconds);
                    if (remaining != lastNotice)
                    {
                        writer.WriteLine($"PRINT GATE WAITING remainingSeconds={remaining}");
                        writer.Flush();
                        lastNotice = remaining;
                    }

                    Thread.Sleep(200);
                }
            }

            writer.WriteLine(
                $"PRINT GATE OPEN gateWaitSeconds={session.GateWaitSeconds:0.###} pass1SeenSeconds={session.Pass1SeenSeconds:0.###} "
                + "请把已打第 1 趟的纸按手动双面方向放回进纸盒，然后输入 go 回车继续第 2 趟；输入 s 回车跳过（进补救，不计失败）。");
            writer.Flush();
            string? answer;
            if (!string.IsNullOrWhiteSpace(operatorFile))
            {
                var operatorPath = Path.GetFullPath(operatorFile);
                writer.WriteLine($"PRINT WAITING OPERATOR file=\"{operatorPath}\" （写入 go 继续第 2 趟；写入 s 跳过）");
                writer.Flush();
                answer = WaitForOperatorFile(operatorPath);
                TryDeleteFile(operatorPath);
            }
            else
            {
                answer = reader.ReadLine();
            }

            if (answer is null || !IsContinueAnswer(answer))
            {
                manualWorker.Skip();
                writer.WriteLine(
                    "PRINT SKIPPED printAttempted=" + printAttempted + " mode=manual skipped=True reason=operator_declined "
                    + $"remedyPending={remedySink?.LastRecordId ?? "-"}");
                return 0;
            }

            if (!manualWorker.Continue())
            {
                writer.WriteLine("PRINT FAILED code=INVALID_STATE error=第 2 趟闸门未放行，Continue 被拒绝");
                return 1;
            }

            var pass2 = manualWorker.RunPass2();
            WaitForDrain(backend, plan.Pass2Job!, printAttempted, writer);
            writer.WriteLine(
                $"PRINT OK backend={backendName} printAttempted={printAttempted} mode=manual "
                + $"printer=\"{options.PrinterName}\" sides={pass1.PagesSent + pass2.PagesSent} sheets={plan.Sheets} "
                + $"pass1Sides={pass1.PagesSent} pass2Sides={pass2.PagesSent} chunks={pass1.Chunks.Count + pass2.Chunks.Count}");
            return 0;
        }
        catch (FormatException exception)
        {
            writer.WriteLine("PRINT USAGE: " + exception.Message);
            return 2;
        }
        catch (PrintBackendException exception)
        {
            writer.WriteLine(
                $"PRINT FAILED code={exception.Code} printAttempted={kind == PrintBackendKind.WinGdi} "
                + $"pagesEmitted={exception.PagesEmitted} chunksStarted={exception.ChunksStarted} error={Clean(exception.Message)}");
            return 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
            writer.WriteLine($"PRINT FAILED code=PRINT_FAILED printAttempted={kind == PrintBackendKind.WinGdi} error={Clean(exception.Message)}");
            return 1;
        }
        finally
        {
            deviceFrames?.Dispose();
            queueLock?.Dispose();
        }
    }

    /// <summary>拿同目录 print-active.lock 的独占句柄；另一作业在飞（IOException）返回 null。</summary>
    private static FileStream? TryAcquirePrintQueueLock(string queueConfig)
    {
        var full = Path.GetFullPath(queueConfig);
        var dir = Path.GetDirectoryName(full);
        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = Directory.GetCurrentDirectory();
        }

        Directory.CreateDirectory(dir);
        try
        {
            return new FileStream(
                Path.Combine(dir, "print-active.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>忙时把本次打印请求落盘入队（resume 强制 true；job 保留恢复所需的原参数与未知字段位）。</summary>
    private static int EnqueueBusyPrint(
        string queueConfig,
        string fullPath,
        PrintSequenceOptions options,
        PrintSequencePlan plan,
        string? pagesArg,
        string? profilesArg)
    {
        var duplexArg = plan.Mode switch
        {
            "auto" => "auto",
            "manual" => "manual",
            _ => "off",
        };
        var job = new Dictionary<string, object?>
        {
            ["file_path"] = fullPath,
            ["display_name"] = Path.GetFileName(fullPath),
            ["duplex"] = duplexArg,
            ["pages"] = pagesArg ?? string.Empty,
            ["copies"] = options.Copies,
            ["first"] = options.First,
            ["printer"] = options.PrinterName,
            ["profiles"] = profilesArg ?? string.Empty,
            ["remedy_pending"] = string.Empty,
            ["source"] = "csharp-print-file-queue",
        };
        var element = JsonSerializer.SerializeToElement(job);
        var added = PrintQueueStore.Enqueue(
            queueConfig,
            new QueuedPrintBatch
            {
                Tab = "local",
                Created = DateTimeOffset.Now.ToUnixTimeMilliseconds() / 1000.0,
                Resume = true,
                Jobs = new List<JsonElement> { element },
            });
        return added.Id;
    }

    /// <summary>解析有效后端：显式参数 &gt; HN_PRINT_BACKEND &gt; record-only。</summary>
    internal static PrintBackendKind ResolveBackendKind(string? argument, string? environment)
    {
        if (argument is not null)
        {
            var value = argument.Trim().ToLowerInvariant();
            return value switch
            {
                "record-only" or "recordonly" or "record" => PrintBackendKind.RecordOnly,
                "win-gdi" or "wingdi" or "csharp" => PrintBackendKind.WinGdi,
                _ => throw new FormatException($"--printer-backend 只能是 record-only/win-gdi（csharp 为 win-gdi 别名），收到 '{argument}'"),
            };
        }

        return string.Equals(environment?.Trim(), WinGdiPrintBackend.BackendSwitchValue, StringComparison.OrdinalIgnoreCase)
            ? PrintBackendKind.WinGdi
            : PrintBackendKind.RecordOnly;
    }

    /// <summary>
    /// 硬规矩 20 的受控入口闸门：真实 auto 双面必须由本队列的人工盖章档案（source=manual、
    /// auto_duplex=true）确认；驱动 DC_DUPLEX/DEVMODE 回读在 HP 1018/1020/1022 上会虚报，
    /// 不能作为自动双面的放行依据。record-only、simplex、manual、虚拟打印机不走本闸门。
    /// </summary>
    internal static string? CheckAutoDuplexCapability(
        PrintBackendKind kind,
        PrintSequenceMode requestedMode,
        string? profilesPath,
        string printerName)
    {
        if (kind != PrintBackendKind.WinGdi || requestedMode != PrintSequenceMode.AutoDuplex)
        {
            return null;
        }

        if (CapabilityResolver.IsVirtualPrinter(printerName))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(profilesPath))
        {
            return $"队列 \"{printerName}\" 未提供能力档案（--profiles），auto 真机打印被拒绝；请先人工盖章或改用 --duplex manual/off";
        }

        var read = PrinterProfileStore.ReadFile(profilesPath);
        if (!read.Healthy)
        {
            return $"能力档案不可读或损坏：{profilesPath}；auto 真机打印被拒绝";
        }

        if (!read.Profiles.TryGetValue(printerName, out var profile))
        {
            return $"能力档案中没有队列 \"{printerName}\" 的条目；auto 真机打印被拒绝";
        }

        var (verdict, source) = CapabilityResolver.Effective(profile);
        if (!string.Equals(source, CapabilityResolver.Manual, StringComparison.Ordinal))
        {
            return $"队列 \"{printerName}\" 的自动双面能力来源为 {source}（auto_duplex={verdict?.ToString() ?? "null"}），"
                + "未人工盖章；auto 真机打印被拒绝，请先按队列人工确认后改 source=manual";
        }

        if (verdict != true)
        {
            return $"队列 \"{printerName}\" 的人工能力档案为不支持自动双面（source=manual, auto_duplex=false）；"
                + "auto 真机打印被拒绝，请改用 --duplex manual 或 off";
        }

        return null;
    }

    private static bool IsContinueAnswer(string answer)
    {
        var value = answer.Trim().ToLowerInvariant();
        return value is "go" or "g" or "continue" or "y" or "yes";
    }

    private static void WaitForDrain(IPrintBackend backend, PrintJobSpec job, bool printAttempted, TextWriter writer)
    {
        if (!printAttempted)
        {
            return;
        }

        var drain = backend.WaitChunkDrained(new PrintChunkPlan(0, 1, 0, 1), job, CancellationToken.None);
        writer.WriteLine(
            $"PRINT DRAIN drained={drain.Drained} timeout={drain.Timeout} unknown={drain.Unknown} stopped={drain.Stopped} "
            + $"elapsedMs={(int)drain.Elapsed.TotalMilliseconds}");
        writer.Flush();
    }

    /// <summary>
    /// 测试/无人值守交互用放行文件：操作员（或代操作员）写入 go 才继续第 2 趟，写入 s/其他跳过。
    /// 文件不存在或尚为空时继续等待；读取竞争（写入中）按空处理重试。
    /// </summary>
    private static string? WaitForOperatorFile(string path)
    {
        while (true)
        {
            if (File.Exists(path))
            {
                try
                {
                    var text = File.ReadAllText(path).Trim();
                    if (text.Length > 0)
                    {
                        return text;
                    }
                }
                catch (IOException)
                {
                    // 写入方尚未完成：下一轮再读
                }
                catch (UnauthorizedAccessException)
                {
                    // 同上
                }
            }

            Thread.Sleep(200);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static DuplexRemedyRecord? BuildRemedyRecord(
        ManualDuplexOutcomeEvent outcome,
        PrintSequenceOptions options,
        PrintSequencePlan plan,
        string pdfPath,
        int dpi,
        DuplexRemedyLedger? ledger = null)
    {
        // 硬规矩 13 / 数据安全：台账里的 pdf 必须是 duplex_pending_pdf 下的独立快照，
        // 绝不能指向用户源文件——Resolve/Abandon 会删除台账 PDF，指向源文件会把用户 PDF 删掉
        // （2026-12-19 真机测试暴露： Resolve 后手动双面源样本被误删）。快照复制失败时留空，
        // 宁可记录缺 PDF，也不回退写源路径。
        var recordId = string.Empty;
        var ledgerPdf = pdfPath;
        if (ledger is not null)
        {
            recordId = DuplexRemedyLedger.GenerateId(ledger.LoadAll().Select(r => r.Id));
            ledgerPdf = ledger.KeepPdf(pdfPath, recordId);
        }

        var reason = outcome.Kind switch
        {
            ManualDuplexOutcomeKind.Skipped => "翻纸未确认/被跳过",
            ManualDuplexOutcomeKind.Pass1Failed => "第 1 趟失败且已出纸",
            ManualDuplexOutcomeKind.Pass2Failed => "第 2 趟失败",
            _ => "手动双面半成品补救",
        };
        var record = DuplexRemedyLedger.MakeRecord(
            stage: DuplexRemedyLedger.StagePass1Done,
            reason: reason,
            printer: options.PrinterName,
            paper: options.Paper,
            dpi: dpi,
            first: options.First,
            reverseSecond: options.ReverseSecond,
            secondRotate180: options.SecondRotate180,
            sheetCount: plan.Sheets,
            totalSides: plan.TotalSides,
            filePlans: new[]
            {
                new DuplexRemedyFilePlan
                {
                    Label = options.Label,
                    Pages = options.Pages.ToList(),
                    Duplex = true,
                },
            },
            items: new[]
            {
                new DuplexRemedyItem
                {
                    Idx = 0,
                    DisplayName = options.Label,
                    FilePath = pdfPath,
                    Copies = options.Copies,
                    Duplex = "on",
                },
            },
            pdf: ledgerPdf);
        if (recordId.Length > 0)
        {
            record.Id = recordId;
        }

        return record;
    }

    private static int IndexOf(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool HasFlag(IReadOnlyList<string> args, string flag) => IndexOf(args, flag) >= 0;

    private static string ResolveColorMode(IReadOnlyList<string> args)
    {
        var explicitMode = Value(args, "--color-mode");
        if (!string.IsNullOrWhiteSpace(explicitMode)) return Hn.Core.Printing.ColorModes.Normalize(explicitMode);
        if (HasFlag(args, "--color")) return Hn.Core.Printing.ColorModes.Color;
        if (HasFlag(args, "--bw")) return Hn.Core.Printing.ColorModes.Bw;
        return Hn.Core.Printing.ColorModes.Grayscale;
    }

    private static string? Value(IReadOnlyList<string> args, string name)
    {
        var prefix = name + "=";
        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return token[prefix.Length..];
            }

            if (!string.Equals(token, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (i + 1 >= args.Count)
            {
                return null;
            }

            var next = args[i + 1];
            return next.StartsWith("--", StringComparison.Ordinal) ? null : next;
        }

        return null;
    }

    private static int ParseInt(string? text, int fallback, string name)
    {
        if (text is null)
        {
            return fallback;
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            throw new FormatException($"{name} 需要整数，收到 '{text}'");
        }

        return value;
    }

    private static double ParseDouble(string? text, double fallback, string name)
    {
        if (text is null)
        {
            return fallback;
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new FormatException($"{name} 需要有限数字，收到 '{text}'");
        }

        return value;
    }

    private static string Clean(string message) => message.Replace('\r', ' ').Replace('\n', ' ').Trim();
}
