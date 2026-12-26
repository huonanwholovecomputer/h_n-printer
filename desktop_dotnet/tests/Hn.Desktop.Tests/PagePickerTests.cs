using Hn.Desktop.Interaction;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>移动端风格页数选择器：多段解析、压缩格式化与回环。</summary>
public class PagePickerTests
{
    [Fact]
    public void Range_text_roundtrips_and_compresses_continuous_pages()
    {
        Assert.Equal("1-3,5-6,8", PagePickerDialog.FormatRanges(new[] { 8, 1, 3, 2, 5, 6, 3 }));
        Assert.Equal("1,3", PagePickerDialog.FormatRanges(new[] { 3, 1 }));
        Assert.Equal("", PagePickerDialog.FormatRanges(Array.Empty<int>()));

        var parsed = PagePickerDialog.ParseSelection("1,3-5,8", 12);
        Assert.Equal(new[] { 1, 3, 4, 5, 8 }, parsed);
        // 空串 = 全部页（以空选择表示，与移动端一致）；越界页被截掉。
        Assert.Empty(PagePickerDialog.ParseSelection("", 12));
        Assert.Equal(new[] { 2, 10, 11, 12 }, PagePickerDialog.ParseSelection("2,10-15", 12));
        // 非法输入不应抛出，只返回能解析的部分/空。
        Assert.NotNull(PagePickerDialog.ParseSelection("abc", 12));
    }
}
