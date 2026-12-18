using System.Text;

namespace Hn.Documents.Tests;

public class TextFileDecoderTests
{
    [Fact]
    public void Decodes_utf8_and_bom_variants_and_strips_bom()
    {
        Assert.Equal("你好ABC", TextFileDecoder.Decode(Encoding.UTF8.GetBytes("你好ABC")));
        Assert.Equal("你好ABC", TextFileDecoder.Decode(new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("你好ABC")).ToArray()));
        Assert.Equal("你a", TextFileDecoder.Decode(new byte[] { 0xFF, 0xFE, 0x60, 0x4F, 0x61, 0x00 }));
        Assert.Equal("你a", TextFileDecoder.Decode(new byte[] { 0xFE, 0xFF, 0x4F, 0x60, 0x00, 0x61 }));
        Assert.Equal("你a", TextFileDecoder.Decode(new byte[] { 0xFF, 0xFE, 0x00, 0x00, 0x60, 0x4F, 0x00, 0x00, 0x61, 0x00, 0x00, 0x00 }));
        Assert.Equal("你a", TextFileDecoder.Decode(new byte[] { 0x00, 0x00, 0xFE, 0xFF, 0x00, 0x00, 0x4F, 0x60, 0x00, 0x00, 0x00, 0x61 }));
    }

    [Fact]
    public void Detects_bomless_utf16_by_nul_distribution()
    {
        var le = Encoding.Unicode.GetBytes("AB你CD");
        Assert.Contains((byte)0, le);
        Assert.Equal("AB你CD", TextFileDecoder.Decode(le));
        var be = Encoding.BigEndianUnicode.GetBytes("AB你CD");
        Assert.Contains((byte)0, be);
        Assert.Equal("AB你CD", TextFileDecoder.Decode(be));
    }

    [Fact]
    public void Decodes_gbk_and_falls_back_to_latin1_never_throwing()
    {
        Assert.Equal("你好", TextFileDecoder.Decode(new byte[] { 0xC4, 0xE3, 0xBA, 0xC3 }));
        Assert.Equal("\u00810", TextFileDecoder.Decode(new byte[] { 0x81, 0x30 }));
        Assert.Equal(string.Empty, TextFileDecoder.Decode(Array.Empty<byte>()));
        Assert.Equal(string.Empty, TextFileDecoder.Decode(null!));
        var latinHost = Encoding.Latin1.GetBytes("café");
        Assert.Equal("café", TextFileDecoder.Decode(latinHost));
    }

    [Fact]
    public void Normalizes_universal_newlines_and_reads_file()
    {
        Assert.Equal("a\nb\nc", TextFileDecoder.Decode(Encoding.UTF8.GetBytes("a\r\nb\rc")));
        using var temp = new TempDirectory();
        var path = temp.Combine("sample.txt");
        File.WriteAllBytes(path, new byte[] { 0xC4, 0xE3, 0xBA, 0xC3, (byte)'\r', (byte)'\n', (byte)'X' });
        Assert.Equal("你好\nX", TextFileDecoder.ReadTextAuto(path));
        Assert.Throws<FileNotFoundException>(() => TextFileDecoder.ReadTextAuto(temp.Combine("missing.txt")));
    }

    [Fact]
    public async Task Csv_generator_uses_auto_decoded_text_for_gbk_input()
    {
        using var temp = new TempDirectory();
        var csv = temp.Combine("gbk.csv");
        // 「名称,数量\r\n甲,2\r\n」 的 GBK 字节
        var bytes = new byte[]
        {
            0xC3, 0xFB, 0xB3, 0xC6, (byte)',', 0xCA, 0xFD, 0xC1, 0xBF, (byte)'\r', (byte)'\n',
            0xBC, 0xD7, (byte)',', (byte)'2', (byte)'\r', (byte)'\n',
        };
        File.WriteAllBytes(csv, bytes);
        var output = temp.Combine("gbk-table.pdf");
        var result = await Hn.Documents.Conversion.DocumentConversionService.ConvertFileAsync(csv, output);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("csv", result.Engine);
        Assert.True(result.PageCount >= 1);
        var text = string.Concat(PdfTestUtil.Read(output).PageTexts);
        Assert.Contains("名称", text);
        Assert.Contains("甲", text);
    }
}
