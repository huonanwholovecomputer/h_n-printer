using System.Globalization;
using System.Text.RegularExpressions;

namespace Hn.LocalServer;

/// <summary>
/// 云端代理路径白名单（对齐 stats_server.normalize_proxy_target；S2-10 ⑤）：
///   · `/api/proxy/<rest>` → 目标 `/api<rest>`；先拒绝反斜杠/NUL/`.`/`..`/空段/编码越界；
///   · 只认精确白名单 + 带数字 id 的三条 COS 下载码动作（绝不做前缀通配）；
///   · 缩略图/预览端点（/api/local/file_thumb、/api/admin/file_preview、/api/local/file_preview、
///     /api/local/order_thumb 等）不在白名单内——硬规矩 16：图片走独立只读路由，绝不进 /api/proxy。
/// </summary>
public static class SettlementProxyPolicy
{
    public const string Prefix = "/api/proxy";

    public static readonly IReadOnlySet<string> AllowedTargets = new HashSet<string>(StringComparer.Ordinal)
    {
        "/api/admin/dl/codes",
        "/api/admin/dl/switch",
        "/api/admin/order_status",
        "/api/admin/order_type",
        "/api/admin/order_user",
        "/api/admin/statistics/months",
        "/api/admin/statistics/revenue",
        "/api/finance/config",
        "/api/fonts/admin/bind",
        "/api/fonts/admin/delete",
        "/api/fonts/admin/list",
        "/api/fonts/admin/stats",
        "/api/fonts/admin/update",
        "/api/pricing",
        "/api/printer/bind_owner",
        "/api/printer/capability",
        "/api/printer/devices",
        "/api/printer/devices/cleanup",
        "/api/printer/devices/delete",
    };

    private static readonly Regex AllowedPattern = new(@"^/api/admin/dl/codes/\d{1,12}/(?:rotate|revoke|extend)$", RegexOptions.CultureInvariant);

    public static (string Target, string Code) Normalize(string? proxyPath)
    {
        if (string.IsNullOrEmpty(proxyPath) || !proxyPath.StartsWith(Prefix + "/", StringComparison.Ordinal)) return ("", "bad_path");
        var rest = proxyPath[Prefix.Length..];
        string decoded;
        try { decoded = Uri.UnescapeDataString(rest); }
        catch (UriFormatException) { return ("", "bad_path"); }
        foreach (var probe in new[] { rest, decoded })
        {
            if (probe.Contains('\\') || probe.Contains('\0')) return ("", "bad_path");
            var segments = probe.Split('/');
            var start = segments.Length > 0 && segments[0].Length == 0 ? 1 : 0;
            for (var i = start; i < segments.Length; i++)
            {
                var segment = segments[i];
                if (segment is "" or "." or "..") return ("", "bad_path");
            }
        }

        var target = "/api" + rest;
        // Python posixpath.normpath 等价：反斜杠/重复斜杠/点段均已拒，且必须以 /api 开头无 /../ 等
        if (!target.StartsWith("/api/", StringComparison.Ordinal) || target.Contains("//", StringComparison.Ordinal) || target.Contains("/./", StringComparison.Ordinal) || target.Contains("/../", StringComparison.Ordinal))
        {
            return ("", "bad_path");
        }

        if (!AllowedTargets.Contains(target) && !AllowedPattern.IsMatch(target)) return ("", "not_allowed");
        return (target, "");
    }

    public static bool IsThumbnailPath(string? path)
    {
        var text = (path ?? "").ToLowerInvariant();
        return text.Contains("thumb", StringComparison.Ordinal) || text.Contains("file_preview", StringComparison.Ordinal) || text.Contains("preview", StringComparison.Ordinal);
    }

    /// <summary>剥离客户端查询串里的 token/t/key/access_token（防止覆盖出站令牌；出站走 X-Printer-Token 头）。</summary>
    public static string StripTokenFromQuery(string? query)
    {
        var raw = (query ?? "").TrimStart('?');
        if (raw.Length == 0) return "";
        var pairs = raw.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(pair =>
            {
                var name = pair.Split('=', 2)[0];
                try { name = Uri.UnescapeDataString(name); } catch (UriFormatException) { }
                return !(name.Equals("token", StringComparison.OrdinalIgnoreCase) || name.Equals("t", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("key", StringComparison.OrdinalIgnoreCase) || name.Equals("access_token", StringComparison.OrdinalIgnoreCase));
            });
        return string.Join("&", pairs);
    }

    public static string? ExtractTokenQuery(string? query)
    {
        var raw = (query ?? "").TrimStart('?');
        foreach (var pair in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length != 2) continue;
            var name = parts[0];
            try { name = Uri.UnescapeDataString(name); } catch (UriFormatException) { }
            if (name.Equals("token", StringComparison.OrdinalIgnoreCase))
            {
                try { return Uri.UnescapeDataString(parts[1].Replace("+", " ")); } catch (UriFormatException) { return null; }
            }
        }
        return null;
    }
}
