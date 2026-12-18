using System.Runtime.InteropServices;

namespace Hn.Raster;

/// <summary>
/// 原生 pdfium BGRA 彩色表面（P1-02b 彩色机路径）：4 B/px、top-down，白底渲染；
/// 像素缓冲为 NativeMemory 非托管块，供 PdfRasterizer 写 PNG / 真实打印 DC。
/// 与 <see cref="PdfiumGraySurface"/> 一样逐页即用即弃（硬规矩 4：不持有位图）。
/// </summary>
public sealed unsafe class PdfiumBgraSurface : IDisposable
{
    private const int FpdfBitmapBgra = 4;
    private const int FpdfAnnot = 0x01;
    private byte* _buffer;
    private IntPtr _bitmap;

    public int Width { get; }
    public int Height { get; }
    public int Stride => Width * 4;
    public int BufferBytes => Stride * Height;
    public ReadOnlySpan<byte> Pixels => new(_buffer, Stride * Height);
    public byte* BufferPointer => _buffer;
    public IntPtr BufferAddress => (IntPtr)_buffer;

    public PdfiumBgraSurface(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"BGRA 表面尺寸必须为正：{width}×{height}");
        }

        Width = width;
        Height = height;
        _buffer = (byte*)NativeMemory.Alloc((nuint)((long)Stride * height));
        lock (PdfiumRuntime.SyncRoot)
        {
            _bitmap = PdfiumNative.FPDFBitmap_CreateEx(width, height, FpdfBitmapBgra, (IntPtr)_buffer, Stride);
        }
        if (_bitmap == IntPtr.Zero)
        {
            NativeMemory.Free(_buffer);
            _buffer = null;
            throw new PdfiumOpenException((PdfiumError)PdfiumNative.FPDF_GetLastError(), "FPDFBitmap_CreateEx(BGRA) 失败");
        }
    }

    /// <summary>渲染一页到本表面（rotationDegrees ∈ {0,90,180,270}）；先铺不透明白底，与 Docnet NaiveTransparencyRemover 等价。</summary>
    public void Render(IntPtr pageHandle, int rotationDegrees = 0)
    {
        if (_bitmap == IntPtr.Zero || _buffer == null)
        {
            throw new ObjectDisposedException(nameof(PdfiumBgraSurface));
        }

        if (rotationDegrees is not (0 or 90 or 180 or 270))
        {
            throw new ArgumentOutOfRangeException(nameof(rotationDegrees), "旋转只允许 0/90/180/270");
        }

        lock (PdfiumRuntime.SyncRoot)
        {
            NativeMemory.Fill(_buffer, (nuint)BufferBytes, 0xFF);
            PdfiumNative.FPDF_RenderPageBitmap(_bitmap, pageHandle, 0, 0, Width, Height, rotationDegrees / 90, FpdfAnnot);
        }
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
