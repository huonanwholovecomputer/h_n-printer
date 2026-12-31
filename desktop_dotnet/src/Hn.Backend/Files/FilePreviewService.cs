using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Runtime;
using Hn.Backend.Users;

namespace Hn.Backend.Files;

public sealed record PreviewPage(byte[] Bytes, string Format, int TotalPages);

/// <summary>预览转换抽象：默认为空实现（不硬依赖本机 soffice），测试/部署可注入真实或 Fake 转换器。</summary>
public interface IPreviewConverter
{
    Task<PreviewPage?> RenderAsync(string sourcePath, string extension, int page, CancellationToken cancellationToken = default);
}

public sealed class NullPreviewConverter : IPreviewConverter
{
    public Task<PreviewPage?> RenderAsync(string sourcePath, string extension, int page, CancellationToken cancellationToken = default)
        => Task.FromResult<PreviewPage?>(null);
}

/// <summary>
/// 文件预览图：懒生成 + SQLite 缓存；转换前必须取得 MemoryBudgetGate 槽位与跨进程文件锁，释放可靠。
/// 无转换器/不支持的格式回 415（不伪造图片）。
/// </summary>
public sealed class FilePreviewService
{
    private const int MaxDiskPreviewBytes = 16 * 1024 * 1024;
    private static readonly Regex UnsafePreviewIdChars = new("[^0-9A-Za-z_-]", RegexOptions.CultureInvariant);
    private static readonly Regex DiskPreviewName = new(@"^(\d{1,20})(?:_p(\d{1,3}))?(?:_([tpz]))?\.(jpe?g|webp)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly SqliteConnectionFactory _factory;
    private readonly BackendOptions _options;
    private readonly FileStorageService _storage;
    private readonly FileAuditService _audit;
    private readonly MemoryBudgetGate _memory;
    private readonly CrossProcessConversionLock _locks;
    private readonly IPreviewConverter _converter;
    private readonly ThumbnailService _thumbs;
    private readonly ILogger<FilePreviewService> _logger;

    public FilePreviewService(BackendOptions options, SqliteConnectionFactory factory, FileStorageService storage, FileAuditService audit,
        MemoryBudgetGate memory, CrossProcessConversionLock locks, ThumbnailService thumbs, IPreviewConverter? converter, ILogger<FilePreviewService> logger)
    {
        _options = options;
        _factory = factory; _storage = storage; _audit = audit; _memory = memory; _locks = locks; _thumbs = thumbs;
        _converter = converter ?? new NullPreviewConverter(); _logger = logger;
    }

    public string MimeFor(string format) => format.Equals("webp", StringComparison.OrdinalIgnoreCase) ? "image/webp" : "image/jpeg";

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return true; }
    }

    private static bool IsStrictChild(string root, string candidate)
    {
        var cleanRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var prefix = cleanRoot + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return candidate.Length > prefix.Length && candidate.StartsWith(prefix, comparison);
    }

    private static string? SafePreviewId(string? fileId)
    {
        var safe = UnsafePreviewIdChars.Replace(fileId ?? "", "");
        if (safe.Length > 64) safe = safe[..64];
        return safe.Length == 0 ? null : safe;
    }

    private static bool TryReadPreviewFile(string root, string fileName, out byte[]? bytes, out string format)
    {
        bytes = null; format = "jpeg";
        if (string.IsNullOrWhiteSpace(fileName) || string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal) is false
            || fileName.Contains("..", StringComparison.Ordinal)
            || fileName.IndexOfAny(new[] { '/', '\\', Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }) >= 0
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        try
        {
            var full = Path.GetFullPath(Path.Combine(root, fileName));
            if (!IsStrictChild(root, full) || !File.Exists(full) || IsReparsePoint(full)) return false;
            var info = new FileInfo(full);
            if (info.Length <= 0 || info.Length > MaxDiskPreviewBytes) return false;
            bytes = File.ReadAllBytes(full);
            format = full.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ? "webp" : "jpeg";
            return bytes.Length > 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            bytes = null;
            return false;
        }
    }

    private static int ReadDiskPreviewPages(string root, string stem)
    {
        var metaName = stem + ".json";
        try
        {
            var full = Path.GetFullPath(Path.Combine(root, metaName));
            if (!IsStrictChild(root, full) || !File.Exists(full) || IsReparsePoint(full)) return 1;
            if (new FileInfo(full).Length is <= 0 or > 64 * 1024) return 1;
            if (JsonNode.Parse(File.ReadAllText(full)) is JsonObject obj
                && obj["pages"] is JsonValue v && v.TryGetValue<int>(out var pages) && pages > 0)
                return Math.Clamp(pages, 1, 999);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException)
        {
        }
        return 1;
    }

    /// <summary>旧 Flask uploads/previews 只读回退：SQLite 未命中时按 file_id + mtime 命名读盘，不写库。</summary>
    private (byte[] Bytes, string Format, int Pages)? ReadDiskCache(FileStorageService.FileRow row, int page)
    {
        if (string.IsNullOrWhiteSpace(_options.UploadDirectory)) return null;
        string root;
        try { root = Path.GetFullPath(Path.Combine(_options.UploadDirectory, "previews")); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        if (!Directory.Exists(root) || IsReparsePoint(root)) return null;
        var safeId = SafePreviewId(row.Id);
        if (safeId is null) return null;
        page = Math.Clamp(page, 1, 999);
        var mtime = "0";
        try
        {
            if (File.Exists(row.Path))
                mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(row.Path)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        var stem = $"{safeId}_{mtime}";
        var exact = new List<string>();
        if (page <= 1)
        {
            exact.Add($"{stem}.jpg"); exact.Add($"{stem}_z.webp"); exact.Add($"{stem}_p.webp");
            exact.Add($"{stem}_p.jpg"); exact.Add($"{stem}_t.webp"); exact.Add($"{stem}_t.jpg");
        }
        else
        {
            exact.Add($"{stem}_p{page}.jpg"); exact.Add($"{stem}_p{page}_z.webp"); exact.Add($"{stem}_p{page}_p.webp");
            exact.Add($"{stem}_p{page}_p.jpg"); exact.Add($"{stem}_p{page}_t.webp"); exact.Add($"{stem}_p{page}_t.jpg");
        }
        foreach (var name in exact)
            if (TryReadPreviewFile(root, name, out var bytes, out var format))
                return (bytes!, format, Math.Max(page, ReadDiskPreviewPages(root, stem)));

        // 目录同步可能不保留源文件 mtime；精确 stem 未命中时，在 root 内按安全文件名枚举同一 file_id/页。
        var prefix = safeId + "_";
        var scanned = new List<(long Mtime, int Rank, string Stem, string Name)>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
            {
                if (IsReparsePoint(file)) continue;
                var name = Path.GetFileName(file);
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var match = DiskPreviewName.Match(name[prefix.Length..]);
                if (!match.Success) continue;
                var candidatePage = match.Groups[2].Success
                    ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 1;
                if (candidatePage != page) continue;
                var tierRank = match.Groups[3].Success
                    ? (match.Groups[3].Value.Equals("z", StringComparison.OrdinalIgnoreCase) ? 3
                        : match.Groups[3].Value.Equals("p", StringComparison.OrdinalIgnoreCase) ? 2 : 1)
                    : 4;
                if (!long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var mtimeValue)) continue;
                scanned.Add((mtimeValue, tierRank, $"{safeId}_{match.Groups[1].Value}", name));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        foreach (var item in scanned.OrderByDescending(x => x.Mtime).ThenByDescending(x => x.Rank))
            if (TryReadPreviewFile(root, item.Name, out var bytes, out var format))
                return (bytes!, format, Math.Max(page, ReadDiskPreviewPages(root, item.Stem)));
        return null;
    }

    private async Task<(byte[] Bytes, string Format, int Pages)?> ReadCacheAsync(string fileId, int page, CancellationToken ct)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT p.data, p.fmt, COALESCE(m.pages,1) FROM file_previews p LEFT JOIN file_preview_meta m ON m.file_id=p.file_id WHERE p.file_id=$f AND p.page=$p ORDER BY p.updated_at DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$f", fileId); cmd.Parameters.AddWithValue("$p", page);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
        return ((byte[])reader[0], reader.IsDBNull(1) ? "jpeg" : reader.GetString(1), reader.IsDBNull(2) ? 1 : reader.GetInt32(2));
    }

    private async Task StoreAsync(string fileId, int page, byte[] bytes, string format, int totalPages, CancellationToken ct)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT OR REPLACE INTO file_previews(file_id, page, size_tier, fmt, bytes, data, updated_at) VALUES($f,$p,'p',$fmt,$b,$d,$u)";
            cmd.Parameters.AddWithValue("$f", fileId); cmd.Parameters.AddWithValue("$p", page); cmd.Parameters.AddWithValue("$fmt", format);
            cmd.Parameters.AddWithValue("$b", bytes.Length); cmd.Parameters.AddWithValue("$d", bytes); cmd.Parameters.AddWithValue("$u", now);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using (var meta = conn.CreateCommand())
        {
            // rendered = 已缓存页数
            meta.CommandText = "INSERT INTO file_preview_meta(file_id, pages, rendered, source, updated_at) VALUES($f,$pages,(SELECT COUNT(*) FROM file_previews WHERE file_id=$f),'converter',$u) ON CONFLICT(file_id) DO UPDATE SET pages=excluded.pages, rendered=(SELECT COUNT(*) FROM file_previews WHERE file_id=$f), updated_at=excluded.updated_at";
            meta.Parameters.AddWithValue("$f", fileId); meta.Parameters.AddWithValue("$pages", totalPages); meta.Parameters.AddWithValue("$u", now);
            await meta.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<(byte[] Bytes, string Format, int Pages)?> RenderPageAsync(FileStorageService.FileRow row, int page, CancellationToken ct = default)
    {
        var outcome = await RenderPageDetailedAsync(row, page, ct).ConfigureAwait(false);
        return outcome is null || outcome.ResourceDenied ? null : (outcome.Bytes, outcome.Format, outcome.Pages);
    }

    private sealed record PreviewOutcome(byte[] Bytes, string Format, int Pages, bool ResourceDenied);

    private async Task<PreviewOutcome?> RenderPageDetailedAsync(FileStorageService.FileRow row, int page, CancellationToken ct)
    {
        page = Math.Clamp(page, 1, 999);
        var cached = await ReadCacheAsync(row.Id, page, ct).ConfigureAwait(false);
        if (cached is not null) return new PreviewOutcome(cached.Value.Bytes, cached.Value.Format, cached.Value.Pages, false);
        var diskCached = ReadDiskCache(row, page);
        if (diskCached is not null) return new PreviewOutcome(diskCached.Value.Bytes, diskCached.Value.Format, diskCached.Value.Pages, false);
        var ext = Path.GetExtension(row.SavedName).ToLowerInvariant();
        if (!File.Exists(row.Path)) return null;
        var thumb = await _thumbs.GetCloudThumbAsync(row.Id, page, ct).ConfigureAwait(false);
        if (thumb.Data is not null)
        {
            var thumbFormat = thumb.Format.Equals("webp", StringComparison.OrdinalIgnoreCase) ? "webp" : "jpeg";
            await StoreAsync(row.Id, page, thumb.Data, thumbFormat, page, ct).ConfigureAwait(false);
            return new PreviewOutcome(thumb.Data, thumbFormat, page, false);
        }
        // 服务层统一持有 MemoryBudgetGate 租约（按配置的 PreviewMemoryBytes）与全局跨进程预览锁；
        // ProcessPreviewConverter 通过 RenderWithHeldResourcesAsync 不再重入同 key 锁/双扣预算。
        var queueWait = TimeSpan.FromSeconds(Math.Max(1, _options.PreviewQueueWaitSeconds));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var wanted = _options.PreviewMemoryBytes > 0 ? Math.Min(_options.PreviewMemoryBytes, _memory.MaxBytes) : 0;
        MemoryBudgetGate.MemoryBudgetLease? memoryLease = null;
        while (memoryLease is null)
        {
            ct.ThrowIfCancellationRequested();
            memoryLease = _memory.TryAcquire(wanted);
            if (memoryLease is not null) break;
            if (sw.Elapsed >= queueWait) return new PreviewOutcome(Array.Empty<byte>(), "", 0, true);
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
        try
        {
            var remaining = queueWait - sw.Elapsed;
            if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
            await using var fileLock = await _locks.TryAcquireAsync(ProcessPreviewConverter.PreviewLockKey, remaining, ct).ConfigureAwait(false);
            if (fileLock is null) return new PreviewOutcome(Array.Empty<byte>(), "", 0, true);
            cached = await ReadCacheAsync(row.Id, page, ct).ConfigureAwait(false);
            if (cached is not null) return new PreviewOutcome(cached.Value.Bytes, cached.Value.Format, cached.Value.Pages, false);
            var result = _converter is ProcessPreviewConverter managed
                ? await managed.RenderWithHeldResourcesAsync(row.Path, ext, page, ct).ConfigureAwait(false)
                : await _converter.RenderAsync(row.Path, ext, page, ct).ConfigureAwait(false);
            if (result is null || result.Bytes.Length == 0) return null;
            var format = result.Format.Equals("webp", StringComparison.OrdinalIgnoreCase) ? "webp" : "jpeg";
            await StoreAsync(row.Id, page, result.Bytes, format, Math.Max(result.TotalPages, page), ct).ConfigureAwait(false);
            return new PreviewOutcome(result.Bytes, format, Math.Max(result.TotalPages, page), false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogWarning("preview render failed type={Type}", exception.GetType().Name);
            return null;
        }
        finally
        {
            memoryLease.Dispose();
        }
    }

    public async Task<(ServiceResult Result, byte[]? Bytes, string? Mime)> GetPreviewAsync(AuthenticatedUser? user, bool deviceAdmin, string fileId, int page, CancellationToken ct = default)
    {
        var row = await _storage.FindAsync(fileId, ct).ConfigureAwait(false);
        if (row is null) return (Fail(404, "文件不存在或已清理"), null, null);
        if (!deviceAdmin)
        {
            if (user is null) return (Fail(401, "未登录，请先授权"), null, null);
            if (!user.IsAdmin && !string.Equals(row.OpenId, user.OpenId, StringComparison.Ordinal)) return (Fail(403, "无权查看该文件"), null, null);
        }
        var rendered = await RenderPageDetailedAsync(row, page, ct).ConfigureAwait(false);
        if (rendered is null || rendered.Bytes.Length == 0)
        {
            var busy = rendered?.ResourceDenied == true || _memory.Active >= _memory.MaxConcurrent;
            await _audit.RecordAsync("preview", busy ? "denied" : "not_found", fileId, user?.OpenId ?? "", deviceAdmin ? "admin-device" : "user", ct: ct).ConfigureAwait(false);
            return (Fail(busy ? 503 : 415, busy ? "转换资源繁忙，请稍后重试" : "该文件暂时没有预览图"), null, null);
        }
        await _audit.RecordAsync("preview", "ok", fileId, user?.OpenId ?? "", deviceAdmin ? "admin-device" : "user", ct: ct).ConfigureAwait(false);
        return (new ServiceResult(200, new JsonObject()), rendered.Bytes, MimeFor(rendered.Format));
    }

    public async Task<ServiceResult> GetInfoAsync(AuthenticatedUser? user, string fileId, CancellationToken ct = default)
    {
        if (user is null) return new ServiceResult(401, new JsonObject { ["success"] = false, ["message"] = "未登录，请先授权" });
        var row = await _storage.FindAsync(fileId, ct).ConfigureAwait(false);
        if (row is null) return new ServiceResult(404, new JsonObject { ["success"] = false, ["message"] = "文件不存在或已清理" });
        if (!user.IsAdmin && !string.Equals(row.OpenId, user.OpenId, StringComparison.Ordinal))
            return new ServiceResult(403, new JsonObject { ["success"] = false, ["message"] = "无权查看该文件" });
        var rendered = await RenderPageDetailedAsync(row, 1, ct).ConfigureAwait(false);
        if (rendered is null || rendered.Bytes.Length == 0)
        {
            var busy = rendered?.ResourceDenied == true;
            await _audit.RecordAsync("preview", busy ? "denied" : "not_found", fileId, user.OpenId, "user", ct: ct).ConfigureAwait(false);
            return new ServiceResult(busy ? 503 : 415, new JsonObject { ["success"] = false, ["message"] = busy ? "转换资源繁忙，请稍后重试" : "该文件暂时没有预览图" });
        }
        await _audit.RecordAsync("preview", "ok", fileId, user.OpenId, "user", ct: ct).ConfigureAwait(false);
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["pages"] = rendered.Pages, ["rendered"] = 1 });
    }

    private static ServiceResult Fail(int status, string message) => new(status, new JsonObject { ["success"] = false, ["message"] = message });
}
