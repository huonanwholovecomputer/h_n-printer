using Hn.Printing.Win32;

namespace Hn.Printing.Tests;

public class DevModePlannerTests
{
    private static DevModeW Base()
    {
        var dm = DevModeW.Create();
        dm.dmFields = DevModeConstants.DM_ORIENTATION;
        dm.u.Print.Orientation = 1;
        dm.dmDuplex = DevModeConstants.DMDUP_SIMPLEX;
        dm.dmColor = DevModeConstants.DMCOLOR_COLOR;
        dm.u.Print.Copies = 1;
        return dm;
    }

    [Theory]
    [InlineData("long-edge", 2)]
    [InlineData("", 2)]
    [InlineData("LONG-EDGE", 2)]
    [InlineData("short-edge", 3)]
    [InlineData(" short-edge ", 3)]
    public void Duplex_request_maps_long_and_short_edge(string mode, short expectedDuplex)
    {
        var dm = DevModePlanner.Apply(Base(), duplexOn: true, mode, copies: 3, monochrome: true);
        Assert.Equal(expectedDuplex, dm.dmDuplex);
        Assert.Equal(3, dm.u.Print.Copies);
        Assert.Equal(DevModeConstants.DMCOLOR_MONOCHROME, dm.dmColor);
        Assert.Equal(220, dm.dmSize);
        Assert.True((dm.dmFields & DevModeConstants.DM_DUPLEX) != 0);
        Assert.True((dm.dmFields & DevModeConstants.DM_COPIES) != 0);
        Assert.True((dm.dmFields & DevModeConstants.DM_COLOR) != 0);
        Assert.True((dm.dmFields & DevModeConstants.DM_ORIENTATION) != 0); // 不覆盖无关位
        Assert.Equal(1, dm.u.Print.Orientation);
        Assert.True((dm.dmFields & DevModeConstants.DM_PAPERSIZE) != 0);
        Assert.Equal((short)DevModeConstants.DMPAPER_A4, dm.u.Print.PaperSize);
        Assert.Equal((short)DevModeConstants.DMORIENT_PORTRAIT, dm.u.Print.Orientation);
    }

    [Fact]
    public void Duplex_off_forces_simplex_even_with_short_edge_and_color_device_sets_color_flag()
    {
        var dm = DevModePlanner.Apply(Base(), duplexOn: false, "short-edge", copies: 1, monochrome: false);
        Assert.Equal(DevModeConstants.DMDUP_SIMPLEX, dm.dmDuplex);
        Assert.Equal(DevModeConstants.DMCOLOR_COLOR, dm.dmColor);
        Assert.Equal(1, dm.u.Print.Copies);
        Assert.False(DevModePlanner.LongEdgeDuplex(false, "long-edge"));
        Assert.True(DevModePlanner.LongEdgeDuplex(true, "long-edge"));
        Assert.False(DevModePlanner.LongEdgeDuplex(true, "short-edge"));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(1, 1)]
    [InlineData(8, 8)]
    [InlineData(99, 99)]
    [InlineData(500, 99)]
    public void Copies_are_clamped_to_printer_field_range(int requested, int expected)
    {
        var dm = DevModePlanner.Apply(Base(), duplexOn: true, "", requested, monochrome: true);
        Assert.Equal(expected, dm.u.Print.Copies);
    }

    [Fact]
    public void Apply_is_pure_and_fills_missing_dmSize()
    {
        var original = Base();
        var snapshot = original;
        var dm = DevModePlanner.Apply(original, duplexOn: true, "short-edge", copies: 2, monochrome: false);
        Assert.Equal(snapshot.dmFields, original.dmFields);
        Assert.Equal(snapshot.dmDuplex, original.dmDuplex);
        Assert.Equal(1, original.u.Print.Copies);
        Assert.NotEqual(snapshot.dmDuplex, dm.dmDuplex);

        var empty = new DevModeW();
        var sized = DevModePlanner.Apply(empty, duplexOn: false, "", 1, monochrome: true);
        Assert.Equal(220, sized.dmSize);
    }

    [Fact]
    public void Job_spec_defaults_keep_simplex_compatibility_knobs()
    {
        var job = new PrintJobSpec();
        Assert.Equal(string.Empty, job.DuplexMode);
        Assert.True(job.Monochrome);
        Assert.Equal("off", job.Duplex);
        Assert.Equal(1, job.Copies);
    }
}
