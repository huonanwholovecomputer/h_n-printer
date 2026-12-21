using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Users;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Files;

/// <summary>
/// 移动端/设备端文件上传、我的文件、删除、页数查询（只读对照 app.py _upload_file_core 口径）。
/// 每个上传保存自己的副本，危险扩展名/MIME 在落盘前拒绝；配额按 openid 或 publisher_client 独立统计。
/// </summary>
public sealed partial class FileStorageService
{
    public static readonly IReadOnlySet<string> AllowedExtensions = new HashSet<string>(StringComparer.Ordinal)
    { "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "csv", "md", "jpg", "jpeg", "png", "bmp", "gif", "webp", "tiff", "tif" };
    public static readonly IReadOnlySet<string> DangerousExtensions = new HashSet<string>(StringComparer.Ordinal)
    { "html", "htm", "shtml", "xhtml", "svg", "js", "mjs" };
    private static readonly string[] ActiveStatuses = { "queued", "printing", "accepted", "reserved", "scheduled", "waiting", "downloading" };
    private readonly SqliteConnectionFactory _factory;
    private readonly BackendOptions _options;
    private readonly FileAuditService _audit;
    private readonly ILogger<FileStorageService> _logger;
    private readonly HashSet<string> _pendingAnalysis = new(StringComparer.Ordinal);

    public FileStorageService(SqliteConnectionFactory factory, BackendOptions options, FileAuditService audit, ILogger<FileStorageService> logger)
    { _factory = factory; _options = options; _audit = audit; _logger = logger; }

    [GeneratedRegex("^[a-zA-Z0-9_.\\-\\u4e00-\\u9fff ]{1,200}$")]
    private static partial Regex DisplayNameRegex();

    public static string CleanDisplayName(string? raw, string extLower)
    {
        var name = Path.GetFileName((raw ?? "").Trim());
        if (name.Length == 0 || name.Length > 200) return "";
        if (name.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0) return "";
        if (name.Any(c => char.IsControl(c))) return "";
        if (!string.Equals(Path.GetExtension(name).TrimStart('.'), extLower, StringComparison.OrdinalIgnoreCase)) return "";
        return name;
    }

    private static string Now() => DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static JsonObject Fail(int status, string message, string? code = null)
    {
        var body = new JsonObject { ["success"] = false, ["message"] = message };
        if (!string.IsNullOrEmpty(code)) body["code"] = code;
        return new JsonObject { ["__status"] = status, ["__body"] = body };
    }

    private static ServiceResult Result(JsonObject wrapped) => new((int)wrapped["__status"]!, (JsonObject)wrapped["__body"]!);

    public async Task<ServiceResult> UploadAsync(HttpContext context, string uploaderOpenId, string publisherClient = "", CancellationToken ct = default)
    {
        if (!context.Request.HasFormContentType) return new ServiceResult(400, new JsonObject { ["success"] = false, ["message"] = "未找到上传文件" });
        var form = await context.Request.ReadFormAsync(ct).ConfigureAwait(false);
        var file = form.Files.GetFile("file");
        if (file is null) return new ServiceResult(400, new JsonObject { ["success"] = false, ["message"] = "未找到上传文件" });
        var original = Path.GetFileName(file.FileName ?? "");
        if (original.Length == 0) return new ServiceResult(400, new JsonObject { ["success"] = false, ["message"] = "文件名为空" });
        var extLower = Path.GetExtension(original).TrimStart('.').ToLowerInvariant();
        if (!Regex.IsMatch(extLower, "^[a-z0-9]{1,8}$"))
            return new ServiceResult(400, new JsonObject { ["success"] = false, ["message"] = "文件扩展名无效" });
        if (DangerousExtensions.Contains(extLower))
            return new ServiceResult(400, new JsonObject { ["success"] = false, ["message"] = "本服务不支持 HTML/SVG/JS 文件；请另存为 PDF/DOCX 后重试" });
        if (!AllowedExtensions.Contains(extLower))
            return new ServiceResult(400, new JsonObject { ["success"] = false, ["message"] = $"本服务不支持 .{extLower} 文件；支持 PDF/Word/Excel/PPT/TXT/CSV/Markdown/图片，请转换后重试" });
        var contentType = (file.ContentType ?? "").Trim().ToLowerInvariant();
        if (contentType is "text/html" or "application/xhtml+xml" or "image/svg+xml" or "application/javascript" or "text/javascript" or "application/x-javascript")
            return new ServiceResult(400, new JsonObject { ["success"] = false, ["message"] = "本服务不支持 HTML/SVG/JS 文件；请另存为 PDF/DOCX 后重试" });
        var displayName = CleanDisplayName(form["file_name"].ToString(), extLower);
        if (displayName.Length == 0) displayName = original;
        if (file.Length > _options.MaxUploadBytes)
            return new ServiceResult(413, new JsonObject { ["success"] = false, ["message"] = "文件过大" });
        var fileId = Guid.NewGuid().ToString("N");
        var now = Now();
        Directory.CreateDirectory(_options.UploadDirectory);
        var savedName = fileId + "." + extLower;
        var finalPath = Path.Combine(_options.UploadDirectory, savedName);
        var tempPath = finalPath + ".part";
        long size = 0; string md5;
        try
        {
            // 流式写入 .part + 增量 MD5：2 GB 机器上大文件上传不再整份拷进内存两份。
            await using var source = file.OpenReadStream();
            await using var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            var buffer = new byte[81920];
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0) break;
                size += read;
                if (size > _options.MaxUploadBytes)
                {
                    await fs.DisposeAsync().ConfigureAwait(false);
                    try { File.Delete(tempPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    return new ServiceResult(413, new JsonObject { ["success"] = false, ["message"] = "文件过大" });
                }
                hash.AppendData(buffer, 0, read);
                await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            await fs.FlushAsync(ct).ConfigureAwait(false);
            // Windows 下必须先关闭临时文件写句柄，随后 File.Move 才能成功（否则共享冲突 → 500 文件保存失败）。
            await fs.DisposeAsync().ConfigureAwait(false);
            md5 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
            var quota = publisherClient.Length > 0 ? _options.PublisherQuotaBytes : _options.UserQuotaBytes;
            if (quota > 0)
            {
                await using var q = conn.CreateCommand();
                q.CommandText = publisherClient.Length > 0
                    ? "SELECT COALESCE(SUM(size),0) FROM files WHERE publisher_client=$o AND deleted_at='' AND path<>''"
                    : "SELECT COALESCE(SUM(size),0) FROM files WHERE openid=$o AND deleted_at='' AND path<>''";
                q.Parameters.AddWithValue("$o", publisherClient.Length > 0 ? publisherClient : uploaderOpenId);
                var used = Convert.ToInt64(await q.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
                if (used + size > quota)
                {
                    try { File.Delete(tempPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    return new ServiceResult(413, new JsonObject { ["success"] = false, ["message"] = "存储配额已满，请删除旧文件后再上传", ["code"] = "QUOTA_EXCEEDED", ["quota_mb"] = quota / (1024 * 1024), ["used_mb"] = Math.Round(used / 1048576.0, 1) });
                }
            }
            File.Move(tempPath, finalPath, overwrite: true);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO files(id, original_name, saved_name, path, size, created_at, page_count, openid, md5, page_count_verified, publisher_client, retention_hours, deleted_at, mime)
                    VALUES($id,$n,$s,$p,$size,$c,0,$o,$m,0,$pc,0,'',$mime)
                    """;
                cmd.Parameters.AddWithValue("$id", fileId);
                cmd.Parameters.AddWithValue("$n", displayName);
                cmd.Parameters.AddWithValue("$s", savedName);
                cmd.Parameters.AddWithValue("$p", finalPath);
                cmd.Parameters.AddWithValue("$size", size);
                cmd.Parameters.AddWithValue("$c", now);
                cmd.Parameters.AddWithValue("$o", uploaderOpenId);
                cmd.Parameters.AddWithValue("$m", md5);
                cmd.Parameters.AddWithValue("$pc", publisherClient);
                cmd.Parameters.AddWithValue("$mime", contentType);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            try { File.Delete(tempPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return new ServiceResult(500, new JsonObject { ["success"] = false, ["message"] = "文件保存失败" });
        }
        catch (OperationCanceledException)
        {
            try { File.Delete(tempPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        await _audit.RecordAsync("upload", "ok", fileId, uploaderOpenId, publisherClient.Length > 0 ? "publisher" : "user", "." + extLower, ct: ct).ConfigureAwait(false);
        _logger.LogInformation("file uploaded id={FileId} size={Size} ext={Ext}", fileId, size, extLower);
        return new ServiceResult(200, new JsonObject
        {
            ["success"] = true, ["message"] = "文件上传成功", ["file_id"] = fileId, ["original_name"] = displayName,
            ["size"] = size, ["page_count"] = 0, ["server_ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
    }

    public sealed record FileRow(string Id, string OriginalName, string SavedName, string Path, long Size, string CreatedAt, int PageCount, int PageCountVerified, string OpenId, int RetentionHours, string PublisherClient);

    public async Task<FileRow?> FindAsync(string fileId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(fileId) || fileId.Length > 128) return null;
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, original_name, saved_name, path, size, created_at, page_count, page_count_verified, openid, retention_hours, publisher_client FROM files WHERE id=$id AND deleted_at='' AND path<>''";
        cmd.Parameters.AddWithValue("$id", fileId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
        return new FileRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), reader.GetString(5),
            reader.IsDBNull(6) ? 0 : reader.GetInt32(6), reader.IsDBNull(7) ? 0 : reader.GetInt32(7), reader.IsDBNull(8) ? "" : reader.GetString(8),
            reader.IsDBNull(9) ? 0 : reader.GetInt32(9), reader.IsDBNull(10) ? "" : reader.GetString(10));
    }

    private static bool ActiveStatus(string? status) => status is not null && ActiveStatuses.Contains(status);

    public async Task<ServiceResult> GetFilePageAsync(AuthenticatedUser user, string fileId, CancellationToken ct = default)
    {
        var row = await FindAsync(fileId, ct).ConfigureAwait(false);
        if (row is null) return new ServiceResult(404, new JsonObject { ["success"] = false, ["message"] = "文件不存在或已清理" });
        if (!user.IsAdmin && !string.Equals(row.OpenId, user.OpenId, StringComparison.Ordinal))
            return new ServiceResult(403, new JsonObject { ["success"] = false, ["message"] = "无权查看该文件" });
        await using var pc = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var pq = pc.CreateCommand();
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-Math.Max(1, _options.DeviceOnlineTimeoutSeconds)).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        pq.CommandText = "SELECT CASE WHEN EXISTS(SELECT 1 FROM devices WHERE deleted_at='' AND last_seen>=$cut) THEN 1 ELSE 0 END";
        pq.Parameters.AddWithValue("$cut", cutoff);
        var printerOnline = Convert.ToInt32(await pq.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0;
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "ok", ["page_count"] = row.PageCount, ["verified"] = row.PageCountVerified != 0, ["printer_online"] = printerOnline });
    }

    public ServiceResult CancelPageAnalysis(AuthenticatedUser user)
    {
        lock (_pendingAnalysis) _pendingAnalysis.Clear();
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "已取消页数分析" });
    }

    private async Task<List<(string FileId, long OrderId, string OrderNumber, string FileName)>> LatestOrdersAsync(SqliteConnection conn, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var list = new List<(string, long, string, string)>();
        if (ids.Count == 0) return list;
        var marks = string.Join(",", ids.Select((_, i) => "$p" + i));
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT of1.file_id, COALESCE(o.id,0), COALESCE(o.order_number,''), of1.file_name FROM order_files of1 LEFT JOIN orders o ON o.id=of1.order_id WHERE of1.file_id IN ({marks}) AND of1.file_name<>'' ORDER BY of1.id DESC";
        for (var i = 0; i < ids.Count; i++) cmd.Parameters.AddWithValue("$p" + i, ids[i]);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add((reader.GetString(0), reader.IsDBNull(1) ? 0 : reader.GetInt64(1), reader.IsDBNull(2) ? "" : reader.GetString(2), reader.IsDBNull(3) ? "" : reader.GetString(3)));
        return list;
    }

    private async Task<HashSet<string>> BusyFilesAsync(SqliteConnection conn, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var busy = new HashSet<string>(StringComparer.Ordinal);
        if (ids.Count == 0) return busy;
        var marks = string.Join(",", ids.Select((_, i) => "$p" + i));
        var sts = string.Join(",", ActiveStatuses.Select((_, i) => "$s" + i));
        async Task Collect(string sql)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            for (var i = 0; i < ids.Count; i++) cmd.Parameters.AddWithValue("$p" + i, ids[i]);
            for (var i = 0; i < ActiveStatuses.Length; i++) cmd.Parameters.AddWithValue("$s" + i, ActiveStatuses[i]);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) if (!reader.IsDBNull(0)) busy.Add(reader.GetString(0));
        }
        await Collect($"SELECT DISTINCT file_id FROM order_files WHERE file_id IN ({marks}) AND status IN ({sts})").ConfigureAwait(false);
        await Collect($"SELECT DISTINCT file_id FROM orders WHERE file_id IN ({marks}) AND status IN ({sts})").ConfigureAwait(false);
        return busy;
    }

    private static async Task<int> ReadGlobalRetentionHoursAsync(SqliteConnection conn, CancellationToken ct)
    {
        int globalHours = 168;
        var daysRaw = await FlagAsync(conn, "storage_retention_days", ct).ConfigureAwait(false);
        var hoursRaw = await FlagAsync(conn, "storage_retention_hours", ct).ConfigureAwait(false);
        if (daysRaw is not null || hoursRaw is not null)
        {
            globalHours = (int.TryParse(daysRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? Math.Clamp(d, 0, 30) : 0) * 24
                + (int.TryParse(hoursRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ? Math.Clamp(h, 0, 23) : 0);
        }
        return globalHours;
    }

    private static async Task<string?> FlagAsync(SqliteConnection conn, string key, CancellationToken ct)
    {
        await using var q = conn.CreateCommand();
        q.CommandText = "SELECT value FROM app_flags WHERE key=$k";
        q.Parameters.AddWithValue("$k", key);
        return await q.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    private static JsonObject BuildItem(FileRow row, string displayName, (long OrderId, string OrderNumber)? order, bool busy, int globalHours)
    {
        int retention;
        string mode;
        if (row.RetentionHours == -1) { retention = -1; mode = "immediate"; }
        else if (row.RetentionHours > 0) { retention = Math.Min(row.RetentionHours, 168); mode = "custom"; }
        else { retention = globalHours; mode = "global"; }
        var label = retention < 0 ? "打印完成立即删除" : $"{retention} 小时";
        return new JsonObject
        {
            ["id"] = row.Id, ["original_name"] = displayName, ["size"] = row.Size, ["created_at"] = row.CreatedAt,
            ["page_count"] = row.PageCount, ["page_count_verified"] = row.PageCountVerified != 0,
            ["retention_hours"] = row.RetentionHours, ["retention_mode"] = mode, ["retention_label"] = label,
            ["in_active_order"] = busy, ["order_id"] = order?.OrderId ?? 0, ["order_number"] = order?.OrderNumber ?? "",
            ["has_preview"] = Path.GetExtension(row.SavedName).ToLowerInvariant() is ".pdf" or ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx",
        };
    }

    public async Task<ServiceResult> ListMyFilesAsync(AuthenticatedUser user, int page, int perPage, CancellationToken ct = default)
    {
        page = Math.Max(1, page); perPage = Math.Clamp(perPage, 1, 50);
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        long total;
        await using (var count = conn.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM files WHERE openid=$o AND deleted_at='' AND path<>''";
            count.Parameters.AddWithValue("$o", user.OpenId);
            total = Convert.ToInt64(await count.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }
        var rows = new List<FileRow>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, original_name, saved_name, path, size, created_at, page_count, page_count_verified, openid, retention_hours, publisher_client FROM files WHERE openid=$o AND deleted_at='' AND path<>'' ORDER BY created_at DESC, id DESC LIMIT $l OFFSET $off";
            cmd.Parameters.AddWithValue("$o", user.OpenId); cmd.Parameters.AddWithValue("$l", perPage); cmd.Parameters.AddWithValue("$off", (page - 1) * perPage);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                rows.Add(new FileRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), reader.GetString(5),
                    reader.IsDBNull(6) ? 0 : reader.GetInt32(6), reader.IsDBNull(7) ? 0 : reader.GetInt32(7), reader.IsDBNull(8) ? "" : reader.GetString(8),
                    reader.IsDBNull(9) ? 0 : reader.GetInt32(9), reader.IsDBNull(10) ? "" : reader.GetString(10)));
        }
        var ids = rows.Select(r => r.Id).ToList();
        var busy = await BusyFilesAsync(conn, ids, ct).ConfigureAwait(false);
        var latest = await LatestOrdersAsync(conn, ids, ct).ConfigureAwait(false);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var orders = new Dictionary<string, (long, string)>(StringComparer.Ordinal);
        foreach (var item in latest)
        {
            if (item.FileName.Length > 0 && !names.ContainsKey(item.FileId)) names[item.FileId] = item.FileName;
            if (!orders.ContainsKey(item.FileId)) orders[item.FileId] = (item.OrderId, item.OrderNumber);
        }
        var files = new JsonArray();
        var globalHours = await ReadGlobalRetentionHoursAsync(conn, ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            orders.TryGetValue(row.Id, out var order);
            var hasOrder = orders.ContainsKey(row.Id);
            files.Add(BuildItem(row, names.GetValueOrDefault(row.Id) ?? row.OriginalName, hasOrder ? order : null, busy.Contains(row.Id), globalHours));
        }
        await _audit.RecordAsync("list", "ok", openid: user.OpenId, actor: "user", count: files.Count, ct: ct).ConfigureAwait(false);
        return new ServiceResult(200, new JsonObject
        {
            ["success"] = true, ["files"] = files, ["total"] = total, ["page"] = page, ["per_page"] = perPage, ["has_more"] = page * perPage < total,
        });
    }

    public async Task<ServiceResult> GetFileDetailAsync(AuthenticatedUser user, string fileId, CancellationToken ct = default)
    {
        var row = await FindAsync(fileId, ct).ConfigureAwait(false);
        if (row is null) return new ServiceResult(404, new JsonObject { ["success"] = false, ["message"] = "文件不存在或已清理" });
        if (!user.IsAdmin && !string.Equals(row.OpenId, user.OpenId, StringComparison.Ordinal))
            return new ServiceResult(403, new JsonObject { ["success"] = false, ["message"] = "无权查看该文件" });
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var ids = new List<string> { row.Id };
        var busy = await BusyFilesAsync(conn, ids, ct).ConfigureAwait(false);
        var latest = await LatestOrdersAsync(conn, ids, ct).ConfigureAwait(false);
        var first = latest.FirstOrDefault();
        var display = !string.IsNullOrEmpty(first.FileName) ? first.FileName : row.OriginalName;
        var globalHours = await ReadGlobalRetentionHoursAsync(conn, ct).ConfigureAwait(false);
        return new ServiceResult(200, new JsonObject
        {
            ["success"] = true,
            ["file"] = BuildItem(row, display, first.FileId is null ? null : (first.OrderId, first.OrderNumber), busy.Contains(row.Id), globalHours),
        });
    }

    public async Task<ServiceResult> DeleteMyFileAsync(AuthenticatedUser user, string fileId, CancellationToken ct = default)
    {
        var row = await FindAsync(fileId, ct).ConfigureAwait(false);
        if (row is null)
        {
            await _audit.RecordAsync("delete", "not_found", fileId, user.OpenId, "user", ct: ct).ConfigureAwait(false);
            return new ServiceResult(404, new JsonObject { ["success"] = false, ["message"] = "文件不存在或已清理" });
        }
        if (!user.IsAdmin && !string.Equals(row.OpenId, user.OpenId, StringComparison.Ordinal))
        {
            await _audit.RecordAsync("delete", "denied", fileId, user.OpenId, "user", ct: ct).ConfigureAwait(false);
            return new ServiceResult(403, new JsonObject { ["success"] = false, ["message"] = "无权删除该文件" });
        }
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var busy = await BusyFilesAsync(conn, new[] { fileId }, ct).ConfigureAwait(false);
        if (busy.Contains(fileId))
        {
            await _audit.RecordAsync("delete", "conflict", fileId, user.OpenId, "user", ct: ct).ConfigureAwait(false);
            return new ServiceResult(409, new JsonObject { ["success"] = false, ["message"] = "文件正在订单中，暂时不能删除" });
        }
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE files SET deleted_at=$t, path='' WHERE id=$id AND deleted_at=''";
            cmd.Parameters.AddWithValue("$t", Now()); cmd.Parameters.AddWithValue("$id", fileId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        try { if (File.Exists(row.Path)) File.Delete(row.Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        await _audit.RecordAsync("delete", "ok", fileId, user.OpenId, "user", Path.GetExtension(row.SavedName), ct: ct).ConfigureAwait(false);
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "文件已删除", ["file_id"] = fileId });
    }
}
