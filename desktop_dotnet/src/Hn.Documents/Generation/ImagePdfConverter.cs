using System.Security;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace Hn.Documents.Generation;

/// <summary>图片转 PDF 选项（长度单位为 PDF 点，1 英寸 = 72 点）。</summary>
public sealed record ImageToPdfOptions
{
    /// <summary>默认页边距 10 毫米（约 28.35 点），与 Python 图片转 PDF 的默认边距一致。</summary>
    public const double DefaultMargin = 10 * 72 / 25.4;

    /// <summary>
    /// 页面方向：<c>"auto"</c>（默认，按应用 EXIF 后的显示宽高决定：宽 &gt; 高横版，否则竖版）|
    /// <c>"landscape"</c>（强制 A4 横版）| <c>"portrait"</c>（强制 A4 竖版）。
    /// 比较前会 trim 并转小写；null、空白或未知值按 <c>auto</c> 处理，与 Python <c>get_image_info</c> 一致。
    /// 无论主动指定还是 auto，EXIF 像素摆正始终生效；显式方向只决定页面方向（内容等比缩放居中，不裁剪不拉伸）。
    /// </summary>
    public string? Orientation { get; init; } = "auto";

    /// <summary>A4 四边统一页边距（点）；默认 10 毫米（约 28.35 点），0 表示无页边距。必须为非负有限数。</summary>
    public double Margin { get; init; } = DefaultMargin;

    /// <summary>
    /// 图片小于版心时是否放大铺满。默认 <c>false</c>：只缩小不放大（与 Python
    /// <c>_convert_image_to_pdf</c> 的 <c>min(..., 1.0)</c> 一致）。
    /// </summary>
    public bool AllowUpscale { get; init; }

    /// <summary>
    /// 允许的最大源图像像素数（原始宽×高，应用 EXIF 旋转前）；默认 50,000,000，与 Python 一致。
    /// 设为 0 或负数表示不限制。
    /// </summary>
    public long MaxImagePixels { get; init; } = 50_000_000;
}

/// <summary>
/// 图片转 PDF 结果。所有失败（参数/路径/格式/损坏/输出写入/取消）均返回 <see cref="Ok"/> = false、
/// 可读的 <see cref="Error"/> 与（如有）<see cref="Failure"/>，不向调用方抛异常。
/// </summary>
/// <param name="Ok">是否成功生成并写出 PDF。</param>
/// <param name="Error">失败原因；成功时为 null。</param>
/// <param name="OutputPath">成功时的输出 PDF 绝对路径；失败时为 null。</param>
/// <param name="PageCount">成功时的 PDF 页数（恒为 1）；失败时为 0。</param>
/// <param name="Orientation">成功时的页面方向：<c>"landscape"</c> 或 <c>"portrait"</c>；失败时为 null。</param>
/// <param name="Failure">导致失败的非预期异常（参数/路径/格式识别类失败可为 null）。</param>
public sealed record ImageToPdfResult(
    bool Ok,
    string? Error,
    string? OutputPath,
    int PageCount,
    string? Orientation,
    Exception? Failure = null)
{
    /// <summary>构造失败结果。</summary>
    public static ImageToPdfResult Fail(string error, Exception? failure = null)
        => new(false, error, null, 0, null, failure);
}

/// <summary>
/// 图片 → PDF（PDFsharp 6.2.0，无外部程序）：一张图片一页 A4，PNG / JPEG / BMP。
///
/// 口径对齐 Python <c>converter._convert_image_to_pdf</c> / <c>pdf_printer.get_image_info</c>：
/// <list type="bullet">
/// <item>先读取 JPEG APP1 EXIF Orientation（1..8，纯 C# 解析）并在绘制时实际摆正像素；5/6/7/8 交换显示宽高；</item>
/// <item>页面方向：<c>auto</c>（或未知值）按摆正后的显示宽高判断，宽 &gt; 高为横版，否则竖版（正方形按竖版）；
/// 显式 <c>landscape</c> / <c>portrait</c> 强制页面方向，内容仍等比缩放居中、不裁剪不拉伸；</item>
/// <item>A4 595.276×841.89 点，默认四边 10 毫米边距；图片只缩小不放大（可用 <see cref="ImageToPdfOptions.AllowUpscale"/> 打开放大）；</item>
/// <item>只读源图片；输出先写同目录唯一临时文件，成功后原子替换，失败不留临时文件也不破坏已有输出；</item>
/// <item>支持格式：PNG、JPEG/JPG、BMP（PDFsharp 6.2.0 内置解码器；GIF/TIFF/WebP 等返回可读失败）。</item>
/// </list>
///
/// 失败统一返回 <see cref="ImageToPdfResult.Ok"/> = false（包括取消与明显非法参数），不抛异常。
/// 取消由 <see cref="CancellationToken"/> 协作检查（入口、解码后、写出前）；取消时返回失败且不留下输出文件。
/// 无共享可变状态：每次调用独立文档与唯一临时文件名，可并发调用。
/// 已知限制：只解析 JPEG APP1 EXIF（PNG eXIf 等不应用）；EXIF 仅支持 Orientation 1..8 的 IFD0 标准位置；
/// 每张图只取单帧（GIF/TIFF 不受支持）；带透明通道的 PNG 由 PDFsharp 以软蒙版绘制，不额外合成白底。
/// </summary>
public static class ImagePdfConverter
{
    private const double A4Width = 595.276;
    private const double A4Height = 841.89;

    /// <summary>
    /// 将单张图片转换为单页 A4 PDF。所有错误（空/非法/不存在路径、非图片、损坏、不支持的格式、选项非法、
    /// 取消、写出失败）均返回 <see cref="ImageToPdfResult.Ok"/> = false 与可读 <see cref="ImageToPdfResult.Error"/>，不抛异常。
    /// 源文件只读不修改；输出路径不能与源图片相同。
    /// </summary>
    /// <param name="imagePath">源图片路径（PNG / JPEG / BMP）。</param>
    /// <param name="outputPdfPath">输出 PDF 路径；父目录不存在会自动创建。</param>
    /// <param name="options">方向、边距、放大与像素上限选项；null 使用默认值。</param>
    /// <param name="ct">取消令牌；已取消时返回失败且不产生输出。</param>
    public static ImageToPdfResult Convert(
        string imagePath,
        string outputPdfPath,
        ImageToPdfOptions? options = null,
        CancellationToken ct = default)
    {
        var opt = options ?? new ImageToPdfOptions();
        if (!IsNonNegativeFinite(opt.Margin))
        {
            return ImageToPdfResult.Fail("图片转 PDF 的页边距必须为非负有限数");
        }

        if (ct.IsCancellationRequested)
        {
            return ImageToPdfResult.Fail("图片转 PDF 已取消");
        }

        if (!TryResolveInputPath(imagePath, out var fullInputPath, out var inputError))
        {
            return ImageToPdfResult.Fail(inputError);
        }

        if (!TryResolveOutputPath(outputPdfPath, out var fullOutputPath, out var outputError))
        {
            return ImageToPdfResult.Fail(outputError);
        }

        if (string.Equals(fullInputPath, fullOutputPath, StringComparison.OrdinalIgnoreCase))
        {
            return ImageToPdfResult.Fail("输出 PDF 路径不能与源图片路径相同（转换只读源图片）");
        }

        byte[] imageBytes;
        try
        {
            imageBytes = File.ReadAllBytes(fullInputPath);
        }
        catch (Exception ex) when (IsFileIoException(ex))
        {
            return ImageToPdfResult.Fail($"读取图片失败：{ex.GetType().Name}: {ex.Message}", ex);
        }

        if (imageBytes.Length == 0)
        {
            return ImageToPdfResult.Fail($"图片文件为空：{fullInputPath}");
        }

        var format = DetectFormat(imageBytes);
        if (format is not (ImageFormat.Png or ImageFormat.Jpeg or ImageFormat.Bmp))
        {
            var detail = format == ImageFormat.Unknown
                ? "无法识别文件头（不是受支持的图片文件）"
                : $"{format} 格式不受支持（当前仅支持 PNG、JPEG/JPG、BMP）";
            return ImageToPdfResult.Fail($"不支持的图片格式：{detail}：{fullInputPath}");
        }

        if (ct.IsCancellationRequested)
        {
            return ImageToPdfResult.Fail("图片转 PDF 已取消");
        }

        var exifOrientation = format == ImageFormat.Jpeg
            ? JpegExifOrientationReader.ReadOrientation(imageBytes)
            : JpegExifOrientationReader.Normal;
        var requestedOrientation = NormalizeOrientation(opt.Orientation);

        using var imageStream = new MemoryStream(imageBytes, writable: false);
        XImage? image = null;
        try
        {
            try
            {
                image = XImage.FromStream(imageStream);
            }
            catch (Exception ex)
            {
                return ImageToPdfResult.Fail(
                    $"无法解码图片（文件损坏或格式不受支持）：{ex.GetType().Name}: {ex.Message}", ex);
            }

            int rawWidth;
            int rawHeight;
            try
            {
                rawWidth = image.PixelWidth;
                rawHeight = image.PixelHeight;
            }
            catch (Exception ex)
            {
                return ImageToPdfResult.Fail($"读取图片尺寸失败：{ex.GetType().Name}: {ex.Message}", ex);
            }

            if (rawWidth <= 0 || rawHeight <= 0)
            {
                return ImageToPdfResult.Fail($"图片尺寸无效（宽高必须大于 0）：{rawWidth}×{rawHeight}");
            }

            var pixelCount = (long)rawWidth * rawHeight;
            if (opt.MaxImagePixels > 0 && pixelCount > opt.MaxImagePixels)
            {
                return ImageToPdfResult.Fail(
                    $"图片分辨率过大（{rawWidth}×{rawHeight} = {pixelCount:N0} 像素，上限 {opt.MaxImagePixels:N0} 像素），无法转换：{fullInputPath}");
            }

            var swapAxes = exifOrientation is >= 5 and <= 8;
            var displayWidth = swapAxes ? rawHeight : rawWidth;
            var displayHeight = swapAxes ? rawWidth : rawHeight;
            var orientation = requestedOrientation == "auto"
                ? (displayWidth > displayHeight ? "landscape" : "portrait")
                : requestedOrientation;

            // auto 与显式强制方向共用页面尺寸表；显式方向只改变页面方向，不改变图片摆正结果。
            var landscapePage = orientation == "landscape";
            var pageWidth = landscapePage ? A4Height : A4Width;
            var pageHeight = landscapePage ? A4Width : A4Height;

            var contentWidth = pageWidth - 2 * opt.Margin;
            var contentHeight = pageHeight - 2 * opt.Margin;
            if (!(contentWidth > 0) || !(contentHeight > 0))
            {
                return ImageToPdfResult.Fail(
                    $"页边距过大：页面 {pageWidth:0.##}×{pageHeight:0.##} 点，边距 {opt.Margin:0.##} 点");
            }

            var scale = Math.Min(contentWidth / displayWidth, contentHeight / displayHeight);
            if (!opt.AllowUpscale)
            {
                scale = Math.Min(scale, 1.0);
            }

            if (!double.IsFinite(scale) || scale <= 0)
            {
                return ImageToPdfResult.Fail("无法计算图片缩放比例");
            }

            var drawWidth = displayWidth * scale;
            var drawHeight = displayHeight * scale;
            var left = (pageWidth - drawWidth) / 2;
            var top = (pageHeight - drawHeight) / 2;
            var scaleX = drawWidth / displayWidth;
            var scaleY = drawHeight / displayHeight;
            var matrix = BuildOrientationMatrix(
                exifOrientation, scaleX, scaleY, left, top, drawWidth, drawHeight);

            if (!TryCreateOutputDirectory(fullOutputPath, out var directoryError))
            {
                return ImageToPdfResult.Fail(directoryError);
            }

            var tempPath = fullOutputPath + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                if (ct.IsCancellationRequested)
                {
                    return ImageToPdfResult.Fail("图片转 PDF 已取消");
                }

                using var document = new PdfDocument();
                var page = document.AddPage();
                page.Width = XUnit.FromPoint(pageWidth);
                page.Height = XUnit.FromPoint(pageHeight);

                using (var gfx = XGraphics.FromPdfPage(page))
                {
                    var state = gfx.Save();
                    try
                    {
                        gfx.MultiplyTransform(matrix, XMatrixOrder.Prepend);
                        gfx.DrawImage(image, 0, 0, rawWidth, rawHeight);
                    }
                    finally
                    {
                        gfx.Restore(state);
                    }
                }

                document.Save(tempPath);
                if (ct.IsCancellationRequested)
                {
                    return ImageToPdfResult.Fail("图片转 PDF 已取消");
                }

                File.Move(tempPath, fullOutputPath, overwrite: true);
                return new ImageToPdfResult(true, null, fullOutputPath, 1, orientation);
            }
            catch (Exception ex)
            {
                return ImageToPdfResult.Fail($"生成图片 PDF 失败（{ex.GetType().Name}）：{ex.Message}", ex);
            }
            finally
            {
                TryDeleteFile(tempPath);
            }
        }
        finally
        {
            image?.Dispose();
        }
    }

    private static string NormalizeOrientation(string? orientation)
    {
        var normalized = orientation?.Trim().ToLowerInvariant();
        return normalized is "landscape" or "portrait" ? normalized : "auto";
    }

    /// <summary>
    /// 计算“原始像素坐标 (u,v) → 页面坐标 (X,Y)”的仿射矩阵，按 EXIF Orientation 1..8 实际旋转/翻转像素。
    /// XMatrix 约定：X = M11*u + M21*v + OffsetX；Y = M12*u + M22*v + OffsetY（PDFsharp 页面坐标原点左上、Y 向下）。
    /// 连续坐标下映射（[0,W]×[0,H] → [0,Dw]×[0,Dh]）：
    /// 1:(u,v) 2:(W-u,v) 3:(W-u,H-v) 4:(u,H-v) 5:(v,u) 6:(H-v,u) 7:(H-v,W-u) 8:(v,W-u)。
    /// </summary>
    private static XMatrix BuildOrientationMatrix(
        int orientation,
        double scaleX,
        double scaleY,
        double left,
        double top,
        double drawWidth,
        double drawHeight)
    {
        return orientation switch
        {
            2 => new XMatrix(-scaleX, 0, 0, scaleY, left + drawWidth, top),
            3 => new XMatrix(-scaleX, 0, 0, -scaleY, left + drawWidth, top + drawHeight),
            4 => new XMatrix(scaleX, 0, 0, -scaleY, left, top + drawHeight),
            5 => new XMatrix(0, scaleY, scaleX, 0, left, top),
            6 => new XMatrix(0, scaleY, -scaleX, 0, left + drawWidth, top),
            7 => new XMatrix(0, -scaleY, -scaleX, 0, left + drawWidth, top + drawHeight),
            8 => new XMatrix(0, -scaleY, scaleX, 0, left, top + drawHeight),
            _ => new XMatrix(scaleX, 0, 0, scaleY, left, top),
        };
    }

    private enum ImageFormat
    {
        Unknown,
        Png,
        Jpeg,
        Bmp,
        Gif,
        Tiff,
    }

    private static ImageFormat DetectFormat(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8
            && data[0] == 0x89
            && data[1] == 0x50
            && data[2] == 0x4E
            && data[3] == 0x47
            && data[4] == 0x0D
            && data[5] == 0x0A
            && data[6] == 0x1A
            && data[7] == 0x0A)
        {
            return ImageFormat.Png;
        }

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return ImageFormat.Jpeg;
        }

        if (data.Length >= 2 && data[0] == (byte)'B' && data[1] == (byte)'M')
        {
            return ImageFormat.Bmp;
        }

        if (data.Length >= 6
            && ((data[..6].SequenceEqual("GIF87a"u8)) || data[..6].SequenceEqual("GIF89a"u8)))
        {
            return ImageFormat.Gif;
        }

        if (data.Length >= 4
            && ((data[0] == (byte)'I' && data[1] == (byte)'I' && data[2] == 42 && data[3] == 0)
                || (data[0] == (byte)'M' && data[1] == (byte)'M' && data[2] == 0 && data[3] == 42)))
        {
            return ImageFormat.Tiff;
        }

        return ImageFormat.Unknown;
    }

    private static bool TryResolveInputPath(string? imagePath, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            error = "图片路径为空";
            return false;
        }

        try
        {
            fullPath = Path.GetFullPath(imagePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                                       or SecurityException)
        {
            error = $"图片路径无效：{ex.GetType().Name}: {ex.Message}";
            return false;
        }

        if (Directory.Exists(fullPath))
        {
            error = $"图片路径是目录而不是文件：{fullPath}";
            return false;
        }

        if (!File.Exists(fullPath))
        {
            error = $"图片文件不存在：{fullPath}";
            return false;
        }

        return true;
    }

    private static bool TryResolveOutputPath(string? outputPdfPath, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(outputPdfPath))
        {
            error = "输出 PDF 路径为空";
            return false;
        }

        try
        {
            fullPath = Path.GetFullPath(outputPdfPath);
            if (Directory.Exists(fullPath))
            {
                error = $"输出路径是目录：{fullPath}";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                                       or IOException or UnauthorizedAccessException or SecurityException)
        {
            error = $"无法准备输出路径：{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static bool TryCreateOutputDirectory(string fullOutputPath, out string error)
    {
        error = string.Empty;
        try
        {
            var directory = Path.GetDirectoryName(fullOutputPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                                       or IOException or UnauthorizedAccessException or SecurityException)
        {
            error = $"无法创建输出目录：{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static bool IsNonNegativeFinite(double value) => double.IsFinite(value) && value >= 0;

    private static bool IsFileIoException(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or SecurityException;

    private static void TryDeleteFile(string path)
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
            // 清理临时文件失败不覆盖主流程的错误/结果。
        }
    }
}
