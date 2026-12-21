using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Hn.Backend.Users;

namespace Hn.Backend.Files;

/// <summary>
/// 缩略图存储（硬规矩 16）：本地单键 = (order_number, file_name)，name_key = md5(name.strip().lower())[:16]；
/// 本地工具回传的云端文件缩略图按 file_id+page 存。只接受 JPEG/WebP 真实魔数，≤512KB。
/// </summary>
public sealed class ThumbnailService
{
    public const int MaxBytes = 512 * 1024;
    private readonly SqliteConnectionFactory _factory;

    public ThumbnailService(SqliteConnectionFactory factory) => _factory = factory;

    public static string NameKey(string? name)
    {
        var normalized = (name ?? "").Trim().ToLowerInvariant();
        return Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant()[..16];
    }

    public static string SniffImageFormat(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return "jpeg";
        if (data.Length >= 12 && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P') return "webp";
        return "";
    }

    private static string Now() => DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static ServiceResult Fail(int status, string message) => new(status, new JsonObject { ["success"] = false, ["message"] = message });

    private static (byte[]? Data, ServiceResult? Fail) DecodeImage(JsonObject payload)
    {
        byte[] data;
        try { data = Convert.FromBase64String(payload["data"]?.GetValue<string>() ?? ""); }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException) { return (null, Fail(400, "图片数据不是合法 base64")); }
        if (data.Length == 0) return (null, Fail(400, "图片数据为空"));
        if (data.Length > MaxBytes) return (null, Fail(400, $"图片过大（{data.Length} > {MaxBytes} 字节）"));
        if (SniffImageFormat(data).Length == 0) return (null, Fail(400, "只接受 JPEG / WebP"));
        return (data, null);
    }

    private static int ReadPage(JsonNode? node)
    {
        var raw = node?.ToJsonString()?.Trim('"') ?? "1";
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var page) ? Math.Clamp(page, 1, 999) : 1;
    }

    /// <summary>POST /api/local/file_thumb：本地打印工具回传云端文件缩略图（设备 admin scope）。</summary>
    public async Task<ServiceResult> UploadFileThumbAsync(JsonObject payload, CancellationToken ct = default)
    {
        var fileId = (payload["file_id"]?.ToString() ?? "").Trim();
        if (fileId.Length == 0) return Fail(400, "缺少 file_id");
        var page = ReadPage(payload["page"]);
        var (data, error) = DecodeImage(payload);
        if (error is not null) return error!;
        var fmt = SniffImageFormat(data!);
        var sizeToken = (payload["size"]?.ToString() ?? "").Trim().ToLowerInvariant();
        if (sizeToken is not ("t" or "p" or "z")) sizeToken = "p";
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT 1 FROM files WHERE id=$id AND deleted_at='' AND path<>''";
            check.Parameters.AddWithValue("$id", fileId);
            if (await check.ExecuteScalarAsync(ct).ConfigureAwait(false) is null) return Fail(404, "文件不存在或已清理");
        }
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO cloud_file_thumbs(file_id, page, fmt, bytes, data, updated_at) VALUES($f,$p,$fmt,$b,$d,$u) ON CONFLICT(file_id,page) DO UPDATE SET fmt=excluded.fmt, bytes=excluded.bytes, data=excluded.data, updated_at=excluded.updated_at";
            cmd.Parameters.AddWithValue("$f", fileId); cmd.Parameters.AddWithValue("$p", page); cmd.Parameters.AddWithValue("$fmt", fmt);
            cmd.Parameters.AddWithValue("$b", data!.Length); cmd.Parameters.AddWithValue("$d", data); cmd.Parameters.AddWithValue("$u", Now());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using var count = conn.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM cloud_file_thumbs WHERE file_id=$f";
        count.Parameters.AddWithValue("$f", fileId);
        var pages = Convert.ToInt32(await count.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["page"] = page, ["size"] = sizeToken, ["fmt"] = fmt, ["bytes"] = data.Length, ["pages"] = pages });
    }

    /// <summary>POST /api/local/order_thumb：本地打印工具回传本地单文件缩略图。</summary>
    public async Task<ServiceResult> UploadOrderThumbAsync(JsonObject payload, CancellationToken ct = default)
    {
        var orderNumber = (payload["order_number"]?.ToString() ?? "").Trim();
        if (orderNumber.Length > 64) orderNumber = orderNumber[..64];
        var name = (payload["name"]?.ToString() ?? "").Trim();
        if (name.Length > 200) name = name[..200];
        if (orderNumber.Length == 0 || name.Length == 0) return Fail(400, "缺少 order_number 或 name");
        var page = ReadPage(payload["page"]);
        var (data, error) = DecodeImage(payload);
        if (error is not null) return error!;
        var fmt = SniffImageFormat(data!);
        var key = NameKey(name);
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT 1 FROM orders WHERE order_number=$n LIMIT 1";
            check.Parameters.AddWithValue("$n", orderNumber);
            if (await check.ExecuteScalarAsync(ct).ConfigureAwait(false) is null) return Fail(404, "订单不存在");
        }
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO local_order_thumbs(order_number, name_key, file_name, page, fmt, bytes, data, updated_at)
                VALUES($o,$k,$n,$p,$fmt,$b,$d,$u)
                ON CONFLICT(order_number,name_key,page) DO UPDATE SET file_name=excluded.file_name, fmt=excluded.fmt, bytes=excluded.bytes, data=excluded.data, updated_at=excluded.updated_at
                """;
            cmd.Parameters.AddWithValue("$o", orderNumber); cmd.Parameters.AddWithValue("$k", key); cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$p", page); cmd.Parameters.AddWithValue("$fmt", fmt); cmd.Parameters.AddWithValue("$b", data!.Length);
            cmd.Parameters.AddWithValue("$d", data); cmd.Parameters.AddWithValue("$u", Now());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        var pages = await CountOrderThumbsAsync(conn, orderNumber, name, ct).ConfigureAwait(false);
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["page"] = page, ["fmt"] = fmt, ["bytes"] = data.Length, ["pages"] = pages });
    }

    public static async Task<int> CountOrderThumbsAsync(Microsoft.Data.Sqlite.SqliteConnection conn, string orderNumber, string name, CancellationToken ct)
    {
        await using var q = conn.CreateCommand();
        q.CommandText = "SELECT COUNT(*) FROM local_order_thumbs WHERE order_number=$o AND name_key=$k";
        q.Parameters.AddWithValue("$o", orderNumber); q.Parameters.AddWithValue("$k", NameKey(name));
        return Convert.ToInt32(await q.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    public async Task<(byte[]? Data, string Mime, int Pages)> GetOrderThumbAsync(string orderNumber, string name, int page, CancellationToken ct = default)
    {
        page = Math.Clamp(page, 1, 999);
        var key = NameKey(name);
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var pages = await CountOrderThumbsAsync(conn, orderNumber, name, ct).ConfigureAwait(false);
        await using var q = conn.CreateCommand();
        q.CommandText = "SELECT fmt, data FROM local_order_thumbs WHERE order_number=$o AND name_key=$k AND page=$p";
        q.Parameters.AddWithValue("$o", orderNumber); q.Parameters.AddWithValue("$k", key); q.Parameters.AddWithValue("$p", page);
        await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) return (null, "image/jpeg", pages);
        var fmt = r.IsDBNull(0) ? "jpeg" : r.GetString(0);
        return ((byte[])r[1], fmt == "webp" ? "image/webp" : "image/jpeg", pages);
    }

    public async Task<(byte[]? Data, string Format)> GetCloudThumbAsync(string fileId, int page, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var q = conn.CreateCommand();
        q.CommandText = "SELECT fmt, data FROM cloud_file_thumbs WHERE file_id=$f AND page=$p";
        q.Parameters.AddWithValue("$f", fileId); q.Parameters.AddWithValue("$p", Math.Clamp(page, 1, 999));
        await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) return (null, "");
        return ((byte[])r[1], r.IsDBNull(0) ? "jpeg" : r.GetString(0));
    }
}
