using Hn.Core.Printing;

namespace Hn.Core.Tests.Printing;

public class NupLayoutTests
{
    [Fact]
    public void Choices_match_python_tuple()
    {
        Assert.Equal(new[] { 1, 2, 4, 6, 8, 16 }, NupLayout.Choices);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 4)]
    [InlineData(6, 6)]
    [InlineData(8, 8)]
    [InlineData(16, 16)]
    [InlineData(3, 1)]
    [InlineData(0, 1)]
    [InlineData(-4, 1)]
    [InlineData("4", 4)]
    [InlineData(" 16 ", 16)]
    [InlineData("+2", 2)]
    [InlineData("6.0", 1)]
    [InlineData("abc", 1)]
    [InlineData("", 1)]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    public void NormalizePagesPerSheet_matches_python_int_parsing(object? raw, int expected)
    {
        Assert.Equal(expected, NupLayout.NormalizePagesPerSheet(raw));
        if (raw is int i)
        {
            Assert.Equal(expected, NupLayout.NormalizePages(i));
        }
    }

    [Fact]
    public void NormalizePagesPerSheet_truncates_float_like_python_int()
    {
        Assert.Equal(4, NupLayout.NormalizePagesPerSheet(4.9));
        Assert.Equal(2, NupLayout.NormalizePagesPerSheet(2.9f));
        Assert.Equal(8, NupLayout.NormalizePagesPerSheet(8.0m));
        Assert.Equal(16, NupLayout.NormalizePagesPerSheet(16.1)); // int(16.1) = 16，仍在枚举内
        Assert.Equal(1, NupLayout.NormalizePagesPerSheet(17.9));
        Assert.Equal(1, NupLayout.NormalizePagesPerSheet(double.NaN));
        Assert.Equal(1, NupLayout.NormalizePagesPerSheet(double.PositiveInfinity));
        Assert.Equal(1, NupLayout.NormalizePagesPerSheet(new object()));
    }

    [Fact]
    public void NormalizePages_accepts_int_and_falls_back_to_one()
    {
        Assert.Equal(16, NupLayout.NormalizePages(16));
        Assert.Equal(1, NupLayout.NormalizePages(5));
    }

    [Theory]
    [InlineData(".pdf", true)]
    [InlineData(".PDF", true)]
    [InlineData(".doc", true)]
    [InlineData(".docx", true)]
    [InlineData(".wps", true)]
    [InlineData(".rtf", true)]
    [InlineData(".txt", true)]
    [InlineData(".csv", true)]
    [InlineData(".md", true)]
    [InlineData("  C:\\dir\\File.DOCX  ", true)]
    [InlineData("dir/note.txt", true)]
    [InlineData("archive.tar.pdf", true)]
    [InlineData(".pptx", false)]
    [InlineData("a.pptx", false)]
    [InlineData("a.xlsx", false)]
    [InlineData("a.png", false)]
    [InlineData("pdf", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    [InlineData("dir/.pdf", false)]
    public void Applies_matches_nup_applies(string? path, bool expected)
    {
        Assert.Equal(expected, NupLayout.Applies(path));
    }

    [Theory]
    [InlineData(10, 1, 10)]
    [InlineData(10, 2, 5)]
    [InlineData(10, 4, 3)]
    [InlineData(10, 6, 2)]
    [InlineData(10, 8, 2)]
    [InlineData(10, 16, 1)]
    [InlineData(11, 4, 3)]
    [InlineData(1, 4, 1)]
    [InlineData(10, 3, 10)]
    [InlineData(10, 0, 10)]
    [InlineData(0, 4, 0)]
    [InlineData(-5, 4, 0)]
    public void PageCount_is_ceil_over_normalized_nup(int pages, int nup, int expected)
    {
        Assert.Equal(expected, NupLayout.PageCount(pages, nup));
    }

    [Theory]
    [InlineData(1, false, 1, 1, false)]
    [InlineData(1, true, 1, 1, true)]
    [InlineData(2, false, 2, 1, true)]
    [InlineData(2, true, 1, 2, false)]
    [InlineData(4, false, 2, 2, false)]
    [InlineData(4, true, 2, 2, true)]
    [InlineData(6, false, 3, 2, true)]
    [InlineData(6, true, 2, 3, false)]
    [InlineData(8, false, 4, 2, true)]
    [InlineData(8, true, 2, 4, false)]
    [InlineData(16, false, 4, 4, false)]
    [InlineData(16, true, 4, 4, true)]
    [InlineData(3, false, 1, 1, false)]
    [InlineData(3, true, 1, 1, true)]
    public void Grid_matches_nup_grid(int nup, bool sourceLandscape, int cols, int rows, bool landscape)
    {
        Assert.Equal(new NupLayout.NupGrid(cols, rows, landscape), NupLayout.Grid(nup, sourceLandscape));
    }

    [Fact]
    public void CacheKey_matches_python_suffix_and_md5()
    {
        Assert.Equal("a.pdf", NupLayout.CacheKey(" a.pdf ", 1, "1-3"));
        Assert.Equal("a.pdf", NupLayout.CacheKey("a.pdf", 3, "1-3")); // 非法 n 归一到 1
        Assert.Equal(string.Empty, NupLayout.CacheKey("   ", 4, "1-3"));
        Assert.Equal("a.pdf_nup4", NupLayout.CacheKey("a.pdf", 4));
        Assert.Equal("a.pdf_nup4", NupLayout.CacheKey(" a.pdf ", 4, "   "));
        Assert.Equal("a.pdf_nup4_r13cee27a", NupLayout.CacheKey("a.pdf", 4, "1-3"));
        Assert.Equal("a.pdf_nup4_r13cee27a", NupLayout.CacheKey("a.pdf", 4, "  1-3  "));
        Assert.Equal("a.pdf_nup4_r104e207a", NupLayout.CacheKey("a.pdf", 4, "2,4-6"));
        Assert.Equal("a.pdf_nup2_r44ff640a", NupLayout.CacheKey("a.pdf", 2, "第1-3页"));
    }

    [Theory]
    [InlineData(1, "每版打印 1 页")]
    [InlineData(2, "每版打印 2 页")]
    [InlineData(4, "每版打印 4 页")]
    [InlineData(6, "每版打印 6 页")]
    [InlineData(8, "每版打印 8 页")]
    [InlineData(16, "每版打印 16 页")]
    public void NupLabel_matches_python_labels(int n, string expected)
    {
        Assert.Equal(expected, NupLayout.NupLabel(n));
    }
}
