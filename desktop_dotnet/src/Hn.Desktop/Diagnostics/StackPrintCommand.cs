using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using Hn.Core.Duplex;
using Hn.Core.Printing;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;
using Hn.Raster;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// P2-02 规则 3（攒批四铁律）的本机真机入口：<c>--print-stack &lt;stack-manifest.json&gt;</c>。
///   · 多单入叠：每份文件是一单，走 <see cref="DuplexStack.Admit"/> 容量准入（出纸槽容量/过期堆不超容）；
///     入叠清单落盘到 state_dir/stack.json（<see cref="DuplexStackStore"/>），运行期间另持 print.lock 独占；
///   · 第 1 趟只调用 <see cref="DuplexStack.MarkPass1Done"/> 并保存清单，**不置 SecondPassCompleted**
///     （第 1 趟不算完成）；之后只等操作员把整叠纸翻面并写 go，没有任何超时自动跳过路径；
///   · 第 2 趟先 <see cref="DuplexStack.MarkPass2Inflight"/> 落盘，整叠一次送完（每张纸都走第 2 趟：
///     pass2 槽位数 == 张数，单面单的背面也以空白占位经过第 2 趟），成功后 <see cref="DuplexStack.MarkPass2Done"/>；
///   · 最后等操作员确认取走，逐单 <see cref="DuplexStack.ToggleTaken"/> 并输出 <see cref="DuplexStack.Reconcile"/>。
///   · 默认 record-only；只有显式 --printer-backend win-gdi（或环境变量）才真实出纸。
/// 本入口只做整叠（每单一份 PDF、copies=1、手动整叠翻面）；不做自动双面、分块与跳过补救。
/// </summary>
public static class StackPrintCommand
{
    private const string Usage =
        "用法：--print-stack <stack-manifest.json> [--printer-backend win-gdi|record-only] [--printer <队列名>] "
        + "[--operator-file <go 文件>] [--state-dir <目录>] [--capacity N] [--chunk-pause-ms N] [--drain-timeout sec]";

    public static int Run(IReadOnlyList<string> args, TextWriter? output = null, TextReader? input = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        var writer = output ?? Console.Out;
        var reader = input ?? Console.In;
        var flagIndex = IndexOf(args, "--print-stack");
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
        StackManifest manifest;
        List<StackFile> files;
        string printer;
        string? operatorFile;
        string stateDir;
        try
        {
            kind = PrintFileCommand.ResolveBackendKind(
                Value(args, "--printer-backend"),
                Environment.GetEnvironmentVariable(WinGdiPrintBackend.BackendSwitchEnv));
            manifest = StackManifest.Load(Path.GetFullPath(manifestArg));
            files = manifest.ResolveFiles();
            printer = (Value(args, "--printer") ?? manifest.Printer ?? string.Empty).Trim();
            if (kind == PrintBackendKind.WinGdi && string.IsNullOrWhiteSpace(printer))
            {
                writer.WriteLine("STACK USAGE: --printer-backend win-gdi 必须同时给出 --printer <队列名>（或 manifest.printer）");
                return 2;
            }

            operatorFile = Value(args, "--operator-file");
            if (operatorFile is not null && string.IsNullOrWhiteSpace(operatorFile))
            {
                throw new FormatException("--operator-file 不能为空白");
            }

            var stateArg = Value(args, "--state-dir") ?? manifest.StateDir;
            stateDir = Path.GetFullPath(Path.IsPathRooted(stateArg) ? stateArg : Path.Combine(manifest.BaseDirectory, stateArg));
        }
        catch (FormatException exception)
        {
            writer.WriteLine("STACK USAGE: " + exception.Message);
            writer.WriteLine(Usage);
            return 2;
        }
        catch (JsonException exception)
        {
            writer.WriteLine("STACK USAGE: manifest JSON 无法解析：" + Clean(exception.Message));
            writer.WriteLine(Usage);
            return 2;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            writer.WriteLine($"STACK FAILED code=STACK_FAILED error={Clean(exception.Message)}");
            return 1;
        }

        var backendName = kind == PrintBackendKind.WinGdi ? WinGdiPrintBackend.BackendSwitchValue : "record-only";
        var printAttempted = kind == PrintBackendKind.WinGdi;
        var colorByLabel = files.ToDictionary(f => f.Label, f => ColorModes.Normalize(f.ColorMode), StringComparer.Ordinal);
        var anyColor = files.Any(f => ColorModes.IsColor(f.ColorMode));
        var defaultColorMode = anyColor ? ColorModes.Color : ColorModes.Grayscale;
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

            multiFrames ??= new MultiFileDeviceFrameSource(real, pdfByLabel, !anyColor, printer, writer, colorMode: defaultColorMode);
            return multiFrames.GetFrame(side);
        }

        try
        {
            Directory.CreateDirectory(stateDir);
            var manifestPath = DuplexStackStore.ManifestPath(stateDir);
            if (File.Exists(manifestPath))
            {
                writer.WriteLine($"STACK FAILED code=STATE_EXISTS error=state_dir 已有 stack.json，请换新目录以免覆盖旧纸叠：{manifestPath}");
                return 1;
            }

            FileStream lockStream;
            try
            {
                lockStream = new FileStream(Path.Combine(stateDir, "print.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                writer.WriteLine($"STACK FAILED code=STACK_BUSY error=出纸槽正被另一攒批进程占用：{stateDir}");
                return 1;
            }

            using (lockStream)
            {
                var capacity = ParseInt(Value(args, "--capacity"), manifest.Capacity, "--capacity");
                var stack = new DuplexStack(capacity, warnAfterSec: DuplexStack.DefaultWarnAfterSec, printerName: string.IsNullOrWhiteSpace(printer) ? "record-only" : printer);
                stack.NewBatch();

                writer.WriteLine(
                    $"STACK START backend={backendName} printAttempted={printAttempted} printer=\"{printer}\" "
                    + $"entries={files.Count} capacity={stack.Capacity} batch_id={stack.BatchId}");
                writer.Flush();

                foreach (var file in files)
                {
                    var plan = new DuplexStackFilePlan
                    {
                        Label = file.Label,
                        Pages = file.Pages.ToList(),
                        Duplex = file.Duplex,
                        FilePages = file.Pages.ToList(),
                    };
                    if (!string.Equals(file.ColorMode, ColorModes.Grayscale, StringComparison.Ordinal))
                    {
                        plan.ExtensionData["color_mode"] = JsonSerializer.SerializeToElement(file.ColorMode);
                    }
                    var sheets = DuplexStackPlans.SheetCountOfPlans(new[] { plan });
                    var admission = stack.Admit(sheets, rotate: true, unknownPages: false);
                    if (!admission.Ok)
                    {
                        writer.WriteLine(
                            $"STACK FAILED code=CAPACITY label=\"{file.Label}\" sheets={sheets} reason={admission.Reason} "
                            + $"error={Clean(admission.Message(stack))}");
                        return 1;
                    }

                    var entry = stack.AddEntry(
                        new[] { plan },
                        title: file.Title ?? file.Label,
                        pageCount: file.Pages.Max(),
                        pdf: file.PdfPath,
                        note: file.Note ?? string.Empty);
                    writer.WriteLine(
                        $"STACK ENTRY seq={entry.Seq} title=\"{Clean(entry.Title)}\" label=\"{file.Label}\" "
                        + $"pages=[{string.Join(",", file.Pages)}] duplex={file.Duplex} sheets={sheets} admitted=True");
                    writer.Flush();
                }

                if (!DuplexStackStore.SaveManifest(stateDir, stack))
                {
                    writer.WriteLine($"STACK FAILED code=STATE_WRITE error=无法写入 stack.json：{stateDir}");
                    return 1;
                }

                var planAll = stack.BuildPlan();
                var pass1Sides = planAll.FirstPass.Select(slot => MakeSide(slot, pass: 1, colorByLabel.GetValueOrDefault(slot.Label, ColorModes.Grayscale))).ToList();
                var pass2Sides = planAll.SecondPass.Select(slot => MakeSide(slot, pass: 2, colorByLabel.GetValueOrDefault(slot.Label, ColorModes.Grayscale))).ToList();
                var job1 = MakeJob(printer, " [pass 1]", args, defaultColorMode);
                var job2 = MakeJob(printer, " [pass 2]", args, defaultColorMode);
                Func<PrintSide, RenderedPrintFrame?>? frameProvider = printAttempted ? FrameProvider : null;

                if (operatorFile is not null)
                {
                    TryDeleteFile(Path.GetFullPath(operatorFile));
                }

                writer.WriteLine(
                    $"STACK PASS1 START sheets={planAll.SheetCount} sides={pass1Sides.Count} "
                    + $"entries={stack.Count} pass1Pages={FormatPages(planAll.FirstPass)}");
                writer.Flush();
                using (var worker1 = PrintWorker.ForSinglePass(backend, job1, pass1Sides, frameProvider))
                {
                    var result1 = worker1.Run();
                    WaitForDrain(backend, job1, printAttempted, writer);
                    writer.WriteLine(
                        $"STACK PASS1 OK backend={backendName} printAttempted={printAttempted} sides={result1.PagesSent} "
                        + $"sheets={planAll.SheetCount} pass1Pages={FormatPages(planAll.FirstPass)} completed=False "
                        + "（第 1 趟不算完成；整叠等操作员翻面）");
                    writer.Flush();
                }

                foreach (var entry in stack.Entries)
                {
                    stack.MarkPass1Done(entry.Seq);
                }

                DuplexStackStore.SaveManifest(stateDir, stack);
                writer.WriteLine(
                    $"STACK STATE after_pass1 entries={stack.Count} pass1_done={stack.Entries.Count(e => e.State == DuplexStack.StateDone)} "
                    + $"secondPassCompleted={stack.SecondPassCompleted} active={stack.ActiveEntries().Count}");
                writer.Flush();

                WaitForGo(writer, operatorFile, reader, "stack-flip",
                    "请把整叠纸一起按手动双面方向翻面放回进纸盒，然后写入 go 回车继续第 2 趟（无超时自动跳过）");

                stack.MarkPass2Inflight();
                DuplexStackStore.SaveManifest(stateDir, stack);
                writer.WriteLine(
                    $"STACK PASS2 START sheets={planAll.SheetCount} sides={pass2Sides.Count} "
                    + $"inflightActive={stack.Pass2InflightActive()} pass2Pages={FormatPages(planAll.SecondPass)}");
                writer.Flush();
                using (var worker2 = PrintWorker.ForSinglePass(backend, job2, pass2Sides, frameProvider))
                {
                    var result2 = worker2.Run();
                    WaitForDrain(backend, job2, printAttempted, writer);
                    stack.MarkPass2Done();
                    DuplexStackStore.SaveManifest(stateDir, stack);
                    writer.WriteLine(
                        $"STACK PASS2 OK backend={backendName} printAttempted={printAttempted} sides={result2.PagesSent} "
                        + $"sheets={planAll.SheetCount} pass2Pages={FormatPages(planAll.SecondPass)} "
                        + $"secondPassCompleted={stack.SecondPassCompleted}");
                    writer.Flush();
                }

                WaitForGo(writer, operatorFile, reader, "stack-taken",
                    "请数清并取走整叠纸，然后写入 go 完成取走对账");

                var reconcile = stack.Reconcile();
                var secondPassDone = stack.SecondPassCompleted;
                writer.WriteLine(
                    $"STACK RECONCILE entries={reconcile.EntryCount} active={reconcile.ActiveEntryCount} "
                    + $"originalSheets={reconcile.OriginalSheets} presentSheets={reconcile.PresentSheets} "
                    + $"takenSheets={reconcile.TakenSheets} secondPassEmpty={reconcile.SecondPassIsEmpty} "
                    + $"secondPassCompleted={secondPassDone}");
                writer.Flush();

                // 与 Python 攒批收尾一致：整叠第 2 趟完成且操作员确认取走后，整叠清单清空并落盘；
                // 清空前留一份 stack-after-pass2.json 作为每单 pass1_done/在叠张数的审计快照。
                var snapshotPath = Path.Combine(stateDir, "stack-after-pass2.json");
                File.Copy(manifestPath, snapshotPath, overwrite: true);
                var collectedEntries = stack.Count;
                var collectedSheets = reconcile.PresentSheets;
                foreach (var entry in stack.Entries.ToList())
                {
                    writer.WriteLine(
                        $"STACK COLLECT seq={entry.Seq} title=\"{Clean(entry.Title)}\" sheets={entry.OriginalSheetValue()} taken=true");
                    writer.Flush();
                }

                stack.Clear();
                DuplexStackStore.SaveManifest(stateDir, stack);
                writer.WriteLine(
                    $"STACK CLEARED entries={collectedEntries} sheets={collectedSheets} presentSheets=0 snapshot=\"{snapshotPath}\"");
                writer.WriteLine(
                    $"STACK OK backend={backendName} printAttempted={printAttempted} printer=\"{printer}\" "
                    + $"entries={collectedEntries} sheets={reconcile.OriginalSheets} "
                    + $"sides={pass1Sides.Count + pass2Sides.Count} collected={collectedSheets} "
                    + $"pass2Completed={secondPassDone} state=\"{manifestPath}\"");
                writer.Flush();
                return 0;
            }
        }
        catch (FormatException exception)
        {
            writer.WriteLine("STACK USAGE: " + exception.Message);
            return 2;
        }
        catch (PrintBackendException exception)
        {
            writer.WriteLine(
                $"STACK FAILED code={exception.Code} printAttempted={printAttempted} "
                + $"pagesEmitted={exception.PagesEmitted} chunksStarted={exception.ChunksStarted} error={Clean(exception.Message)}");
            return 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
            writer.WriteLine($"STACK FAILED code=STACK_FAILED printAttempted={printAttempted} error={Clean(exception.Message)}");
            return 1;
        }
        finally
        {
            multiFrames?.Dispose();
        }
    }

    private static PrintSide MakeSide(PassSlot slot, int pass, string colorMode)
    {
        var normalized = ColorModes.Normalize(colorMode);
        return new PrintSide
        {
            PageNumber = slot.Page,
            SheetIndex = slot.SheetIndex,
            Pass = pass,
            Rotation = pass == 2 && slot.Rotate ? PrintRotation.Rotate180 : PrintRotation.None,
            Label = slot.Label,
            Monochrome = !ColorModes.IsColor(normalized),
            ColorMode = normalized,
        };
    }

    private static PrintJobSpec MakeJob(string printer, string suffix, IReadOnlyList<string> args, string colorMode)
    {
        var normalized = ColorModes.Normalize(colorMode);
        return new PrintJobSpec
        {
            JobName = "HN|csharp stack" + suffix,
            PrinterName = printer,
            Duplex = "off",
            Copies = 1,
            Monochrome = !ColorModes.IsColor(normalized),
            ColorMode = normalized,
            SplitAllowed = false,
            ChunkPauseMs = ParseInt(Value(args, "--chunk-pause-ms"), 400, "--chunk-pause-ms"),
            DrainTimeoutSeconds = ParseInt(Value(args, "--drain-timeout"), 180, "--drain-timeout"),
        };
    }

    private static void WaitForGo(TextWriter writer, string? operatorFile, TextReader reader, string stage, string prompt)
    {
        writer.WriteLine($"STACK WAIT stage={stage} message=\"{prompt}\"");
        writer.Flush();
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

                            writer.WriteLine($"PRINT WAITING OPERATOR stage={stage} 收到 '{Clean(text)}'，只有 go 才继续");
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

            if (!string.IsNullOrWhiteSpace(answer))
            {
                writer.WriteLine($"PRINT WAITING OPERATOR stage={stage} 收到 '{Clean(answer)}'，只有 go 才继续");
                writer.Flush();
            }
        }
    }

    private static bool IsGo(string text) =>
        text.Equals("go", StringComparison.OrdinalIgnoreCase)
        || text.Equals("已取走", StringComparison.Ordinal)
        || text.Equals("继续", StringComparison.Ordinal);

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

    private static string Clean(string message) => message.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private sealed record StackFile(string Label, string? Title, string PdfPath, List<int> Pages, bool Duplex, string? Note, string ColorMode = "grayscale");

    private sealed class StackManifest
    {
        public string? Printer { get; private init; }
        public int Capacity { get; private init; } = DuplexStack.DefaultCapacity;
        public string StateDir { get; private init; } = "stack-state";
        public string BaseDirectory { get; private init; } = string.Empty;
        public List<RawFile> RawFiles { get; private init; } = new();

        public sealed record RawFile(string? Label, string? Title, string Pdf, List<int>? Pages, bool Duplex, string? Note, string ColorMode = "grayscale");

        public static StackManifest Load(string manifestPath)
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

            var printer = ReadString(root, "printer");
            var capacity = DuplexStack.DefaultCapacity;
            if (root.TryGetProperty("capacity", out var capacityEl) && capacityEl.ValueKind != JsonValueKind.Null)
            {
                if (capacityEl.ValueKind != JsonValueKind.Number || !capacityEl.TryGetInt32(out capacity))
                {
                    throw new FormatException("manifest.capacity 必须是整数");
                }

                capacity = DuplexStack.ClampCapacity(capacity);
            }

            var stateDir = ReadString(root, "state_dir") ?? "stack-state";
            if (string.IsNullOrWhiteSpace(stateDir))
            {
                throw new FormatException("manifest.state_dir 不能为空白");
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

                var pdf = ReadString(fileEl, "pdf");
                if (string.IsNullOrWhiteSpace(pdf))
                {
                    throw new FormatException("manifest.files[].pdf 必须是非空字符串");
                }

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

                var colorMode = ColorModes.Normalize(ReadString(fileEl, "color_mode"));
                rawFiles.Add(new RawFile(ReadString(fileEl, "label"), ReadString(fileEl, "title"), pdf.Trim(), pages, duplex, ReadString(fileEl, "note"), colorMode));
            }

            return new StackManifest
            {
                Printer = printer,
                Capacity = capacity,
                StateDir = stateDir,
                BaseDirectory = baseDir,
                RawFiles = rawFiles,
            };
        }

        public List<StackFile> ResolveFiles()
        {
            if (RawFiles.Count == 0)
            {
                throw new FormatException("manifest.files 不能为空");
            }

            var seenLabels = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<StackFile>();
            foreach (var raw in RawFiles)
            {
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

                result.Add(new StackFile(label, raw.Title, pdfPath, pages, raw.Duplex, raw.Note, raw.ColorMode));
            }

            return result;
        }

        private static string? ReadString(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
