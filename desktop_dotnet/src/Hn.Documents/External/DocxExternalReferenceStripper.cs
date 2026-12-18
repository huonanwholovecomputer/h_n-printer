using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Hn.Documents.External;

/// <summary>剥离结果：CreatedTemp=false 表示没有外部引用，Path 即原文件；CreatedTemp=true 时 Path 是临时副本，调用方负责删除。</summary>
public sealed record DocxStripResult(string Path, int Stripped, bool CreatedTemp);

/// <summary>
/// OOXML .docx 外部引用剥离（P1-03，对应 Python converter._strip_docx_external_refs）：
/// Office 打开文档时会去抓 TargetMode="External" 的链接图片（沙箱也挡不住）。
///   1) 解析 word/_rels/*.rels 删除 TargetMode="External" 的 Relationship 并记下 Id；
///   2) 在对应部件删除只引用这些 Id 的 r:link / r:embed / r:id 属性；
///   3) 把 w:instrText 里 INCLUDEPICTURE / LINK 开头的域指令清空（保留域占位元素）；
/// 按原始字节（Latin1 一一映射）做字节级替换，不重新序列化 XML，避免破坏 mc:Ignorable 命名空间；
/// 没有可剥内容原样返回原路径且不产生临时文件；源文件只读不改。
/// </summary>
public static class DocxExternalReferenceStripper
{
    private static readonly Regex ExternalRel = new(
        "<Relationship\\b[^>]*TargetMode\\s*=\\s*\"External\"[^>]*/>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RelId = new("\\bId\\s*=\\s*\"([^\"]+)\"", RegexOptions.CultureInvariant);
    private static readonly Regex InstrBlock = new(
        "<w:instrText\\b[^>]*>.*?</w:instrText>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex InstrInner = new(
        "<w:instrText\\b[^>]*>(.*?)</w:instrText>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex InnerTags = new("<[^>]+>", RegexOptions.CultureInvariant);

    public static DocxStripResult StripExternalReferences(string srcPath)
    {
        if (string.IsNullOrWhiteSpace(srcPath) || !File.Exists(srcPath))
        {
            throw new DocumentConversionException("DOCX_INVALID", $"docx 文件不存在: {srcPath}");
        }

        var sourceFull = Path.GetFullPath(srcPath);
        var changed = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var externalIds = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var stripped = 0;
        var names = new List<string>();
        try
        {
            using var zip = ZipFile.OpenRead(sourceFull);
            foreach (var entry in zip.Entries)
            {
                names.Add(entry.FullName);
            }

            foreach (var name in names)
            {
                if (!name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase) || !name.Contains("/_rels/", StringComparison.Ordinal))
                {
                    continue;
                }

                var raw = ReadAll(zip, name);
                var text = Latin1(raw);
                var hitIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (Match match in ExternalRel.Matches(text))
                {
                    var idMatch = RelId.Match(match.Value);
                    if (idMatch.Success)
                    {
                        hitIds.Add(idMatch.Groups[1].Value);
                    }
                }

                if (hitIds.Count == 0)
                {
                    continue;
                }

                var body = ExternalRel.Replace(text, string.Empty);
                changed[name] = Bytes(body);
                stripped += hitIds.Count;
                var marker = name.LastIndexOf("/_rels/", StringComparison.Ordinal);
                var baseDir = name[..marker];
                var relsName = name[(marker + "/_rels/".Length)..];
                var part = (baseDir.Length > 0 ? baseDir + "/" : string.Empty) + relsName[..^".rels".Length];
                if (!externalIds.TryGetValue(part, out var ids))
                {
                    ids = new HashSet<string>(StringComparer.Ordinal);
                    externalIds[part] = ids;
                }

                ids.UnionWith(hitIds);
            }

            var targets = new SortedSet<string>(externalIds.Keys, StringComparer.Ordinal);
            foreach (var name in names)
            {
                if (name.StartsWith("word/", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    targets.Add(name);
                }
            }

            foreach (var name in targets)
            {
                if (!names.Contains(name, StringComparer.Ordinal))
                {
                    continue;
                }

                var raw = changed.TryGetValue(name, out var pre) ? pre : ReadAll(zip, name);
                var text = Latin1(raw);
                var output = text;
                if (externalIds.TryGetValue(name, out var idsForPart))
                {
                    foreach (var rid in idsForPart)
                    {
                        var pattern = "\\s[\\w]+:(?:link|embed|id)\\s*=\\s*\"" + Regex.Escape(rid) + "\"";
                        output = Regex.Replace(output, pattern, string.Empty, RegexOptions.CultureInvariant);
                    }
                }

                var instrHits = 0;
                var cleanedText = InstrBlock.Replace(output, match =>
                {
                    var block = match.Value;
                    var inner = InstrInner.Match(block);
                    var innerText = inner.Success ? InnerTags.Replace(inner.Groups[1].Value, string.Empty).Trim() : string.Empty;
                    if (innerText.StartsWith("INCLUDEPICTURE", StringComparison.OrdinalIgnoreCase)
                        || innerText.StartsWith("LINK ", StringComparison.OrdinalIgnoreCase))
                    {
                        instrHits++;
                        var headEnd = block.IndexOf('>');
                        var head = headEnd >= 0 ? block[..(headEnd + 1)] : "<w:instrText>";
                        return head + "</w:instrText>";
                    }

                    return block;
                });
                stripped += instrHits;
                var cleaned = Bytes(cleanedText);
                if (!cleaned.AsSpan().SequenceEqual(raw))
                {
                    changed[name] = cleaned;
                }
            }

            if (changed.Count == 0)
            {
                return new DocxStripResult(sourceFull, 0, false);
            }

            var tempPath = Path.Combine(Path.GetTempPath(), "_hn_noref_" + Guid.NewGuid().ToString("N") + ".docx");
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

            return new DocxStripResult(tempPath, stripped, true);
        }
        catch (DocumentConversionException)
        {
            throw;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new DocumentConversionException("DOCX_INVALID", $"docx 外部引用剥离失败: {exception.Message}", exception);
        }
    }

    private static byte[] ReadAll(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new DocumentConversionException("DOCX_INVALID", $"docx 缺少部件: {name}");
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static string Latin1(byte[] bytes) => Encoding.Latin1.GetString(bytes);

    private static byte[] Bytes(string text) => Encoding.Latin1.GetBytes(text);
}
