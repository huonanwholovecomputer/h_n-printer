using System.Runtime.InteropServices;

namespace Hn.Printing.Win32;

/// <summary>DEVMODEW 打印相关公共字段的 union（16 字节）。</summary>
[StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode)]
public struct DevModeUnion
{
    [FieldOffset(0)]
    public DevModePrintInfo Print;

    [FieldOffset(0)]
    public DevModeDisplayInfo Display;
}

[StructLayout(LayoutKind.Sequential)]
public struct DevModePrintInfo
{
    public short Orientation;
    public short PaperSize;
    public short PaperLength;
    public short PaperWidth;
    public short Scale;
    public short Copies;
    public short DefaultSource;
    public short PrintQuality;
}

[StructLayout(LayoutKind.Sequential)]
public struct DevModeDisplayInfo
{
    public int PositionX;
    public int PositionY;
    public uint DisplayOrientation;
    public uint DisplayFixedOutput;
}

/// <summary>
/// DEVMODEW（Unicode，Windows x64 实测 220 字节）。用于 DocumentPropertiesW/GetPrinter/CreateDC；
/// 字段名与偏移对齐 wingdi.h（dmFields=72、dmSize=68、dmDuplex=94）。
/// </summary>
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public unsafe struct DevModeW
{
    public fixed char dmDeviceName[32];
    public ushort dmSpecVersion;
    public ushort dmDriverVersion;
    public ushort dmSize;
    public ushort dmDriverExtra;
    public uint dmFields;
    public DevModeUnion u;
    public short dmColor;
    public short dmDuplex;
    public short dmYResolution;
    public short dmTTOption;
    public short dmCollate;
    public fixed char dmFormName[32];
    public ushort dmLogPixels;
    public uint dmBitsPerPel;
    public uint dmPelsWidth;
    public uint dmPelsHeight;
    public uint dmDisplayFlags;
    public uint dmDisplayFrequency;
    public uint dmICMMethod;
    public uint dmICMIntent;
    public uint dmMediaType;
    public uint dmDitherType;
    public uint dmReserved1;
    public uint dmReserved2;
    public uint dmPanningWidth;
    public uint dmPanningHeight;

    public static DevModeW Create()
    {
        var dm = default(DevModeW);
        dm.dmSize = (ushort)Marshal.SizeOf<DevModeW>();
        return dm;
    }
}

public static class DevModeConstants
{
    public const uint DM_ORIENTATION = 0x00000001;
    public const uint DM_PAPERSIZE = 0x00000002;
    public const uint DM_COPIES = 0x00000100;
    public const uint DM_COLOR = 0x00000800;
    public const uint DM_DUPLEX = 0x00001000;
    public const uint DM_FORMNAME = 0x00010000;
        public const uint DMPAPER_A4 = 9;
        public const uint DMPAPER_LETTER = 1;
        public const uint DMPAPER_LEGAL = 5;
        public const uint DMPAPER_A3 = 8;
        public const uint DMPAPER_A5 = 11;
        public const uint DMPAPER_B5 = 13;
    public const int DMORIENT_PORTRAIT = 1;
    public const int DMORIENT_LANDSCAPE = 2;
    public const short DMCOLOR_MONOCHROME = 1;
    public const short DMCOLOR_COLOR = 2;
    public const short DMDUP_SIMPLEX = 1;
    public const short DMDUP_VERTICAL = 2;
    public const short DMDUP_HORIZONTAL = 3;

    public const uint DM_IN_BUFFER = 8;
    public const uint DM_OUT_BUFFER = 2;
    public const uint DM_OUT_DEFAULT = 1;
}
