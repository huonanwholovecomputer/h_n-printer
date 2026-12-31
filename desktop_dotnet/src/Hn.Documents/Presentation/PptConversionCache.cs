using System.Security.Cryptography;
using Hn.Core.Presentation;
using Hn.Documents.External;

namespace Hn.Documents.Presentation;

/// <summary>
/// 演示文稿 PDF 转换缓存（H-6 隔离）：
///   · key 只用 <see cref="PptOptions.CacheKey"/>：{md5}[_landscape/_portrait]_ppt{pp|wps|lo}[_o{sig}]；
///     默认选项/空签名不带 _o；不同版式/引擎/方向各自独立文件，绝不以裸 md5 命名 PPT 产物；
///   · 查找按调用方给出的「可用引擎顺序」逐个匹配该引擎的 key，只命中可用引擎且校验 %PDF 头；
///   · 写入以唯一临时文件 + 原子覆盖替换 {key}.pdf，失败不破坏已有缓存；
///   · metadata 写入 index.json（engine/options/signature/hash/time 等），由 <see cref="PdfConversionCacheIndex"/>
///     的跨线程+跨进程锁保护。
/// </summary>
public sealed class PptConversionCache
{
    public const string IndexFileName = "index.json";
    private const int HashBufferSize = 1 << 20;

    public PptConversionCache(string cacheDirectory)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory))
        {
            throw new ArgumentException("缓存目录不能为空", nameof(cacheDirectory));
        }

        CacheDirectory = PdfConversionCacheIndex.NormalizeDirectory(cacheDirectory);
        Index = new PdfConversionCacheIndex(CacheDirectory);
    }

    public string CacheDirectory { get; }

    public PdfConversionCacheIndex Index { get; }

    public string PathForKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)
            || key.IndexOf(Path.DirectorySeparatorChar) >= 0
            || key.IndexOf(Path.AltDirectorySeparatorChar) >= 0
            || key.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("缓存 key 非法", nameof(key));
        }

        return Path.Combine(CacheDirectory, key + ".pdf");
    }

    /// <summary>流式计算源文件 MD5（32 位小写十六进制；大文件不整块读入内存）。</summary>
    public static string ComputeMd5(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var buffer = new byte[HashBufferSize];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>流式计算 SHA-256（32 字节 / 64 位小写十六进制）。</summary>
    public static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[HashBufferSize];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// 按 <paramref name="availableEnginesInOrder"/>（只应包含当前可用引擎，顺序即优先级）查缓存。
    /// 命中条件：对应 key 的 PDF 文件存在、非空且以 %PDF 开头；裸 md5 文件永远不命中。
    /// </summary>
    public PptCacheHit? FindCached(
        string sourceMd5,
        string imageOrientation,
        PptLayoutOptions? options,
        IEnumerable<string> availableEnginesInOrder)
    {
        ArgumentNullException.ThrowIfNull(availableEnginesInOrder);
        var md5 = (sourceMd5 ?? string.Empty).Trim();
        if (md5.Length == 0)
        {
            return null;
        }

        foreach (var rawEngine in availableEnginesInOrder)
        {
            var engine = PptPrinter.NormalizeEngineName(rawEngine);
            if (engine.Length == 0)
            {
                continue;
            }

            var key = PptOptions.CacheKey(md5, imageOrientation, engine, options);
            if (key.Length == 0)
            {
                continue;
            }

            string path;
            try
            {
                path = PathForKey(key);
            }
            catch (ArgumentException)
            {
                continue;
            }

            if (!PdfProductValidator.LooksLikePdf(path))
            {
                continue;
            }

            var metadata = Index.TryGetMetadata(key) ?? BuildFallbackMetadata(md5, imageOrientation, engine, options);
            metadata = metadata with { Engine = engine };
            return new PptCacheHit(path, key, engine, metadata);
        }

        return null;
    }

    /// <summary>
    /// 原子写入缓存 PDF：先写同目录唯一临时文件（校验源为非空 %PDF），再覆盖替换目标；失败不影响已有缓存。
    /// 成功后更新 index.json 元数据（附带 PDF 字节数 / SHA-256 / 时间）。返回缓存 PDF 路径。
    /// </summary>
    public string Store(string key, string generatedPdfPath, PptCacheMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("缓存 key 不能为空", nameof(key));
        }

        if (!PdfProductValidator.LooksLikePdf(generatedPdfPath))
        {
            throw new InvalidOperationException($"生成的 PDF 无效（空文件或非 PDF），不写入缓存：{generatedPdfPath}");
        }

        if (IsBareMd5Key(key))
        {
            throw new ArgumentException("演示文稿缓存 key 必须带引擎 tag，不能使用裸 md5", nameof(key));
        }

        Directory.CreateDirectory(CacheDirectory);
        var target = PathForKey(key);
        var temp = Path.Combine(CacheDirectory, "." + key + "-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(generatedPdfPath, temp, overwrite: false);
            using (var stream = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, target, overwrite: true);
            temp = string.Empty;
        }
        finally
        {
            if (temp.Length > 0)
            {
                try
                {
                    if (File.Exists(temp))
                    {
                        File.Delete(temp);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        var enriched = metadata with
        {
            PdfBytes = metadata.PdfBytes > 0 ? metadata.PdfBytes : new FileInfo(target).Length,
            PdfSha256 = string.IsNullOrWhiteSpace(metadata.PdfSha256) ? ComputeSha256(target) : metadata.PdfSha256,
            OptionsSignature = string.IsNullOrEmpty(metadata.OptionsSignature) ? string.Empty : metadata.OptionsSignature,
            CreatedUtc = metadata.CreatedUtc == default ? DateTimeOffset.UtcNow : metadata.CreatedUtc,
        };
        try
        {
            Index.Upsert(key, PptCacheMetadataJson.ToJson(enriched));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TimeoutException)
        {
            // PDF 已原子落缓存；索引写失败不回滚产物、不弄坏旧索引，转换仍按成功处理。
        }

        return target;
    }

    private static PptCacheMetadata BuildFallbackMetadata(
        string md5,
        string imageOrientation,
        string engine,
        PptLayoutOptions? options)
    {
        var norm = PptOptions.Normalize(options);
        var signature = PptOptions.Signature(options);
        var honored = engine != PptOptions.EngineLibreOffice || signature.Length == 0;
        var warning = engine == PptOptions.EngineLibreOffice && !honored
            ? "LibreOffice 兜底只支持整页幻灯片：演示文稿版式/讲义设置未生效，本次按每页 1 张幻灯片导出。"
            : null;
        return new PptCacheMetadata
        {
            Engine = engine,
            Layout = engine == PptOptions.EngineLibreOffice ? PptOptions.LayoutSlides : norm.Layout,
            SourceMd5 = md5,
            ImageOrientation = imageOrientation,
            OptionsSignature = signature,
            OptionsJson = PptOptions.ToJson(norm).ToJsonString(),
            OptionsHonored = honored,
            Warning = warning,
            Fallback = engine == PptOptions.EngineLibreOffice,
            CreatedUtc = DateTimeOffset.UtcNow,
        };
    }

    private static bool IsBareMd5Key(string key)
    {
        if (key.Length != 32)
        {
            return false;
        }

        foreach (var ch in key)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }
}
