using System.Windows.Media;
using Hn.Desktop.Fonts;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 云端字体库状态说明对齐 Python cloud_font_dialog：
/// 图标 + 具体原因（含子集字形数）、状态颜色（蓝/琥珀/橙/灰/红/绿）、安装成功/失败后的行状态。
/// </summary>
public sealed class CloudFontStatusDisplayTests
{
    private static CloudFontRow Row(
        string status,
        string family = "TEST字体",
        string detail = "",
        int glyphs = 0,
        bool installed = false,
        bool? installable = null) =>
        new("TEST-ID", family, status, detail, "TEST-SHA", ".ttf", Glyphs: glyphs, Installed: installed, Installable: installable);

    [Fact]
    public void Status_descriptions_icons_and_colors_match_python_status_style()
    {
        var available = Row("available", detail: "名字对得上，可一键安装");
        Assert.Equal("⬇ 名字对得上，可一键安装", available.StatusDisplayText);
        Assert.Equal("名字对得上，可一键安装", available.StatusReason);
        Assert.Equal("#2F6FD0", available.StatusColorHex);
        Assert.Equal(Color.FromRgb(0x2F, 0x6F, 0xD0), ((SolidColorBrush)available.StatusBrush).Color);

        var subset = Row("subset", glyphs: 702);
        Assert.Equal("◐ 只有 702 个字形（从 PDF 抽的子集），装了可能仍缺字", subset.StatusDisplayText);
        Assert.Equal("#B7791F", subset.StatusColorHex);
        Assert.Equal(Color.FromRgb(0xB7, 0x79, 0x1F), ((SolidColorBrush)subset.StatusBrush).Color);

        var subsetNoGlyphs = Row("subset", glyphs: 0);
        Assert.Equal("◐ 只有子集，装了可能仍缺字", subsetNoGlyphs.StatusDisplayText);

        var mismatch = Row("mismatch", family: "ArialMT");
        Assert.Equal("⚠ 名字对不上（实为 ArialMT），装上也救不了", mismatch.StatusDisplayText);
        Assert.Equal("#C05621", mismatch.StatusColorHex);
        Assert.Equal(Color.FromRgb(0xC0, 0x56, 0x21), ((SolidColorBrush)mismatch.StatusBrush).Color);

        var missing = Row("missing", detail: "云端还没有，已上报（等别的设备装上）");
        Assert.Equal("⌛ 云端还没有，已上报（等别的设备装上）", missing.StatusDisplayText);
        Assert.Equal("#6B7280", missing.StatusColorHex);

        var exempt = Row("exempt");
        Assert.Equal("☁ Word 云字体，不需要安装", exempt.StatusDisplayText);
        Assert.Equal("#6B7280", exempt.StatusColorHex);

        var unfixable = Row("unfixable");
        Assert.Equal("✗ 云端标记为无法修复", unfixable.StatusDisplayText);
        Assert.Equal("#C53030", unfixable.StatusColorHex);
        Assert.Equal(Color.FromRgb(0xC5, 0x30, 0x30), ((SolidColorBrush)unfixable.StatusBrush).Color);

        var installed = Row("installed", installed: true);
        Assert.Equal("✅ 本机已经装了这个字体，不用再下", installed.StatusDisplayText);
        Assert.Equal("#2F855A", installed.StatusColorHex);
        Assert.Equal(Color.FromRgb(0x2F, 0x85, 0x5A), ((SolidColorBrush)installed.StatusBrush).Color);

        // 云端记录还是 available/ok、但本机已经装了：按已装展示（绿 / ✅ / 不用再下）。
        foreach (var status in new[] { "available", "ok" })
        {
            var rawInstalled = Row(status, installed: true);
            Assert.Equal("✅ 本机已经装了这个字体，不用再下", rawInstalled.StatusDisplayText);
            Assert.Equal("#2F855A", rawInstalled.StatusColorHex);
        }

        // 保留原有短标签，供筛选/测试使用；详细说明走 StatusDisplayText。
        Assert.Equal("只有子集字体", subset.StatusBadge);
        Assert.Equal("本机已装", installed.StatusBadge);

        // 来源列对齐 Python：seed 显示「种子」，其余有字体对象的行（即使旧接口没给 source_kind）显示「用户上传」，无字体对象才是「—」。
        Assert.Equal("用户上传", Row("available").SourceText);
        Assert.Equal("种子", new CloudFontRow("TEST-ID", "测试字体", "available", "", "TEST-SHA", ".ttf", SourceKind: "seed").SourceText);
        Assert.Equal("用户上传", new CloudFontRow("TEST-ID", "测试字体", "available", "", "TEST-SHA", ".ttf", SourceKind: "upload").SourceText);
        Assert.Equal("—", new CloudFontRow("", "测试字体", "missing", "", "", ".ttf").SourceText);
    }

    [Fact]
    public void Install_success_and_failure_update_row_colored_description_like_python()
    {
        var row = Row("available", family: "思源黑体", detail: "名字对得上，可一键安装", installable: true);
        Assert.True(row.CanInstall);
        Assert.True(row.IsChecked);

        row.MarkInstallSucceeded();
        Assert.Equal("installed", row.Status);
        Assert.Equal("安装成功", row.Detail);
        Assert.True(row.Installed);
        Assert.False(row.Installable);
        Assert.False(row.CanInstall);
        Assert.False(row.IsChecked);
        Assert.Equal("✅ 已装好", row.StatusDisplayText);
        Assert.Equal("安装成功", row.StatusReason);
        Assert.Equal("#2F855A", row.StatusColorHex);
        Assert.Equal("本机已装", row.StatusBadge);

        var failedRow = Row("available", family: "思源黑体", detail: "名字对得上，可一键安装", installable: true);
        failedRow.MarkInstallFailed("下载超时");
        Assert.Equal("failed", failedRow.Status);
        Assert.Equal("✗ 下载超时", failedRow.StatusDisplayText);
        Assert.Equal("#C53030", failedRow.StatusColorHex);
        Assert.Equal("失败", failedRow.StatusBadge);
        Assert.False(failedRow.Installed);

        failedRow.MarkInstallFailed("");
        Assert.Equal("✗ 失败", failedRow.StatusDisplayText);
    }
}
