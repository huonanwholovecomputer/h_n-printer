using System.Runtime.InteropServices;

namespace Hn.Raster;

/// <summary>PDFium FPDF_GetLastError 错误码（fpdfview.h）。</summary>
internal enum PdfiumError : uint
{
    Success = 0,
    Unknown = 1,
    File = 2,
    Format = 3,
    Password = 4,
    Security = 5,
    Page = 6,
}

internal sealed class PdfiumOpenException : Exception
{
    public PdfiumError Error { get; }

    public string StableCode => Error is PdfiumError.Password or PdfiumError.Security ? "ENCRYPTED" : "CORRUPT";

    public PdfiumOpenException(PdfiumError error, string? detail = null)
        : base(detail ?? $"FPDF_GetLastError={(uint)error}")
    {
        Error = error;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct PdfiumSizeF
{
    public float Width;
    public float Height;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PdfiumMatrix
{
    public float A;
    public float B;
    public float C;
    public float D;
    public float E;
    public float F;
}

/// <summary>FPDF_FILEWRITE 头布局（fpdf_save.h）：version + 回调指针；后续 State 为本实现私有的非托管状态指针。</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PdfiumFileWrite
{
    public int Version;
    public delegate* unmanaged[Cdecl]<PdfiumFileWrite*, byte*, uint, int> WriteBlock;
    public IntPtr State;
}

/// <summary>
/// 原生 pdfium.dll 的 C ABI 声明（P1-00 定版：直接 P/Invoke，不经 Docnet 托管封装）。
/// 含 inspect/渲染/文本抽取与矢量 N-up（form XObject）所需函数。
/// </summary>
internal static class PdfiumNative
{
    private const string Dll = "pdfium.dll";

    internal const int FpdfAnnot = 0x01;
    internal const int FpdfPrinting = 0x800;
    /// <summary>真实打印渲染固定标志：显示批注 + FPDF_PRINTING（打印语义，驱动/颜色处理一致）。</summary>
    internal const int PrintRenderFlags = FpdfAnnot | FpdfPrinting;

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_InitLibrary();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDF_GetLastError();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDF_LoadMemDocument(IntPtr data, int size, IntPtr password);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_CloseDocument(IntPtr document);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDF_GetPageCount(IntPtr document);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDF_GetPageSizeByIndexF(IntPtr document, int pageIndex, out PdfiumSizeF size);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDF_GetDocPermissions(IntPtr document);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern float FPDF_GetPageWidthF(IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern float FPDF_GetPageHeightF(IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDF_LoadPage(IntPtr document, int pageIndex);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_ClosePage(IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFBitmap_CreateEx(int width, int height, int format, IntPtr firstScan, int stride);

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
    public static extern int FPDFFormObj_CountObjects(IntPtr formObj);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFFormObj_GetObject(IntPtr formObj, int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPageObj_GetFillColor(IntPtr pageObj, out uint r, out uint g, out uint b, out uint a);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPageObj_GetStrokeColor(IntPtr pageObj, out uint r, out uint g, out uint b, out uint a);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPageObj_GetStrokeWidth(IntPtr pageObj, out float width);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPageObj_GetBounds(IntPtr pageObj, out float left, out float bottom, out float right, out float top);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPath_GetDrawMode(IntPtr pathObj, out int fillMode, out int strokeMode);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPath_SetDrawMode(IntPtr pathObj, int fillMode, int strokeMode);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFPageObj_CreateNewRect(float x, float y, float width, float height);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPageObj_SetStrokeColor(IntPtr pageObj, uint r, uint g, uint b, uint a);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPageObj_SetFillColor(IntPtr pageObj, uint r, uint g, uint b, uint a);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPageObj_SetStrokeWidth(IntPtr pageObj, float width);

    // ---- 矢量 N-up（fpdf_edit.h / fpdf_save.h）----

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDF_CreateNewDocument();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDF_NewXObjectFromPage(IntPtr destDoc, IntPtr srcDoc, int srcPageIndex);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDF_NewFormObjectFromXObject(IntPtr xobject);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_CloseXObject(IntPtr xobject);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFPage_New(IntPtr document, int pageIndex, double width, double height);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFPage_InsertObject(IntPtr page, IntPtr pageObj);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPage_GenerateContent(IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPageObj_SetMatrix(IntPtr pageObj, ref PdfiumMatrix matrix);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFPageObj_Destroy(IntPtr pageObj);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDF_SaveAsCopy(IntPtr document, IntPtr fileWrite, uint flags);

    // ---- 文本抽取（fpdf_text.h）----

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFText_LoadPage(IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFText_ClosePage(IntPtr textPage);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFText_CountChars(IntPtr textPage);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFText_GetText(IntPtr textPage, int startIndex, int count, IntPtr result);
}

/// <summary>一页的 PDFium 句柄（必须 Dispose；不持有位图）。</summary>
internal sealed class PdfiumPageHandle : IDisposable
{
    private IntPtr _page;

    public IntPtr Handle => _page;

    private PdfiumPageHandle(IntPtr page) => _page = page;

    public static PdfiumPageHandle Load(PdfiumHandle document, int zeroBasedIndex)
    {
        if (zeroBasedIndex < 0 || zeroBasedIndex >= document.PageCount)
        {
            throw new PdfiumOpenException(PdfiumError.Page, $"页码越界 {zeroBasedIndex}");
        }

        IntPtr page;
        lock (PdfiumRuntime.SyncRoot)
        {
            page = PdfiumNative.FPDF_LoadPage(document.DocumentHandle, zeroBasedIndex);
        }
        if (page == IntPtr.Zero)
        {
            throw new PdfiumOpenException((PdfiumError)PdfiumNative.FPDF_GetLastError(), $"LoadPage({zeroBasedIndex})");
        }

        return new PdfiumPageHandle(page);
    }

    public void Dispose()
    {
        lock (PdfiumRuntime.SyncRoot)
        {
            if (_page != IntPtr.Zero)
            {
                PdfiumNative.FPDF_ClosePage(_page);
                _page = IntPtr.Zero;
            }
        }
    }
}

internal static class PdfiumRuntime
{
    private static int _initialized;
    internal static readonly object SyncRoot = new();

    public static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _initialized, 1) == 0)
        {
            PdfiumNative.FPDF_InitLibrary();
        }
    }
}

/// <summary>只读打开的 PDFium 文档：文件字节复制到非托管缓冲（不占托管 LOH），Dispose 释放。</summary>
internal sealed class PdfiumHandle : IDisposable
{
    private IntPtr _bytes;
    private IntPtr _document;

    public int PageCount { get; }

    private PdfiumHandle(IntPtr bytes, IntPtr document)
    {
        _bytes = bytes;
        _document = document;
        PageCount = PdfiumNative.FPDF_GetPageCount(document);
    }

    public static PdfiumHandle Open(string path)
    {
        lock (PdfiumRuntime.SyncRoot)
        {
            return OpenCore(path);
        }
    }

    private static PdfiumHandle OpenCore(string path)
    {
        PdfiumRuntime.EnsureInitialized();
        var fileInfo = new FileInfo(path);
        var length = fileInfo.Length;
        if (length <= 0 || length > int.MaxValue)
        {
            throw new PdfiumOpenException(PdfiumError.Format, $"文件为空或过大（{length} bytes）");
        }

        var bytes = Marshal.AllocHGlobal((int)length);
        try
        {
            var chunk = new byte[65536];
            using (var stream = File.OpenRead(path))
            {
                var offset = 0;
                while (offset < length)
                {
                    var read = stream.Read(chunk, 0, (int)Math.Min(chunk.Length, length - offset));
                    if (read <= 0)
                    {
                        break;
                    }

                    Marshal.Copy(chunk, 0, IntPtr.Add(bytes, offset), read);
                    offset += read;
                }

                if (offset < length)
                {
                    throw new PdfiumOpenException(PdfiumError.File, "文件读取不完整");
                }
            }

            var document = PdfiumNative.FPDF_LoadMemDocument(bytes, (int)length, IntPtr.Zero);
            if (document == IntPtr.Zero)
            {
                throw new PdfiumOpenException((PdfiumError)PdfiumNative.FPDF_GetLastError());
            }

            // 空用户密码的加密 PDF 能打开：权限位非全 1 即视为加密（与引擎 encrypted 口径一致）。
            if (PdfiumNative.FPDF_GetDocPermissions(document) != 0xFFFFFFFF)
            {
                PdfiumNative.FPDF_CloseDocument(document);
                throw new PdfiumOpenException(PdfiumError.Password, "encrypted document (empty user password)");
            }

            return new PdfiumHandle(bytes, document);
        }
        catch
        {
            Marshal.FreeHGlobal(bytes);
            throw;
        }
    }

    public bool TryGetPageSize(int zeroBasedIndex, out float width, out float height)
    {
        int ok;
        PdfiumSizeF size;
        lock (PdfiumRuntime.SyncRoot)
        {
            ok = PdfiumNative.FPDF_GetPageSizeByIndexF(_document, zeroBasedIndex, out size);
        }
        width = size.Width;
        height = size.Height;
        return ok != 0;
    }

    internal IntPtr DocumentHandle => _document;

    public void Dispose()
    {
        lock (PdfiumRuntime.SyncRoot)
        {
            if (_document != IntPtr.Zero)
            {
                PdfiumNative.FPDF_CloseDocument(_document);
                _document = IntPtr.Zero;
            }
        }

        if (_bytes != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_bytes);
            _bytes = IntPtr.Zero;
        }
    }
}
