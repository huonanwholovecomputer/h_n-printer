using System.IO;
using System.IO.Compression;
using System.Text;
using Hn.Desktop.Diagnostics;
using Hn.Desktop.Engine;
using Hn.Documents.Conversion;

namespace Hn.Desktop.Tests;

public class ShadowCorpusBoundaryTests
{
    private static string TempRoot() =>
        Path.Combine(Path.GetTempPath(), "hn-shadow-corpus-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Empty_pdf_is_rejected_by_dry_run_and_shadow_without_manifest()
    {
        var root = TempRoot();
        Directory.CreateDirectory(root);
        try
        {
            var empty = Path.Combine(root, "empty.pdf");
            File.WriteAllBytes(empty, Array.Empty<byte>());
            using var gateway = EngineGateway.CreateDefault();
            var dryEx = await Assert.ThrowsAsync<InvalidOperationException>(() => DryRunCommand.ExecuteAsync(
                gateway, empty, Path.Combine(root, "dry"), pageRange: "", copies: 1,
                first: "odd", reverseSecond: true, secondRotate180: true, dpi: 72));
            Assert.False(string.IsNullOrWhiteSpace(dryEx.Message));
            Assert.False(File.Exists(Path.Combine(root, "dry", "manifest.json")));
            var shadowEx = Assert.Throws<InvalidOperationException>(() => ShadowRunCommand.Execute(
                empty, Path.Combine(root, "shadow"), pageRange: "", copies: 1,
                first: "odd", reverseSecond: true, secondRotate180: true, dpi: 72, modeText: "manual"));
            Assert.False(string.IsNullOrWhiteSpace(shadowEx.Message));
            Assert.False(File.Exists(Path.Combine(root, "shadow", "manifest.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void AddZipEntry(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name);
        using var stream = entry.Open();
        stream.Write(Encoding.UTF8.GetBytes(text));
    }

    private static string CreateMinimalDocx(string path)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        AddZipEntry(zip, "[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
        AddZipEntry(zip, "_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
        AddZipEntry(zip, "word/document.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>影子语料：真实 DOCX 转换</w:t></w:r></w:p></w:body></w:document>");
        return path;
    }

    private static string CreateMinimalXlsx(string path)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        AddZipEntry(zip, "[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
        AddZipEntry(zip, "_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
        AddZipEntry(zip, "xl/workbook.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Sheet1\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
        AddZipEntry(zip, "xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
        AddZipEntry(zip, "xl/worksheets/sheet1.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>影子语料 XLSX</t></is></c><c r=\"B1\"><v>7</v></c></row></sheetData></worksheet>");
        return path;
    }

    /// <summary>
    /// 可执行真实工具证据（默认门禁不依赖本机工具；HN_REAL_DOC_TOOLS=1 时运行）：
    /// Markdown / DOCX / XLSX 经 DocumentConversionService 真实转成 PDF，再喂给 dry-run 与 shadow，
    /// 校验两者逐槽一致、printAttempted=false。日志：artifacts/real_shadow_corpus.log。
    /// </summary>
    [Fact]
    public async Task Real_converted_markdown_docx_xlsx_feed_dry_run_and_shadow_when_enabled()
    {
        if (Environment.GetEnvironmentVariable("HN_REAL_DOC_TOOLS") != "1")
        {
            return;
        }

        var root = TempRoot();
        Directory.CreateDirectory(root);
        try
        {
            var md = Path.Combine(root, "real.md");
            File.WriteAllText(md, "# 影子语料 Markdown\n\n| 列 | 值 |\n|---|---|\n| 甲 | 1 |\n\n正文 **粗体**\n", new UTF8Encoding(false));
            var docx = CreateMinimalDocx(Path.Combine(root, "real.docx"));
            var xlsx = CreateMinimalXlsx(Path.Combine(root, "real.xlsx"));
            var sources = new[] { ("markdown", md), ("docx", docx), ("xlsx", xlsx) };
            using var gateway = EngineGateway.CreateDefault();
            foreach (var (label, input) in sources)
            {
                var pdf = Path.Combine(root, label + ".pdf");
                var converted = await DocumentConversionService.ConvertFileAsync(input, pdf);
                Assert.True(converted.Ok, $"{label}: {converted.Error}");
                Assert.True(converted.PageCount >= 1, $"{label}: pages={converted.PageCount}");
                var dry = await DryRunCommand.ExecuteAsync(
                    gateway, pdf, Path.Combine(root, label + "-dry"), pageRange: "", copies: 1,
                    first: "odd", reverseSecond: true, secondRotate180: true, dpi: 72);
                var shadow = ShadowRunCommand.Execute(
                    pdf, Path.Combine(root, label + "-shadow"), pageRange: "", copies: 1,
                    first: "odd", reverseSecond: true, secondRotate180: true, dpi: 72, modeText: "manual");
                Assert.Equal(dry.PageCount, shadow.PageCount);
                Assert.Equal(dry.Pages, shadow.Pages);
                Assert.Equal(dry.SheetCount, shadow.SheetCount);
                Assert.Equal(dry.BlankSlotsFirst, shadow.BlankSlotsFirst);
                Assert.Equal(dry.BlankSlotsSecond, shadow.BlankSlotsSecond);
                Assert.Equal(dry.RenderedFiles, shadow.RenderedFiles);
                Assert.Equal(
                    dry.Slots.Select(s => (s.Pass, s.Index, s.Sheet, s.Page, s.Rotated, s.PixelWidth, s.PixelHeight)).ToArray(),
                    shadow.Slots.Select(s => (s.Pass, s.Index, s.Sheet, s.Page, s.Rotated, s.PixelWidth, s.PixelHeight)).ToArray());
                Assert.False(shadow.PrintAttempted);
                Assert.True(File.Exists(Path.Combine(root, label + "-shadow", "manifest.json")));
                Assert.True(File.Exists(Path.Combine(root, label + "-shadow", "record-events.ndjson")));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
