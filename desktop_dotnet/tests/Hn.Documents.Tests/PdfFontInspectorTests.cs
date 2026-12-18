using System.Text;
using Hn.Documents.Fonts;

namespace Hn.Documents.Tests;

public class PdfFontInspectorTests
{
    [Fact]
    public void Embedded_cjk_fixture_reports_simhei_embedded_and_helvetica_nonembedded()
    {
        var result = PdfFontInspector.Inspect(TestPaths.Fixture("fonts_embedded_cjk.pdf"));

        Assert.True(result.Ok, result.Error);
        Assert.Null(result.Error);
        Assert.Equal(1, result.PageCount);
        Assert.Equal(new[] { "Helvetica", "SimHei" }, result.UsedFontNames);

        var simhei = Assert.Single(result.Fonts, font => font.Name == "SimHei");
        Assert.Equal("TrueType", simhei.Subtype);
        Assert.True(simhei.Embedded);
        Assert.False(simhei.IsType3);

        var helvetica = Assert.Single(result.Fonts, font => font.Name == "Helvetica");
        Assert.Equal("Type1", helvetica.Subtype);
        Assert.False(helvetica.Embedded);
        Assert.False(helvetica.IsType3);

        Assert.Equal(new[] { "Helvetica" }, result.NonEmbeddedFontNames);
        Assert.Empty(result.MissingFontNames);

        var page = Assert.Single(result.Pages);
        Assert.Equal(1, page.PageNumber);
        Assert.Equal(2, page.Fonts.Count);
        Assert.Equal(result.Fonts, page.Fonts);
    }

    [Fact]
    public void Nonembedded_cjk_fixture_reports_stsong_light_type0_cidfonttype0()
    {
        var result = PdfFontInspector.Inspect(TestPaths.Fixture("fonts_nonembedded_cjk.pdf"));

        Assert.True(result.Ok, result.Error);
        Assert.Equal(new[] { "Helvetica", "STSong-Light" }, result.UsedFontNames);

        var stsong = Assert.Single(result.Fonts, font => font.Name == "STSong-Light");
        Assert.Equal("Type0/CIDFontType0", stsong.Subtype);
        Assert.False(stsong.Embedded);
        Assert.False(stsong.IsType3);

        Assert.Equal(new[] { "Helvetica", "STSong-Light" }, result.NonEmbeddedFontNames);
        Assert.Empty(result.MissingFontNames);
    }

    [Fact]
    public void Missing_fonts_only_consider_nonembedded_non_type3_fonts_with_injected_install_check()
    {
        var path = TestPaths.Fixture("fonts_nonembedded_cjk.pdf");
        var asked = new List<string>();
        var result = PdfFontInspector.Inspect(path, name =>
        {
            asked.Add(name);
            return name == "Helvetica";
        });

        Assert.True(result.Ok, result.Error);
        Assert.Equal(new[] { "Helvetica", "STSong-Light" }, asked);
        Assert.Equal(new[] { "STSong-Light" }, result.MissingFontNames);

        var allMissing = PdfFontInspector.Inspect(path, _ => false);
        Assert.Equal(new[] { "Helvetica", "STSong-Light" }, allMissing.MissingFontNames);

        var allInstalled = PdfFontInspector.Inspect(path, _ => true);
        Assert.Empty(allInstalled.MissingFontNames);

        var embeddedAsked = new List<string>();
        var embedded = PdfFontInspector.Inspect(
            TestPaths.Fixture("fonts_embedded_cjk.pdf"),
            name =>
            {
                embeddedAsked.Add(name);
                return false;
            });
        Assert.Equal(new[] { "Helvetica" }, embeddedAsked);
        Assert.Equal(new[] { "Helvetica" }, embedded.MissingFontNames);
    }

    [Fact]
    public void Base14_fixture_reports_helvetica_type1_nonembedded()
    {
        var result = PdfFontInspector.Inspect(TestPaths.Fixture("fonts_base14.pdf"));

        Assert.True(result.Ok, result.Error);
        Assert.Equal(new[] { "Helvetica" }, result.UsedFontNames);
        var font = Assert.Single(result.Fonts);
        Assert.Equal("Helvetica", font.Name);
        Assert.Equal("Type1", font.Subtype);
        Assert.False(font.Embedded);
        Assert.False(font.IsType3);
        Assert.Equal(new[] { "Helvetica" }, result.NonEmbeddedFontNames);
        Assert.Empty(result.MissingFontNames);

        var withCheck = PdfFontInspector.Inspect(TestPaths.Fixture("fonts_base14.pdf"), _ => false);
        Assert.Equal(new[] { "Helvetica" }, withCheck.MissingFontNames);
    }

    [Fact]
    public void Byte_array_and_stream_overloads_match_path_result_and_leave_stream_open()
    {
        var path = TestPaths.Fixture("fonts_embedded_cjk.pdf");
        var bytes = File.ReadAllBytes(path);
        var fromPath = PdfFontInspector.Inspect(path);
        var fromBytes = PdfFontInspector.Inspect(bytes);
        using var stream = new MemoryStream(bytes);
        var fromStream = PdfFontInspector.Inspect(stream);

        Assert.True(fromPath.Ok, fromPath.Error);
        Assert.True(fromBytes.Ok, fromBytes.Error);
        Assert.True(fromStream.Ok, fromStream.Error);
        Assert.Equal(fromPath.Fonts, fromBytes.Fonts);
        Assert.Equal(fromPath.Fonts, fromStream.Fonts);
        Assert.Equal(fromPath.UsedFontNames, fromStream.UsedFontNames);
        Assert.Equal(fromPath.NonEmbeddedFontNames, fromStream.NonEmbeddedFontNames);
        Assert.True(stream.CanRead);
    }

    [Fact]
    public void Missing_corrupt_empty_and_text_inputs_return_failure_without_throwing()
    {
        using var temp = new TempDirectory();
        var missing = PdfFontInspector.Inspect(temp.Combine("missing.pdf"));
        Assert.False(missing.Ok);
        Assert.False(string.IsNullOrWhiteSpace(missing.Error));
        Assert.Empty(missing.Fonts);
        Assert.Empty(missing.UsedFontNames);

        var corruptBytes = Encoding.ASCII.GetBytes("%PDF-1.7\nthis body is garbage and has no xref");
        var corrupt = PdfFontInspector.Inspect(corruptBytes);
        Assert.False(corrupt.Ok);
        Assert.False(string.IsNullOrWhiteSpace(corrupt.Error));
        Assert.Empty(corrupt.UsedFontNames);
        Assert.Empty(corrupt.NonEmbeddedFontNames);
        Assert.Empty(corrupt.MissingFontNames);
        Assert.Empty(corrupt.Pages);
        Assert.Same(PdfFontSummary.Empty, corrupt.Summary);

        var corruptPath = temp.Combine("corrupt.pdf");
        File.WriteAllBytes(corruptPath, corruptBytes);
        var corruptFile = PdfFontInspector.Inspect(corruptPath);
        Assert.False(corruptFile.Ok);
        Assert.False(string.IsNullOrWhiteSpace(corruptFile.Error));

        var textFile = temp.Combine("not_pdf.txt");
        File.WriteAllText(textFile, "not a pdf");
        Assert.False(PdfFontInspector.Inspect(textFile).Ok);
        Assert.False(PdfFontInspector.Inspect(Array.Empty<byte>()).Ok);
        Assert.False(PdfFontInspector.Inspect("   ").Ok);
        Assert.False(PdfFontInspector.Inspect((byte[])null!).Ok);
        Assert.False(PdfFontInspector.Inspect((Stream)null!).Ok);
    }

    [Fact]
    public void Subset_prefix_is_stripped_and_duplicates_are_deduped_per_page_and_globally()
    {
        var result = PdfFontInspector.Inspect(CraftedPdfFactory.TwoPageSubsetAndDuplicate());

        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, result.PageCount);
        Assert.Equal(new[] { "MyFont", "OtherFont" }, result.UsedFontNames);
        Assert.Equal(new[] { "MyFont", "OtherFont" }, result.NonEmbeddedFontNames);
        Assert.Equal(2, result.Fonts.Count);
        Assert.Equal("MyFont", result.Fonts[0].Name);
        Assert.Equal("OtherFont", result.Fonts[1].Name);
        Assert.All(result.Fonts, font => Assert.DoesNotContain("+", font.Name));
        Assert.Equal(new[] { "MyFont" }, result.Pages[0].Fonts.Select(font => font.Name));
        Assert.Equal(new[] { "MyFont", "OtherFont" }, result.Pages[1].Fonts.Select(font => font.Name));
        Assert.Equal(1, result.Pages[0].PageNumber);
        Assert.Equal(2, result.Pages[1].PageNumber);
    }

    [Fact]
    public void Type3_font_is_embedded_never_nonembedded_or_missing_and_skips_install_check()
    {
        var called = new List<string>();
        var result = PdfFontInspector.Inspect(
            CraftedPdfFactory.Type3(),
            name =>
            {
                called.Add(name);
                return false;
            });

        Assert.True(result.Ok, result.Error);
        var font = Assert.Single(result.Fonts);
        Assert.Equal("Type3Font", font.Name);
        Assert.Equal("Type3", font.Subtype);
        Assert.True(font.IsType3);
        Assert.True(font.Embedded);
        Assert.Equal(new[] { "Type3Font" }, result.UsedFontNames);
        Assert.Empty(result.NonEmbeddedFontNames);
        Assert.Empty(result.MissingFontNames);
        Assert.Empty(called);

        var defaultInspect = PdfFontInspector.Inspect(CraftedPdfFactory.Type3());
        Assert.Empty(defaultInspect.NonEmbeddedFontNames);
        Assert.Empty(defaultInspect.MissingFontNames);
    }

    [Fact]
    public void Embedded_flag_requires_nonempty_fontfile_stream()
    {
        var nonEmpty = PdfFontInspector.Inspect(CraftedPdfFactory.TrueTypeWithFontFile2(nonEmptyStream: true));
        Assert.True(nonEmpty.Ok, nonEmpty.Error);
        var font = Assert.Single(nonEmpty.Fonts);
        Assert.Equal("EmbeddedTest", font.Name);
        Assert.Equal("TrueType", font.Subtype);
        Assert.True(font.Embedded);
        Assert.False(font.IsType3);
        Assert.Empty(nonEmpty.NonEmbeddedFontNames);
        Assert.Empty(PdfFontInspector.Inspect(CraftedPdfFactory.TrueTypeWithFontFile2(true), _ => false).MissingFontNames);

        var empty = PdfFontInspector.Inspect(CraftedPdfFactory.TrueTypeWithFontFile2(nonEmptyStream: false));
        Assert.True(empty.Ok, empty.Error);
        var emptyFont = Assert.Single(empty.Fonts);
        Assert.False(emptyFont.Embedded);
        Assert.Equal(new[] { "EmbeddedTest" }, empty.NonEmbeddedFontNames);
        Assert.Equal(
            new[] { "EmbeddedTest" },
            PdfFontInspector.Inspect(CraftedPdfFactory.TrueTypeWithFontFile2(false), _ => false).MissingFontNames);
    }

    [Fact]
    public void Page_inherits_resources_from_parent_pages_node()
    {
        var result = PdfFontInspector.Inspect(CraftedPdfFactory.InheritedResources());

        Assert.True(result.Ok, result.Error);
        var font = Assert.Single(result.Fonts);
        Assert.Equal("Base14Inherited", font.Name);
        Assert.False(font.Embedded);
        Assert.Equal(new[] { "Base14Inherited" }, result.UsedFontNames);
        Assert.Equal(new[] { "Base14Inherited" }, result.NonEmbeddedFontNames);
        Assert.Equal("Base14Inherited", Assert.Single(result.Pages[0].Fonts).Name);
    }

    [Fact]
    public void Fonts_inside_form_xobject_resources_are_reported_on_the_page()
    {
        var result = PdfFontInspector.Inspect(CraftedPdfFactory.FontInsideFormXObject());

        Assert.True(result.Ok, result.Error);
        var font = Assert.Single(result.Fonts);
        Assert.Equal("FormFont", font.Name);
        Assert.Equal("Type1", font.Subtype);
        Assert.False(font.Embedded);
        Assert.Equal("FormFont", Assert.Single(result.Pages[0].Fonts).Name);
    }

    [Fact]
    public void Page_without_fonts_is_successful_with_empty_summary()
    {
        var result = PdfFontInspector.Inspect(CraftedPdfFactory.EmptyPage());

        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.PageCount);
        Assert.Empty(result.Fonts);
        Assert.Empty(result.UsedFontNames);
        Assert.Empty(result.NonEmbeddedFontNames);
        Assert.Empty(result.MissingFontNames);
        var page = Assert.Single(result.Pages);
        Assert.Equal(1, page.PageNumber);
        Assert.Empty(page.Fonts);
    }

    [Fact]
    public void Exception_from_install_callback_is_not_swallowed_as_pdf_failure()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            PdfFontInspector.Inspect(
                TestPaths.Fixture("fonts_base14.pdf"),
                _ => throw new InvalidOperationException("本机字体枚举失败")));
        Assert.Equal("本机字体枚举失败", exception.Message);
    }
}
