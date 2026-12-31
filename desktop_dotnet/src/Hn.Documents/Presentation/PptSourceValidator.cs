using System.IO.Compression;
using System.Text;
using Hn.Core.Presentation;

namespace Hn.Documents.Presentation;

/// <summary>
/// 演示文稿预检（对齐 Python ppt_printer.validate_ppt）：空文件 / EncryptedPackage /
/// .ppt/.dps OLE 头 / .pptx(presentation.xml) 与 .odp(zip) 结构；错误消息中文、错误码稳定。
/// </summary>
public static class PptSourceValidator
{
    private const int HeadBytes = 65536;
    private static readonly byte[] OleHeader = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };

    public static PptValidationResult Check(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return new PptValidationResult(
                false,
                PptErrorCodes.DocumentNotFound,
                $"要转换的演示文稿不存在：{path}",
                string.Empty);
        }

        var full = Path.GetFullPath(path);
        var ext = Path.GetExtension(full).ToLowerInvariant();
        var name = Path.GetFileName(full);
        if (!PptOptions.IsPresentation(ext))
        {
            return new PptValidationResult(
                false,
                PptErrorCodes.UnsupportedFormat,
                $"不是演示文稿文件（支持 .ppt/.pptx/.dps/.odp）：{name}",
                ext);
        }

        try
        {
            long size;
            try
            {
                size = new FileInfo(full).Length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new PptValidationResult(
                    false,
                    PptErrorCodes.CorruptFile,
                    $"演示文稿读取失败：{name}（{exception.Message}）",
                    ext);
            }

            if (size == 0)
            {
                return new PptValidationResult(
                    false,
                    PptErrorCodes.EmptyFile,
                    $"演示文稿是空的（0 字节），无法打印：{name}",
                    ext);
            }

            var head = ReadHead(full, HeadBytes);
            if (ContainsEncryptedPackage(head))
            {
                return new PptValidationResult(
                    false,
                    PptErrorCodes.Encrypted,
                    $"演示文稿已加密（受密码保护），无法打印：{name}\n" +
                    "请在 PowerPoint / WPS 中打开 → 文件 → 信息 → 保护演示文稿 → 用密码进行加密 → 清除密码并保存后重试。",
                    ext);
            }

            if (ext is ".pptx" or ".odp")
            {
                if (head.Length < 2 || head[0] != (byte)'P' || head[1] != (byte)'K')
                {
                    return new PptValidationResult(
                        false,
                        PptErrorCodes.InvalidFormat,
                        $"文件不是有效的 {ext}（不是 zip 结构）：{name}",
                        ext);
                }

                try
                {
                    using var zip = ZipFile.OpenRead(full);
                    var names = new HashSet<string>(zip.Entries.Select(entry => entry.FullName), StringComparer.Ordinal);
                    if (ext == ".pptx")
                    {
                        if (!names.Contains("ppt/presentation.xml"))
                        {
                            return new PptValidationResult(
                                false,
                                PptErrorCodes.InvalidFormat,
                                $"文件里没有 ppt/presentation.xml，不是有效的演示文稿：{name}",
                                ext);
                        }
                    }
                    else if (!names.Contains("content.xml") && !names.Contains("presentation.xml"))
                    {
                        // 标准 ODP 含 content.xml；同时接受 presentation.xml，兼容调用方按 pptx 口径生成的夹具。
                        return new PptValidationResult(
                            false,
                            PptErrorCodes.InvalidFormat,
                            $"文件里没有 content.xml / presentation.xml，不是有效的演示文稿：{name}",
                            ext);
                    }
                }
                catch (InvalidDataException)
                {
                    return new PptValidationResult(
                        false,
                        PptErrorCodes.CorruptFile,
                        $"文件已损坏（zip 结构解析失败）：{name}",
                        ext);
                }
            }
            else if (ext is ".ppt" or ".dps")
            {
                if (head.Length < OleHeader.Length || !head.AsSpan(0, OleHeader.Length).SequenceEqual(OleHeader))
                {
                    return new PptValidationResult(
                        false,
                        PptErrorCodes.InvalidFormat,
                        $"文件不是有效的 {ext}（OLE 复合文档头不对）：{name}",
                        ext);
                }
            }

            return PptValidationResult.Success(ext);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return new PptValidationResult(
                false,
                PptErrorCodes.CorruptFile,
                $"演示文稿读取失败：{name}（{exception.Message}）",
                ext);
        }
    }

    /// <summary>预检失败抛 <see cref="PptExportException"/>（Code 稳定、消息中文）。</summary>
    public static void Validate(string? path)
    {
        var result = Check(path);
        if (!result.Ok)
        {
            throw new PptExportException(result.Code ?? PptErrorCodes.InvalidFormat, result.Error ?? "演示文稿预检失败");
        }
    }

    internal static bool ContainsEncryptedPackage(byte[] head)
    {
        const string marker = "EncryptedPackage";
        if (head.Length < marker.Length)
        {
            return false;
        }

        if (head.AsSpan().IndexOf(Encoding.ASCII.GetBytes(marker)) >= 0)
        {
            return true;
        }

        return head.AsSpan().IndexOf(Encoding.Unicode.GetBytes(marker)) >= 0;
    }

    private static byte[] ReadHead(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = (int)Math.Min(maxBytes, stream.Length);
        var buffer = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = stream.Read(buffer, offset, length - offset);
            if (read <= 0)
            {
                break;
            }

            offset += read;
        }

        return offset == length ? buffer : buffer[..offset];
    }
}
