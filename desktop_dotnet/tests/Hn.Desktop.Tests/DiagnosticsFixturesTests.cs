using System.IO;
using Hn.Desktop.Diagnostics;
using Hn.Desktop.Engine;
using Hn.Engine.Client;

namespace Hn.Desktop.Tests;

/// <summary>P1-05 前置：自检/诊断 PDF 夹具纯 C# 生成，不依赖 Python/PyMuPDF。</summary>
public class DiagnosticsFixturesTests
{
    [Fact]
    public async Task Fixtures_generate_expected_page_counts_landscape_encrypted_and_corrupt_without_python()
    {
        var originalPython = Environment.GetEnvironmentVariable("HN_PYTHON");
        try
        {
            Environment.SetEnvironmentVariable("HN_PYTHON", @"Z:\definitely-missing\python.exe");
            using var fixtures = PdfFixtures.Create();
            Assert.True(File.Exists(fixtures.OnePagePath));
            Assert.True(File.Exists(fixtures.SevenPagePath));
            Assert.True(File.Exists(fixtures.ThirtyOnePagePath));
            Assert.True(File.Exists(fixtures.EncryptedPath));
            Assert.True(File.Exists(fixtures.CorruptPath));
            Assert.Equal(5, Directory.GetFiles(fixtures.DirectoryPath).Length);

            using var gateway = EngineGateway.CreateDefault();
            var inspect = await gateway.InspectPdfAsync(new[]
            {
                fixtures.OnePagePath, fixtures.SevenPagePath, fixtures.ThirtyOnePagePath,
                fixtures.EncryptedPath, fixtures.CorruptPath,
            });
            Assert.Equal(5, inspect.Items.Count);
            Assert.Equal(1, inspect.Items[0].Pages);
            Assert.Equal(7, inspect.Items[1].Pages);
            Assert.Equal(31, inspect.Items[2].Pages);
            Assert.Equal(new[] { 3, 4 }, inspect.Items[2].LandscapePages);
            Assert.Null(inspect.Items[2].Error);
            Assert.Equal("ENCRYPTED", inspect.Items[3].Error?.Code);
            Assert.Equal("CORRUPT", inspect.Items[4].Error?.Code);

            // 生成物本身是合法 PDF 字节（页数来自原生 PDFium 解析，不是硬编码返回值）
            var firstBytes = File.ReadAllBytes(fixtures.OnePagePath);
            Assert.Equal(0x25, firstBytes[0]); // %
            Assert.EndsWith("%%EOF\n", System.Text.Encoding.ASCII.GetString(firstBytes));
            Assert.Equal(200, new FileInfo(fixtures.CorruptPath).Length);
            Assert.Equal(1425, new FileInfo(fixtures.EncryptedPath).Length);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HN_PYTHON", originalPython);
        }
    }

    [Fact]
    public void Minimal_pdf_generator_is_deterministic_and_validates_arguments()
    {
        var a = PdfFixtures.BuildMinimalPdf(3, new[] { 2 });
        var b = PdfFixtures.BuildMinimalPdf(3, new[] { 2 });
        Assert.Equal(a, b);
        var text = System.Text.Encoding.ASCII.GetString(a);
        Assert.Contains("/Count 3", text);
        Assert.Contains("/MediaBox [0 0 842 595]", text);
        Assert.Contains("/MediaBox [0 0 595 842]", text);
        Assert.Contains("(page 3)", text);
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfFixtures.BuildMinimalPdf(0, Array.Empty<int>()));
    }
}
