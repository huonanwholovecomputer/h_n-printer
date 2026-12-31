using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using Hn.Core.Batching;
using Hn.Core.Duplex;
using Hn.Core.Interaction;
using Hn.Desktop.ViewModels;
using Hn.Printing;
using Hn.Printing.ManualDuplex;
using Hn.Raster;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// P2-02 规则 14（空白页率拆单）的本机真机入口：<c>--print-batch &lt;manifest.json&gt;</c>。
///   · 空白页率只由 <see cref="BlankSplit.Summarize"/> 数（与 Python blank_split 同一口径），
///     阈值 manual=0.40；拆单块排序只由 <see cref="BlankSplit.PlanBlocks"/> 决定（单面块置顶）；
///   · <c>interactive=false</c>（或 --no-interactive）只记日志、不拆单（对齐 blank_split_interactive=False）；
///   · 拆单时先打单面块 → 等操作员“已取走”（写入 go/已取走）→ 从 --tray-ledger 扣减单面纸张数
///     → 再用手动双面（两趟）打需要背面的块；
///   · 多 PDF 逐面渲染由 <see cref="MultiFileDeviceFrameSource"/> 按 side.Label 懒加载，逐面即用即弃；
///   · 默认 record-only；只有显式 --printer-backend win-gdi（或环境变量）才真实出纸。
        /// 该入口只做单趟/手动双面，不做自动双面与分块（块内小批量）；测试/验收用，不改变 --print-file 行为。
        /// 颜色：输入是诊断夹具（无用户任务颜色），固定单色；真实任务颜色走 PrintSprintCoordinator/StackPrintCommand。
/// </summary>
public static class BatchPrintCommand
{
    private const string Usage =
        "用法：--print-batch <manifest.json> [--printer-backend win-gdi|record-only] [--printer <队列名>] "
        + "[--profiles <printer_profiles.json>] [--operator-file <go 文件>] [--tray-ledger <json>] [--no-interactive] "
        + "[--estimate N --gate-ratio r] [--first odd|even] [--flip-timeout sec] [--chunk-threshold N --chunk-sides N]";

    public static int Run(IReadOnlyList<string> args, TextWriter? output = null, TextReader? input = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        var writer = output ?? Console.Out;
        var reader = input ?? Console.In;
        var flagIndex = IndexOf(args, "--print-batch");
        if (flagIndex < 0 || flagIndex + 1 >= args.Count)
        {
            writer.WriteLine(Usage);
            return 2;
        }

        var manifestArg = args[flagIndex + 1];
        if (string.IsNullOrWhiteSpace(manifestArg) || manifestArg.StartsWith("--", StringComparison.Ordinal))
        {
            writer.WriteLine(Usage);
            return 2;
        }

        PrintBackendKind kind;
        Manifest manifest;
        List<BatchFile> files;
        BlankStat stat;
        double threshold;
        bool interactive;
        bool shouldSplit;
        List<Block> blocks;
        List<Block> orderedBlocks;
        string printer;
        string? operatorFile;
        string? trayLedger;
        try
        {
            kind = PrintFileCommand.ResolveBackendKind(
                Value(args, "--printer-backend"),
                Environment.GetEnvironmentVariable(WinGdiPrintBackend.BackendSwitchEnv));
            manifest = Manifest.Load(Path.GetFullPath(manifestArg));
            files = manifest.ResolveFiles();
            operatorFile = Value(args, "--operator-file");
            if (operatorFile is not null && string.IsNullOrWhiteSpace(operatorFile))
            {
                throw new FormatException("--operator-file 不能为空白");
            }

            trayLedger = Value(args, "--tray-ledger");
            if (trayLedger is not null && string.IsNullOrWhiteSpace(trayLedger))
            {
                throw new FormatException("--tray-ledger 不能为空白");
            }

            printer = (Value(args, "--printer") ?? manifest.Printer ?? string.Empty).Trim();
            if (kind == PrintBackendKind.WinGdi && string.IsNullOrWhiteSpace(printer))
            {
                writer.WriteLine("PRINT USAGE: --printer-backend win-gdi 必须同时给出 --printer <队列名>（或 manifest.printer）");
                return 2;
            }

            interactive = manifest.Interactive && !HasFlag(args, "--no-interactive");
            var entries = files.Select(f => new FileEntry(
                f.Label,
                f.Pages,
                duplex: f.Duplex,
                simplexPages: null,
                copies: 1,
                blockId: f.BlockId)).ToList();
            stat = BlankSplit.Summarize(entries);
            threshold = BlankSplit.ThresholdFor(autoDuplex: false);
            shouldSplit = interactive && BlankSplit.ShouldSplit(stat, threshold);
            blocks = BlankSplit.BlocksFrom(entries);
            orderedBlocks = shouldSplit ? BlankSplit.PlanBlocks(stat, blocks) : blocks.ToList();
        }
        catch (FormatException exception)
        {
            writer.WriteLine("PRINT USAGE: " + exception.Message);
            writer.WriteLine(Usage);
            return 2;
        }
        catch (JsonException exception)
        {
            writer.WriteLine("PRINT USAGE: manifest JSON 无法解析：" + Clean(exception.Message));
            writer.WriteLine(Usage);
            return 2;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            writer.WriteLine($"PRINT FAILED code=BATCH_FAILED error={Clean(exception.Message)}");
            return 1;
        }

        var backendName = kind == PrintBackendKind.WinGdi ? WinGdiPrintBackend.BackendSwitchValue : "record-only";
        var printAttempted = kind == PrintBackendKind.WinGdi;
        using var backend = kind == PrintBackendKind.WinGdi
            ? (IPrintBackend)WinGdiPrintBackend.CreateReal()
            : new RecordOnlyBackend();
        var pdfByLabel = files.ToDictionary(f => f.Label, f => f.PdfPath, StringComparer.Ordinal);
        MultiFileDeviceFrameSource? multiFrames = null;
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

            multiFrames ??= new MultiFileDeviceFrameSource(real, pdfByLabel, true, printer, writer);
            return multiFrames.GetFrame(side);
        }

        var totalSides = 0;
        var totalSheets = 0;
        var blockNo = 0;
        var pickupDone = false;
        try
        {
            writer.WriteLine(
                $"BATCH START backend={backendName} printAttempted={printAttempted} interactive={interactive} "
                + $"printer=\"{printer}\" files={files.Count} sheets={stat.Sheets} blanks={stat.Blanks} "
                + $"simplexSheets={stat.SimplexSheets} duplexSheets={stat.DuplexSheets} "
                + $"ratio={Inv(stat.Ratio, "0.###")} percent={Inv(stat.Percent, "0.0")} "
                + $"threshold={Inv(threshold, "0.###")} splittable={stat.Splittable} split={shouldSplit} "
                + $"blocks={orderedBlocks.Count}");
            writer.Flush();

            if (operatorFile is not null)
            {
                TryDeleteFile(Path.GetFullPath(operatorFile));
            }

            var estimate = ParseDouble(Value(args, "--estimate"), 0.0, "--estimate");
            var gateRatio = Value(args, "--gate-ratio") is { } gateRatioText
                ? ParseDouble(gateRatioText, 0.5, "--gate-ratio")
                : (double?)null;
            var gateExtra = ParseDouble(Value(args, "--gate-extra"), 0.0, "--gate-extra");
            var flipTimeout = ParseInt(Value(args, "--flip-timeout"), FlipGate.DefaultFlipTimeoutSeconds, "--flip-timeout");
            var first = (Value(args, "--first") ?? "odd").Trim().ToLowerInvariant();
            if (first is not ("odd" or "even"))
            {
                throw new FormatException($"--first 只能是 odd/even，收到 '{first}'");
            }

            if (gateRatio is < 0 or > 1 || double.IsNaN(gateRatio ?? 0.0))
            {
                throw new FormatException("--gate-ratio 必须在 [0,1] 之间");
            }

            var chunkSides = ParseInt(Value(args, "--chunk-sides"), 40, "--chunk-sides");
            var chunkThreshold = ParseInt(Value(args, "--chunk-threshold"), 60, "--chunk-threshold");
            var chunkPause = ParseInt(Value(args, "--chunk-pause-ms"), 400, "--chunk-pause-ms");
            var drainTimeout = ParseInt(Value(args, "--drain-timeout"), 180, "--drain-timeout");
            Func<PrintSide, RenderedPrintFrame?>? frameProvider = printAttempted ? FrameProvider : null;

            var simplexBlockCount = shouldSplit ? orderedBlocks.TakeWhile(b => b.SimplexOnly).Count() : 0;
            for (var i = 0; i < orderedBlocks.Count; i++)
            {
                blockNo = i + 1;
                var block = orderedBlocks[i];
                var isSimplex = !block.Entries.Any(e => e.Duplex && e.Pages.Count > 1);
                var labels = string.Join(",", block.Entries.Select(e => e.Label));
                var blockSides = block.Entries.Sum(e => e.Pages.Count);
                var blockSheets = blockSides;

                if (shouldSplit && simplexBlockCount > 0 && i == simplexBlockCount && !pickupDone)
                {
                    pickupDone = true;
                    var takeSheets = orderedBlocks.Take(simplexBlockCount)
                        .Sum(b => b.Entries.Sum(e => e.Pages.Count));
                    writer.WriteLine($"BATCH PICKUP WAIT sheets={takeSheets} message=\"请把先打出的单面那叠取走，然后写入 go 回车继续\"");
                    writer.Flush();
                    WaitForGo(writer, operatorFile, reader, "pickup");
                    if (trayLedger is not null)
                    {
                        var (before, after) = DeductTrayLedger(trayLedger, takeSheets);
                        writer.WriteLine(
                            $"BATCH TRAY DEDUCT deducted={takeSheets} before={before} after={after} ledger=\"{Path.GetFullPath(trayLedger)}\"");
                    }
                    else
                    {
                        writer.WriteLine($"BATCH TRAY DEDUCT deducted={takeSheets} ledger=- (未提供 --tray-ledger)");
                    }

                    writer.Flush();
                }

                writer.WriteLine(
                    $"BATCH BLOCK index={blockNo} kind={(isSimplex ? "simplex" : "manual")} labels=\"{labels}\" "
                    + $"sheets={blockSheets} sides={blockSides} splitPhase={(shouldSplit && i < simplexBlockCount ? "simplex-first" : (shouldSplit ? "duplex-after" : "unified"))}");
                writer.Flush();

                if (isSimplex)
                {
                    var sides = new List<PrintSide>();
                    var sheetIndex = 0;
                    foreach (var entry in block.Entries)
                    {
                        foreach (var page in entry.Pages)
                        {
                            sides.Add(new PrintSide
                            {
                                PageNumber = page,
                                SheetIndex = sheetIndex++,
                                Pass = 1,
                                Rotation = PrintRotation.None,
                                Label = entry.Label,
                                Monochrome = true,
                            });
                        }
                    }

                    var job = new PrintJobSpec
                    {
                JobName = $"HN|csharp batch {blockNo}: {labels}",
                        PrinterName = printer,
                        Duplex = "off",
                        Copies = 1,
                        Monochrome = true,
                        SplitAllowed = true,
                        ChunkSides = chunkSides,
                        ChunkThreshold = chunkThreshold,
                        ChunkPauseMs = chunkPause,
                        DrainTimeoutSeconds = drainTimeout,
                    };
                    writer.WriteLine(
                        $"PRINT START backend={backendName} printAttempted={printAttempted} mode=simplex printer=\"{printer}\" "
                        + $"block={blockNo} labels=\"{labels}\" sides={sides.Count} sheets={blockSheets}");
                    writer.Flush();
                    using var worker = PrintWorker.ForSinglePass(backend, job, sides, frameProvider);
                    var result = worker.Run();
                    WaitForDrain(backend, job, printAttempted, writer);
                    totalSides += result.PagesSent;
                    totalSheets += blockSheets;
                    writer.WriteLine(
                        $"PRINT OK backend={backendName} printAttempted={printAttempted} mode=simplex printer=\"{printer}\" "
                        + $"block={blockNo} labels=\"{labels}\" sides={result.PagesSent} sheets={blockSheets} "
                        + $"chunks={result.Chunks.Count} drains={result.Drains.Count}");
                    writer.Flush();
                    continue;
                }

                var filePlans = block.Entries
                    .Select(e => new FilePlan(e.Label, e.Pages, e.Duplex, SecondRotate: null))
                    .ToList();
                var plan = ManualDuplexPlanner.PlanPasses(
                    filePlans,
                    copies: 1,
                    first: first,
                    reverseSecond: true,
                    secondRotate180: true);
                var pass1Sides = plan.FirstPass.Select(slot => MakeSide(slot, pass: 1)).ToList();
                var pass2Sides = plan.SecondPass.Select(slot => MakeSide(slot, pass: 2)).ToList();
                var job1 = MakeManualJob(printer, $"{blockNo}: {labels} [pass 1]", chunkSides, chunkThreshold, chunkPause, drainTimeout);
                var job2 = MakeManualJob(printer, $"{blockNo}: {labels} [pass 2]", chunkSides, chunkThreshold, chunkPause, drainTimeout);
                var session = new ManualDuplexSession();
                var manualPlan = new ManualDuplexJobPlan(
                    new ManualDuplexPassJob(job1, pass1Sides),
                    new ManualDuplexPassJob(job2, pass2Sides),
                    estimate,
                    gateRatio,
                    gateExtra,
                    plan.SheetCount,
                    flipTimeout);
                using var manualWorker = PrintWorker.ForManualDuplex(backend, session, manualPlan, null, frameProvider);
                writer.WriteLine(
                    $"PRINT START backend={backendName} printAttempted={printAttempted} mode=manual printer=\"{printer}\" "
                    + $"block={blockNo} labels=\"{labels}\" sides={pass1Sides.Count + pass2Sides.Count} sheets={plan.SheetCount} "
                    + $"pass1Sides={pass1Sides.Count} pass2Sides={pass2Sides.Count}");
                writer.Flush();

                var pass1 = manualWorker.Run();
                writer.WriteLine(
                    $"PRINT PASS1 OK sides={pass1.PagesSent} sheets={plan.SheetCount} pass1Pages={FormatPages(plan.FirstPass)} "
                    + $"continueEnabled={session.ContinueEnabled} gateWaitSeconds={Inv(session.GateWaitSeconds, "0.###")} "
                    + $"estimate={Inv(session.EstimateSeconds, "0.###")}");
                writer.Flush();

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
                    $"PRINT GATE OPEN gateWaitSeconds={Inv(session.GateWaitSeconds, "0.###")} "
                    + $"pass1SeenSeconds={Inv(session.Pass1SeenSeconds, "0.###")} "
                    + "请把已打第 1 趟的纸按手动双面方向放回进纸盒，然后输入 go 回车继续第 2 趟");
                writer.Flush();
                WaitForGo(writer, operatorFile, reader, "continue-pass2");
                if (!manualWorker.Continue())
                {
                    writer.WriteLine("PRINT FAILED code=INVALID_STATE error=第 2 趟闸门未放行，Continue 被拒绝");
                    return 1;
                }

                var pass2 = manualWorker.RunPass2();
                WaitForDrain(backend, job2, printAttempted, writer);
                totalSides += pass1.PagesSent + pass2.PagesSent;
                totalSheets += plan.SheetCount;
                writer.WriteLine(
                    $"PRINT OK backend={backendName} printAttempted={printAttempted} mode=manual printer=\"{printer}\" "
                    + $"block={blockNo} labels=\"{labels}\" sides={pass1.PagesSent + pass2.PagesSent} sheets={plan.SheetCount} "
                    + $"pass1Sides={pass1.PagesSent} pass2Sides={pass2.PagesSent} "
                    + $"pass2Pages={FormatPages(plan.SecondPass)} chunks={pass1.Chunks.Count + pass2.Chunks.Count}");
                writer.Flush();
            }

            writer.WriteLine(
                $"BATCH OK backend={backendName} printAttempted={printAttempted} printer=\"{printer}\" blocks={orderedBlocks.Count} "
                + $"sides={totalSides} sheets={totalSheets} split={shouldSplit}");
            writer.Flush();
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
                $"BATCH FAILED code={exception.Code} printAttempted={printAttempted} block={blockNo} "
                + $"pagesEmitted={exception.PagesEmitted} chunksStarted={exception.ChunksStarted} error={Clean(exception.Message)}");
            return 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
            writer.WriteLine($"BATCH FAILED code=BATCH_FAILED printAttempted={printAttempted} block={blockNo} error={Clean(exception.Message)}");
            return 1;
        }
        finally
        {
            multiFrames?.Dispose();
        }
    }

    private static PrintSide MakeSide(PassSlot slot, int pass) => new()
    {
        PageNumber = slot.Page,
        SheetIndex = slot.SheetIndex,
        Pass = pass,
        Rotation = pass == 2 && slot.Rotate ? PrintRotation.Rotate180 : PrintRotation.None,
        Label = slot.Label,
        Monochrome = true,
    };

    private static PrintJobSpec MakeManualJob(string printer, string suffix, int chunkSides, int chunkThreshold, int chunkPause, int drainTimeout) => new()
    {
                JobName = "HN|csharp batch: " + suffix,
        PrinterName = printer,
        Duplex = "off",
        Copies = 1,
        Monochrome = true,
        SplitAllowed = false,
        ChunkSides = chunkSides,
        ChunkThreshold = chunkThreshold,
        ChunkPauseMs = chunkPause,
        DrainTimeoutSeconds = drainTimeout,
    };

    /// <summary>手动双面两趟之间的操作员放行：只接受 go（或 已取走/继续），其他输入忽略并重问，不自动继续。</summary>
    private static void WaitForGo(TextWriter writer, string? operatorFile, TextReader reader, string stage)
    {
        if (operatorFile is not null)
        {
            var path = Path.GetFullPath(operatorFile);
            writer.WriteLine($"PRINT WAITING OPERATOR stage={stage} file=\"{path}\" （写入 go）");
            writer.Flush();
            while (true)
            {
                if (File.Exists(path))
                {
                    try
                    {
                        var text = File.ReadAllText(path).Trim();
                        if (text.Length > 0)
                        {
                            TryDeleteFile(path);
                            if (IsGo(text))
                            {
                                return;
                            }

                            writer.WriteLine($"PRINT WAITING OPERATOR stage={stage} 收到 '{text}'，只有 go 才继续");
                            writer.Flush();
                            continue;
                        }
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }

                Thread.Sleep(200);
            }
        }

        while (true)
        {
            writer.WriteLine($"PRINT WAITING OPERATOR stage={stage} 请输入 go 回车继续");
            writer.Flush();
            var answer = reader.ReadLine();
            if (answer is not null && IsGo(answer.Trim()))
            {
                return;
            }
        }
    }

    private static bool IsGo(string text) =>
        text.Equals("go", StringComparison.OrdinalIgnoreCase)
        || text.Equals("已取走", StringComparison.Ordinal)
        || text.Equals("继续", StringComparison.Ordinal);

    /// <summary>从 --tray-ledger JSON 的 sheets 字段扣减单面张数（不低于 0），原子写回并保留其他字段。</summary>
    private static (int Before, int After) DeductTrayLedger(string ledgerPath, int sheets)
    {
        var path = Path.GetFullPath(ledgerPath);
        var before = 0;
        System.Text.Json.Nodes.JsonObject root;
        if (File.Exists(path))
        {
            var raw = File.ReadAllText(path);
            root = System.Text.Json.Nodes.JsonNode.Parse(raw) as System.Text.Json.Nodes.JsonObject
                ?? throw new InvalidDataException("tray-ledger 根不是 JSON 对象：" + path);
            if (root["sheets"] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<int>(out var current))
            {
                before = current;
            }
        }
        else
        {
            root = new System.Text.Json.Nodes.JsonObject();
        }

        var after = Math.Max(0, before - Math.Max(0, sheets));
        root["sheets"] = after;
        root["last_deducted"] = Math.Max(0, sheets);
        root["updated_at"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(
            tmp,
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
        return (before, after);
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

    private static string FormatPages(IReadOnlyList<PassSlot> slots) =>
        "[" + string.Join(",", slots.Select(s => s.Page?.ToString(CultureInfo.InvariantCulture) ?? "空白")) + "]";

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

    private static string? Value(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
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

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || double.IsNaN(value))
        {
            throw new FormatException($"{name} 需要数字，收到 '{text}'");
        }

        return value;
    }

    private static string Clean(string message) => message.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string Inv(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture);

    private static string Inv(double value, string format, IFormatProvider provider) => value.ToString(format, provider);

    private sealed record BatchFile(string Label, string PdfPath, List<int> Pages, bool Duplex, string BlockId);

    private sealed class Manifest
    {
        public bool Interactive { get; private init; } = true;
        public string? Printer { get; private init; }
        public string BaseDirectory { get; private init; } = string.Empty;
        public List<RawFile> RawFiles { get; private init; } = new();

        public sealed record RawFile(string? Label, string Pdf, List<int>? Pages, bool Duplex, int Copies, string BlockId);

        public static Manifest Load(string manifestPath)
        {
            if (!File.Exists(manifestPath))
            {
                throw new FileNotFoundException("manifest 不存在：" + manifestPath, manifestPath);
            }

            var baseDir = Path.GetDirectoryName(manifestPath) ?? Directory.GetCurrentDirectory();
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException("manifest 根必须是 JSON 对象");
            }

            var interactive = true;
            if (root.TryGetProperty("interactive", out var interactiveEl))
            {
                if (interactiveEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new FormatException("manifest.interactive 必须是布尔值");
                }

                interactive = interactiveEl.GetBoolean();
            }

            string? printer = null;
            if (root.TryGetProperty("printer", out var printerEl) && printerEl.ValueKind == JsonValueKind.String)
            {
                printer = printerEl.GetString();
            }

            if (!root.TryGetProperty("files", out var filesEl) || filesEl.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("manifest.files 必须是数组");
            }

            var rawFiles = new List<RawFile>();
            foreach (var fileEl in filesEl.EnumerateArray())
            {
                if (fileEl.ValueKind != JsonValueKind.Object)
                {
                    throw new FormatException("manifest.files 的每一项必须是对象");
                }

                if (!fileEl.TryGetProperty("pdf", out var pdfEl) || pdfEl.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(pdfEl.GetString()))
                {
                    throw new FormatException("manifest.files[].pdf 必须是非空字符串");
                }

                var pdf = pdfEl.GetString()!.Trim();
                var label = fileEl.TryGetProperty("label", out var labelEl) && labelEl.ValueKind == JsonValueKind.String
                    ? labelEl.GetString()
                    : null;
                List<int>? pages = null;
                if (fileEl.TryGetProperty("pages", out var pagesEl) && pagesEl.ValueKind != JsonValueKind.Null)
                {
                    if (pagesEl.ValueKind != JsonValueKind.Array)
                    {
                        throw new FormatException("manifest.files[].pages 必须是数组");
                    }

                    pages = new List<int>();
                    foreach (var pageEl in pagesEl.EnumerateArray())
                    {
                        if (pageEl.ValueKind != JsonValueKind.Number || !pageEl.TryGetInt32(out var page))
                        {
                            throw new FormatException("manifest.files[].pages 只能包含整数");
                        }

                        pages.Add(page);
                    }
                }

                var duplex = true;
                if (fileEl.TryGetProperty("duplex", out var duplexEl))
                {
                    if (duplexEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        throw new FormatException("manifest.files[].duplex 必须是布尔值");
                    }

                    duplex = duplexEl.GetBoolean();
                }

                var copies = 1;
                if (fileEl.TryGetProperty("copies", out var copiesEl) && copiesEl.ValueKind != JsonValueKind.Null)
                {
                    if (copiesEl.ValueKind != JsonValueKind.Number || !copiesEl.TryGetInt32(out copies) || copies < 1)
                    {
                        throw new FormatException("manifest.files[].copies 必须是正整数");
                    }
                }

                var blockId = fileEl.TryGetProperty("blockId", out var blockEl) && blockEl.ValueKind == JsonValueKind.String
                    ? blockEl.GetString() ?? string.Empty
                    : string.Empty;
                rawFiles.Add(new RawFile(label, pdf, pages, duplex, copies, blockId));
            }

            return new Manifest
            {
                Interactive = interactive,
                Printer = printer,
                BaseDirectory = baseDir,
                RawFiles = rawFiles,
            };
        }

        public List<BatchFile> ResolveFiles()
        {
            if (RawFiles.Count == 0)
            {
                throw new FormatException("manifest.files 不能为空");
            }

            var seenLabels = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<BatchFile>();
            foreach (var raw in RawFiles)
            {
                if (raw.Copies != 1)
                {
                    throw new FormatException("--print-batch 目前只支持 copies=1（多份请展开为多个 manifest 项）");
                }

                var pdfPath = Path.GetFullPath(Path.IsPathRooted(raw.Pdf) ? raw.Pdf : Path.Combine(BaseDirectory, raw.Pdf));
                if (!File.Exists(pdfPath))
                {
                    throw new FileNotFoundException("manifest 里的 PDF 不存在：" + pdfPath, pdfPath);
                }

                var label = string.IsNullOrWhiteSpace(raw.Label) ? Path.GetFileName(pdfPath) : raw.Label!;
                if (!seenLabels.Add(label))
                {
                    throw new FormatException($"manifest 的 label 必须唯一：'{label}' 重复");
                }

                int pageCount;
                using (var document = new PdfiumGrayDocument(pdfPath))
                {
                    pageCount = document.PageCount;
                }

                if (pageCount <= 0)
                {
                    throw new FormatException($"PDF 没有页：{pdfPath}");
                }

                var pages = raw.Pages is null ? Enumerable.Range(1, pageCount).ToList() : raw.Pages.ToList();
                if (pages.Count == 0 || pages.Any(p => p < 1 || p > pageCount))
                {
                    throw new FormatException($"manifest 的 pages 超出范围或为空：{label}（文档 {pageCount} 页）");
                }

                result.Add(new BatchFile(label, pdfPath, pages, raw.Duplex, raw.BlockId ?? string.Empty));
            }

            return result;
        }
    }
}
