using System.Runtime.InteropServices;

namespace Hn.Printing.Win32;

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct DocInfoW
{
    public int cbSize;
    public IntPtr lpszDocName;
    public IntPtr lpszOutput;
    public IntPtr lpszDatatype;
    public uint fwType;
}

[StructLayout(LayoutKind.Sequential)]
public struct BitmapInfoHeader
{
    public uint biSize;
    public int biWidth;
    public int biHeight;
    public ushort biPlanes;
    public ushort biBitCount;
    public uint biCompression;
    public uint biSizeImage;
    public int biXPelsPerMeter;
    public int biYPelsPerMeter;
    public uint biClrUsed;
    public uint biClrImportant;
}

[StructLayout(LayoutKind.Sequential)]
public struct RgbQuad
{
    public byte rgbBlue;
    public byte rgbGreen;
    public byte rgbRed;
    public byte rgbReserved;
}

/// <summary>gdi32.dll 原生声明（仅声明；WinGdiPrintBackend 在显式开关后才调用）。</summary>
public static unsafe class GdiNative
{
    private const string Dll = "gdi32.dll";

    public const uint BI_RGB = 0;
    public const uint DIB_RGB_COLORS = 0;
    public const uint SRCCOPY = 0x00CC0020;
    public const int GDI_ERROR = -1;

    public const int HORZRES = 8;
    public const int VERTRES = 10;
    public const int LOGPIXELSX = 88;
    public const int LOGPIXELSY = 90;

    [DllImport(Dll, EntryPoint = "CreateDCW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateDC(string? lpszDriver, string? lpszDevice, string? lpszOutput, IntPtr lpInitData);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport(Dll, EntryPoint = "StartDocW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int StartDoc(IntPtr hdc, ref DocInfoW lpdi);

    [DllImport(Dll, SetLastError = true)]
    public static extern int StartPage(IntPtr hdc);

    [DllImport(Dll, SetLastError = true)]
    public static extern int EndPage(IntPtr hdc);

    [DllImport(Dll, SetLastError = true)]
    public static extern int EndDoc(IntPtr hdc);

    [DllImport(Dll, SetLastError = true)]
    public static extern int AbortDoc(IntPtr hdc);

    [DllImport(Dll, SetLastError = true)]
    public static extern int StretchDIBits(
        IntPtr hdc,
        int xDest,
        int yDest,
        int destWidth,
        int destHeight,
        int xSrc,
        int ySrc,
        int srcWidth,
        int srcHeight,
        IntPtr lpBits,
        IntPtr lpbmi,
        uint iUsage,
        uint rop);

    [DllImport(Dll, SetLastError = true)]
    public static extern int GetDeviceCaps(IntPtr hdc, int index);
}
