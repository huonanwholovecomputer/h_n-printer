using Hn.Raster;

namespace Hn.Raster.Tests;

public class InkCoverageTests
{
    [Fact]
    public void Visible_box_full_page_inside_printable_area_and_invalid_inputs()
    {
        Assert.Equal((0, 0, 100, 100), InkCoverage.VisibleImageBox(100, 100, 80, 60, 100, 100));
        Assert.Null(InkCoverage.VisibleImageBox(0, 100, 80, 60, 100, 100));
        Assert.Null(InkCoverage.VisibleImageBox(100, 100, 80, 60, 0, 100));
        Assert.Null(InkCoverage.VisibleImageBox(100, 100, 0, 60, 100, 100));
    }

    [Fact]
    public void Visible_box_matches_python_overflow_center_crop_and_floor_division()
    {
        // Python: (1654-400=... center) → box=(627,869,1027,1469)，可见区正好 400×600。
        Assert.Equal((627, 869, 1027, 1469), InkCoverage.VisibleImageBox(1654, 2338, 1654, 2338, 400, 600, rotated: false));

        // rotated=True 时位图宽 == draw 高：Python 对换 sx/sy 后得到 (869,627,1469,1027)。
        Assert.Equal((869, 627, 1469, 1027), InkCoverage.VisibleImageBox(2338, 1654, 1654, 2338, 400, 600, rotated: true));

        // Python // 是向下取整：x0=(99-100)//2=-1，左裁 1 像素；C# 截断除会错成 0。
        Assert.Equal((1, 0, 100, 100), InkCoverage.VisibleImageBox(100, 100, 100, 100, 99, 100, rotated: false));
    }
}
