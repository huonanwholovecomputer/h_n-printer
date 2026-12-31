using System.Globalization;
using System.Text;

namespace Hn.Station;

/// <summary>
/// Dry-run 出纸替身（镜像 <c>local_print_tool/station/printer_dryrun.py</c>）：
/// 手写最小合法 PDF（A4 595×842、Helvetica /F1、每页一个 /Page、正确 xref/trailer），
/// 只用于证明「这一批该出几页」，绝不 import/调用 spooler 或任何真实打印机。
/// </summary>
public static class DryRunPdf
{
    public const int PageWidth = 595;
    public const int PageHeight = 842;
    public const int MinPages = 1;
    public const int MaxPages = 5000;

    /// <summary>把任意文本变成 PDF 字面量里的安全 ASCII（括号/反斜杠转义，非 ASCII 变 ?）。</summary>
    public static string EscapePdfText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var code = rune.Value;
            if (code == '\\' || code == '(' || code == ')')
            {
                sb.Append('\\').Append((char)code);
            }
            else if (code == '\r' || code == '\n' || code == '\t')
            {
                sb.Append(' ');
            }
            else if (code >= 32 && code <= 126)
            {
                sb.Append((char)code);
            }
            else
            {
                sb.Append('?');
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// 生成最小合法 PDF 字节串；<paramref name="pageCount"/> 必须在 1..5000。
    /// 结构与 Python <c>printer_dryrun.build_pdf</c> 逐字节对齐。
    /// </summary>
    public static byte[] BuildPdf(
        int pageCount,
        string title = "",
        string batchId = "",
        IEnumerable<string>? lines = null)
    {
        if (pageCount < MinPages || pageCount > MaxPages)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pageCount),
                pageCount,
                $"page_count 必须在 {MinPages}..{MaxPages}（收到 {pageCount}）");
        }

        var labelLines = (lines ?? Enumerable.Empty<string>())
            .Select(item => item ?? string.Empty)
            .ToList();

        using var output = new MemoryStream();
        // %PDF-1.4\n%\xe2\xe3\xcf\xd3\n —— 高位字节注释标识二进制文件。
        output.Write(new byte[]
        {
            0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x34, 0x0A,
            0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A,
        });

        // 1: catalog, 2: pages tree, 3: font；之后每页两个对象（page, content）。
        const int firstPageObj = 4;
        var kids = new StringBuilder();
        for (var index = 0; index < pageCount; index++)
        {
            if (index > 0)
            {
                kids.Append(' ');
            }

            kids.Append(firstPageObj + 2 * index).Append(" 0 R");
        }

        var offsets = new List<long>(3 + pageCount * 2 + 1) { 0 };
        WriteObject(output, offsets, 1,
            "<< /Type /Catalog /Pages 2 0 R >>");
        WriteObject(output, offsets, 2,
            string.Create(CultureInfo.InvariantCulture,
                $"<< /Type /Pages /Kids [{kids}] /Count {pageCount} >>"));
        WriteObject(output, offsets, 3,
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");

        for (var index = 0; index < pageCount; index++)
        {
            var pageObj = firstPageObj + 2 * index;
            var contentObj = pageObj + 1;
            WriteObject(output, offsets, pageObj,
                string.Create(CultureInfo.InvariantCulture,
                    $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth} {PageHeight}]"
                    + $" /Resources << /Font << /F1 3 0 R >> >> /Contents {contentObj} 0 R >>"));

            var stream = Encoding.ASCII.GetBytes(ContentStream(
                index + 1, pageCount, title, batchId, labelLines));
            offsets.Add(output.Position);
            output.Write(Encoding.ASCII.GetBytes(
                string.Create(CultureInfo.InvariantCulture,
                    $"{contentObj} 0 obj\n<< /Length {stream.Length} >>\nstream\n")));
            output.Write(stream);
            output.Write(Encoding.ASCII.GetBytes("endstream\nendobj\n"));
        }

        var xrefAt = output.Position;
        var size = offsets.Count;
        var builder = new StringBuilder();
        builder.Append(CultureInfo.InvariantCulture, $"xref\n0 {size}\n");
        builder.Append("0000000000 65535 f \n");
        for (var number = 1; number < size; number++)
        {
            builder.Append(offsets[number].ToString("D10", CultureInfo.InvariantCulture));
            builder.Append(" 00000 n \n");
        }

        builder.Append(CultureInfo.InvariantCulture,
            $"trailer\n<< /Size {size} /Root 1 0 R >>\nstartxref\n{xrefAt}\n%%EOF\n");
        output.Write(Encoding.ASCII.GetBytes(builder.ToString()));
        return output.ToArray();
    }

    /// <summary>批次 dry-run PDF 路径：<c>&lt;dataDir&gt;/dryrun/&lt;batchId&gt;.pdf</c>（批次号必须是规范小写 UUID）。</summary>
    public static string BatchPdfPath(string dataDir, string batchId)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            throw new ArgumentException("dataDir 不能为空", nameof(dataDir));
        }

        StationIds.ValidateBatchId(batchId);
        return Path.Combine(dataDir, "dryrun", batchId + ".pdf");
    }

    /// <summary>
    /// 原子写 dry-run PDF（同目录临时文件 + 替换）。返回是否真正创建/覆盖：
    /// <paramref name="overwrite"/> 为 false 且目标已存在时直接返回 false（不覆盖、不校验页数）。
    /// </summary>
    public static bool WriteDryRunPdf(
        string path,
        int pageCount,
        bool overwrite = false,
        string title = "",
        string batchId = "",
        IEnumerable<string>? lines = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("path 不能为空", nameof(path));
        }

        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath) && !overwrite)
        {
            return false;
        }

        var data = BuildPdf(pageCount, title, batchId, lines);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = Path.Combine(
            directory ?? string.Empty,
            "." + Path.GetFileName(fullPath) + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture)
            + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
            tempPath = string.Empty;
            return true;
        }
        finally
        {
            if (tempPath.Length > 0)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    /// <summary>按账本记录渲染批次（页数默认取页数 → expected_sheets → 1）；返回写入/已有路径。</summary>
    public static string RenderBatch(
        StationLedger ledger,
        string batchId,
        string dataDir,
        int? pageCount = null,
        string title = "",
        IEnumerable<string>? lines = null,
        bool overwrite = false)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var record = ledger.GetBatch(batchId)
            ?? throw new LedgerException($"批次不存在：{batchId}");
        var pages = pageCount ?? record.PageCount;
        if (pages == 0)
        {
            pages = record.ExpectedSheets;
        }

        if (pages == 0)
        {
            pages = 1;
        }

        if (string.IsNullOrEmpty(title))
        {
            title = !string.IsNullOrEmpty(record.OrderId)
                ? $"order {record.OrderId}"
                : $"batch {batchId}";
        }

        var path = BatchPdfPath(dataDir, batchId);
        WriteDryRunPdf(path, pages, overwrite, title, batchId, lines);
        return path;
    }

    private static string ContentStream(
        int pageNo,
        int pageCount,
        string title,
        string batchId,
        IReadOnlyList<string> lines)
    {
        var sb = new StringBuilder();
        sb.Append("BT\n");
        sb.Append("/F1 22 Tf\n");
        sb.Append(CultureInfo.InvariantCulture, $"72 {PageHeight - 80} Td\n");
        sb.Append("(HN STATION - DRY RUN) Tj\n");
        sb.Append("0 -36 Td\n");
        sb.Append("/F1 12 Tf\n");
        sb.Append(CultureInfo.InvariantCulture, $"(batch: {EscapePdfText(batchId)}) Tj\n");
        sb.Append("0 -20 Td\n");
        sb.Append(CultureInfo.InvariantCulture, $"(title: {EscapePdfText(title)}) Tj\n");
        sb.Append("0 -20 Td\n");
        sb.Append(CultureInfo.InvariantCulture, $"(page: {pageNo} / {pageCount}) Tj\n");
        var offset = -20;
        foreach (var line in lines)
        {
            sb.Append(offset.ToString(CultureInfo.InvariantCulture)).Append(" Td\n");
            sb.Append(CultureInfo.InvariantCulture, $"({EscapePdfText(line)}) Tj\n");
            offset = -18;
        }

        sb.Append("ET\n");
        return sb.ToString();
    }

    private static void WriteObject(MemoryStream output, List<long> offsets, int number, string body)
    {
        offsets.Add(output.Position);
        output.Write(Encoding.ASCII.GetBytes(
            number.ToString(CultureInfo.InvariantCulture) + " 0 obj\n"));
        output.Write(Encoding.ASCII.GetBytes(body));
        output.Write(Encoding.ASCII.GetBytes("\nendobj\n"));
    }

}
