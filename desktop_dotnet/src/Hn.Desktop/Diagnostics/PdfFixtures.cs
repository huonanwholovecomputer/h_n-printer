using System.IO;
using System.Text;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// 纯 C# 生成 <c>pdf.inspect</c> 自检样本（1 / 7 / 31 页，31 页第 3、4 页横向；加密；200 字节垃圾）。
/// P1-05：不再启动 Python / PyMuPDF；页面用最小的合法 PDF 1.4 手写，加密样本为内嵌测试夹具，损坏样本为垃圾字节。
/// 生成目录在 <c>%TEMP%</c>，Dispose 时删除。
/// </summary>
internal sealed class PdfFixtures : IDisposable
{
    private PdfFixtures(
        string directoryPath,
        string onePagePath,
        string sevenPagePath,
        string thirtyOnePagePath,
        string encryptedPath,
        string corruptPath)
    {
        DirectoryPath = directoryPath;
        OnePagePath = onePagePath;
        SevenPagePath = sevenPagePath;
        ThirtyOnePagePath = thirtyOnePagePath;
        EncryptedPath = encryptedPath;
        CorruptPath = corruptPath;
    }

    public string DirectoryPath { get; }
    public string OnePagePath { get; }
    public string SevenPagePath { get; }
    public string ThirtyOnePagePath { get; }
    public string EncryptedPath { get; }
    public string CorruptPath { get; }

    public static PdfFixtures Create()
    {
        var directoryPath = Path.Combine(
            Path.GetTempPath(),
            "hn-desktop-pdf-fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directoryPath);

        try
        {
            var one = Path.Combine(directoryPath, "one.pdf");
            var seven = Path.Combine(directoryPath, "seven.pdf");
            var thirtyOne = Path.Combine(directoryPath, "thirtyone.pdf");
            File.WriteAllBytes(one, BuildMinimalPdf(1, Array.Empty<int>()));
            File.WriteAllBytes(seven, BuildMinimalPdf(7, Array.Empty<int>()));
            File.WriteAllBytes(thirtyOne, BuildMinimalPdf(31, new[] { 3, 4 }));

            var encrypted = Path.Combine(directoryPath, "encrypted.pdf");
            using (var asset = typeof(PdfFixtures).Assembly.GetManifestResourceStream("Hn.Desktop.Diagnostics.encrypted.pdf")
                               ?? throw new InvalidOperationException("缺少内嵌加密 PDF 夹具资产"))
            using (var output = File.Create(encrypted))
            {
                asset.CopyTo(output);
            }

            var corrupt = Path.Combine(directoryPath, "corrupt.pdf");
            File.WriteAllBytes(corrupt, BuildCorruptBytes(200));

            return new PdfFixtures(directoryPath, one, seven, thirtyOne, encrypted, corrupt);
        }
        catch (Exception)
        {
            TryDeleteDirectory(directoryPath);
            throw;
        }
    }

    public void Dispose() => TryDeleteDirectory(DirectoryPath);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception)
        {
            // 临时目录清理失败不影响测试结论
        }
    }

    private static byte[] BuildCorruptBytes(int size)
    {
        var bytes = new byte[size];
        var seed = Encoding.ASCII.GetBytes("%PDF-1.4 not a real pdf document with broken xref ");
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = seed[i % seed.Length];
        }

        return bytes;
    }

    /// <summary>
    /// 最小 PDF 1.4：Catalog + Pages + Helvetica + 每页一个内容流（BT ... Tj ET）。
    /// 页尺寸纵向 595×842、横向 842×595；横向页号（1-based）由<paramref name="landscapePages"/>指定。
    /// </summary>
    internal static byte[] BuildMinimalPdf(int pageCount, IReadOnlyCollection<int> landscapePages)
    {
        if (pageCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(pageCount));
        }

        var landscape = new HashSet<int>(landscapePages);
        var objects = new List<byte[]>();
        // obj 1 Catalog
        objects.Add(Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"));
        // obj 2 Pages（先占位，页对象编号确定后填 Kids）
        var kids = new StringBuilder();
        for (var i = 0; i < pageCount; i++)
        {
            kids.Append(4 + i * 2).Append(" 0 R ");
        }

        objects.Add(Encoding.ASCII.GetBytes($"<< /Type /Pages /Count {pageCount} /Kids [ {kids.ToString().Trim()} ] >>"));
        // obj 3 字体
        objects.Add(Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));

        for (var i = 0; i < pageCount; i++)
        {
            var pageNumber = i + 1;
            var pageObject = 4 + i * 2;
            var contentObject = pageObject + 1;
            var (width, height) = landscape.Contains(pageNumber) ? (842, 595) : (595, 842);
            objects.Add(Encoding.ASCII.GetBytes(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width} {height}] " +
                $"/Resources << /Font << /F1 3 0 R >> >> /Contents {contentObject} 0 R >>"));
            var stream = Encoding.ASCII.GetBytes($"BT /F1 12 Tf 72 750 Td (page {pageNumber}) Tj ET");
            var content = new List<byte>();
            content.AddRange(Encoding.ASCII.GetBytes($"<< /Length {stream.Length} >>\nstream\n"));
            content.AddRange(stream);
            content.AddRange(Encoding.ASCII.GetBytes("\nendstream"));
            objects.Add(content.ToArray());
        }

        using var buffer = new MemoryStream();
        void WriteAscii(string text) => buffer.Write(Encoding.ASCII.GetBytes(text));
        WriteAscii("%PDF-1.4\n");
        var offsets = new List<long> { 0 };
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(buffer.Position);
            WriteAscii($"{i + 1} 0 obj\n");
            buffer.Write(objects[i]);
            WriteAscii("\nendobj\n");
        }

        var xrefOffset = buffer.Position;
        WriteAscii($"xref\n0 {objects.Count + 1}\n");
        WriteAscii("0000000000 65535 f \n");
        for (var i = 1; i <= objects.Count; i++)
        {
            WriteAscii($"{offsets[i]:D10} 00000 n \n");
        }

        WriteAscii($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return buffer.ToArray();
    }
}
