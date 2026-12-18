using Hn.Persistence;
using Hn.Printing.Capabilities;

namespace Hn.Printing.Tests;

public class PrinterProbeTests
{
    [Theory]
    [InlineData(0, 0, false, "high", "无自动双面")]
    [InlineData(0, null, false, "medium", "无自动双面（能力位=0）")]
    [InlineData(1, true, true, "medium", "驱动声明支持双面且未拒绝")]
    [InlineData(1, false, false, "high", "拒绝 Duplex")]
    [InlineData(1, null, true, "low", "未能验证 DEVMODE")]
    [InlineData(null, null, null, "low", "判不出来")]
    public void Classify_duplex_matches_python_decision_tree(
        object? dc, object? accepted, object? expected, string expectedConfidence, string detailPart)
    {
        int? dcValue = dc is null ? null : Convert.ToInt32(dc);
        bool? acceptedValue = accepted is null ? null : Convert.ToBoolean(accepted);
        bool? expectedValue = expected is null ? null : Convert.ToBoolean(expected);
        var verdict = PrinterCapabilityClassifier.ClassifyDuplex(dcValue, acceptedValue, virtualPrinter: false);
        Assert.Equal(expectedValue, verdict.AutoDuplex);
        Assert.Equal(expectedConfidence, verdict.Confidence);
        Assert.Contains(detailPart, verdict.Detail);
    }

    [Fact]
    public void Virtual_printer_probe_keeps_semantics_and_does_not_stamp_profile()
    {
        var verdict = PrinterCapabilityClassifier.ClassifyDuplex(0, false, virtualPrinter: true);
        Assert.False(verdict.AutoDuplex);
        Assert.Equal("high", verdict.Confidence);
        Assert.Contains("虚拟打印机", verdict.Detail);
        Assert.Contains("按请求放行", verdict.Detail);

        var p = new PrinterProfile { AutoDuplex = true, CapabilitySource = "manual", ManualDuplex = false, VerifiedBy = "店长" };
        var result = new PrinterProbeResult("Microsoft Print to PDF", "", "PORTPROMPT:", true, 0, false, false, "high", verdict.Detail, 0, true,
            Array.Empty<string>(), Array.Empty<string>(), null);
        Assert.False(PrinterCapabilityClassifier.ApplyProbeToProfile(p, result));
        Assert.True(p.AutoDuplex);
        Assert.Equal("manual", p.CapabilitySource);
        Assert.Equal("店长", p.VerifiedBy);
    }

    [Fact]
    public void Probe_result_never_overwrites_manual_but_fills_probe_on_unset_profile()
    {
        var manual = new PrinterProfile { AutoDuplex = true, CapabilitySource = "manual", VerifiedBy = "甲" };
        var probeFalse = new PrinterProbeResult("HP LaserJet 1020", "hp", "USB001", false, 0, false, false, "high", "无自动双面", 0, true,
            Array.Empty<string>(), Array.Empty<string>(), null);
        Assert.False(PrinterCapabilityClassifier.ApplyProbeToProfile(manual, probeFalse));
        Assert.True(manual.AutoDuplex);
        Assert.Equal("manual", manual.CapabilitySource);

        var fresh = new PrinterProfile();
        Assert.True(PrinterCapabilityClassifier.ApplyProbeToProfile(fresh, probeFalse));
        Assert.False(fresh.AutoDuplex);
        Assert.Equal("probe", fresh.CapabilitySource);
        Assert.Contains("无自动双面", fresh.Note);
    }

    [Fact]
    public void Local_port_status_bits_block_matching_hard_errors()
    {
        var jam = PrinterCapabilityClassifier.DescribeStatusBits(0x00000008 | 0x00400000 | 0x00040000, "USB001");
        Assert.False(jam.Ok);
        Assert.Equal(new[] { "卡纸", "缺墨粉", "门/盖未关" }, jam.Blocking);
        Assert.Empty(jam.Warnings);
        Assert.Contains("卡纸", jam.Detail);

        var offlineLocal = PrinterCapabilityClassifier.DescribeStatusBits(0x00000080 | 0x00001000, "DOT4_001");
        Assert.False(offlineLocal.Ok);
        Assert.Contains("离线", offlineLocal.Blocking);
        Assert.Contains("不可用", offlineLocal.Blocking);
    }

    [Fact]
    public void Network_port_offline_is_warning_only_and_page_punt_never_blocks()
    {
        var network = PrinterCapabilityClassifier.DescribeStatusBits(0x00000080 | 0x00001000 | 0x00080000, "IP_192.0.2.5");
        Assert.True(network.Ok);
        Assert.Empty(network.Blocking);
        Assert.Equal(new[] { "离线", "不可用", "页面过于复杂（设备放弃该页）" }, network.Warnings);

        var both = PrinterCapabilityClassifier.DescribeStatusBits(0x00000002 | 0x00080000, "IP_192.0.2.5");
        Assert.False(both.Ok);
        Assert.Equal(new[] { "错误" }, both.Blocking);
        Assert.Equal(new[] { "页面过于复杂（设备放弃该页）" }, both.Warnings);
    }

    [Fact]
    public void Zero_status_is_ok_and_local_port_detection_covers_prefixes()
    {
        Assert.True(PrinterCapabilityClassifier.DescribeStatusBits(0, "USB001").Ok);
        Assert.True(PrinterCapabilityClassifier.IsLocalPort("usb001"));
        Assert.True(PrinterCapabilityClassifier.IsLocalPort("LPT1:"));
        Assert.True(PrinterCapabilityClassifier.IsLocalPort("COM3"));
        Assert.True(PrinterCapabilityClassifier.IsLocalPort("DOT4_001"));
        Assert.True(PrinterCapabilityClassifier.IsLocalPort("DUSB001"));
        Assert.False(PrinterCapabilityClassifier.IsLocalPort("IP_192.0.2.5"));
        Assert.False(PrinterCapabilityClassifier.IsLocalPort("PORTPROMPT:"));
        Assert.False(PrinterCapabilityClassifier.IsLocalPort(""));
    }
}
