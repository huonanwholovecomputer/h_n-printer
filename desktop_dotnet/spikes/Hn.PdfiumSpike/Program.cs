using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Hn.PdfiumSpike;

internal static unsafe class Program
{
    private static int _pass;
    private static int _fail;

    internal static void Pass(string name, string detail)
    {
        _pass++;
        Console.WriteLine($"SPIKE PASS {name} {detail}");
    }

    internal static void Fail(string name, string detail)
    {
        _fail++;
        Console.WriteLine($"SPIKE FAIL {name} {detail}");
    }

    private static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
        }
        catch
        {
            // ignore
        }

        if (args.Length == 0)
        {
            Console.WriteLine("usage: Hn.PdfiumSpike <errors|sizes|objects|render|memory|all> <fixturesDir> [outDir]");
            return 2;
        }

        var mode = args[0].ToLowerInvariant();
        var fixtures = args.Length > 1 ? Path.GetFullPath(args[1]) : Path.Combine(Environment.CurrentDirectory, "spike-fixtures");
        var outDir = args.Length > 2 ? Path.GetFullPath(args[2]) : Path.Combine(Environment.CurrentDirectory, "spike-out");
        try
        {
            switch (mode)
            {
                case "errors":
                    ProbeErrors(fixtures);
                    break;
                case "sizes":
                    ProbeSizes(Path.Combine(fixtures, "mixed_sizes.pdf"));
                    break;
                case "objects":
                    ProbeObjects(fixtures);
                    break;
                case "render":
                    Directory.CreateDirectory(outDir);
                    ProbeRender(fixtures, outDir);
                    break;
                case "memory":
                    ProbeMemory(fixtures);
                    break;
                case "fonts":
                    FontSpike.Run(fixtures, outDir);
                    break;
                case "all":
                    Directory.CreateDirectory(outDir);
                    ProbeErrors(fixtures);
                    ProbeSizes(Path.Combine(fixtures, "mixed_sizes.pdf"));
                    ProbeObjects(fixtures);
                    ProbeRender(fixtures, outDir);
                    ProbeMemory(fixtures);
                    FontSpike.Run(fixtures, outDir);
                    break;
                default:
                    Console.WriteLine("unknown mode: " + mode);
                    return 2;
            }
        }
        catch (Exception exception)
        {
            Console.WriteLine("SPIKE FAIL unhandled: " + exception);
            return 1;
        }

        Console.WriteLine($"SPIKE SUMMARY pass={_pass} fail={_fail}");
        return _fail == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok, string detail)
    {
        if (ok)
        {
            _pass++;
            Console.WriteLine($"SPIKE PASS {name} {detail}");
        }
        else
        {
            _fail++;
            Console.WriteLine($"SPIKE FAIL {name} {detail}");
        }
    }

    private static void ProbeErrors(string fixtures)
    {
        var expectations = new (string File, string Code, uint CodeNumber)[]
        {
            ("mixed_sizes.pdf", "SUCCESS", 0),
            ("encrypted.pdf", "ENCRYPTED", 4),
            ("corrupt.pdf", "CORRUPT", 3),
            ("not_pdf.txt", "CORRUPT", 3),
        };
        foreach (var (file, code, number) in expectations)
        {
            var path = Path.Combine(fixtures, file);
            if (code == "SUCCESS")
            {
                using var doc = PdfiumDocument.Load(path);
                Check($"errors/{file}", doc.PageCount == 3 && PdfiumNative.FPDF_GetLastError() == 0,
                    $"lastError={PdfiumNative.FPDF_GetLastError()} pages={doc.PageCount}");
                continue;
            }

            try
            {
                using var doc = PdfiumDocument.Load(path);
                Check($"errors/{file}", false, $"本应失败却打开成功 pages={doc.PageCount}");
            }
            catch (PdfiumException ex)
            {
                Check($"errors/{file}", ex.Error == (PdfiumError)number && ex.StableCode == code,
                    $"lastError={(uint)ex.Error} mapped={ex.StableCode} expected={code}({number})");
            }
        }
    }

    private static void ProbeSizes(string mixedPath)
    {
        using var doc = PdfiumDocument.Load(mixedPath);
        Check("sizes/pagecount", doc.PageCount == 3, $"pages={doc.PageCount}");
        var expected = new (float W, float H)[] { (595.276f, 841.89f), (841.89f, 595.276f), (400f, 600f) };
        for (var i = 0; i < doc.PageCount; i++)
        {
            var ok = doc.TryGetPageSize(i, out var w, out var h);
            using var page = doc.LoadPage(i);
            var near = Math.Abs(w - expected[i].W) < 0.05f && Math.Abs(h - expected[i].H) < 0.05f
                       && Math.Abs(page.Width - w) < 0.05f && Math.Abs(page.Height - h) < 0.05f;
            Check($"sizes/page{i}", ok && near,
                $"ByIndexF=({w:F3}x{h:F3}) LoadPage=({page.Width:F3}x{page.Height:F3}) expected=({expected[i].W}x{expected[i].H})");
        }
    }

    private sealed record ObjectSummary(
        string File, int Page, int Count, int Text, int Path, int Image, int Shading, int Form,
        int HairlineZeroWidthStrokes, bool NonBlackText, bool NonBlackFill, bool NonBlackStroke, bool NeedsDither);

    private static ObjectSummary ScanObjects(PdfiumDocument doc, string file, int pageIndex)
    {
        using var page = doc.LoadPage(pageIndex);
        var count = PdfiumNative.FPDFPage_CountObjects(page.Handle);
        int text = 0, path = 0, image = 0, shading = 0, form = 0, hairline = 0;
        var nonBlackText = false;
        var nonBlackFill = false;
        var nonBlackStroke = false;
        for (var i = 0; i < count; i++)
        {
            var obj = PdfiumNative.FPDFPage_GetObject(page.Handle, i);
            if (obj == IntPtr.Zero)
            {
                continue;
            }

            var type = PdfiumNative.FPDFPageObj_GetType(obj);
            switch (type)
            {
                case PdfiumNative.FPDF_PAGEOBJ_TEXT:
                    text++;
                    if (PdfiumNative.FPDFPageObj_GetFillColor(obj, out var tr, out var tg, out var tb, out _) != 0
                        && !(tr == 0 && tg == 0 && tb == 0))
                    {
                        nonBlackText = true;
                    }

                    break;
                case PdfiumNative.FPDF_PAGEOBJ_PATH:
                    path++;
                    if (PdfiumNative.FPDFPageObj_GetFillColor(obj, out var fr, out var fg, out var fb, out _) != 0
                        && !IsBlackish(fr, fg, fb))
                    {
                        nonBlackFill = true;
                    }

                    if (PdfiumNative.FPDFPageObj_GetStrokeColor(obj, out var sr, out var sg, out var sb, out _) != 0)
                    {
                        if (!IsBlackish(sr, sg, sb))
                        {
                            nonBlackStroke = true;
                        }

                        if (PdfiumNative.FPDFPageObj_GetStrokeWidth(obj, out var strokeWidth) != 0 && strokeWidth <= 0.0001f)
                        {
                            hairline++;
                        }
                    }

                    break;
                case PdfiumNative.FPDF_PAGEOBJ_IMAGE:
                    image++;
                    break;
                case PdfiumNative.FPDF_PAGEOBJ_SHADING:
                    shading++;
                    break;
                case PdfiumNative.FPDF_PAGEOBJ_FORM:
                    form++;
                    break;
            }
        }

        var needsDither = image > 0 || text > 0 && nonBlackText || nonBlackFill || nonBlackStroke || shading > 0;
        return new ObjectSummary(file, pageIndex, count, text, path, image, shading, form, hairline,
            nonBlackText, nonBlackFill, nonBlackStroke, needsDither);
    }

    private static bool IsBlackish(uint r, uint g, uint b) => r <= 5 && g <= 5 && b <= 5;

    private static void ProbeObjects(string fixtures)
    {
        var files = new[]
        {
            "hundred_pages.pdf", "gray_table.pdf", "color_text.pdf", "image_page.pdf",
            "cad_zero_width_lines.pdf", "fonts_embedded_cjk.pdf", "fonts_nonembedded_cjk.pdf", "fonts_base14.pdf",
        };
        var summaries = new List<ObjectSummary>();
        foreach (var file in files)
        {
            using var doc = PdfiumDocument.Load(Path.Combine(fixtures, file));
            var s = ScanObjects(doc, file, 0);
            summaries.Add(s);
            Console.WriteLine(
                $"OBJECTS {file} page=0 count={s.Count} text={s.Text} path={s.Path} image={s.Image} shading={s.Shading} form={s.Form} " +
                $"hairline0={s.HairlineZeroWidthStrokes} nonBlackText={s.NonBlackText} nonBlackFill={s.NonBlackFill} nonBlackStroke={s.NonBlackStroke} needsDither={s.NeedsDither}");
        }

        bool Get(string f) => summaries.Single(s => s.File == f).NeedsDither;
        Check("objects/pure-black-text-needs-no-dither", !Get("hundred_pages.pdf"), "pure black text => hard threshold");
        Check("objects/gray-table-needs-dither", Get("gray_table.pdf"), "gray fill detected via FPDFPageObj_GetFillColor");
        Check("objects/color-text-needs-dither", Get("color_text.pdf"), "non-black text fill detected");
        Check("objects/image-needs-dither", Get("image_page.pdf"), "image object detected");
        var cad = summaries.Single(s => s.File == "cad_zero_width_lines.pdf");
        Check("objects/cad-zero-width-strokes", !cad.NeedsDither && cad.HairlineZeroWidthStrokes > 0,
            $"hairline0={cad.HairlineZeroWidthStrokes} needsDither={cad.NeedsDither}");
    }

    private static void ProbeRender(string fixtures, string outDir)
    {
        var samples = new (string File, int Page, bool Dither)[]
        {
            ("hundred_pages.pdf", 0, false),
            ("gray_table.pdf", 0, true),
            ("color_text.pdf", 0, true),
            ("image_page.pdf", 0, true),
            ("cad_zero_width_lines.pdf", 0, false),
        };
        foreach (var (file, pageIndex, dither) in samples)
        {
            using var doc = PdfiumDocument.Load(Path.Combine(fixtures, file));
            using var page = doc.LoadPage(pageIndex);
            var width = Math.Max(1, (int)Math.Floor(page.Width * 600.0 / 72.0));
            var height = Math.Max(1, (int)Math.Floor(page.Height * 600.0 / 72.0));
            using var bitmap = new GrayBitmap(width, height);
            bitmap.Fill(255);
            var sw = Stopwatch.StartNew();
            bitmap.Render(page);
            sw.Stop();
            var hist = MonoOps.Histogram(bitmap);
            var total = MonoOps.TotalPixels(bitmap);
            var coverage = MonoOps.CoverageMilli(hist);
            var hardBlack = MonoOps.CountHardThresholdBlack(bitmap);
            var ditherBlack = dither ? MonoOps.CountFloydSteinbergBlack(bitmap) : 0;
            var min = Array.FindIndex(hist, c => c > 0);
            var max = Array.FindLastIndex(hist, c => c > 0);
            Console.WriteLine(
                $"RENDER {file} p{pageIndex} dpi=600 {width}x{height} stride={bitmap.Stride} renderMs={sw.ElapsedMilliseconds} " +
                $"grayMin={min} grayMax={max} coverageMilli={coverage} hardBlackPct={100.0 * hardBlack / total:F3} " +
                $"ditherBlackPct={(dither ? (100.0 * ditherBlack / total).ToString("F3") : "-")} needsDither={dither}");
            var baseName = Path.GetFileNameWithoutExtension(file);
            MonoOps.SavePgm(Path.Combine(outDir, $"{baseName}_p{pageIndex}_600_gray.pgm"), bitmap);
            Check($"render/{file}", coverage > 0 && sw.ElapsedMilliseconds < 10000,
                $"coverageMilli={coverage} renderMs={sw.ElapsedMilliseconds}");
            if (file == "cad_zero_width_lines.pdf")
            {
                // 0 宽竖线 x=40pt → 600dpi 约 x=333px；沿线 y=334..6666 检查每一行窗口内是否至少一个像素 <136。
                var rowsChecked = 0;
                var rowsWithInk = 0;
                for (var y = 334; y < 6666; y++)
                {
                    rowsChecked++;
                    var row = bitmap.Buffer + (long)y * bitmap.Stride;
                    var found = false;
                    for (var x = 322; x <= 345; x++)
                    {
                        if (row[x] < MonoOps.MonoThreshold)
                        {
                            found = true;
                            break;
                        }
                    }

                    if (found)
                    {
                        rowsWithInk++;
                    }
                }

                var continuity = (double)rowsWithInk / rowsChecked;
                Console.WriteLine($"CADCONTINUITY zeroWidthVerticalLine rows={rowsChecked} withInk={rowsWithInk} continuity={continuity:P2}");
                Check("render/cad-zero-width-line-continuity", continuity >= 0.98, $"continuity={continuity:P2}");
            }
        }
    }

    private static void ProbeMemory(string fixtures)
    {
        var path = Path.Combine(fixtures, "hundred_pages.pdf");
        using var doc = PdfiumDocument.Load(path);
        var width = (int)Math.Floor(595.276 * 600.0 / 72.0);
        var height = (int)Math.Floor(841.89 * 600.0 / 72.0);
        using var bitmap = new GrayBitmap(width, height);
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var totalMs = 0L;
        var firstTenMs = 0L;
        var lastTenMs = 0L;
        var samples = new List<string>();
        long peakWorkingSet = 0;
        long minManaged = long.MaxValue;
        long maxManaged = 0;
        var gen2Before = GC.CollectionCount(2);
        long renderAlloc = 0;
        for (var i = 0; i < 100; i++)
        {
            var sw = Stopwatch.StartNew();
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            using (var page = doc.LoadPage(i))
            {
                bitmap.Fill(255);
                bitmap.Render(page);
            }

            sw.Stop();
            renderAlloc += GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            totalMs += sw.ElapsedMilliseconds;
            if (i < 10) firstTenMs += sw.ElapsedMilliseconds;
            if (i >= 90) lastTenMs += sw.ElapsedMilliseconds;
            if (i % 10 == 0 || i == 99)
            {
                var ws = Environment.WorkingSet;
                var managed = GC.GetTotalMemory(false);
                peakWorkingSet = Math.Max(peakWorkingSet, ws);
                minManaged = Math.Min(minManaged, managed);
                maxManaged = Math.Max(maxManaged, managed);
                // 取一个像素和做非空校验，避免整页工作量被优化/跳过
                var row = bitmap.Buffer + (long)(height / 2) * bitmap.Stride;
                samples.Add($"i={i + 1} ws={ws / 1048576.0:F1}MB managed={managed / 1048576.0:F1}MB px={row[width / 2]}");
            }
        }

        var gen2 = GC.CollectionCount(2) - gen2Before;
        Console.WriteLine($"MEMORY pages=100 dpi=600 size={width}x{height} bufferMiB={bitmap.Stride * (long)bitmap.Height / 1048576.0:F2}");
        foreach (var s in samples)
        {
            Console.WriteLine("MEMORY " + s);
        }

        Console.WriteLine($"MEMORY totalMs={totalMs} first10Ms={firstTenMs} last10Ms={lastTenMs} renderAllocBytes={renderAlloc} " +
                          $"managedMin={minManaged} managedMax={maxManaged} peakWorkingSet={peakWorkingSet} gen2={gen2}");
        Check("memory/100-pages-600dpi", totalMs > 0 && totalMs < 120_000, $"totalMs={totalMs} avgMs={totalMs / 100.0:F1}");
        Check("memory/no-per-page-managed-alloc", renderAlloc <= 200_000, $"renderAllocBytes={renderAlloc} (100 pages)");
        var managedGrowth = maxManaged - minManaged;
        Check("memory/managed-heap-stable", managedGrowth <= 8 * 1024 * 1024,
            $"managedGrowth={managedGrowth / 1048576.0:F1}MB (min={minManaged / 1048576.0:F1} max={maxManaged / 1048576.0:F1})");
    }
}
