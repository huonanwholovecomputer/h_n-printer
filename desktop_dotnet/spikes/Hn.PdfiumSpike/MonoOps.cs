using System.Runtime.InteropServices;

namespace Hn.PdfiumSpike;

/// <summary>8bit 灰度统计/1bit 量化（与 Python ink_coverage / pdf_printer 口径对齐的 Spike 实现）。</summary>
public static unsafe class MonoOps
{
    public const int MonoThreshold = 136;

    public static long[] Histogram(GrayBitmap bitmap)
    {
        var hist = new long[256];
        for (var y = 0; y < bitmap.Height; y++)
        {
            var row = bitmap.Buffer + (long)y * bitmap.Stride;
            for (var x = 0; x < bitmap.Width; x++)
            {
                hist[row[x]]++;
            }
        }

        return hist;
    }

    public static long TotalPixels(GrayBitmap bitmap) => (long)bitmap.Width * bitmap.Height;

    public static int CoverageMilli(long[] hist)
    {
        long total = 0;
        long ink = 0;
        for (var value = 0; value < 256; value++)
        {
            var count = hist[value];
            if (count == 0)
            {
                continue;
            }

            total += count;
            ink += (255 - value) * count;
        }

        if (total <= 0)
        {
            return 0;
        }

        return (int)Math.Clamp(Math.Round(ink * 1000.0 / (255.0 * total), MidpointRounding.AwayFromZero), 0, 1000);
    }

    /// <summary>硬阈值：gray &lt; threshold 判黑（对应 Python _to_bilevel / MONO_THRESHOLD=136）。</summary>
    public static long CountHardThresholdBlack(GrayBitmap bitmap, int threshold = MonoThreshold)
    {
        long black = 0;
        for (var y = 0; y < bitmap.Height; y++)
        {
            var row = bitmap.Buffer + (long)y * bitmap.Stride;
            for (var x = 0; x < bitmap.Width; x++)
            {
                if (row[x] < threshold)
                {
                    black++;
                }
            }
        }

        return black;
    }

    /// <summary>Floyd–Steinberg 抖动（在非托管 int 工作副本上，复用 NativeMemory，不污染原灰度图）。</summary>
    public static long CountFloydSteinbergBlack(GrayBitmap bitmap)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        var pixels = (long)width * height;
        var work = (int*)NativeMemory.Alloc((nuint)(pixels * sizeof(int)));
        try
        {
            for (var y = 0; y < height; y++)
            {
                var src = bitmap.Buffer + (long)y * bitmap.Stride;
                var dst = work + (long)y * width;
                for (var x = 0; x < width; x++)
                {
                    dst[x] = src[x];
                }
            }

            long black = 0;
            for (var y = 0; y < height; y++)
            {
                var row = work + (long)y * width;
                var next = y + 1 < height ? work + (long)(y + 1) * width : null;
                for (var x = 0; x < width; x++)
                {
                    var old = row[x];
                    var newValue = old < 128 ? 0 : 255;
                    var outPixel = newValue == 0 ? 0 : 255;
                    if (newValue == 0)
                    {
                        black++;
                    }

                    var error = old - newValue;
                    if (x + 1 < width)
                    {
                        row[x + 1] += error * 7 / 16;
                    }

                    if (next is not null)
                    {
                        if (x > 0)
                        {
                            next[x - 1] += error * 3 / 16;
                        }

                        next[x] += error * 5 / 16;
                        if (x + 1 < width)
                        {
                            next[x + 1] += error * 1 / 16;
                        }
                    }
                }
            }

            return black;
        }
        finally
        {
            NativeMemory.Free(work);
        }
    }

    /// <summary>写出 P5 灰度 PGM 证据图（8bit）。</summary>
    public static void SavePgm(string path, GrayBitmap bitmap)
    {
        using var stream = File.Create(path);
        var header = System.Text.Encoding.ASCII.GetBytes($"P5\n{bitmap.Width} {bitmap.Height}\n255\n");
        stream.Write(header);
        var row = new byte[bitmap.Width];
        for (var y = 0; y < bitmap.Height; y++)
        {
            Marshal.Copy((IntPtr)(bitmap.Buffer + (long)y * bitmap.Stride), row, 0, bitmap.Width);
            stream.Write(row);
        }
    }
}
