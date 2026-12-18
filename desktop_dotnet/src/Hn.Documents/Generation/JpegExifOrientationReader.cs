namespace Hn.Documents.Generation;

/// <summary>
/// 纯 C# 读取 JPEG APP1 EXIF IFD0 的 Orientation（0x0112，1..8）。
/// 只做边界安全的只读解析：不是 JPEG、没有 EXIF、EXIF 损坏或值不在 1..8 时返回 1（正常方向），不抛异常。
/// 仅解析 IFD0（手机/相机写入 Orientation 的标准位置），不跟随子 IFD，也不解析 PNG eXIf / TIFF / WebP。
/// </summary>
internal static class JpegExifOrientationReader
{
    public const int Normal = 1;

    private static ReadOnlySpan<byte> ExifSignature => "Exif\0\0"u8;

    public static int ReadOrientation(ReadOnlySpan<byte> imageBytes)
    {
        if (imageBytes.Length < 4 || imageBytes[0] != 0xFF || imageBytes[1] != 0xD8)
        {
            return Normal;
        }

        var position = 2;
        while (position + 1 < imageBytes.Length)
        {
            if (imageBytes[position] != 0xFF)
            {
                position++;
                continue;
            }

            while (position < imageBytes.Length && imageBytes[position] == 0xFF)
            {
                position++;
            }

            if (position >= imageBytes.Length)
            {
                break;
            }

            var marker = imageBytes[position++];
            if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                // 无长度字段的独立标记：SOI、TEM、RST0..RST7。
                continue;
            }

            if (marker == 0xD9 || marker == 0xDA)
            {
                // EOI 或 SOS：图像元数据段已结束。
                break;
            }

            if (position + 2 > imageBytes.Length)
            {
                break;
            }

            var segmentLength = (imageBytes[position] << 8) | imageBytes[position + 1];
            if (segmentLength < 2 || position + segmentLength > imageBytes.Length)
            {
                break;
            }

            var payload = imageBytes.Slice(position + 2, segmentLength - 2);
            if (marker == 0xE1 && payload.Length >= 6 && payload[..6].SequenceEqual(ExifSignature))
            {
                var orientation = ParseTiffOrientation(payload[6..]);
                if (orientation != 0)
                {
                    return orientation;
                }
            }

            position += segmentLength;
        }

        return Normal;
    }

    private static int ParseTiffOrientation(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8)
        {
            return 0;
        }

        bool littleEndian;
        if (tiff[0] == (byte)'I' && tiff[1] == (byte)'I')
        {
            littleEndian = true;
        }
        else if (tiff[0] == (byte)'M' && tiff[1] == (byte)'M')
        {
            littleEndian = false;
        }
        else
        {
            return 0;
        }

        if (ReadUInt16(tiff, 2, littleEndian) != 42)
        {
            return 0;
        }

        var ifdOffset = ReadUInt32(tiff, 4, littleEndian);
        if (ifdOffset < 8 || ifdOffset + 2 > (ulong)tiff.Length)
        {
            return 0;
        }

        var ifd = (int)ifdOffset;
        var entryCount = ReadUInt16(tiff, ifd, littleEndian);
        var entryStart = ifd + 2;
        for (var i = 0; i < entryCount; i++)
        {
            var entry = entryStart + i * 12;
            if (entry + 12 > tiff.Length)
            {
                break;
            }

            if (ReadUInt16(tiff, entry, littleEndian) != 0x0112)
            {
                continue;
            }

            var valueType = ReadUInt16(tiff, entry + 2, littleEndian);
            var count = ReadUInt32(tiff, entry + 4, littleEndian);
            if (count < 1)
            {
                return 0;
            }

            long value;
            switch (valueType)
            {
                case 3: // SHORT：单值直接放在 4 字节 value 字段的前 2 字节。
                    value = ReadUInt16(tiff, entry + 8, littleEndian);
                    break;
                case 4: // LONG
                    value = ReadUInt32(tiff, entry + 8, littleEndian);
                    break;
                default:
                    return 0;
            }

            return value is >= 1 and <= 8 ? (int)value : 0;
        }

        return 0;
    }

    private static int ReadUInt16(ReadOnlySpan<byte> data, int offset, bool littleEndian)
    {
        if (offset < 0 || offset > data.Length - 2)
        {
            return 0;
        }

        return littleEndian
            ? data[offset] | (data[offset + 1] << 8)
            : (data[offset] << 8) | data[offset + 1];
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset, bool littleEndian)
    {
        if (offset < 0 || offset > data.Length - 4)
        {
            return 0;
        }

        return littleEndian
            ? (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24))
            : ((uint)data[offset] << 24)
              | ((uint)data[offset + 1] << 16)
              | ((uint)data[offset + 2] << 8)
              | data[offset + 3];
    }
}
