using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Hn.LocalServer;

/// <summary>
/// 本地订单缩略图存储（对齐 local_print_tool/order_thumbs 查找口径；硬规矩 16 键=(订单号, 文件名)）：
///   · 目录 `<dataDir>/order_thumbs/<安全订单号>/`；订单号不匹配 ^[0-9A-Za-z._-]{1,64}$ → x+sha1(原名)[:16]，绝不拼用户输入路径；
///   · 文件名键 = sha1(basename(name.replace('\\','/')).strip().lower())[:20]（与 Python name_key 相同，区分于云端上传键 MD5）；
///     file_name 取调用方传入的 order_files.file_name / job.display_name；
///   · 第 1 页 `<key>.webp|jpg`，第 N 页 `<key>_pN.webp|jpg`；page_count 为同 key 最大页；≤4MiB；仅本机只读，不出站、不进 /api/proxy。
/// </summary>
public sealed class LocalThumbStore
{
    private static readonly Regex SafeOrder = new("^[0-9A-Za-z._-]{1,64}$", RegexOptions.CultureInvariant);
    private static readonly Regex PageFile = new("^(?<key>[0-9a-f]{20})(?:_p(?<page>\\d{1,3}))?\\.(?<ext>webp|jpg)$", RegexOptions.CultureInvariant);
    private const int MaxBytes = 4 * 1024 * 1024;
    private readonly string _root;

    public LocalThumbStore(string dataDirectory)
    {
        _root = Path.Combine(Path.GetFullPath(dataDirectory), "order_thumbs");
    }

    public string Root => _root;

    public static string NameKey(string? name)
    {
        var text = (name ?? "").Replace('\\', '/');
        var slash = text.LastIndexOf('/');
        var baseName = (slash >= 0 ? text[(slash + 1)..] : text).Trim().ToLowerInvariant();
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(baseName))).ToLowerInvariant()[..20];
    }

    public string OrderDirectory(string? orderNumber, bool create = false)
    {
        var number = (orderNumber ?? "").Trim();
        if (number.Length == 0) return "";
        if (!SafeOrder.IsMatch(number))
        {
            number = "x" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(number))).ToLowerInvariant()[..16];
        }
        var directory = Path.Combine(_root, number);
        if (create) Directory.CreateDirectory(directory);
        return directory;
    }

    private static string FileName(string key, int page, string format)
    {
        var ext = string.Equals(format, "webp", StringComparison.OrdinalIgnoreCase) ? ".webp" : ".jpg";
        return key + (page <= 1 ? "" : $"_p{page}") + ext;
    }

    public static string Save(string dataDirectory, string orderNumber, string name, byte[] data, string format = "webp", int page = 1)
    {
        if (data.Length == 0 || string.IsNullOrWhiteSpace(name)) return "";
        var store = new LocalThumbStore(dataDirectory);
        var dir = store.OrderDirectory(orderNumber, create: true);
        if (dir.Length == 0) return "";
        var key = NameKey(name);
        var target = Path.GetFullPath(Path.Combine(dir, FileName(key, Math.Max(1, page), format)));
        var rootWithSep = Path.GetFullPath(store._root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!target.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)) return "";
        var temp = target + ".part";
        try
        {
            File.WriteAllBytes(temp, data);
            File.Move(temp, target, overwrite: true);
            return target;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
            return "";
        }
    }

    public string Find(string? orderNumber, string? name, int page = 1)
    {
        if (string.IsNullOrWhiteSpace(orderNumber) || string.IsNullOrWhiteSpace(name)) return "";
        var directory = OrderDirectory(orderNumber, create: false);
        if (directory.Length == 0 || !Directory.Exists(directory)) return "";
        var key = NameKey(name);
        foreach (var ext in new[] { "webp", "jpg" })
        {
            var path = Path.GetFullPath(Path.Combine(directory, FileName(key, page, ext)));
            var rootWithSep = Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)) continue;
            if (File.Exists(path)) return path;
        }
        return "";
    }

    public int PageCount(string? orderNumber, string? name)
    {
        if (string.IsNullOrWhiteSpace(orderNumber) || string.IsNullOrWhiteSpace(name)) return 0;
        var directory = OrderDirectory(orderNumber, create: false);
        if (directory.Length == 0 || !Directory.Exists(directory)) return 0;
        var key = NameKey(name);
        var best = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var match = PageFile.Match(Path.GetFileName(file));
                if (!match.Success || match.Groups["key"].Value != key) continue;
                var page = match.Groups["page"].Success ? int.Parse(match.Groups["page"].Value, System.Globalization.CultureInfo.InvariantCulture) : 1;
                if (page > best) best = page;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
        return best;
    }

    public (byte[]? Data, string ContentType, int Pages, string Error)? Read(string? orderNumber, string? name, int page)
    {
        var path = Find(orderNumber, name, page);
        var pages = PageCount(orderNumber, name);
        if (path.Length == 0)
        {
            var message = page > 1 && pages > 0 ? $"这一页没有本地缩略图（本机这份文件共 {pages} 页）" : "这一单还没有本地缩略图（换新版本地工具重打一次即可生成）";
            return (null, "", pages, message);
        }
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0) return (null, "", pages, "缩略图异常");
            if (bytes.Length > MaxBytes) return (null, "", pages, "缩略图异常");
            var contentType = path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ? "image/webp" : "image/jpeg";
            return (bytes, contentType, pages > 0 ? pages : page, "");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (null, "", pages, "缩略图读不出来");
        }
    }
}
