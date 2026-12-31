using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Hn.Raster;

/// <summary>PDF 路径对象摘要（供加框判定与测试；坐标为 PDF 页面坐标，原点左下）。</summary>
internal sealed record PdfFrameShape(
    double Left,
    double Bottom,
    double Right,
    double Top,
    bool IsFill,
    bool IsStroke,
    uint FillR,
    uint FillG,
    uint FillB,
    uint FillA,
    double StrokeWidth,
    uint StrokeR,
    uint StrokeG,
    uint StrokeB,
    uint StrokeA)
{
    public double Width => Right - Left;
    public double Height => Top - Bottom;
    public double Area => Math.Max(0, Width) * Math.Max(0, Height);

    public bool IsVisibleWhiteFill =>
        IsFill && FillA != 0 && FillR >= PdfFrameOverlay.WhiteThreshold
        && FillG >= PdfFrameOverlay.WhiteThreshold && FillB >= PdfFrameOverlay.WhiteThreshold;

    public bool IsStrokeOnly => IsStroke && !IsFill;
}

/// <summary>
/// PDF 幻灯片加框（对齐 Python ppt_printer._frame_slides_in_pdf）：
///   · layout=slides：页边内缩 0.75pt 画 0.75pt 黑色描边矩形（不填充）；
///   · layout=handouts/notes：识别匹配源幻灯片宽高比（容差 4%）的白色填充矩形（排除过小 &gt; 20pt、
///     占页面面积 &gt; 85% 的背景块），内缩 0.6pt 画 0.75pt 黑色描边矩形；
///   · 跳过已存在描边矩形（四边容差 1pt）防止重复叠加，重复调用幂等；
///   · 用 PDFium 直接插入矢量路径对象，保留原文本/矢量，不栅格化；无改动时不重写文件；
///   · 原子写盘（同目录临时文件 + 覆盖替换），失败保留原 PDF。
/// </summary>
public static class PdfFrameOverlay
{
    public const double StrokeWidthPt = 0.75;
    public const double SlideInsetPt = 0.75;
    public const double ContentInsetPt = 0.6;
    public const double AspectTolerance = 0.04;
    public const double ExistingStrokeTolerancePt = 1.0;
    public const double MinThumbnailSizePt = 20.0;
    public const double MaxThumbnailAreaFraction = 0.85;
    public const uint WhiteThreshold = 250;

    private const uint FpdfSaveNoIncremental = 2;

    private readonly record struct RectF(double Left, double Bottom, double Right, double Top)
    {
        public double Width => Right - Left;
        public double Height => Top - Bottom;

        public RectF Inset(double delta) => new(Left + delta, Bottom + delta, Right - delta, Top - delta);
    }

    /// <summary>
    /// 给 <paramref name="pdfPath"/> 补画幻灯片边框（原地原子替换）。
    /// 返回 true 表示至少画了一个框（文件被改写）；false 表示无需/无法补框（未改动文件）。
    /// </summary>
    public static bool Apply(string pdfPath, double slideAspect, string layout)
    {
        if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
        {
            return false;
        }

        var layoutKey = (layout ?? string.Empty).Trim().ToLowerInvariant();
        if (layoutKey is not ("slides" or "handouts" or "notes"))
        {
            return false;
        }

        if (double.IsNaN(slideAspect) || double.IsInfinity(slideAspect) || slideAspect <= 0)
        {
            return false;
        }

        var fullPath = Path.GetFullPath(pdfPath);
        try
        {
            lock (PdfiumRuntime.SyncRoot)
            {
                PdfiumRuntime.EnsureInitialized();
                using var document = PdfiumHandle.Open(fullPath);
                var drawnTotal = 0;
                for (var pageIndex = 0; pageIndex < document.PageCount; pageIndex++)
                {
                    using var page = PdfiumPageHandle.Load(document, pageIndex);
                    var pageWidth = PdfiumNative.FPDF_GetPageWidthF(page.Handle);
                    var pageHeight = PdfiumNative.FPDF_GetPageHeightF(page.Handle);
                    if (!(pageWidth > 0) || !(pageHeight > 0))
                    {
                        if (!document.TryGetPageSize(pageIndex, out pageWidth, out pageHeight))
                        {
                            continue;
                        }
                    }

                    if (!(pageWidth > 0) || !(pageHeight > 0))
                    {
                        continue;
                    }

                    var shapes = CollectPathShapes(page.Handle);
                    var existingStrokes = shapes
                        .Where(shape => shape.IsStrokeOnly)
                        // PDFium 的 GetBounds 对描边路径外扩一个 strokeWidth（实测），
                        // 还原成路径几何矩形后与白块/页面目标矩形按 Python 口径（容差 1pt）比较。
                        .Select(shape =>
                        {
                            var pad = Math.Max(0, shape.StrokeWidth);
                            return new RectF(shape.Left + pad, shape.Bottom + pad, shape.Right - pad, shape.Top - pad);
                        })
                        .ToList();
                    var targets = new List<RectF>();
                    if (layoutKey == "slides")
                    {
                        var target = new RectF(0, 0, pageWidth, pageHeight).Inset(SlideInsetPt);
                        if (target.Width > 0 && target.Height > 0
                            && !existingStrokes.Any(existing => NearlySame(target, existing)))
                        {
                            targets.Add(target);
                        }
                    }
                    else
                    {
                        var pageArea = (double)pageWidth * pageHeight;
                        var seen = new HashSet<(long, long, long, long)>();
                        foreach (var shape in shapes)
                        {
                            if (!shape.IsVisibleWhiteFill)
                            {
                                continue;
                            }

                            if (shape.Width < MinThumbnailSizePt || shape.Height < MinThumbnailSizePt)
                            {
                                continue;
                            }

                            if (shape.Area > MaxThumbnailAreaFraction * pageArea)
                            {
                                continue;
                            }

                            var ratio = shape.Width / shape.Height;
                            if (ratio <= 0 || Math.Abs(ratio - slideAspect) / slideAspect > AspectTolerance)
                            {
                                continue;
                            }

                            var dedupeKey = (
                                (long)Math.Round(shape.Left * 10, MidpointRounding.AwayFromZero),
                                (long)Math.Round(shape.Bottom * 10, MidpointRounding.AwayFromZero),
                                (long)Math.Round(shape.Right * 10, MidpointRounding.AwayFromZero),
                                (long)Math.Round(shape.Top * 10, MidpointRounding.AwayFromZero));
                            if (!seen.Add(dedupeKey))
                            {
                                continue;
                            }

                            var target = new RectF(shape.Left, shape.Bottom, shape.Right, shape.Top).Inset(ContentInsetPt);
                            if (target.Width <= 0 || target.Height <= 0)
                            {
                                continue;
                            }

                            if (existingStrokes.Any(existing => NearlySame(target, existing)))
                            {
                                continue;
                            }

                            targets.Add(target);
                        }
                    }

                    if (targets.Count == 0)
                    {
                        continue;
                    }

                    foreach (var target in targets)
                    {
                        var pageObject = PdfiumNative.FPDFPageObj_CreateNewRect(
                            (float)target.Left,
                            (float)target.Bottom,
                            (float)target.Width,
                            (float)target.Height);
                        if (pageObject == IntPtr.Zero)
                        {
                            throw new PdfRasterException("OVERLAY_FAILED", "FPDFPageObj_CreateNewRect 失败");
                        }

                        var inserted = false;
                        try
                        {
                            if (PdfiumNative.FPDFPageObj_SetStrokeColor(pageObject, 0, 0, 0, 255) == 0
                                || PdfiumNative.FPDFPageObj_SetStrokeWidth(pageObject, (float)StrokeWidthPt) == 0
                                || PdfiumNative.FPDFPath_SetDrawMode(pageObject, 0, 1) == 0)
                            {
                                throw new PdfRasterException("OVERLAY_FAILED", "设置矩形描边属性失败");
                            }

                            // 明确无填充（fillmode=0）；同时把填充色设成全透明，避免任何版本默认填充黑色。
                            PdfiumNative.FPDFPageObj_SetFillColor(pageObject, 0, 0, 0, 0);
                            PdfiumNative.FPDFPage_InsertObject(page.Handle, pageObject);
                            inserted = true;
                        }
                        finally
                        {
                            if (!inserted)
                            {
                                PdfiumNative.FPDFPageObj_Destroy(pageObject);
                            }
                        }
                    }

                    if (PdfiumNative.FPDFPage_GenerateContent(page.Handle) == 0)
                    {
                        throw new PdfRasterException("OVERLAY_FAILED", $"FPDFPage_GenerateContent({pageIndex}) 失败");
                    }

                    drawnTotal += targets.Count;
                }

                if (drawnTotal == 0)
                {
                    return false;
                }

                SaveAtomically(document.DocumentHandle, fullPath);
                return true;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 与 Python 同口径：加框失败按无框继续（调用方把选项记为未生效）。
            return false;
        }
    }

    /// <summary>检查某页所有直接路径对象（测试/诊断用；只读打开）。</summary>
    internal static IReadOnlyList<PdfFrameShape> InspectPageShapes(string pdfPath, int pageIndex)
    {
        var fullPath = Path.GetFullPath(pdfPath);
        lock (PdfiumRuntime.SyncRoot)
        {
            PdfiumRuntime.EnsureInitialized();
            using var document = PdfiumHandle.Open(fullPath);
            using var page = PdfiumPageHandle.Load(document, pageIndex);
            return CollectPathShapes(page.Handle);
        }
    }

    private static List<PdfFrameShape> CollectPathShapes(IntPtr pageHandle)
    {
        var shapes = new List<PdfFrameShape>();
        var count = PdfiumNative.FPDFPage_CountObjects(pageHandle);
        for (var index = 0; index < count; index++)
        {
            var pageObject = PdfiumNative.FPDFPage_GetObject(pageHandle, index);
            if (pageObject == IntPtr.Zero || PdfiumNative.FPDFPageObj_GetType(pageObject) != 2)
            {
                continue;
            }

            if (PdfiumNative.FPDFPath_GetDrawMode(pageObject, out var fillMode, out var strokeMode) == 0)
            {
                continue;
            }

            if (PdfiumNative.FPDFPageObj_GetBounds(pageObject, out var left, out var bottom, out var right, out var top) == 0)
            {
                continue;
            }

            if (right < left || top < bottom)
            {
                continue;
            }

            PdfiumNative.FPDFPageObj_GetFillColor(pageObject, out var fr, out var fg, out var fb, out var fa);
            PdfiumNative.FPDFPageObj_GetStrokeColor(pageObject, out var sr, out var sg, out var sb, out var sa);
            PdfiumNative.FPDFPageObj_GetStrokeWidth(pageObject, out var strokeWidth);
            shapes.Add(new PdfFrameShape(
                left,
                bottom,
                right,
                top,
                fillMode != 0,
                strokeMode != 0,
                fr,
                fg,
                fb,
                fa,
                strokeWidth,
                sr,
                sg,
                sb,
                sa));
        }

        return shapes;
    }

    private static bool NearlySame(RectF target, RectF existing) =>
        Math.Abs(target.Left - existing.Left) < ExistingStrokeTolerancePt
        && Math.Abs(target.Bottom - existing.Bottom) < ExistingStrokeTolerancePt
        && Math.Abs(target.Right - existing.Right) < ExistingStrokeTolerancePt
        && Math.Abs(target.Top - existing.Top) < ExistingStrokeTolerancePt;

    private static void SaveAtomically(IntPtr document, string fullOutput)
    {
        var directory = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = fullOutput + "." + Guid.NewGuid().ToString("N") + ".framed.tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var handle = GCHandle.Alloc(stream, GCHandleType.Normal);
                try
                {
                    unsafe
                    {
                        PdfiumFileWrite writer = default;
                        writer.Version = 1;
                        writer.WriteBlock = &WriteBlock;
                        writer.State = GCHandle.ToIntPtr(handle);
                        var ok = PdfiumNative.FPDF_SaveAsCopy(document, (IntPtr)(&writer), FpdfSaveNoIncremental);
                        if (ok == 0)
                        {
                            throw new PdfRasterException("OVERLAY_FAILED", "FPDF_SaveAsCopy 失败");
                        }
                    }
                }
                finally
                {
                    handle.Free();
                }

                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullOutput, overwrite: true);
            tempPath = string.Empty;
        }
        finally
        {
            if (tempPath.Length > 0)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static unsafe int WriteBlock(PdfiumFileWrite* self, byte* data, uint size)
    {
        try
        {
            if (self == null || self->State == IntPtr.Zero)
            {
                return 0;
            }

            var handle = GCHandle.FromIntPtr(self->State);
            if (handle.Target is not Stream stream)
            {
                return 0;
            }

            stream.Write(new ReadOnlySpan<byte>(data, checked((int)size)));
            return 1;
        }
        catch
        {
            return 0;
        }
    }
}
