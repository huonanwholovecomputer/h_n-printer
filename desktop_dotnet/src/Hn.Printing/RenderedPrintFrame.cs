namespace Hn.Printing;

/// <summary>
/// 一页可直接送 GDI DC 的原生渲染帧（不经过 PNG/托管大数组）：PixelPointer 指向非托管灰度/1bit/BGRA 缓冲，
/// 只在当前 PrintPage 调用期间有效；Dispose 立即释放/归还缓冲（硬规矩 4：不持有 pix/img/Dib）。
/// DrawWidth/DrawHeight 是设备物理尺寸（可能因 dpiCap/pixelLimit 小于源位图，由 GDI 拉伸）。
/// </summary>
public sealed class RenderedPrintFrame : IDisposable
{
    private Action? _dispose;
    private IntPtr _pointer;

    public RenderedPrintFrame(
        IntPtr pixelPointer,
        int width,
        int height,
        int stride,
        int bitsPerPixel,
        PrintBitmapFormat format,
        int drawWidth,
        int drawHeight,
        Action? dispose = null,
        int? coverageMilli = null)
    {
        if (pixelPointer == IntPtr.Zero)
        {
            throw new ArgumentException("像素缓冲指针不能为空", nameof(pixelPointer));
        }

        if (width <= 0 || height <= 0 || stride <= 0 || bitsPerPixel <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"渲染帧尺寸非法：{width}×{height}, stride={stride}, bpp={bitsPerPixel}");
        }

        _pointer = pixelPointer;
        Width = width;
        Height = height;
        Stride = stride;
        BitsPerPixel = bitsPerPixel;
        Format = format;
        DrawWidth = drawWidth > 0 ? drawWidth : width;
        DrawHeight = drawHeight > 0 ? drawHeight : height;
        CoverageMilli = coverageMilli;
        _dispose = dispose;
    }

    public IntPtr PixelPointer => _pointer;
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public int BitsPerPixel { get; }
    public PrintBitmapFormat Format { get; }
    public int DrawWidth { get; }
    public int DrawHeight { get; }
    /// <summary>旋转前按可见裁剪盒统计的墨量覆盖率（0..1000）；旧手工构造/无测量时为 null。</summary>
    public int? CoverageMilli { get; }
    public bool IsDisposed { get; private set; }

    public void Dispose()
    {
        if (IsDisposed)
        {
            return;
        }

        IsDisposed = true;
        _pointer = IntPtr.Zero;
        var dispose = _dispose;
        _dispose = null;
        dispose?.Invoke();
    }
}
