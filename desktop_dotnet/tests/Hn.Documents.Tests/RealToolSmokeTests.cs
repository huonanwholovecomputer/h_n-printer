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
    public async Task Real_markdown_docx_and_xlsx_convert_when_opt_in_enabled()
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
        Assert.Equal(1, mdResult.PageCount);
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
        Assert.Equal(1, loResult.PageCount);
        Assert.Equal(sourceBytes, File.ReadAllBytes(docx));
        using (var doc = PdfDocument.Open(docxPdf))
        {
            var text = string.Concat(doc.GetPages().SelectMany(p => p.Letters).Select(l => l.Value));
            Assert.Equal(1, doc.NumberOfPages);
            Assert.Contains("真实 LibreOffice 转换验证", text);
            Assert.Contains("第二段", text);
        }

        var xlsx = temp.Combine("real.xlsx");
        using (var zip = ZipFile.Open(xlsx, ZipArchiveMode.Create))
        {
            void Add(string name, string xml)
            {
                var entry = zip.CreateEntry(name);
                using var stream = entry.Open();
                stream.Write(Encoding.UTF8.GetBytes(xml));
            }

            Add("[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
            Add("_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            Add("xl/workbook.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Sheet1\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            Add("xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            Add("xl/worksheets/sheet1.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>项目</t></is></c><c r=\"B1\" t=\"inlineStr\"><is><t>数量</t></is></c></row><row r=\"2\"><c r=\"A2\" t=\"inlineStr\"><is><t>甲</t></is></c><c r=\"B2\"><v>12</v></c></row></sheetData></worksheet>");
        }

        var xlsxPdf = temp.Combine("real_xlsx.pdf");
        var xlsxResult = await DocumentConversionService.ConvertFileAsync(xlsx, xlsxPdf);
        Assert.True(xlsxResult.Ok, xlsxResult.Error);
        Assert.Equal("libreoffice", xlsxResult.Engine);
        Assert.True(xlsxResult.PageCount >= 1);
        using (var doc = PdfDocument.Open(xlsxPdf))
        {
            var text = string.Concat(doc.GetPages().SelectMany(p => p.Letters).Select(l => l.Value));
            Assert.True(doc.NumberOfPages >= 1);
            Assert.Contains("项目", text);
            Assert.Contains("甲", text);
        }

        foreach (var name in new[] { "format_sample.gif", "format_sample.webp", "format_sample.tiff", "multiframe_sample.tiff" })
        {
            var copy = temp.Combine(name);
            File.Copy(LocateFixture(name), copy);
            var pdf = temp.Combine(name + ".pdf");
            var result = await DocumentConversionService.ConvertFileAsync(copy, pdf);
            Assert.True(result.Ok, name + ": " + result.Error);
            Assert.Equal("libreoffice", result.Engine);
            using var doc = PdfDocument.Open(pdf);
            if (name == "multiframe_sample.tiff")
            {
                Assert.Equal(2, doc.NumberOfPages);
                Assert.Equal(2, result.PageCount);
            }
            else
            {
                Assert.Equal(1, doc.NumberOfPages);
                Assert.Equal(1, result.PageCount);
            }
        }

        // 数学公式：auto 且含公式走真实无头 Edge/Chrome + 随程序分发 KaTeX（离线注入），不能回落 wkhtmltopdf。
        var mathMd = temp.Combine("math.md");
        File.WriteAllText(mathMd, "# 公式\n\n质能方程 $E = mc^2$ 与积分：\n\n$$\\int_0^1 x^2\\,dx = \\frac{1}{3}$$\n", new UTF8Encoding(false));
        var mathPdf = temp.Combine("math.pdf");
        var browser = await MarkdownToPdfConverter.ConvertFileAsync(
            mathMd,
            mathPdf,
            runner: null,
            executablePath: null,
            markdownEngine: "browser");
        Assert.True(browser.Ok, browser.Error);
        Assert.Equal("browser-katex", browser.Engine);
        Assert.True(new FileInfo(mathPdf).Length > 10_000, "KaTeX 浏览器产物过小");
        using (var mathDocument = PdfDocument.Open(mathPdf))
        {
            Assert.True(mathDocument.NumberOfPages >= 1);
            Assert.Contains("质能方程", string.Concat(mathDocument.GetPages().Select(p => p.Text)));
        }

        var autoMathPdf = temp.Combine("math-auto.pdf");
        var autoMath = await DocumentConversionService.ConvertFileAsync(mathMd, autoMathPdf);
        Assert.True(autoMath.Ok, autoMath.Error);
        Assert.True(autoMath.PageCount >= 1);

        // Pandoc 引擎：真实 pandoc 自包含 HTML → wkhtmltopdf（中文标题/表格/代码）。
        var pandocMd = temp.Combine("pandoc-sample.md");
        File.WriteAllText(
            pandocMd,
            "# Pandoc 转换\n\n| 列 | 值 |\n|---|---|\n| 甲 | 1 |\n\n正文 `code`\n",
            new UTF8Encoding(false));
        var pandocPdf = temp.Combine("pandoc.pdf");
        var pandoc = await MarkdownToPdfConverter.ConvertFileAsync(pandocMd, pandocPdf, markdownEngine: "pandoc");
        Assert.True(pandoc.Ok, pandoc.Error);
        Assert.Equal("pandoc", pandoc.Engine);
        using (var pandocDocument = PdfDocument.Open(pandocPdf))
        {
            Assert.True(pandocDocument.NumberOfPages >= 1);
            Assert.Contains("Pandoc 转换", string.Concat(pandocDocument.GetPages().Select(p => p.Text)));
        }

        // RTF 路由：真实 LibreOffice 转换。
        var rtf = temp.Combine("legacy.rtf");
        File.WriteAllText(rtf, @"{\rtf1\ansi\deff0 {\fonttbl {\f0 Arial;}}\f0\fs24 RTF conversion test\par Second line}");
        var rtfPdf = temp.Combine("legacy-rtf.pdf");
        var rtfResult = await DocumentConversionService.ConvertFileAsync(rtf, rtfPdf);
        Assert.True(rtfResult.Ok, rtfResult.Error);
        Assert.Equal("libreoffice", rtfResult.Engine);
        using (var rtfDocument = PdfDocument.Open(rtfPdf))
        {
            Assert.True(rtfDocument.NumberOfPages >= 1);
            Assert.Contains("RTF conversion test", string.Concat(rtfDocument.GetPages().Select(p => p.Text)));
        }
    }

    [Fact]
    public async Task Real_word_com_convert_when_explicit_opt_in_enabled()
    {
        if (Environment.GetEnvironmentVariable("HN_REAL_COM") != "1")
        {
            return;
        }

        using var temp = new TempDirectory();
        var docx = temp.Combine("com.docx");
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
            Add("word/document.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>COM 引擎真实转换验证</w:t></w:r></w:p></w:body></w:document>");
        }

        var pdf = temp.Combine("com.pdf");
        var sourceBefore = File.ReadAllBytes(docx);
        var engine = new ComOfficeEngine("word", "Word.Application", timeout: TimeSpan.FromSeconds(25));
        var result = await engine.ConvertAsync(docx, pdf);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("word", result.Engine);
        Assert.Equal(sourceBefore, File.ReadAllBytes(docx));
        using var document = PdfDocument.Open(pdf);
        Assert.True(document.NumberOfPages >= 1);
        Assert.Contains("COM", string.Concat(document.GetPages().SelectMany(p => p.Letters).Select(l => l.Value)));
    }

    [Fact]
    public async Task Real_wps_com_guard_skips_without_touching_existing_wps_processes_when_opt_in()
    {
        if (Environment.GetEnvironmentVariable("HN_REAL_COM") != "1")
        {
            return;
        }

        var existing = new[] { "wps", "wpsoffice", "et" }
            .SelectMany(name => System.Diagnostics.Process.GetProcessesByName(name))
            .Select(p => { using (p) { return p.Id; } })
            .OrderBy(id => id)
            .ToArray();
        if (existing.Length == 0)
        {
            return; // 无既有 WPS 进程时不主动启动 WPS 冒烟（避免干扰本机 Office）
        }

        using var temp = new TempDirectory();
        var docx = temp.Combine("guard.docx");
        File.WriteAllText(docx, "placeholder");
        var pdf = temp.Combine("guard.pdf");
        var engine = new ComOfficeEngine("wps", "KWps.Application", timeout: TimeSpan.FromSeconds(5));
        var result = await engine.ConvertAsync(docx, pdf);
        Assert.False(result.Ok);
        Assert.Equal("COM_BUSY", result.Code);
        Assert.Contains("跳过 COM 引擎", result.Error);
        Assert.False(File.Exists(pdf));
        var after = new[] { "wps", "wpsoffice", "et" }
            .SelectMany(name => System.Diagnostics.Process.GetProcessesByName(name))
            .Select(p => { using (p) { return p.Id; } })
            .OrderBy(id => id)
            .ToArray();
        Assert.Equal(existing, after);
    }

    [Fact]
    public async Task Real_excel_com_convert_xlsx_when_explicit_opt_in_enabled()
    {
        if (Environment.GetEnvironmentVariable("HN_REAL_COM") != "1")
        {
            return;
        }

        using var temp = new TempDirectory();
        var xlsx = temp.Combine("com-book.xlsx");
        using (var zip = ZipFile.Open(xlsx, ZipArchiveMode.Create))
        {
            void Add(string name, string xml)
            {
                var entry = zip.CreateEntry(name);
                using var stream = entry.Open();
                stream.Write(Encoding.UTF8.GetBytes(xml));
            }

            Add("[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
            Add("_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            Add("xl/workbook.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Sheet1\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            Add("xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            Add("xl/worksheets/sheet1.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>Excel COM 验证</t></is></c></row></sheetData></worksheet>");
        }

        var pdf = temp.Combine("com-book.pdf");
        var sourceBefore = File.ReadAllBytes(xlsx);
        var engine = new ComOfficeEngine("excel", "Excel.Application", timeout: TimeSpan.FromSeconds(30), spreadsheet: true);
        var result = await engine.ConvertAsync(xlsx, pdf);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("excel", result.Engine);
        Assert.Equal(sourceBefore, File.ReadAllBytes(xlsx));
        using var document = PdfDocument.Open(pdf);
        Assert.True(document.NumberOfPages >= 1);
        Assert.Contains("Excel COM", string.Concat(document.GetPages().SelectMany(p => p.Letters).Select(l => l.Value)));
    }

    [Fact]
    public async Task Real_wps_spreadsheet_com_guard_skips_existing_wps_processes_when_opt_in()
    {
        if (Environment.GetEnvironmentVariable("HN_REAL_COM") != "1")
        {
            return;
        }

        var existing = new[] { "wps", "wpsoffice", "et" }
            .SelectMany(name => System.Diagnostics.Process.GetProcessesByName(name))
            .Select(p => { using (p) { return p.Id; } })
            .OrderBy(id => id)
            .ToArray();
        if (existing.Length == 0)
        {
            return;
        }

        using var temp = new TempDirectory();
        var xlsx = temp.Combine("guard.xlsx");
        File.WriteAllText(xlsx, "placeholder");
        var pdf = temp.Combine("guard.pdf");
        var engine = new ComOfficeEngine("wps-excel", "KET.Application", timeout: TimeSpan.FromSeconds(5), spreadsheet: true);
        var result = await engine.ConvertAsync(xlsx, pdf);
        Assert.False(result.Ok);
        Assert.Equal("COM_BUSY", result.Code);
        Assert.Contains("跳过 COM 引擎", result.Error);
        Assert.False(File.Exists(pdf));
        var after = new[] { "wps", "wpsoffice", "et" }
            .SelectMany(name => System.Diagnostics.Process.GetProcessesByName(name))
            .Select(p => { using (p) { return p.Id; } })
            .OrderBy(id => id)
            .ToArray();
        Assert.Equal(existing, after);
    }
}
