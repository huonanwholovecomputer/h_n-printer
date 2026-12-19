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

    [Theory]
    [InlineData("A4", 9)]
    [InlineData("a4", 9)]
    [InlineData("A4(210x297)", 9)]
    [InlineData("A4纸", 9)]
    [InlineData("A3", 8)]
    [InlineData("A5", 11)]
    [InlineData("Letter", 1)]
    [InlineData("LEGAL", 5)]
    [InlineData("B5", 13)]
    public void Paper_names_follow_python_mapping(string paper, int expectedCode)
    {
        Assert.Equal((uint)expectedCode, DevModePlanner.PaperCodeFor(paper));
    }

    [Fact]
    public void Apply_honors_job_paper_orientation_and_empty_or_unknown_keeps_driver_default_unforced()
    {
        var dm = DevModePlanner.Apply(Base(), duplexOn: true, "long-edge", copies: 1, monochrome: true, paper: "A3", orientation: "landscape");
        Assert.True((dm.dmFields & DevModeConstants.DM_PAPERSIZE) != 0);
        Assert.True((dm.dmFields & DevModeConstants.DM_ORIENTATION) != 0);
        Assert.Equal((short)DevModeConstants.DMPAPER_A3, dm.u.Print.PaperSize);
        Assert.Equal((short)DevModeConstants.DMORIENT_LANDSCAPE, dm.u.Print.Orientation);

        var raw = new DevModeW { dmFields = 0 };
        raw.u.Print.PaperSize = 0;
        raw.u.Print.Orientation = 0;
        var defaulted = DevModePlanner.Apply(raw, duplexOn: false, "", 1, monochrome: true, paper: "", orientation: "");
        Assert.Equal(0u, defaulted.dmFields & DevModeConstants.DM_PAPERSIZE);
        Assert.Equal(0u, defaulted.dmFields & DevModeConstants.DM_ORIENTATION);
        Assert.Equal(0, defaulted.u.Print.PaperSize);
        Assert.Equal(0, defaulted.u.Print.Orientation);

        var unknown = DevModePlanner.Apply(raw, duplexOn: false, "", 1, monochrome: true, paper: "R3", orientation: "sideways");
        Assert.Equal(0u, unknown.dmFields & DevModeConstants.DM_PAPERSIZE);
        Assert.Equal(0u, unknown.dmFields & DevModeConstants.DM_ORIENTATION);
        Assert.Null(DevModePlanner.PaperCodeFor("R3"));
        Assert.Null(DevModePlanner.PaperCodeFor(""));
        Assert.Null(DevModePlanner.OrientationCodeFor("sideways"));
    }

    [Fact]
    public void Job_spec_defaults_are_a4_portrait_but_allow_driver_default_or_other_paper()
    {
        var defaults = new PrintJobSpec();
        Assert.Equal("A4", defaults.Paper);
        Assert.Equal("portrait", defaults.Orientation);
        Assert.Equal("A3", new PrintJobSpec { Paper = "A3", Orientation = "landscape" }.Paper);
        Assert.Equal("", new PrintJobSpec { Paper = "", Orientation = "" }.Paper);
    }
}
