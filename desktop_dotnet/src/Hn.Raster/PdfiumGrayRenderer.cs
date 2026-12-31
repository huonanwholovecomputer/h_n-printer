using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Hn.Raster;

/// <summary>页对象摘要（FPDFPage_CountObjects/Obj_*）；列语义对齐 Python <c>pdf_printer._page_needs_dither</c>。</summary>
public sealed record PageObjectSummary(
    int Count,
    int TextCount,
    int PathCount,
    int ImageCount,
    int ShadingCount,
    int FormCount,
    int HairlineZeroWidthStrokes,
    bool NonBlackText,
    bool NonBlackFill,
    bool NonBlackStroke,
    bool NeedsDither);

/// <summary>
/// 原生 pdfium.dll 文档（P1-02b）：可重复逐页渲染，ClosePage 每页即释放，不持页面句柄。
/// </summary>
public sealed class PdfiumGrayDocument : IDisposable
{
    private readonly PdfiumHandle _document;

    public int PageCount => _document.PageCount;

    public PdfiumGrayDocument(string path)
    {
        _document = PdfiumHandle.Open(path);
    }

    /// <summary>把第 zeroBasedIndex 页渲染到复用灰度表面；返回渲染毫秒。rotationDegrees 仅接受 0/90/180/270。</summary>
    public long RenderPage(int zeroBasedIndex, PdfiumGraySurface surface, int rotationDegrees = 0)
    {
        ArgumentNullException.ThrowIfNull(surface);
        if (rotationDegrees is not (0 or 90 or 180 or 270))
        {
            throw new ArgumentOutOfRangeException(nameof(rotationDegrees), "旋转只允许 0/90/180/270");
        }

        using var page = PdfiumPageHandle.Load(_document, zeroBasedIndex);
        var sw = Stopwatch.StartNew();
        surface.Render(page.Handle, rotationDegrees);
        sw.Stop();
        return sw.ElapsedMilliseconds;
    }

    /// <summary>彩色/BGRA 表面渲染（彩色机路径；同样每页即开即关）。</summary>
    public long RenderPage(int zeroBasedIndex, PdfiumBgraSurface surface, int rotationDegrees = 0)
    {
        ArgumentNullException.ThrowIfNull(surface);
        if (rotationDegrees is not (0 or 90 or 180 or 270))
        {
            throw new ArgumentOutOfRangeException(nameof(rotationDegrees), "旋转只允许 0/90/180/270");
        }

        using var page = PdfiumPageHandle.Load(_document, zeroBasedIndex);
        var sw = Stopwatch.StartNew();
        surface.Render(page.Handle, rotationDegrees);
        sw.Stop();
        return sw.ElapsedMilliseconds;
    }

    public bool TryGetPageSize(int zeroBasedIndex, out float width, out float height) =>
        _document.TryGetPageSize(zeroBasedIndex, out width, out height);

    /// <summary>原生对象扫描（不渲染）：图片/非黑文字/非黑填充或描边/Shading ⇒ 整页应抖动。</summary>
    public PageObjectSummary InspectObjects(int zeroBasedIndex)
    {
        using var page = PdfiumPageHandle.Load(_document, zeroBasedIndex);
        lock (PdfiumRuntime.SyncRoot)
        {
            return InspectObjectsCore(page.Handle);
        }
    }

    /// <summary>抽取该页文本（含 Form XObject 内文本；用于 N-up 选页/矢量保真断言）。</summary>
    public string ExtractPageText(int zeroBasedIndex)
    {
        using var page = PdfiumPageHandle.Load(_document, zeroBasedIndex);
        lock (PdfiumRuntime.SyncRoot)
        {
            var textPage = PdfiumNative.FPDFText_LoadPage(page.Handle);
            if (textPage == IntPtr.Zero)
            {
                return string.Empty;
            }

            try
            {
                var count = PdfiumNative.FPDFText_CountChars(textPage);
                if (count <= 0)
                {
                    return string.Empty;
                }

                var buffer = new ushort[count + 2];
                int written;
                unsafe
                {
                    fixed (ushort* ptr = buffer)
                    {
                        written = PdfiumNative.FPDFText_GetText(textPage, 0, count, (IntPtr)ptr);
                    }
                }

                var length = Math.Min(count, Math.Max(0, written - 1));
                if (length <= 0)
                {
                    return string.Empty;
                }

                var chars = new char[length];
                for (var i = 0; i < length; i++)
                {
                    chars[i] = (char)buffer[i];
                }

                return new string(chars);
            }
            finally
            {
                PdfiumNative.FPDFText_ClosePage(textPage);
            }
        }
    }

    private sealed class ObjectAccumulator
    {
        public int Text;
        public int Path;
        public int Image;
        public int Shading;
        public int Form;
        public int Hairline;
        public bool NonBlackText;
        public bool NonBlackFill;
        public bool NonBlackStroke;
    }

    private static PageObjectSummary InspectObjectsCore(IntPtr handle)
    {
        var count = PdfiumNative.FPDFPage_CountObjects(handle);
        var acc = new ObjectAccumulator();
        for (var i = 0; i < count; i++)
        {
            AccumulateObject(PdfiumNative.FPDFPage_GetObject(handle, i), acc, depth: 0);
        }

        return new PageObjectSummary(
            count,
            acc.Text,
            acc.Path,
            acc.Image,
            acc.Shading,
            acc.Form,
            acc.Hairline,
            acc.NonBlackText,
            acc.NonBlackFill,
            acc.NonBlackStroke,
            acc.Image > 0 || (acc.Text > 0 && acc.NonBlackText) || acc.NonBlackFill || acc.NonBlackStroke || acc.Shading > 0);
    }

    private static void AccumulateObject(IntPtr obj, ObjectAccumulator acc, int depth)
    {
        if (obj == IntPtr.Zero || depth > 32)
        {
            return;
        }

        switch (PdfiumNative.FPDFPageObj_GetType(obj))
        {
            case 1: // FPDF_PAGEOBJ_TEXT
                acc.Text++;
                if (PdfiumNative.FPDFPageObj_GetFillColor(obj, out var tr, out var tg, out var tb, out var ta) != 0
                    && IsVisibleInk(tr, tg, tb, ta) && !IsBlackish(tr, tg, tb))
                {
                    acc.NonBlackText = true;
                }

                break;
            case 2: // FPDF_PAGEOBJ_PATH
                acc.Path++;
                if (PdfiumNative.FPDFPageObj_GetFillColor(obj, out var fr, out var fg, out var fb, out var fa) != 0
                    && IsVisibleInk(fr, fg, fb, fa) && !IsBlackish(fr, fg, fb))
                {
                    acc.NonBlackFill = true;
                }

                if (PdfiumNative.FPDFPageObj_GetStrokeColor(obj, out var sr, out var sg, out var sb, out var sa) != 0)
                {
                    if (IsVisibleInk(sr, sg, sb, sa) && !IsBlackish(sr, sg, sb))
                    {
                        acc.NonBlackStroke = true;
                    }

                    if (PdfiumNative.FPDFPageObj_GetStrokeWidth(obj, out var strokeWidth) != 0 && strokeWidth <= 0.0001f)
                    {
                        acc.Hairline++;
                    }
                }

                break;
            case 3: // FPDF_PAGEOBJ_IMAGE
                acc.Image++;
                break;
            case 4: // FPDF_PAGEOBJ_SHADING
                acc.Shading++;
                break;
            case 5: // FPDF_PAGEOBJ_FORM：递归扫描 Form XObject 内部对象（图片/灰底纹/非黑文字）
                acc.Form++;
                var childCount = PdfiumNative.FPDFFormObj_CountObjects(obj);
                for (var childIndex = 0; childIndex < childCount; childIndex++)
                {
                    AccumulateObject(PdfiumNative.FPDFFormObj_GetObject(obj, childIndex), acc, depth + 1);
                }

                break;
        }
    }

    private static bool IsBlackish(uint r, uint g, uint b) => r <= 5 && g <= 5 && b <= 5;

    /// <summary>透明（alpha=0）或纯白（≥250）不是可见的非黑墨迹：白底/透明填充不得误触发整页抖动。</summary>
    private static bool IsVisibleInk(uint r, uint g, uint b, uint a) =>
        a != 0 && !(r >= 250 && g >= 250 && b >= 250);

    public void Dispose() => _document.Dispose();
}

/// <summary>
/// 可复用 8bit 灰度表面（P1-02b）：像素缓冲是 NativeMemory 非托管块，FPDFBitmap_CreateEx(Gray=1)
/// 直接写入，不经过托管 byte[]（600dpi A4 约 33.18 MiB，零 LOH、逐页复用、不持位图）。
/// </summary>
public sealed unsafe class PdfiumGraySurface : IDisposable
{
    public const int MonoThreshold = 136;
    private const int FpdfBitmapGray = 1;

    private byte* _buffer;
    private IntPtr _bitmap;

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public int BufferBytes => Stride * Height;
    public ReadOnlySpan<byte> Pixels => new(_buffer, Stride * Height);

    public PdfiumGraySurface(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"灰度表面尺寸必须为正：{width}×{height}");
        }

        Width = width;
        Height = height;
        Stride = (width + 3) & ~3; // 4 字节对齐
        _buffer = (byte*)NativeMemory.Alloc((nuint)((long)Stride * height));
        lock (PdfiumRuntime.SyncRoot)
        {
            _bitmap = PdfiumNative.FPDFBitmap_CreateEx(width, height, FpdfBitmapGray, (IntPtr)_buffer, Stride);
        }
        if (_bitmap == IntPtr.Zero)
        {
            NativeMemory.Free(_buffer);
            _buffer = null;
            throw new PdfiumOpenException((PdfiumError)PdfiumNative.FPDF_GetLastError(), "FPDFBitmap_CreateEx(Gray) 失败");
        }
    }

    public byte this[int x, int y] => _buffer[(long)y * Stride + x];

    public void Render(IntPtr pageHandle, int rotationDegrees = 0)
    {
        if (_bitmap == IntPtr.Zero || _buffer == null)
        {
            throw new ObjectDisposedException(nameof(PdfiumGraySurface));
        }

        lock (PdfiumRuntime.SyncRoot)
        {
            NativeMemory.Fill(_buffer, (nuint)Stride * (nuint)Height, 0xFF); // 先铺白（空白占位/透明边缘）
            // PDFium 原始 API 的 rotate 是 90° 的倍数（0/1/2/3），不是角度；换算后 1=90°、2=180°、3=270°。
            PdfiumNative.FPDF_RenderPageBitmap(_bitmap, pageHandle, 0, 0, Width, Height, rotationDegrees / 90, PdfiumNative.PrintRenderFlags);
        }
    }

    public byte* BufferPointer => _buffer;
    public IntPtr BufferAddress => (IntPtr)_buffer;

    public long[] Histogram() => HistogramCore(0, 0, Width, Height);

    public long[] HistogramCore(int left, int top, int right, int bottom)
    {
        var hist = new long[256];
        var (l, t, r, b) = NormalizeBox(left, top, right, bottom);
        if (r <= l || b <= t)
        {
            return hist;
        }

        for (var y = t; y < b; y++)
        {
            var row = _buffer + (long)y * Stride;
            for (var x = l; x < r; x++)
            {
                hist[row[x]]++;
            }
        }

        return hist;
    }

    public int CoverageMilli() => CoverageMilliCore(0, 0, Width, Height);

    /// <summary>墨量覆盖率（0..1000 千分比）：Σ(255-gray)/(255*total)；空/非法盒返回 0（口径同 ink_coverage.coverage_milli）。</summary>
    public int CoverageMilliCore(int left, int top, int right, int bottom)
    {
        var (l, t, r, b) = NormalizeBox(left, top, right, bottom);
        if (r <= l || b <= t)
        {
            return 0;
        }

        long total = 0;
        long ink = 0;
        for (var y = t; y < b; y++)
        {
            var row = _buffer + (long)y * Stride;
            for (var x = l; x < r; x++)
            {
                total++;
                ink += 255 - row[x];
            }
        }

        if (total <= 0)
        {
            return 0;
        }

        return (int)Math.Clamp(Math.Round(ink * 1000.0 / (255.0 * total), MidpointRounding.ToEven), 0, 1000);
    }

    public long CountHardThresholdBlack(int threshold = MonoThreshold) => CountBlackRegion(threshold, 0, 0, Width, Height, null, 0, false).BlackCount;

    public long CountDitheredBlack(int threshold = 128) => CountBlackRegion(threshold, 0, 0, Width, Height, null, 0, true).BlackCount;

    public static int Mono1Stride(int width) => ((width + 31) / 32) * 4;

    /// <summary>硬阈值：gray&lt;136 判黑；打包 1bit（MSB first，1=白 0=黑，行按 4 字节对齐）。返回黑像素数。</summary>
    public long QuantizeHardToMono1(Span<byte> destination, int threshold = MonoThreshold)
    {
        var stride = Mono1Stride(Width);
        if (destination.Length < stride * Height)
        {
            throw new ArgumentException($"1bit 目标缓冲太小：需要 {stride * Height} 字节", nameof(destination));
        }

        fixed (byte* output = destination)
        {
            return CountBlackRegion(threshold, 0, 0, Width, Height, output, stride, false).BlackCount;
        }
    }

    /// <summary>Floyd–Steinberg（与 Python PIL convert("1") 同算法方向），打包 1bit。返回黑像素数。</summary>
    public long QuantizeDitherToMono1(Span<byte> destination, int threshold = 128)
    {
        var stride = Mono1Stride(Width);
        if (destination.Length < stride * Height)
        {
            throw new ArgumentException($"1bit 目标缓冲太小：需要 {stride * Height} 字节", nameof(destination));
        }

        fixed (byte* output = destination)
        {
            return CountBlackRegion(threshold, 0, 0, Width, Height, output, stride, true).BlackCount;
        }
    }

    /// <summary>直接量化到非托管 1bit 缓冲（真实打印路径，不分配托管大数组）；返回黑像素数。</summary>
    public unsafe long QuantizeHardToMono1(byte* destination, int destinationStride, int threshold = MonoThreshold) =>
        CountBlackRegionChecked(threshold, destination, destinationStride, false).BlackCount;

    /// <summary>抖动直接量化到非托管 1bit 缓冲；返回黑像素数。</summary>
    public unsafe long QuantizeDitherToMono1(byte* destination, int destinationStride, int threshold = 128) =>
        CountBlackRegionChecked(threshold, destination, destinationStride, true).BlackCount;

    public long QuantizeHardToMono1(IntPtr destination, int destinationStride, int threshold = MonoThreshold)
    {
        unsafe
        {
            return QuantizeHardToMono1((byte*)destination, destinationStride, threshold);
        }
    }

    public long QuantizeDitherToMono1(IntPtr destination, int destinationStride, int threshold = 128)
    {
        unsafe
        {
            return QuantizeDitherToMono1((byte*)destination, destinationStride, threshold);
        }
    }

    private unsafe (long BlackCount, int? LastRowStepGap) CountBlackRegionChecked(int threshold, byte* destination, int destinationStride, bool dither)
    {
        if (destination == null)
        {
            throw new ArgumentNullException(nameof(destination));
        }

        var required = Mono1Stride(Width);
        if (destinationStride < required)
        {
            throw new ArgumentOutOfRangeException(nameof(destinationStride), $"1bit 行距至少 {required} 字节，收到 {destinationStride}");
        }

        return CountBlackRegion(threshold, 0, 0, Width, Height, destination, destinationStride, dither);
    }

    private unsafe (long BlackCount, int? LastRowStepGap) CountBlackRegion(
        int threshold, int left, int top, int right, int bottom, byte* output, int outputStride, bool dither)
    {
        long black = 0;
        if (output is not null)
        {
            for (var row = 0; row < Height; row++)
            {
                NativeMemory.Fill(output + (long)row * outputStride, (nuint)outputStride, 0xFF);
            }
        }

        if (!dither)
        {
            for (var y = 0; y < Height; y++)
            {
                var row = _buffer + (long)y * Stride;
                for (var x = 0; x < Width; x++)
                {
                    var isBlack = row[x] < threshold;
                    if (isBlack) black++;
                    if (output is not null)
                    {
                        var byteIndex = (long)y * outputStride + (x >> 3);
                        var mask = (byte)(0x80 >> (x & 7));
                        if (isBlack) output[byteIndex] &= (byte)~mask;
                        else output[byteIndex] |= mask;
                    }
                }
            }

            return (black, null);
        }

        // 流式 Floyd–Steinberg：仅两行 int 误差缓冲（2×width×4B，非整页 int 副本）。
        var curr = (int*)NativeMemory.Alloc((nuint)((long)Width * sizeof(int)));
        var next = (int*)NativeMemory.Alloc((nuint)((long)Width * sizeof(int)));
        try
        {
            NativeMemory.Clear(next, (nuint)((long)Width * sizeof(int)));
            for (var y = 0; y < Height; y++)
            {
                var row = _buffer + (long)y * Stride;
                for (var x = 0; x < Width; x++)
                {
                    curr[x] = row[x] + next[x];
                }

                NativeMemory.Clear(next, (nuint)((long)Width * sizeof(int)));
                for (var x = 0; x < Width; x++)
                {
                    var old = curr[x];
                    var newValue = old < threshold ? 0 : 255;
                    var isBlack = newValue == 0;
                    if (isBlack) black++;
                    if (output is not null)
                    {
                        var byteIndex = (long)y * outputStride + (x >> 3);
                        var mask = (byte)(0x80 >> (x & 7));
                        if (isBlack) output[byteIndex] &= (byte)~mask;
                        else output[byteIndex] |= mask;
                    }

                    var error = old - newValue;
                    if (x + 1 < Width)
                    {
                        curr[x + 1] += error * 7 / 16;
                    }

                    if (y + 1 < Height)
                    {
                        if (x > 0) next[x - 1] += error * 3 / 16;
                        next[x] += error * 5 / 16;
                        if (x + 1 < Width) next[x + 1] += error * 1 / 16;
                    }
                }
            }

            return (black, null);
        }
        finally
        {
            NativeMemory.Free(curr);
            NativeMemory.Free(next);
        }
    }

    private (int Left, int Top, int Right, int Bottom) NormalizeBox(int left, int top, int right, int bottom)
    {
        left = Math.Max(0, Math.Min(left, Width));
        top = Math.Max(0, Math.Min(top, Height));
        right = Math.Max(left, Math.Min(right, Width));
        bottom = Math.Max(top, Math.Min(bottom, Height));
        return (left, top, right, bottom);
    }

    public void Dispose()
    {
        lock (PdfiumRuntime.SyncRoot)
        {
            if (_bitmap != IntPtr.Zero)
            {
                PdfiumNative.FPDFBitmap_Destroy(_bitmap);
                _bitmap = IntPtr.Zero;
            }
        }

        if (_buffer != null)
        {
            NativeMemory.Free(_buffer);
            _buffer = null;
        }
    }
}
