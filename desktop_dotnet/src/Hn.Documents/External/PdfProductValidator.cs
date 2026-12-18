namespace Hn.Documents.External;

/// <summary>
/// 外部引擎产物真实性校验（对齐 Python _pdf_product_ok）：存在、非空、文件头以 `%PDF` 开头。
/// 用于防止引擎“正常返回”但留下 0 字节/半截/非 PDF 残次品被当成功，或覆盖已有有效输出。
/// </summary>
public static class PdfProductValidator
{
    public static bool LooksLikePdf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0)
            {
                return false;
            }

            Span<byte> header = stackalloc byte[4];
            using var stream = info.OpenRead();
            var read = stream.Read(header);
            return read == 4
                   && header[0] == (byte)'%'
                   && header[1] == (byte)'P'
                   && header[2] == (byte)'D'
                   && header[3] == (byte)'F';
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool HasExpectedExtension(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase);
}
