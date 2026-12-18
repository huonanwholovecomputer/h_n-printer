using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Hn.Documents.External;

/// <summary>字体名修复结果：CreatedTemp=false 表示无需修改，Path 为原文件。</summary>
public sealed record DocxFontRepairResult(string Path, int FixedCount, bool CreatedTemp);

/// <summary>
/// DOCX 字体名修复（P1-03，对齐 Python converter._repair_docx_font_names + font_check 的族名拆分）：
/// 部分生成器把字体名写成列表（`黑体;黑体` / `宋体；黑体`），Word 当成单一字体名匹配失败 → 静默回落默认字体。
/// 只修改临时副本：遍历 `word/*.xml` 的 &lt;w:rFonts&gt; 元素，把 ascii/hAnsi/eastAsia/cs 属性中含 `;` 或 `；` 的值
/// 归一成第一个非空族名；没有分隔符、无任何可修内容的部件和源文件一字节不动；无可修时返回原路径不产生临时文件。
/// 坏 zip 抛 DOCX_INVALID（由上层决定是否按原文件继续）。
/// </summary>
public static class DocxFontNameRepairer
{
    private static readonly Regex RFontsElement = new(
        "<w:rFonts\\b[^>]*/?>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RFontsAttr = new(
        "\\b(w:ascii|w:hAnsi|w:eastAsia|w:cs)\\s*=\\s*\"([^\"]*)\"",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly char[] FamilySeparators = { ';', '；' };

    public static bool IsBrokenFamilyName(string? name) =>
        !string.IsNullOrEmpty(name) && name.IndexOfAny(FamilySeparators) >= 0;

    public static string PrimaryFamilyName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return string.Empty;
        }

        foreach (var part in name.Split(FamilySeparators))
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return name;
    }

    public static DocxFontRepairResult Repair(string srcPath)
    {
        if (string.IsNullOrWhiteSpace(srcPath) || !File.Exists(srcPath))
        {
            throw new DocumentConversionException("DOCX_INVALID", $"docx 文件不存在: {srcPath}");
        }

        var sourceFull = Path.GetFullPath(srcPath);
        var changed = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var fixedCount = 0;
        try
        {
            using var zip = ZipFile.OpenRead(sourceFull);
            foreach (var entry in zip.Entries)
            {
                var name = entry.FullName;
                if (!name.StartsWith("word/", StringComparison.Ordinal) || !name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                byte[] raw;
                using (var stream = entry.Open())
                using (var memory = new MemoryStream())
                {
                    stream.CopyTo(memory);
                    raw = memory.ToArray();
                }

                var quick = Encoding.UTF8.GetString(raw);
                if (!quick.Contains(';') && !quick.Contains('；'))
                {
                    continue;
                }

                var updated = RFontsElement.Replace(quick, element => RFontsAttr.Replace(element.Value, attribute =>
                {
                    var attr = attribute.Groups[1].Value;
                    var value = attribute.Groups[2].Value;
                    if (!IsBrokenFamilyName(value))
                    {
                        return attribute.Value;
                    }

                    var primary = PrimaryFamilyName(value);
                    if (string.IsNullOrWhiteSpace(primary) || string.Equals(primary, value, StringComparison.Ordinal))
                    {
                        return attribute.Value;
                    }

                    fixedCount++;
                    return attr + "=\"" + primary + "\"";
                }));
                if (!string.Equals(updated, quick, StringComparison.Ordinal))
                {
                    changed[name] = Encoding.UTF8.GetBytes(updated);
                }
            }

            if (changed.Count == 0)
            {
                return new DocxFontRepairResult(sourceFull, fixedCount, false);
            }

            var tempPath = Path.Combine(Path.GetTempPath(), "_hn_fontfix_" + Guid.NewGuid().ToString("N") + ".docx");
            try
            {
                using var outputFile = File.Create(tempPath);
                using var outputZip = new ZipArchive(outputFile, ZipArchiveMode.Create);
                foreach (var entry in zip.Entries)
                {
                    var created = outputZip.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                    created.LastWriteTime = entry.LastWriteTime;
                    using var target = created.Open();
                    if (changed.TryGetValue(entry.FullName, out var data))
                    {
                        target.Write(data);
                    }
                    else
                    {
                        using var from = entry.Open();
                        from.CopyTo(target);
                    }
                }
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception)
                {
                    // 清理失败不覆盖原异常
                }

                throw;
            }

            return new DocxFontRepairResult(tempPath, fixedCount, true);
        }
        catch (DocumentConversionException)
        {
            throw;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new DocumentConversionException("DOCX_INVALID", $"docx 字体名修复失败: {exception.Message}", exception);
        }
    }
}
