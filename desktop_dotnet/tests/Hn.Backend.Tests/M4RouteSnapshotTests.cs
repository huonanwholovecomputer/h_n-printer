using System.Text.Json;
using System.Text.RegularExpressions;
using Hn.Backend;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Hn.Backend.Tests;

/// <summary>
/// M4 路由基线：逐条对照 Python 4.9.3 的 backend_route_snapshot.json（135 条登记项 / 130 个唯一路径）。
/// Flask 自动补的 HEAD/OPTIONS 属框架行为，不要求 ASP.NET 逐条显式映射；业务方法必须一一对应。
/// Flask /static/&lt;path:filename&gt; 是后端静态目录托管，C# 后端没有对应静态站需求，明确跳过并在验收报告注明。
/// </summary>
public class M4RouteSnapshotTests
{
    private static readonly Regex AngledParam = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex BracedParam = new("\\{[^}]+\\}", RegexOptions.Compiled);
    private static readonly HashSet<string> IgnoredActualRoutes = new(StringComparer.Ordinal) { "/api/health" };

    private static string RepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("找不到仓库测试夹具: " + relative);
    }

    private static string Normalize(string path) =>
        BracedParam.Replace(AngledParam.Replace(path.Trim(), "{}"), "{}");

    [Fact]
    public async Task Backend_routes_match_python_route_snapshot_entry_by_entry()
    {
        var snapshotPath = RepoFile(Path.Combine("other", "tests", "fixtures", "backend_route_snapshot.json"));
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(snapshotPath));
        var routeEntries = doc.RootElement.GetProperty("routes").EnumerateArray().ToList();
        Assert.Equal(135, routeEntries.Count);
        Assert.Equal(130, routeEntries.Select(e => Normalize(e[0].GetString() ?? "")).Distinct(StringComparer.Ordinal).Count());

        var expected = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var rows = new List<(string RawPath, string Endpoint, string[] BusinessMethods)>();
        foreach (var entry in routeEntries)
        {
            var rawPath = entry[0].GetString() ?? "";
            var endpoint = entry[2].GetString() ?? "";
            var methods = entry[1].EnumerateArray().Select(m => (m.GetString() ?? "").ToUpperInvariant()).ToList();
            var business = methods.Where(m => m is not ("HEAD" or "OPTIONS")).Distinct(StringComparer.Ordinal).ToArray();
            rows.Add((rawPath, endpoint, business));
            var key = Normalize(rawPath);
            if (!expected.TryGetValue(key, out var set)) expected[key] = set = new HashSet<string>(StringComparer.Ordinal);
            set.UnionWith(business);
        }

        var root = Path.Combine(Path.GetTempPath(), "hn-m4-routes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        WebApplication? app = null;
        try
        {
            var options = new BackendOptions
            {
                DatabasePath = Path.Combine(root, "orders.db"),
                ConversionLockDirectory = Path.Combine(root, "locks"),
                PricingPath = Path.Combine(root, "pricing.json"),
                RetentionConfigPath = Path.Combine(root, "retention_config.json"),
                AvatarDirectory = Path.Combine(root, "avatars"),
                UploadDirectory = Path.Combine(root, "uploads"),
                FontDirectory = Path.Combine(root, "fonts"),
                SchedulerEnabled = false,
                LoginTokenSecret = "TEST-M4-ROUTE-SNAPSHOT-SECRET-0123456789",
                LegacyPrinterToken = "TEST-M4-ROUTE-LEGACY-TOKEN",
                WeChatAppId = "TEST-WX-APPID",
                WeChatAppSecret = "TEST-WX-SECRET",
            };
            app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options);
            await app.StartAsync();

            var actual = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var sources = app.Services.GetServices<EndpointDataSource>();
            foreach (var endpoint in sources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>())
            {
                var raw = endpoint.RoutePattern.RawText;
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (!raw.StartsWith("/api/", StringComparison.Ordinal) && !raw.StartsWith("/dl/", StringComparison.Ordinal)) continue;
                var key = Normalize(raw);
                if (IgnoredActualRoutes.Contains(key)) continue;
                var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods
                    ?.Select(m => (m ?? "").ToUpperInvariant())
                    .Where(m => m.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                if (methods is null || methods.Length == 0) continue;
                if (!actual.TryGetValue(key, out var set)) actual[key] = set = new HashSet<string>(StringComparer.Ordinal);
                set.UnionWith(methods);
            }

            var failures = new List<string>();
            var skippedStatic = 0;
            foreach (var row in rows)
            {
                var key = Normalize(row.RawPath);
                if (key == "/static/{}")
                {
                    // Flask 静态目录托管；C# 后端不需要静态站。只允许这一条跳过。
                    skippedStatic++;
                    continue;
                }

                if (!actual.TryGetValue(key, out var actualMethods))
                {
                    failures.Add($"缺失路由 {row.RawPath} ({row.Endpoint})");
                    continue;
                }

                foreach (var method in row.BusinessMethods)
                {
                    if (!actualMethods.Contains(method))
                        failures.Add($"缺失方法 {method} {row.RawPath} ({row.Endpoint})，实际 [{string.Join(",", actualMethods)}]");
                }
            }
            Assert.Equal(1, skippedStatic);
            Assert.True(failures.Count == 0, "路由快照不匹配（" + failures.Count + " 项）:\n" + string.Join('\n', failures));

            // 逐条核对之外也确保 C# 没有快照之外的 API/下载路由（仅忽略明确登记的内部健康检查）。
            var expectedWithoutStatic = expected.Where(kv => kv.Key != "/static/{}").ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            var extras = actual.Keys.Where(k => !expectedWithoutStatic.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            Assert.True(extras.Count == 0, "存在快照之外的 API 路由: " + string.Join(", ", extras));
            var missingPaths = expectedWithoutStatic.Keys.Where(k => !actual.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            Assert.True(missingPaths.Count == 0, "缺少快照路由路径: " + string.Join(", ", missingPaths));
        }
        finally
        {
            if (app is not null)
            {
                try { await app.StopAsync(); } catch (Exception) { }
                await app.DisposeAsync();
            }
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void Nine_previously_missing_m4_routes_are_present_in_snapshot_baseline()
    {
        var snapshotPath = RepoFile(Path.Combine("other", "tests", "fixtures", "backend_route_snapshot.json"));
        using var doc = JsonDocument.Parse(File.ReadAllText(snapshotPath));
        var routes = doc.RootElement.GetProperty("routes").EnumerateArray()
            .Select(e => (Path: Normalize(e[0].GetString() ?? ""), Methods: e[1].EnumerateArray().Select(m => m.GetString() ?? "").ToHashSet(StringComparer.Ordinal)))
            .ToList();
        foreach (var (path, method) in new[]
                 {
                     ("/api/printer/mode", "POST"),
                     ("/api/printer/pause_deferred", "POST"),
                     ("/api/admin/local_order_thumb", "GET"),
                     ("/api/admin/mobile_order_status", "POST"),
                     ("/api/station/list", "GET"),
                     ("/api/station/claim", "POST"),
                     ("/api/station/command", "POST"),
                     ("/api/station/commands", "GET"),
                     ("/api/station/command_ack", "POST"),
                 })
        {
            Assert.Contains(routes, r => r.Path == path && r.Methods.Contains(method));
        }
    }
}
