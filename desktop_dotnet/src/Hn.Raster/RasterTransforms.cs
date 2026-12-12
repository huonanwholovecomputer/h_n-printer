namespace Hn.Raster;

/// <summary>
/// 位图几何变换（目前只有 180°）。**纯字节操作**，不依赖 PNG 解码库：
/// 输入是 PDFium 的 BGRA 缓冲（4 B/px，top-down），原地反转像素顺序即可。
///
/// 为什么要它：手动双面的第 2 趟需要按纸路径把整面转 180°（<c>rotate_second</c>）；
/// dry-run 要在**不打印**的前提下证明「转的是对的那些面」。旋转只改内容方向，
/// 不改像素尺寸，也不改两趟页序。
/// </summary>
public static class RasterTransforms
{
    /// <summary>原地旋转 180°（上下 + 左右同时翻转 = 像素顺序整体反转）。</summary>
    public static void Rotate180(Span<byte> bgra, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"尺寸必须为正（{width}×{height}）");
        }

        var expected = (long)width * height * 4;
        if (bgra.Length != expected)
        {
            throw new ArgumentException(
                $"BGRA 缓冲长度不符：{bgra.Length} ≠ {width}×{height}×4 = {expected}",
                nameof(bgra));
        }

        var pixels = width * height;
        for (int left = 0, right = pixels - 1; left < right; left++, right--)
        {
            var a = left * 4;
            var b = right * 4;
            for (var channel = 0; channel < 4; channel++)
            {
                (bgra[a + channel], bgra[b + channel]) = (bgra[b + channel], bgra[a + channel]);
            }
        }
    }
}
