using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Hn.LocalServer;

/// <summary>本地订单缩略图读取结果（Status 与 stats_server 路由错误码同口径：404 缺失 / 502 文件异常）。</summary>
public readonly record struct LocalThumbReadResult(byte[]? Data, string ContentType, int Pages, string Error, int Status);

/// <summary>
/// 本地订单缩略图存储（对齐 local_print_tool/order_thumbs 查找口径；硬规矩 16 键=(订单号, 文件名)）：
///   · 目录 `<dataDir>/order_thumbs/<安全订单号>/`；订单号不匹配 ^[0-9A-Za-z._-]{1,64}$ 或含 `..`/首尾点
///     → x+sha1(原名)[:16]，绝不拼用户输入路径（对齐 order_thumbs.order_dir）；
///   · 文件名键 = sha1(basename(name.replace('\\','/')).strip().lower())[:20]（与 Python name_key 相同，区分于云端上传键 MD5）；
///     file_name 取调用方传入的 order_files.file_name / job.display_name；
///   · 第 1 页 `<key>.webp|jpg`，第 N 页 `<key>_pN.webp|jpg`；page_count 为同 key 最大页；≤4MiB；仅本机只读，不出站、不进 /api/proxy；
///     Find(page=1) 兼容旧版 C# 写过的 `<key>_p1.jpg`（Python 不读它，但本机存量不能丢）。
///   · PruneExpired / ClearAll 对齐 order_thumbs.prune_expired / clear_all（保留期与真实清理入口共用）。
/// </summary>
public sealed class LocalThumbStore
{
    private static readonly Regex SafeOrder = new("^[0-9A-Za-z._-]{1,64}$", RegexOptions.CultureInvariant);
    private static readonly Regex PageFile = new("^(?<key>[0-9a-f]{20})(?:_p(?<page>\\d{1,3}))?\\.(?<ext>webp|jpg)$", RegexOptions.CultureInvariant);
    private const int MaxBytes = 4 * 1024 * 1024;
    private static readonly object Gate = new();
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

    private static string RootWithSeparator(string root) =>
        Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

    private static bool IsWithinRoot(string root, string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            return full.StartsWith(RootWithSeparator(root), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public string OrderDirectory(string? orderNumber, bool create = false)
    {
        var number = (orderNumber ?? "").Trim();
        if (number.Length == 0) return "";
        if (!SafeOrder.IsMatch(number) || number.StartsWith('.') || number.EndsWith('.') || number.Contains("..", StringComparison.Ordinal))
        {
            number = "x" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(number))).ToLowerInvariant()[..16];
        }

        var directory = Path.Combine(_root, number);
        if (!IsWithinRoot(_root, directory)) return "";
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
        if (data is null || data.Length == 0 || string.IsNullOrWhiteSpace(name)) return "";
        var store = new LocalThumbStore(dataDirectory);
        lock (Gate)
        {
            var dir = store.OrderDirectory(orderNumber, create: true);
            if (dir.Length == 0) return "";
            var key = NameKey(name);
            var target = Path.GetFullPath(Path.Combine(dir, FileName(key, Math.Max(1, page), format)));
            if (!IsWithinRoot(store._root, target)) return "";
            var temp = target + ".part";
            try
            {
                File.WriteAllBytes(temp, data);
                File.Move(temp, target, overwrite: true);
                return target;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
                return "";
            }
        }
    }

    public string Find(string? orderNumber, string? name, int page = 1)
    {
        if (string.IsNullOrWhiteSpace(orderNumber) || string.IsNullOrWhiteSpace(name)) return "";
        var directory = OrderDirectory(orderNumber, create: false);
        if (directory.Length == 0 || !Directory.Exists(directory)) return "";
        var key = NameKey(name);
        page = Math.Max(1, page);
        // 第 1 页顺带兼容旧版 DesktopPrintSink 写出的 `<key>_p1.jpg`（新写入已统一为 `<key>.jpg`）。
        var candidates = page == 1
            ? new[] { key + ".webp", key + ".jpg", key + "_p1.webp", key + "_p1.jpg" }
            : new[] { FileName(key, page, "webp"), FileName(key, page, "jpg") };
        foreach (var candidate in candidates)
        {
            var path = Path.GetFullPath(Path.Combine(directory, candidate));
            if (!IsWithinRoot(_root, path)) continue;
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

    /// <summary>按页读取已落盘的缩略图（默认最多 6 页，对齐 order_thumbs.load_pages 的云端补传上限）。</summary>
    public IReadOnlyList<(int Page, byte[] Data, string Fmt)> LoadPages(string? orderNumber, string? name, int limit = 6)
    {
        var result = new List<(int Page, byte[] Data, string Fmt)>();
        if (string.IsNullOrWhiteSpace(orderNumber) || string.IsNullOrWhiteSpace(name) || limit <= 0) return result;
        var total = Math.Min(limit, PageCount(orderNumber, name));
        for (var page = 1; page <= total; page++)
        {
            var path = Find(orderNumber, name, page);
            if (path.Length == 0) continue;
            try
            {
                var bytes = File.ReadAllBytes(path);
                if (bytes.Length == 0 || bytes.Length > MaxBytes) continue;
                var fmt = path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ? "webp" : "jpeg";
                result.Add((page, bytes, fmt));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 单页读失败不影响其它页（缩略图是锦上添花）。
            }
        }
        return result;
    }

    public LocalThumbReadResult Read(string? orderNumber, string? name, int page)
    {
        var path = Find(orderNumber, name, page);
        var pages = PageCount(orderNumber, name);
        if (path.Length == 0)
        {
            var message = page > 1 && pages > 0
                ? $"这一页没有本地缩略图（本机这份文件共 {pages} 页）"
                : "本机未找到该单缩略图（当前未连接云端，无法查看其他电脑的本地单；若是本机旧单，重打一次即可生成）";
            return new LocalThumbReadResult(null, "", pages, message, 404);
        }
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new LocalThumbReadResult(null, "", pages, "本机缩略图文件读取失败", 404);
        }
        if (bytes.Length == 0 || bytes.Length > MaxBytes)
        {
            return new LocalThumbReadResult(null, "", pages, "本机缩略图文件异常", 502);
        }
        var contentType = path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ? "image/webp" : "image/jpeg";
        return new LocalThumbReadResult(bytes, contentType, pages > 0 ? pages : page, "", 200);
    }

    /// <summary>
    /// 订单换号（离线临时号 -L → 云端正式号）时把缩略图目录合并到新订单号下（对齐 order_thumbs.rename_order）：
    /// 目标目录已存在同名文件时保留目标、删掉旧的；源目录只在清空后删除。返回目标目录（失败/无源时返回目标或空）。
    /// </summary>
    public string RenameOrder(string? oldOrderNumber, string? newOrderNumber)
    {
        var source = OrderDirectory(oldOrderNumber, create: false);
        var target = OrderDirectory(newOrderNumber, create: true);
        if (source.Length == 0 || target.Length == 0) return "";
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) return target;
        lock (Gate)
        {
            if (!Directory.Exists(source)) return target;
            try
            {
                foreach (var file in Directory.EnumerateFiles(source))
                {
                    var fileName = Path.GetFileName(file);
                    if (fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
                    var destination = Path.Combine(target, fileName);
                    try
                    {
                        if (File.Exists(destination)) File.Delete(file);
                        else File.Move(file, destination);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                    }
                }

                if (!Directory.EnumerateFileSystemEntries(source).Any()) Directory.Delete(source);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
            return target;
        }
    }

    /// <summary>按保留时长（小时）清理本机过期订单缩略图目录（按订单目录 mtime，对齐 order_thumbs.prune_expired），返回删除的订单目录数。</summary>
    public int PruneExpired(double retentionHours, DateTimeOffset? now = null)
    {
        if (double.IsNaN(retentionHours) || double.IsInfinity(retentionHours) || retentionHours <= 0) return 0;
        var cutoff = (now ?? DateTimeOffset.UtcNow).UtcDateTime.AddHours(-retentionHours);
        lock (Gate)
        {
            if (!Directory.Exists(_root)) return 0;
            string[] directories;
            try { directories = Directory.GetDirectories(_root); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 0; }
            var removed = 0;
            foreach (var directory in directories)
            {
                try
                {
                    if (!IsWithinRoot(_root, directory)) continue;
                    var info = new DirectoryInfo(directory);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (info.LastWriteTimeUtc >= cutoff) continue;
                    Directory.Delete(directory, recursive: true);
                    removed++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // 正被读取/占用：本次少删一点，下次再清。
                }
            }
            return removed;
        }
    }

    public static int PruneExpired(string dataDirectory, double retentionHours, DateTimeOffset? now = null) =>
        new LocalThumbStore(dataDirectory).PruneExpired(retentionHours, now);

    /// <summary>清空本机所有本地订单缩略图（对齐 order_thumbs.clear_all），返回成功删除的文件张数。</summary>
    public int ClearAll()
    {
        lock (Gate)
        {
            if (!Directory.Exists(_root)) return 0;
            string[] directories;
            try { directories = Directory.GetDirectories(_root); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 0; }
            var removed = 0;
            foreach (var directory in directories)
            {
                try
                {
                    if (!IsWithinRoot(_root, directory)) continue;
                    var info = new DirectoryInfo(directory);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            File.Delete(file);
                            removed++;
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        {
                        }
                    }
                    try { Directory.Delete(directory, recursive: true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
                {
                }
            }
            return removed;
        }
    }

    public static int ClearAll(string dataDirectory) => new LocalThumbStore(dataDirectory).ClearAll();
}
