using System.Text.Json;
using System.Text.RegularExpressions;

namespace Hn.Architecture.Tests;

public sealed record PackageRef(string Project, string Id, string Version);

public sealed record LockedPackage(string Id, string Version, string License, string Scope = "");

/// <summary>依赖锁：所有 PackageReference 必须与 dependency-lock.json 精确一致，且不得是 copyleft/营收限制许可。</summary>
public static class DependencyLockRules
{
    private static readonly Regex ForbiddenLicense = new(
        @"\b(A?GPL|LGPL|SSPL)\b|Commons Clause|Business Source",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RevenueRestrictedLicense = new(
        @"revenue[\s-]*restricted|营收限制|营收受限",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsForbiddenLicense(string? license) =>
        !string.IsNullOrWhiteSpace(license)
        && (ForbiddenLicense.IsMatch(license) || RevenueRestrictedLicense.IsMatch(license));

    public static List<string> Evaluate(IEnumerable<PackageRef> references, IEnumerable<LockedPackage> locked)
    {
        var violations = new List<string>();
        var lockById = locked
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var group in lockById.Values.Where(g => g.Count > 1))
        {
            violations.Add($"[lock] 同一包登记了多个版本：{string.Join(", ", group.Select(g => g.Id + "@" + g.Version))}");
        }

        foreach (var entry in lockById.Values.SelectMany(g => g))
        {
            if (IsForbiddenLicense(entry.License))
            {
                violations.Add($"[license] {entry.Id}@{entry.Version} 许可证 {entry.License} 禁止进入分发路径");
            }
        }

        foreach (var r in references)
        {
            if (!lockById.TryGetValue(r.Id, out var matches))
            {
                violations.Add($"[lock] {r.Project} 引用了未登记的包 {r.Id}@{r.Version}（先登记依赖与许可证）");
                continue;
            }

            if (!matches.Any(m => string.Equals(m.Version, r.Version, StringComparison.OrdinalIgnoreCase)))
            {
                violations.Add(
                    $"[lock] {r.Project} 的 {r.Id} 版本 {r.Version} 与锁文件不一致（锁：{string.Join("/", matches.Select(m => m.Version))}）");
            }
        }

        return violations;
    }
}

public class DependencyLockTests
{
    private static readonly string RepoRoot = ProjectLoader.LocateRepoRoot();
    private static readonly string LockPath = Path.Combine(RepoRoot, "desktop_dotnet", "dependency-lock.json");

    private sealed class LockFile
    {
        public int SchemaVersion { get; set; }
        public List<LockedPackage> Packages { get; set; } = new();
    }

    private static List<LockedPackage> LoadLock() =>
        JsonSerializer.Deserialize<LockFile>(File.ReadAllText(LockPath), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        })!.Packages;

    private static List<PackageRef> LoadActualRefs()
    {
        var refs = new List<PackageRef>();
        foreach (var p in ProjectLoader.LoadAll(RepoRoot))
        {
            foreach (var entry in p.PackageReferences)
            {
                var at = entry.LastIndexOf('@');
                refs.Add(new PackageRef(p.Name, entry[..at], entry[(at + 1)..]));
            }
        }

        return refs;
    }

    [Fact]
    public void Lock_file_exists_and_schema_is_current()
    {
        Assert.True(File.Exists(LockPath), "缺少 desktop_dotnet/dependency-lock.json");
        var lockFile = JsonSerializer.Deserialize<LockFile>(File.ReadAllText(LockPath), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        })!;
        Assert.Equal(1, lockFile.SchemaVersion);
        Assert.NotEmpty(lockFile.Packages);
    }

    [Fact]
    public void Actual_package_references_match_lock()
    {
        var violations = DependencyLockRules.Evaluate(LoadActualRefs(), LoadLock());
        Assert.True(violations.Count == 0, "依赖锁违规：\n" + string.Join('\n', violations));
    }

    [Fact]
    public void Lock_has_no_forbidden_license()
    {
        var locked = LoadLock();
        Assert.DoesNotContain(locked, p => DependencyLockRules.IsForbiddenLicense(p.License));
        Assert.All(locked, p => Assert.False(string.IsNullOrWhiteSpace(p.Scope), $"{p.Id} 缺少 scope 用途说明"));
        foreach (var id in new[] { "PdfPig", "PDFsharp", "System.Security.Cryptography.Pkcs" })
        {
            Assert.Contains(locked, p => p.Id == id && p.Scope.Contains("Hn.Documents", StringComparison.Ordinal));
        }

        Assert.Contains(locked, p => p.Id == "Docnet.Core" && p.Scope.Contains("pdfium.dll", StringComparison.Ordinal));
    }

    [Fact]
    public void Mutation_unregistered_package_is_red()
    {
        var violations = DependencyLockRules.Evaluate(
            new[] { new PackageRef("Hn.Cloud", "SomeMagicLib", "1.0.0") },
            new[] { new LockedPackage("xunit", "2.5.3", "Apache-2.0") });
        Assert.Contains(violations, v => v.Contains("未登记的包") && v.Contains("SomeMagicLib"));
    }

    [Fact]
    public void Mutation_version_drift_is_red()
    {
        var violations = DependencyLockRules.Evaluate(
            new[] { new PackageRef("Hn.Raster", "Docnet.Core", "2.7.0") },
            new[] { new LockedPackage("Docnet.Core", "2.6.0", "MIT") });
        Assert.Contains(violations, v => v.Contains("版本") && v.Contains("2.7.0"));
    }

    [Fact]
    public void Mutation_copyleft_or_revenue_restricted_license_is_red()
    {
        var violations = DependencyLockRules.Evaluate(
            Array.Empty<PackageRef>(),
            new[]
            {
                new LockedPackage("BadAgpl", "1.0.0", "AGPL-3.0"),
                new LockedPackage("BadQuest", "1.0.0", "Community License (revenue restricted)"),
                new LockedPackage("BadCommons", "1.0.0", "Apache-2.0 with Commons Clause"),
            });
        Assert.Contains(violations, v => v.Contains("BadAgpl"));
        Assert.Contains(violations, v => v.Contains("BadQuest"));
        Assert.Contains(violations, v => v.Contains("BadCommons"));
    }
}
