using System.IO;
using System.Text;
using Hn.Desktop.Diagnostics;

namespace Hn.Desktop.Tests;

public class DocumentConvertCommandTests
{
    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hn-convert-cli-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public string Combine(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose()
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Missing_arguments_print_usage_and_return_2()
    {
        using var writer = new StringWriter();
        var code = DocumentConvertCommand.Run(new[] { "--convert-doc" }, writer);
        Assert.Equal(2, code);
        Assert.Contains("用法：--convert-doc", writer.ToString());
    }

    [Fact]
    public void Converts_txt_and_csv_in_process_without_python_or_printer()
    {
        using var temp = new TempDir();
        var txt = temp.Combine("note.txt");
        File.WriteAllText(txt, "产品内转换验证\n第二行", new UTF8Encoding(false));
        var txtPdf = temp.Combine("note.pdf");
        using (var writer = new StringWriter())
        {
            var code = DocumentConvertCommand.Run(new[] { "--convert-doc", txt, txtPdf }, writer);
            Assert.Equal(0, code);
            var output = writer.ToString();
            Assert.Contains("CONVERT OK engine=text", output);
            Assert.Contains("pages=", output);
            Assert.Contains("out=", output);
        }

        Assert.True(File.Exists(txtPdf));
        Assert.Equal("%PDF", Encoding.Latin1.GetString(File.ReadAllBytes(txtPdf), 0, 4));

        var csv = temp.Combine("table.csv");
        File.WriteAllText(csv, "名称,数量\n甲,2\n", new UTF8Encoding(false));
        var csvPdf = temp.Combine("table.pdf");
        using (var writer = new StringWriter())
        {
            var code = DocumentConvertCommand.Run(new[] { "--convert-doc", csv, csvPdf }, writer);
            Assert.Equal(0, code);
            Assert.Contains("CONVERT OK engine=csv", writer.ToString());
        }

        Assert.True(File.Exists(csvPdf));
        Assert.True(new FileInfo(csvPdf).Length > 100);
    }

    [Fact]
    public void Html_rejection_and_unsupported_or_missing_input_are_readable_failures()
    {
        using var temp = new TempDir();
        var html = temp.Combine("page.html");
        File.WriteAllText(html, "<html><body>x</body></html>");
        var htmlPdf = temp.Combine("page.pdf");
        using (var writer = new StringWriter())
        {
            Assert.Equal(1, DocumentConvertCommand.Run(new[] { "--convert-doc", html, htmlPdf }, writer));
            var output = writer.ToString();
            Assert.Contains("CONVERT FAILED code=HTML_FILE_REJECTED", output);
            Assert.Contains("D-2", output);
        }

        Assert.False(File.Exists(htmlPdf));

        var unknown = temp.Combine("file.xyz");
        File.WriteAllText(unknown, "x");
        using (var writer = new StringWriter())
        {
            Assert.Equal(1, DocumentConvertCommand.Run(new[] { "--convert-doc", unknown, temp.Combine("x.pdf") }, writer));
            Assert.Contains("CONVERT FAILED code=UNSUPPORTED_FORMAT", writer.ToString());
        }

        using (var writer = new StringWriter())
        {
            Assert.Equal(1, DocumentConvertCommand.Run(new[] { "--convert-doc", temp.Combine("missing.txt"), temp.Combine("m.pdf") }, writer));
            Assert.Contains("CONVERT FAILED code=DOCUMENT_NOT_FOUND", writer.ToString());
        }
    }
}
