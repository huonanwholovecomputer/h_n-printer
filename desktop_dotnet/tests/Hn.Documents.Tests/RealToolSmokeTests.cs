using System.IO.Compression;
using System.Text;
using Hn.Documents.Conversion;
using Hn.Documents.External;
using UglyToad.PdfPig;

namespace Hn.Documents.Tests;

/// <summary>
/// 真实外部工具冒烟（P1-03 可执行证据，默认门禁不依赖本机安装工具）：
/// 设置环境变量 HN_REAL_DOC_TOOLS=1 后运行：
///   dotnet test tests/Hn.Documents.Tests/Hn.Documents.Tests.csproj --filter RealToolSmokeTests
/// 在本机存在 wkhtmltopdf / LibreOffice 时真实转换 Markdown（含表格、本地图片、粗体）与 DOCX（含坏字体名修复），
/// 用 PdfPig 校验产物页数与文字；不调用打印机、不联网（Markdown 无远程引用）、不修改源文件。
/// </summary>
public class RealToolSmokeTests
{
    private static string LocateFixture(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "Fixtures", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("找不到测试夹具 " + fileName);
    }

    [Fact]
    public async Task Real_markdown_and_docx_convert_when_opt_in_enabled()
    {
        if (Environment.GetEnvironmentVariable("HN_REAL_DOC_TOOLS") != "1")
        {
            return;
        }

        Assert.False(string.IsNullOrWhiteSpace(ExternalToolLocator.FindWkhtmltopdf()), "未找到 wkhtmltopdf（HN_REAL_DOC_TOOLS=1 需要本机安装）");
        Assert.False(string.IsNullOrWhiteSpace(ExternalToolLocator.FindLibreOffice()), "未找到 LibreOffice（HN_REAL_DOC_TOOLS=1 需要本机安装）");
        using var temp = new TempDirectory();

        var mdDir = temp.Combine("md");
        Directory.CreateDirectory(mdDir);
        File.Copy(LocateFixture("quadrants_200x200.png"), Path.Combine(mdDir, "pic.png"));
        var mdPath = Path.Combine(mdDir, "real.md");
        File.WriteAllText(mdPath, "# 真实转换验证\n\n| 列A | 列B |\n|---|---|\n| 甲 | 1 |\n\n![图](pic.png)\n\n段落 **粗体** 中文\n", new UTF8Encoding(false));
        var mdPdf = temp.Combine("real_md.pdf");
        var mdResult = await DocumentConversionService.ConvertFileAsync(mdPath, mdPdf);
        Assert.True(mdResult.Ok, mdResult.Error);
        Assert.Equal("markdown", mdResult.Engine);
        using (var doc = PdfDocument.Open(mdPdf))
        {
            var text = string.Concat(doc.GetPages().SelectMany(p => p.Letters).Select(l => l.Value)).Replace(" ", string.Empty);
            Assert.True(doc.NumberOfPages >= 1);
            Assert.Contains("真实转换验证", text);
            Assert.Contains("列A", text);
            Assert.Contains("甲", text);
            Assert.Contains("粗体", text);
        }

        var docx = temp.Combine("real.docx");
        using (var zip = ZipFile.Open(docx, ZipArchiveMode.Create))
        {
            void Add(string name, string xml)
            {
                var entry = zip.CreateEntry(name);
                using var stream = entry.Open();
                stream.Write(Encoding.UTF8.GetBytes(xml));
            }

            Add("[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
            Add("_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
            Add("word/document.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:rPr><w:rFonts w:ascii=\"Calibri\" w:hAnsi=\"Calibri\" w:eastAsia=\"黑体;黑体\"/></w:rPr><w:t>真实 LibreOffice 转换验证</w:t></w:r></w:p><w:p><w:r><w:t>第二段</w:t></w:r></w:p><w:sectPr><w:pgSz w:w=\"11906\" w:h=\"16838\"/></w:sectPr></w:body></w:document>");
        }

        var sourceBytes = File.ReadAllBytes(docx);
        var docxPdf = temp.Combine("real_docx.pdf");
        var loResult = await DocumentConversionService.ConvertFileAsync(docx, docxPdf);
        Assert.True(loResult.Ok, loResult.Error);
        Assert.Equal("libreoffice", loResult.Engine);
        Assert.Equal(sourceBytes, File.ReadAllBytes(docx));
        using (var doc = PdfDocument.Open(docxPdf))
        {
            var text = string.Concat(doc.GetPages().SelectMany(p => p.Letters).Select(l => l.Value));
            Assert.Equal(1, doc.NumberOfPages);
            Assert.Contains("真实 LibreOffice 转换验证", text);
            Assert.Contains("第二段", text);
        }
    }
}
