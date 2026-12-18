using System.IO.Compression;

namespace Hn.Raster;

/// <summary>
/// Minimal PNG encoder (no System.Drawing / no extra NuGet package).
/// Input is the raw BGRA buffer that PDFium hands back, 4 bytes per pixel, top-down.
/// Output is an 8-bit/colour-type-2 (truecolour RGB) PNG with filter type 0 on every row.
/// </summary>
internal static class PngWriter
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static void WriteBgraAsPng(string path, ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (bgra.Length < (long)width * height * 4)
        {
            throw new ArgumentException($"buffer too small: {bgra.Length} < {width}x{height}x4");
        }

        // 1. BGRA -> RGB scanlines, one leading filter byte per row.
        int stride = width * 3;
        byte[] raw = new byte[(stride + 1) * height];
        for (int y = 0; y < height; y++)
        {
            int dst = y * (stride + 1);
            raw[dst] = 0; // filter: None
            int src = y * width * 4;
            int d = dst + 1;
            for (int x = 0; x < width; x++)
            {
                raw[d] = bgra[src + 2];     // R
                raw[d + 1] = bgra[src + 1]; // G
                raw[d + 2] = bgra[src];     // B
                src += 4;
                d += 3;
            }
        }

        byte[] idat;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                z.Write(raw, 0, raw.Length);
            }
            idat = ms.ToArray();
        }

        using var fs = File.Create(path);
        fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }); // signature

        byte[] ihdr = new byte[13];
        WriteBE32(ihdr, 0, width);
        WriteBE32(ihdr, 4, height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 2;  // colour type: truecolour
        ihdr[10] = 0; // compression
        ihdr[11] = 0; // filter
        ihdr[12] = 0; // interlace
        WriteChunk(fs, "IHDR", ihdr);
        WriteChunk(fs, "IDAT", idat);
        WriteChunk(fs, "IEND", Array.Empty<byte>());
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        byte[] len = new byte[4];
        WriteBE32(len, 0, data.Length);
        s.Write(len, 0, 4);

        byte[] typeBytes = { (byte)type[0], (byte)type[1], (byte)type[2], (byte)type[3] };
        s.Write(typeBytes, 0, 4);
        if (data.Length > 0)
        {
            s.Write(data, 0, data.Length);
        }

        byte[] crcInput = new byte[4 + data.Length];
        Buffer.BlockCopy(typeBytes, 0, crcInput, 0, 4);
        if (data.Length > 0)
        {
            Buffer.BlockCopy(data, 0, crcInput, 4, data.Length);
        }
        uint crc = Crc(crcInput, 0, crcInput.Length);
        byte[] crcBytes = new byte[4];
        WriteBE32(crcBytes, 0, (int)crc);
        s.Write(crcBytes, 0, 4);
    }

    private static void WriteBE32(byte[] buf, int offset, int value)
    {
        buf[offset] = (byte)((value >> 24) & 0xFF);
        buf[offset + 1] = (byte)((value >> 16) & 0xFF);
        buf[offset + 2] = (byte)((value >> 8) & 0xFF);
        buf[offset + 3] = (byte)(value & 0xFF);
    }

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            t[n] = c;
        }
        return t;
    }

    private static uint Crc(byte[] buf, int offset, int len)
    {
        uint c = 0xFFFFFFFFu;
        for (int i = 0; i < len; i++)
        {
            c = CrcTable[(c ^ buf[offset + i]) & 0xFF] ^ (c >> 8);
        }
        return c ^ 0xFFFFFFFFu;
    }
}
