using System.Diagnostics;

namespace Hn.Raster;

/// <summary>一页光栅化的结果（不含像素缓冲：缓冲在方法返回前已释放）。</summary>
public sealed record RasterPageInfo(
    string PdfPath,
    int PageNumber,
    int PageCount,
    int PixelWidth,
    int PixelHeight,
    int Dpi,
    long RawBytes,
    long RenderMs,
    long PngBytes);

/// <summary>
/// PDF 页 → PNG 的光栅化器（P1-02b：直接 P/Invoke 原生 pdfium.dll；已移除 Docnet 托管封装）。
///
/// **硬规矩 4 的落实方式**：一次只渲染一页到非托管 BGRA 表面，方法返回前销毁位图/DIB；
/// 本类不缓存、不持有任何位图，循环渲染 100 页时峰值 ≈ 1 页（300dpi A4 = 34.8 MB），
/// 不是 3.5 GB。需要连续多页时用 <see cref="RenderPagesToDirectory"/>（内部逐页调用）。
///
/// 只做渲染，不打印、不转换、不分块；不出现任何打印 API（验收脚本的 grep 守卫盯着这一点）。
/// </summary>
public static class PdfRasterizer
{
    /// <summary>读页数（只读打开；失败抛 <see cref="PdfRasterException"/>）。</summary>
    public static int GetPageCount(string pdfPath)
    {
        EnsurePdfExists(pdfPath);
        try
        {
            using var document = PdfiumHandle.Open(pdfPath);
            return document.PageCount;
        }
        catch (PdfiumOpenException exception)
        {
            throw new PdfRasterException("PDF_UNREADABLE", $"打不开 PDF：{exception.Message}", exception);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not PdfRasterException)
        {
            throw new PdfRasterException("PDF_UNREADABLE", $"打不开 PDF：{exception.Message}", exception);
        }
    }

    /// <summary>
    /// 渲染一页到 PNG（1-based 页码）；返回像素尺寸/耗时，不保留缓冲。
    /// <paramref name="rotate180"/> 用于手动双面第 2 趟的旋转（<c>rotate_second</c>）。
    /// 像素尺寸口径 = <see cref="RasterGeometry.PixelSize"/>（floor(pt×dpi/72)），与 PDFium 原生一致。
    /// </summary>
    public static RasterPageInfo RenderPageToPng(
        string pdfPath,
        int pageNumber,
        double dpi,
        string outputPath,
        bool rotate180 = false)
    {
        EnsurePdfExists(pdfPath);
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("outputPath 不能为空", nameof(outputPath));
        }

        RasterGeometry.ValidateDpi(dpi);
        var fullOutput = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var stopwatch = Stopwatch.StartNew();
        int width;
        int height;
        long rawBytes;
        int pageCount;
        try
        {
            using var document = PdfiumHandle.Open(pdfPath);
            pageCount = document.PageCount;
            if (pageNumber < 1 || pageNumber > pageCount)
            {
                throw new PdfRasterException("PAGE_OUT_OF_RANGE", $"页码 {pageNumber} 超出 1..{pageCount}");
            }

            if (!document.TryGetPageSize(pageNumber - 1, out var widthPoints, out var heightPoints))
            {
                throw new PdfRasterException("PDF_UNREADABLE", $"读取第 {pageNumber} 页尺寸失败");
            }

            (width, height) = RasterGeometry.PixelSize(widthPoints, heightPoints, dpi);
            rawBytes = (long)width * height * 4;
            using var page = PdfiumPageHandle.Load(document, pageNumber - 1);
            using var surface = new PdfiumBgraSurface(width, height);
            surface.Render(page.Handle, rotate180 ? 180 : 0);
            PngWriter.WriteBgraAsPng(fullOutput, surface.Pixels, width, height);
        }
        catch (PdfRasterException)
        {
            throw;
        }
        catch (PdfiumOpenException exception)
        {
            throw new PdfRasterException("PDF_UNREADABLE", $"渲染失败：{exception.Message}", exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PdfRasterException("OUTPUT_WRITE_FAILED", $"PNG 写盘失败：{exception.Message}", exception);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new PdfRasterException("PDF_UNREADABLE", $"渲染失败：{exception.Message}", exception);
        }

        stopwatch.Stop();
        long pngBytes;
        try
        {
            pngBytes = new FileInfo(fullOutput).Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PdfRasterException("OUTPUT_WRITE_FAILED", $"PNG 写盘失败：{exception.Message}", exception);
        }

        return new RasterPageInfo(
            pdfPath,
            pageNumber,
            pageCount,
            width,
            height,
            (int)dpi,
            rawBytes,
            stopwatch.ElapsedMilliseconds,
            pngBytes);
    }

    /// <summary>
    /// 连续渲染多页到目录（文件名 <c>page-0001.png</c> 起）。逐页调用 <see cref="RenderPageToPng"/>，
    /// 因此峰值内存仍是「一页」。dry-run / 页序核对用。
    /// </summary>
    public static IReadOnlyList<RasterPageInfo> RenderPagesToDirectory(
        string pdfPath,
        IEnumerable<int> pageNumbers,
        double dpi,
        string outputDirectory)
    {
        ArgumentNullException.ThrowIfNull(pageNumbers);
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("outputDirectory 不能为空", nameof(outputDirectory));
        }

        Directory.CreateDirectory(outputDirectory);
        var results = new List<RasterPageInfo>();
        foreach (var pageNumber in pageNumbers)
        {
            var outputPath = Path.Combine(
                outputDirectory,
                $"page-{pageNumber:D4}.png");
            results.Add(RenderPageToPng(pdfPath, pageNumber, dpi, outputPath));
        }

        return results;
    }

    /// <summary>
    /// 检测 PDF 末尾连续空白页数量（用于「排除末尾空白页」）：
    /// 从最后一页向前按低分辨率（默认 36 DPI）逐页光栅化并立即释放（硬规矩 4），
    /// 若深色像素（灰度 &lt; 245）占比 ≤ <paramref name="inkRatioThreshold"/> 判为空白页；
    /// 至少保留第 1 页（不会返回等于总页数的值）。
    /// </summary>
    public static int DetectTrailingBlankPages(string pdfPath, double dpi = 36, double inkRatioThreshold = 0.0005)
    {
        EnsurePdfExists(pdfPath);
        try
        {
            using var document = PdfiumHandle.Open(pdfPath);
            var total = document.PageCount;
            if (total <= 1) return 0;

            var trailing = 0;
            for (var index = total - 1; index >= 1; index--)
            {
                if (!document.TryGetPageSize(index, out var widthPt, out var heightPt)) break;
                var (width, height) = RasterGeometry.PixelSize(widthPt, heightPt, dpi);
                if (width <= 0 || height <= 0) break;

                using var page = PdfiumPageHandle.Load(document, index);
                using var surface = new PdfiumBgraSurface(width, height);
                surface.Render(page.Handle, 0);

                var pixels = surface.Pixels;
                var stride = width * 4;
                long darkPixels = 0;
                var totalPixels = (long)width * height;
                var maxDarkAllowed = (long)Math.Floor(totalPixels * Math.Max(0, inkRatioThreshold));
                for (var y = 0; y < height; y++)
                {
                    var rowOffset = y * stride;
                    for (var x = 0; x < stride; x += 4)
                    {
                        var p = rowOffset + x;
                        if (p + 2 >= pixels.Length) break;
                        // BGRA：简单亮度判断（任意通道 < 245 视为有墨迹）
                        if (pixels[p] < 245 || pixels[p + 1] < 245 || pixels[p + 2] < 245)
                        {
                            darkPixels++;
                        }
                    }

                    if (darkPixels > maxDarkAllowed) break;
                }

                if (darkPixels <= maxDarkAllowed)
                {
                    trailing++;
                }
                else
                {
                    break;
                }
            }

            return trailing;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return 0;
        }
    }

    private static void EnsurePdfExists(string pdfPath)
    {
        if (string.IsNullOrWhiteSpace(pdfPath))
        {
            throw new PdfRasterException("PDF_NOT_FOUND", "pdfPath 不能为空");
        }

        if (!File.Exists(pdfPath))
        {
            throw new PdfRasterException("PDF_NOT_FOUND", $"PDF 不存在：{pdfPath}");
        }
    }
}
