using System.Globalization;
using System.IO;
using Hn.Core.Printing;
using Hn.Desktop.Cloud;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// <c>--reprint-remedy &lt;state-dir&gt; --remedy-id &lt;id&gt;</c>（P2-02 规则 13 的补打入口）：
///   · 从 <c>duplex_pending.json</c> 读 pending 记录；只支持 stage=pass1_done 的“补打第 2 趟”；
///   · 用 <see cref="DuplexRemedyLedger.BuildPlan"/> → <c>ManualDuplexPlanner.PlanPasses</c> 重建第 2 趟槽位，
///     绝不另算页序/旋转；只送第 2 趟（不重打第 1 趟）；
///   · 成功出纸/排空后将该记录 Resolve（state=resolved）；失败保持 pending（不做状态写回）；
///   · record-only / win-gdi 走与 --print-file 相同的显式后端开关；真实模式必须 --printer 或记录内 printer。
/// 退出码：0 成功；1 失败；2 用法错误。
/// </summary>
public static class RemedyReprintCommand
{
    private const string Usage =
        "用法：--reprint-remedy <补救台账目录> --remedy-id <记录id> [--printer <队列名>] "
        + "[--printer-backend record-only|win-gdi] [--drain-timeout N]";

    public static int Run(IReadOnlyList<string> args, TextWriter? output = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        var writer = output ?? Console.Out;
        var stateDir = Value(args, "--reprint-remedy");
        var id = Value(args, "--remedy-id");
        if (string.IsNullOrWhiteSpace(stateDir) || string.IsNullOrWhiteSpace(id))
        {
            writer.WriteLine(Usage);
            return 2;
        }

        try
        {
            PrintBackendKind kind;
            try
            {
                kind = PrintFileCommand.ResolveBackendKind(
                    Value(args, "--printer-backend"),
                    Environment.GetEnvironmentVariable(WinGdiPrintBackend.BackendSwitchEnv));
            }
            catch (FormatException exception)
            {
                writer.WriteLine("REPRINT USAGE: " + exception.Message);
                return 2;
            }

            var ledger = DuplexRemedyLedger.ForConfigDirectory(stateDir);
            var record = ledger.Load(includeDone: true)
                .FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
            if (record is null)
            {
                writer.WriteLine($"REPRINT FAILED code=NOT_FOUND error=补救记录不存在：{id}");
                return 1;
            }

            if (!string.Equals(record.State, DuplexRemedyLedger.StatePending, StringComparison.Ordinal))
            {
                writer.WriteLine($"REPRINT FAILED code=INVALID_STATE error=补救记录不是 pending（当前 state={record.State}）");
                return 1;
            }

            var build = DuplexRemedyLedger.BuildPlan(record);
            if (!build.Success || build.Plan is null)
            {
                writer.WriteLine("REPRINT FAILED code=INVALID_STATE error=" + Clean(build.Error ?? "页序计划无法重建"));
                return 1;
            }

            if (!build.CanReprintSecondPassOnly)
            {
                writer.WriteLine(
                    $"REPRINT FAILED code=INVALID_STATE error=记录阶段 {record.Stage} 不能只补打第 2 趟（需整单重打或作废）");
                return 1;
            }

            var pdfPath = record.Pdf;
            if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
            {
                writer.WriteLine($"REPRINT FAILED code=NOT_FOUND error=补救记录里的 PDF 不存在：{pdfPath}");
                return 1;
            }

            // 数据安全闸门：补打成功后 Resolve 会删除 record.Pdf。只允许删除台账自己的
            // duplex_pending_pdf 快照，绝不允许一条记录（例如手工/旧数据把 pdf 指向源文件）
            // 让 Resolve 删掉用户源 PDF。
            if (!IsInsideDirectory(pdfPath, ledger.PdfDirectory))
            {
                writer.WriteLine(
                    $"REPRINT FAILED code=INVALID_STATE error=补救记录的 pdf 不在台账快照目录内，拒绝补打：{pdfPath}（期望位于 {ledger.PdfDirectory}）");
                return 1;
            }

            var printer = Value(args, "--printer");
            if (string.IsNullOrWhiteSpace(printer))
            {
                printer = record.Printer;
            }

            if (kind == PrintBackendKind.WinGdi && string.IsNullOrWhiteSpace(printer))
            {
                writer.WriteLine("REPRINT USAGE: win-gdi 需要 --printer 或记录内 printer");
                return 2;
            }

            if (string.IsNullOrWhiteSpace(printer))
            {
                printer = "record-only";
            }

            var drainTimeout = ParseInt(Value(args, "--drain-timeout"), 180, "--drain-timeout");
            // 与原任务逐面颜色一致：优先 PassColorModes(2)，缺省回退记录级 color_mode（缺省 grayscale）。
            var restored = PrintSprintCoordinator.JobFromRemedy(record);
            var fallbackColor = restored.EffectiveColorMode;
            var slotColors = build.Plan.PassColorModes(2);
            var sides = build.Plan.SecondPass.Select((slot, index) =>
            {
                var colorMode = index < slotColors.Count && !string.IsNullOrWhiteSpace(slotColors[index])
                    ? ColorModes.Normalize(slotColors[index])
                    : fallbackColor;
                return new PrintSide
                {
                    PageNumber = slot.Page,
                    SheetIndex = slot.SheetIndex,
                    Pass = 2,
                    Rotation = slot.Rotate ? PrintRotation.Rotate180 : PrintRotation.None,
                    Label = string.IsNullOrWhiteSpace(slot.Label) ? Path.GetFileName(pdfPath) : slot.Label,
                    Monochrome = !ColorModes.IsColor(colorMode),
                    ColorMode = colorMode,
                };
            }).ToList();
            if (sides.Count == 0)
            {
                writer.WriteLine("REPRINT FAILED code=INVALID_STATE error=重建出的第 2 趟没有任何槽位");
                return 1;
            }

            var jobColorMode = sides.Any(side => ColorModes.IsColor(side.ColorMode)) ? ColorModes.Color : fallbackColor;
            var monochrome = !ColorModes.IsColor(jobColorMode);
            var job = new PrintJobSpec
            {
            JobName = "HN|remedy pass2: " + id,
                PrinterName = printer,
                Duplex = "off",
                Paper = string.IsNullOrWhiteSpace(record.Paper) ? "A4" : record.Paper,
                Orientation = "portrait",
                Copies = 1,
                Monochrome = monochrome,
                ColorMode = jobColorMode,
                SplitAllowed = false,
                ChunkPauseMs = 400,
                DrainTimeoutSeconds = drainTimeout,
            };

            var printAttempted = kind == PrintBackendKind.WinGdi;
            var backendName = printAttempted ? WinGdiPrintBackend.BackendSwitchValue : "record-only";
            writer.WriteLine(
                $"REPRINT START backend={backendName} printAttempted={printAttempted} record={id} stage={record.Stage} "
                + $"printer=\"{printer}\" pdf=\"{Path.GetFileName(pdfPath)}\" sides={sides.Count} "
                + $"pages={string.Join(" ", sides.Select(s => s.PageNumber?.ToString(CultureInfo.InvariantCulture) ?? "空白"))} "
                + $"rotations={string.Join(",", sides.Select(s => (int)s.Rotation))}");
            writer.Flush();

            using var backend = kind == PrintBackendKind.WinGdi
                ? (IPrintBackend)WinGdiPrintBackend.CreateReal()
                : new RecordOnlyBackend();
            using var deviceFrames = printAttempted && backend is WinGdiPrintBackend real
                ? new DeviceFrameSource(real, pdfPath, monochrome: monochrome, printer, writer, colorMode: jobColorMode)
                : null;
            Func<PrintSide, RenderedPrintFrame?>? frameProvider = deviceFrames is null ? null : side => deviceFrames.GetFrame(side);
            using var worker = PrintWorker.ForSinglePass(backend, job, sides, frameProvider);
            var result = worker.Run();
            if (printAttempted)
            {
                var drain = backend.WaitChunkDrained(new PrintChunkPlan(0, 1, 0, 1), job, CancellationToken.None);
                writer.WriteLine(
                    $"REPRINT DRAIN drained={drain.Drained} timeout={drain.Timeout} unknown={drain.Unknown} "
                    + $"stopped={drain.Stopped} elapsedMs={(int)drain.Elapsed.TotalMilliseconds}");
                writer.Flush();
            }

            var saved = ledger.Resolve(id, note: "C# --reprint-remedy 补打第 2 趟成功");
            if (saved is null)
            {
                writer.WriteLine("REPRINT FAILED code=PRINT_FAILED error=第 2 趟已发送但台账状态写回失败");
                return 1;
            }

            try
            {
                // 硬规矩 13：只有补打第 2 趟成功并 Resolve 后才允许向云端报成功；无云端 task_id/未配置时只记日志。
                RemedyCloudOutcome.ReportResolvedAsync(stateDir, saved, log: message => writer.WriteLine("REPRINT CLOUD: " + message)).GetAwaiter().GetResult();
                if (saved.Items.Any(item => item.TaskId > 0)) writer.WriteLine("REPRINT CLOUD: 已处理补救台账关联云端任务回执。");
            }
            catch (Exception cloudException) when (cloudException is not OutOfMemoryException)
            {
                writer.WriteLine("REPRINT CLOUD: 回执发送异常（不影响打印成功状态）：" + Clean(cloudException.Message));
            }

            writer.WriteLine(
                $"REPRINT OK backend={backendName} printAttempted={printAttempted} record={id} state={saved.State} "
                + $"sides={result.PagesSent} chunks={result.Chunks.Count}");
            return 0;
        }
        catch (FormatException exception)
        {
            writer.WriteLine("REPRINT USAGE: " + exception.Message);
            return 2;
        }
        catch (PrintBackendException exception)
        {
            writer.WriteLine(
                $"REPRINT FAILED code={exception.Code} pagesEmitted={exception.PagesEmitted} "
                + $"chunksStarted={exception.ChunksStarted} error={Clean(exception.Message)}");
            return 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
            writer.WriteLine("REPRINT FAILED code=PRINT_FAILED error=" + Clean(exception.Message));
            return 1;
        }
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

    private static bool IsInsideDirectory(string filePath, string directory)
    {
        var fullFile = Path.GetFullPath(filePath);
        var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return fullFile.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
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

    private static string Clean(string message) => message.Replace('\r', ' ').Replace('\n', ' ').Trim();
}
