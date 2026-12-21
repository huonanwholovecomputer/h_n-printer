namespace Hn.Cloud.Tests;

public class FontNameTests
{
    [Fact]
    public void Key_applies_nfkc_subset_prefix_alias_and_strips_spaces_at()
    {
        Assert.Equal("华文琥珀", FontName.Key("ＳＴＨｕｐｏ"));
        Assert.Equal("宋体", FontName.Key("ABCXYZ+SimSun"));
        Assert.Equal("宋体", FontName.Key(" @宋体 "));
        Assert.Equal("timesnewroman", FontName.Key("Times New Roman"));
        Assert.Equal("等线light", FontName.Key(" 等线 Light "));
        Assert.Equal("", FontName.Key(" "));
        Assert.Equal("", FontName.Key(null));
        Assert.Equal("未知字体", FontName.Key(" 未 知 字 体 "));
    }

    [Fact]
    public void SplitFamilyList_splits_semicolons_dedupes_by_key_and_preserves_original_case()
    {
        Assert.Equal(new[] { "黑体", "宋体", "楷体" }, FontName.SplitFamilyList("黑体;黑体; 宋体；楷体").ToArray());
        Assert.Equal(new[] { "SimHei", "KaiTi" }, FontName.SplitFamilyList(" SimHei ; simhei ； KaiTi ").ToArray());
        Assert.Equal(new[] { "times new roman" }, FontName.SplitFamilyList("times new roman").ToArray());
        Assert.Empty(FontName.SplitFamilyList(" ; ； "));
    }

    [Fact]
    public void PsVariants_and_candidates_match_python_reference_lists()
    {
        Assert.Equal(new[] { "timesnewroman", "timesnewromanps", "timesnewromanbold", "timesnewromanpsbold" },
            FontName.PsVariants("timesnewromanps-boldmt").ToArray());
        Assert.Equal(new[] { "timesnewromanps-boldmt", "timesnewroman", "timesnewromanps", "timesnewromanbold", "timesnewromanpsbold" },
            FontName.Candidates("timesnewromanps-boldmt").ToArray());
        Assert.Equal(new[] { "方正书宋_gbk-bold", "方正书宋_gbk", "方正书宋_gbkbold", "方正书宋_gbk-" },
            FontName.Candidates("方正书宋_gbk-bold").ToArray());
        Assert.Empty(FontName.PsVariants(""));
        Assert.Empty(FontName.Candidates(null));
        Assert.Equal(new[] { "宋体" }, FontName.Candidates("SimSun").ToArray());
    }
}
