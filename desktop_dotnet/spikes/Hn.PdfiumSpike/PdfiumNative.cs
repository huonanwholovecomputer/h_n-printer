using System.Runtime.InteropServices;
using System.Text;

namespace Hn.PdfiumSpike;

/// <summary>PDFium FPDF_GetLastError 错误码。</summary>
public enum PdfiumError : uint
{
    Success = 0,
    Unknown = 1,
    File = 2,
    Format = 3,
    Password = 4,
    Security = 5,
    Page = 6,
}

public sealed class PdfiumException : Exception
{
    public PdfiumError Error { get; }
    public string StableCode { get; }

    public PdfiumException(PdfiumError error, string context)
        : base($"{StableCodeFor(error)} (FPDF_GetLastError={(uint)error}) {context}")
    {
        Error = error;
        StableCode = StableCodeFor(error);
    }

    public static string StableCodeFor(PdfiumError error) => error switch
    {
        PdfiumError.Password or PdfiumError.Security => "ENCRYPTED",
        PdfiumError.Format or PdfiumError.File => "CORRUPT",
        PdfiumError.Page => "PAGE",
        PdfiumError.Success => "SUCCESS",
        _ => "ERROR",
    };
}

[StructLayout(LayoutKind.Sequential)]
public struct FsSizeF
{
    public float Width;
    public float Height;
}

/// <summary>
/// 直接 P/Invoke 原生 pdfium.dll（不经过 Docnet.Core 托管封装）。
/// 只声明 P1-00 Spike 需要的 FPDF_* C ABI。
/// </summary>
public static unsafe class PdfiumNative
{
    public const int FPDFBitmapGray = 1;
    public const int FPDF_ANNOT = 0x01;
    public const int FPDF_LCD_TEXT = 0x02;
    public const int FPDF_NO_NATIVETEXT = 0x04;
    public const int FPDF_GRAYSCALE = 0x08;
    public const int FPDF_NO_CATCH = 0x100;
    public const int FPDF_RENDERING_FOR_PRINTING = 0x1000; // 新版 PDFium 才有；不支持的版本可能忽略

    public const int FPDF_PAGEOBJ_TEXT = 1;
    public const int FPDF_PAGEOBJ_PATH = 2;
    public const int FPDF_PAGEOBJ_IMAGE = 3;
    public const int FPDF_PAGEOBJ_SHADING = 4;
    public const int FPDF_PAGEOBJ_FORM = 5;

    private const string Dll = "pdfium.dll";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_InitLibrary();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_DestroyLibrary();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDF_GetLastError();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDF_LoadMemDocument(IntPtr data, int size, IntPtr password);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_CloseDocument(IntPtr document);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDF_GetPageCount(IntPtr document);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDF_LoadPage(IntPtr document, int pageIndex);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_ClosePage(IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern float FPDF_GetPageWidthF(IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern float FPDF_GetPageHeightF(IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDF_GetPageSizeByIndexF(IntPtr document, int pageIndex, out FsSizeF size);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFBitmap_CreateEx(int width, int height, int format, void* firstScan, int stride);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFBitmap_Destroy(IntPtr bitmap);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFBitmap_GetBuffer(IntPtr bitmap);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFBitmap_GetStride(IntPtr bitmap);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_RenderPageBitmap(
        IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPage_CountObjects(IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFPage_GetObject(IntPtr page, int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPageObj_GetType(IntPtr pageObj);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPageObj_GetFillColor(IntPtr pageObj, out uint r, out uint g, out uint b, out uint a);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPageObj_GetStrokeColor(IntPtr pageObj, out uint r, out uint g, out uint b, out uint a);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPageObj_GetStrokeWidth(IntPtr pageObj, out float width);
}

/// <summary>PDFium 库生命周期（进程内一次）。</summary>
public static class Pdfium
{
    private static int _initialized;

    public static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _initialized, 1) == 0)
        {
            PdfiumNative.FPDF_InitLibrary();
        }
    }
}

/// <summary>
/// 一个 PDF 文档：文件字节复制到非托管缓冲（零托管 LOH），用 FPDF_LoadMemDocument 打开，
/// 让含中文/空格的路径也走同一字节路径。
/// </summary>
public sealed unsafe class PdfiumDocument : IDisposable
{
    private byte* _bytes;
    private IntPtr _handle;

    public IntPtr Handle => _handle;
    public int PageCount { get; }
    public long ByteLength { get; }

    private PdfiumDocument(byte* bytes, long length, IntPtr handle)
    {
        _bytes = bytes;
        ByteLength = length;
        _handle = handle;
        PageCount = PdfiumNative.FPDF_GetPageCount(handle);
    }

    public static PdfiumDocument Load(string path)
    {
        Pdfium.EnsureInitialized();
        var length = new FileInfo(path).Length;
        if (length <= 0 || length > int.MaxValue)
        {
            throw new PdfiumException(PdfiumError.Format, $"文件为空或过大：{path}");
        }

        var bytes = (byte*)NativeMemory.Alloc((nuint)length);
        try
        {
            using (var stream = File.OpenRead(path))
            {
                var offset = 0;
                while (offset < length)
                {
                    var toRead = (int)Math.Min(65536, length - offset);
                    var read = stream.Read(new Span<byte>(bytes + offset, toRead));
                    if (read <= 0)
                    {
                        break;
                    }

                    offset += read;
                }
            }

            var handle = PdfiumNative.FPDF_LoadMemDocument((IntPtr)bytes, (int)length, IntPtr.Zero);
            if (handle == IntPtr.Zero)
            {
                var error = (PdfiumError)PdfiumNative.FPDF_GetLastError();
                throw new PdfiumException(error, path);
            }

            return new PdfiumDocument(bytes, length, handle);
        }
        catch
        {
            NativeMemory.Free(bytes);
            throw;
        }
    }

    public PdfiumPage LoadPage(int zeroBasedIndex)
    {
        if (zeroBasedIndex < 0 || zeroBasedIndex >= PageCount)
        {
            throw new PdfiumException(PdfiumError.Page, $"页码越界 {zeroBasedIndex}");
        }

        var page = PdfiumNative.FPDF_LoadPage(_handle, zeroBasedIndex);
        if (page == IntPtr.Zero)
        {
            throw new PdfiumException((PdfiumError)PdfiumNative.FPDF_GetLastError(), $"LoadPage({zeroBasedIndex})");
        }

        return new PdfiumPage(page);
    }

    public bool TryGetPageSize(int zeroBasedIndex, out float width, out float height)
    {
        var ok = PdfiumNative.FPDF_GetPageSizeByIndexF(_handle, zeroBasedIndex, out var size);
        width = size.Width;
        height = size.Height;
        return ok != 0;
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            PdfiumNative.FPDF_CloseDocument(_handle);
            _handle = IntPtr.Zero;
        }

        if (_bytes != null)
        {
            NativeMemory.Free(_bytes);
            _bytes = null;
        }
    }
}

public sealed class PdfiumPage : IDisposable
{
    public IntPtr Handle { get; }

    internal PdfiumPage(IntPtr handle) => Handle = handle;

    public float Width => PdfiumNative.FPDF_GetPageWidthF(Handle);
    public float Height => PdfiumNative.FPDF_GetPageHeightF(Handle);

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
        {
            PdfiumNative.FPDF_ClosePage(Handle);
        }
    }
}

/// <summary>
/// 8bit 灰度渲染目标：像素缓冲由 NativeMemory 分配并复用（不经过托管 byte[] → 不产生 LOH），
/// 通过 FPDFBitmap_CreateEx(FPDFBitmap_Gray) 交给 PDFium 直接写入。
/// </summary>
public sealed unsafe class GrayBitmap : IDisposable
{
    private byte* _buffer;
    private IntPtr _bitmap;

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }

    public GrayBitmap(int width, int height)
    {
        Width = width;
        Height = height;
        Stride = (width + 3) & ~3; // 4 字节对齐
        _buffer = (byte*)NativeMemory.Alloc((nuint)((long)Stride * height));
        _bitmap = PdfiumNative.FPDFBitmap_CreateEx(width, height, PdfiumNative.FPDFBitmapGray, _buffer, Stride);
        if (_bitmap == IntPtr.Zero)
        {
            NativeMemory.Free(_buffer);
            _buffer = null;
            throw new InvalidOperationException("FPDFBitmap_CreateEx(Gray) 返回空");
        }
    }

    public byte* Buffer => _buffer;
    public IntPtr BitmapHandle => _bitmap;

    public void Fill(byte gray)
    {
        NativeMemory.Fill(_buffer, (nuint)((long)Stride * Height), gray);
    }

    public void Render(PdfiumPage page, int flags = PdfiumNative.FPDF_ANNOT)
    {
        PdfiumNative.FPDF_RenderPageBitmap(_bitmap, page.Handle, 0, 0, Width, Height, 0, flags);
    }

    public void Dispose()
    {
        if (_bitmap != IntPtr.Zero)
        {
            PdfiumNative.FPDFBitmap_Destroy(_bitmap);
            _bitmap = IntPtr.Zero;
        }

        if (_buffer != null)
        {
            NativeMemory.Free(_buffer);
            _buffer = null;
        }
    }
}
