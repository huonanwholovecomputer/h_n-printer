namespace Hn.Raster;

/// <summary>
/// 墨量覆盖率可见区域换算（纯函数，逐行对齐 Python <c>ink_coverage.visible_image_box</c>）：
/// 缩放 &gt;100% 时居中贴图超出可打印区会被纸张裁掉，只统计真正落在纸上的那部分像素；
/// 输入 image_size 是**旋转前**渲染位图尺寸，draw_size 是旋转后贴图矩形，rotated 表示随后整页转 90°。
/// </summary>
public static class InkCoverage
{
    public static (int Left, int Top, int Right, int Bottom)? VisibleImageBox(
        int imageWidth,
        int imageHeight,
        int drawWidth,
        int drawHeight,
        int printableWidth,
        int printableHeight,
        bool rotated = false)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || drawWidth <= 0 || drawHeight <= 0
            || printableWidth <= 0 || printableHeight <= 0)
        {
            return null;
        }

        var x0 = FloorDiv2(printableWidth - drawWidth);
        var y0 = FloorDiv2(printableHeight - drawHeight);
        var vx0 = Math.Max(0, x0);
        var vy0 = Math.Max(0, y0);
        var vx1 = Math.Min(printableWidth, x0 + drawWidth);
        var vy1 = Math.Min(printableHeight, y0 + drawHeight);
        if (vx1 <= vx0 || vy1 <= vy0)
        {
            return null;
        }

        var left = vx0 - x0;
        var right = (x0 + drawWidth) - vx1;
        var top = vy0 - y0;
        var bottom = (y0 + drawHeight) - vy1;
        int x1Box, y1Box, x2Box, y2Box;
        if (rotated)
        {
            var sx = imageWidth / (double)drawHeight;
            var sy = imageHeight / (double)drawWidth;
            x1Box = (int)Math.Ceiling(top * sx);
            y1Box = (int)Math.Ceiling(left * sy);
            x2Box = imageWidth - (int)Math.Ceiling(bottom * sx);
            y2Box = imageHeight - (int)Math.Ceiling(right * sy);
        }
        else
        {
            var sx = imageWidth / (double)drawWidth;
            var sy = imageHeight / (double)drawHeight;
            x1Box = (int)Math.Ceiling(left * sx);
            y1Box = (int)Math.Ceiling(top * sy);
            x2Box = imageWidth - (int)Math.Ceiling(right * sx);
            y2Box = imageHeight - (int)Math.Ceiling(bottom * sy);
        }

        return x2Box <= x1Box || y2Box <= y1Box ? null : (x1Box, y1Box, x2Box, y2Box);
    }

    private static int FloorDiv2(int value) => value >= 0 ? value / 2 : -((-value + 1) / 2);
}
