using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using Hn.LocalServer;

namespace Hn.Integration.Tests;

/// <summary>
/// 静态资源脱离仓库自足性：构建产物 Hn.Desktop/bin/&lt;Config&gt;/net10.0-windows/finance/ 下存在输出；
/// 复制到仓库外临时目录并只指向该目录启动 LocalSettlementServer，仍能返回真实 settlement.html/chart（与源文件 SHA256 一致）。
/// </summary>
public class SettlementStaticIsolationTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "local_print_tool", "finance")) && Directory.Exists(Path.Combine(dir.FullName, "desktop_dotnet"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("未找到仓库根目录");
    }

    private static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    [Fact]
    public async Task Build_output_finance_assets_can_be_copied_outside_repo_and_served_independently()
    {
        var repo = FindRepoRoot();
        var sourceFinance = Path.Combine(repo, "local_print_tool", "finance");
        var csharpStaticFinance = Path.Combine(repo, "desktop_dotnet", "src", "Hn.Desktop", "Static", "finance");
        var desktopFinanceCandidates = new[]
        {
            Path.Combine(repo, "desktop_dotnet", "src", "Hn.Desktop", "bin", "Debug", "net10.0-windows", "finance"),
            Path.Combine(repo, "desktop_dotnet", "src", "Hn.Desktop", "bin", "Release", "net10.0-windows", "finance"),
        };
        var builtFinance = desktopFinanceCandidates.FirstOrDefault(Directory.Exists);
        Assert.NotNull(builtFinance);
        foreach (var asset in new[] { "settlement.html", "chart.umd.min.js" })
        {
            Assert.True(File.Exists(Path.Combine(builtFinance!, asset)), "Desktop 构建输出缺少 finance/" + asset);
            var expectedSource = asset == "settlement.html" ? Path.Combine(csharpStaticFinance, asset) : Path.Combine(sourceFinance, asset);
            Assert.Equal(Sha256(expectedSource), Sha256(Path.Combine(builtFinance!, asset)));
        }

        var isolated = Path.Combine(Path.GetTempPath(), "hn-isolated-finance-" + Guid.NewGuid().ToString("N"));
        var dataDir = Path.Combine(isolated, "data");
        var financeDir = Path.Combine(isolated, "app", "finance");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(financeDir);
        File.Copy(Path.Combine(builtFinance!, "settlement.html"), Path.Combine(financeDir, "settlement.html"));
        File.Copy(Path.Combine(builtFinance!, "chart.umd.min.js"), Path.Combine(financeDir, "chart.umd.min.js"));
        try
        {
            await using var server = await LocalSettlementServer.StartAsync(new LocalSettlementOptions
            {
                Port = 0,
                DataDirectory = dataDir,
                StaticDirectory = financeDir,
                LaunchToken = "TEST-LAUNCH-ISOLATED",
            });
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var html = await client.GetAsync("/?token=TEST-LAUNCH-ISOLATED");
            Assert.Equal(HttpStatusCode.OK, html.StatusCode);
            var text = await html.Content.ReadAsStringAsync();
            Assert.Contains("var LAUNCH_TOKEN = 'TEST-LAUNCH-ISOLATED'", text);
            Assert.DoesNotContain("__LAUNCH_TOKEN__", text);
            Assert.DoesNotContain("__PRINT_MODEL_JSON__", text);
            var chart = await client.GetAsync("/chart.umd.min.js");
            Assert.Equal(HttpStatusCode.OK, chart.StatusCode);
            Assert.True((await chart.Content.ReadAsByteArrayAsync()).Length > 200_000);
            Assert.Equal(Path.GetFullPath(financeDir), server.StaticDirectory);
        }
        finally { try { Directory.Delete(isolated, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Csharp_settlement_source_carries_v754_color_fields_and_injects_placeholders()
    {
        var repo = FindRepoRoot();
        var csharpStaticFinance = Path.Combine(repo, "desktop_dotnet", "src", "Hn.Desktop", "Static", "finance");
        var sourceHtml = Path.Combine(csharpStaticFinance, "settlement.html");
        var sourceText = await File.ReadAllTextAsync(sourceHtml);
        Assert.Contains("var APP_VER = 'v7.54';", sourceText);
        Assert.Contains("color_simplex_price", sourceText);
        Assert.Contains("color_duplex_price", sourceText);
        Assert.Contains("pages_per_sheet", sourceText);
        Assert.Contains("color_mode", sourceText);
        Assert.Contains("'__LAUNCH_TOKEN__'", sourceText);
        Assert.Contains("'__PRINT_MODEL_JSON__'", sourceText);

        var dataDir = Path.Combine(Path.GetTempPath(), "hn-finance-v754-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        try
        {
            await using var server = await LocalSettlementServer.StartAsync(new LocalSettlementOptions
            {
                Port = 0,
                DataDirectory = dataDir,
                StaticDirectory = csharpStaticFinance,
                LaunchToken = "TEST-LAUNCH-V754",
            });
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var response = await client.GetAsync("/?token=TEST-LAUNCH-V754");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var served = await response.Content.ReadAsStringAsync();
            Assert.Contains("var LAUNCH_TOKEN = 'TEST-LAUNCH-V754'", served);
            Assert.DoesNotContain("__LAUNCH_TOKEN__", served);
            Assert.DoesNotContain("__FINANCE_MODE__", served);
            Assert.DoesNotContain("__PRINT_MODEL_JSON__", served);
            Assert.Contains("var APP_VER = 'v7.54';", served);
        }
        finally { try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { } }
    }
}
