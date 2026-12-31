using Hn.Core.Printing;

namespace Hn.Core.Tests.Printing;

public class ColorModesTests
{
    [Fact]
    public void Constants_and_choices_match_python()
    {
        Assert.Equal("grayscale", ColorModes.Grayscale);
        Assert.Equal("bw", ColorModes.Bw);
        Assert.Equal("color", ColorModes.Color);
        Assert.Equal("grayscale", ColorModes.Default);
        Assert.Equal(new[] { "grayscale", "bw", "color" }, ColorModes.Choices);
    }

    [Theory]
    [InlineData("grayscale", "grayscale")]
    [InlineData("GRAYSCALE", "grayscale")]
    [InlineData(" bw ", "bw")]
    [InlineData("COLOR", "color")]
    [InlineData("mono", "grayscale")]
    [InlineData("gray", "grayscale")]
    [InlineData("grey", "grayscale")]
    [InlineData("auto", "grayscale")]
    [InlineData("", "grayscale")]
    [InlineData("   ", "grayscale")]
    [InlineData(null, "grayscale")]
    [InlineData("invalid", "grayscale")]
    [InlineData("灰度", "grayscale")]
    public void Normalize_matches_normalize_color_mode(string? raw, string expected)
    {
        Assert.Equal(expected, ColorModes.Normalize(raw));
    }

    [Fact]
    public void IsColor_and_IsBw_follow_normalized_value()
    {
        Assert.True(ColorModes.IsColor("color"));
        Assert.True(ColorModes.IsColor("  COLOR  "));
        Assert.False(ColorModes.IsColor("grayscale"));
        Assert.False(ColorModes.IsColor("bw"));
        Assert.False(ColorModes.IsColor(null));
        Assert.False(ColorModes.IsColor("invalid"));

        Assert.True(ColorModes.IsBw("bw"));
        Assert.True(ColorModes.IsBw(" BW "));
        Assert.False(ColorModes.IsBw("grayscale"));
        Assert.False(ColorModes.IsBw("color"));
        Assert.False(ColorModes.IsBw(null));
    }
}
