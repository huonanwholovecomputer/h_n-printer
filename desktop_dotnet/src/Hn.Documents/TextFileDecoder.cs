using System.Text;

namespace Hn.Documents;

/// <summary>
/// 文本文件编码自动探测（P1-03，对齐 Python converter._read_text_auto）：
///   · 先嗅探 BOM（按长→短：UTF-32 LE/BE、UTF-16 LE/BE，UTF-32 不被 UTF-16 截胡）；
///   · 无 BOM 但字节含 NUL：按奇数位/偶数位 NUL 占比识别 UTF-16 LE/BE（纯中文无 BOM 的短文本可能落到后续回退）；
///   · 否则严格 UTF-8（剥 UTF-8 BOM）→ 严格 GBK(CP936) → Latin-1 兜底（永不失败）；
///   · 换行统一转成 \n（等同 Python 文本模式 universal newlines）。
/// 注意：静态注册 CodePagesEncodingProvider（BCL 自带，无需新 NuGet）；绝不吞 IO 异常。
/// </summary>
public static class TextFileDecoder
{
    static TextFileDecoder()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static string ReadTextAuto(string path)
    {
        var raw = File.ReadAllBytes(path);
        return Decode(raw);
    }

    public static string Decode(byte[] raw)
    {
        raw ??= Array.Empty<byte>();
        if (raw.Length == 0)
        {
            return string.Empty;
        }

        string? decoded = null;
        // ① BOM（长→短）
        if (StartsWith(raw, 0xFF, 0xFE, 0x00, 0x00))
        {
            decoded = TryStrict(new UTF32Encoding(bigEndian: false, byteOrderMark: false, throwOnInvalidCharacters: true), raw, 4);
        }
        else if (StartsWith(raw, 0x00, 0x00, 0xFE, 0xFF))
        {
            decoded = TryStrict(new UTF32Encoding(bigEndian: true, byteOrderMark: false, throwOnInvalidCharacters: true), raw, 4);
        }
        else if (StartsWith(raw, 0xFF, 0xFE))
        {
            decoded = TryStrict(new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true), raw, 2);
        }
        else if (StartsWith(raw, 0xFE, 0xFF))
        {
            decoded = TryStrict(new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true), raw, 2);
        }

        // ② 无 BOM UTF-16：看前 8192 字节里 NUL 在奇/偶位置的分布
        if (decoded is null)
        {
            var sampleLength = Math.Min(raw.Length, 8192);
            var hasNul = false;
            for (var index = 0; index < sampleLength; index++)
            {
                if (raw[index] == 0)
                {
                    hasNul = true;
                    break;
                }
            }

            if (hasNul)
            {
                var odd = 0;
                var even = 0;
                for (var index = 0; index < sampleLength; index++)
                {
                    if (raw[index] != 0) continue;
                    if ((index & 1) == 1) odd++;
                    else even++;
                }

                var pairs = sampleLength / 2;
                if (pairs > 0 && (odd * 2 > pairs || even * 2 > pairs))
                {
                    var little = odd >= even;
                    decoded = TryStrict(
                        new UnicodeEncoding(bigEndian: !little, byteOrderMark: false, throwOnInvalidBytes: true),
                        raw,
                        0);
                }
            }
        }

        // ③ UTF-8（剥 UTF-8 BOM）
        if (decoded is null)
        {
            var skip = StartsWith(raw, 0xEF, 0xBB, 0xBF) ? 3 : 0;
            decoded = TryStrict(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true), raw, skip);
        }

        // ④ GBK(CP936)
        if (decoded is null)
        {
            try
            {
                var gbk = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                decoded = gbk.GetString(raw);
            }
            catch (Exception exception) when (exception is DecoderFallbackException or ArgumentException or NotSupportedException)
            {
                decoded = null;
            }
        }

        // ⑤ Latin-1 兜底（单字节一一映射，永不失败）
        decoded ??= Encoding.Latin1.GetString(raw);
        return decoded.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    private static string? TryStrict(Encoding encoding, byte[] raw, int skip)
    {
        try
        {
            return encoding.GetString(raw, skip, raw.Length - skip);
        }
        catch (Exception exception) when (exception is DecoderFallbackException or ArgumentException)
        {
            return null;
        }
    }

    private static bool StartsWith(byte[] raw, params byte[] prefix)
    {
        if (raw.Length < prefix.Length)
        {
            return false;
        }

        for (var index = 0; index < prefix.Length; index++)
        {
            if (raw[index] != prefix[index])
            {
                return false;
            }
        }

        return true;
    }
}
