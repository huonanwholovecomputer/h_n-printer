using System.Xml.Linq;

namespace Hn.Architecture.Tests;

/// <summary>一个 csproj 的架构投影（只取守卫关心的字段）。</summary>
public sealed record ProjectModel(
    string Name,
    string RelativePath,
    string Sdk,
    string TargetFramework,
    bool UseWpf,
    bool UseWindowsForms,
    string OutputType,
    IReadOnlyList<string> ProjectReferences,
    IReadOnlyList<string> PackageReferences)
{
    public bool IsTestProject =>
        RelativePath.StartsWith("tests/", StringComparison.Ordinal)
        || Name.EndsWith(".Tests", StringComparison.Ordinal);
}

public static class ProjectLoader
{
    /// <summary>从测试输出目录向上找到仓库根（含 desktop_dotnet/Hn.Desktop.sln）。</summary>
    public static string LocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "desktop_dotnet", "Hn.Desktop.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("找不到仓库根（desktop_dotnet/Hn.Desktop.sln）：" + AppContext.BaseDirectory);
    }

    public static IReadOnlyList<ProjectModel> LoadAll(string repoRoot)
    {
        var desktop = Path.Combine(repoRoot, "desktop_dotnet");
        var list = new List<ProjectModel>();
        foreach (var path in Directory.EnumerateFiles(desktop, "*.csproj", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(desktop, path).Replace('\\', '/');
            if (rel.Contains("/bin/", StringComparison.Ordinal) || rel.Contains("/obj/", StringComparison.Ordinal))
            {
                continue;
            }

            list.Add(Load(path, rel));
        }

        return list.OrderBy(p => p.RelativePath, StringComparer.Ordinal).ToList();
    }

    public static ProjectModel Load(string path, string relativePath)
    {
        var doc = XDocument.Load(path);
        var ns = doc.Root!.Name.Namespace;
        string? Prop(string name) =>
            doc.Descendants(ns + name).Select(e => e.Value.Trim()).FirstOrDefault();
        var refs = doc.Descendants(ns + "ProjectReference")
            .Select(e => Path.GetFileNameWithoutExtension((string?)e.Attribute("Include") ?? string.Empty))
            .Where(n => !string.IsNullOrEmpty(n))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        var packages = doc.Descendants(ns + "PackageReference")
            .Select(e => ((string?)e.Attribute("Include") ?? string.Empty) + "@" + ((string?)e.Attribute("Version") ?? "?"))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        return new ProjectModel(
            Name: Path.GetFileNameWithoutExtension(path),
            RelativePath: relativePath,
            Sdk: (string?)doc.Root.Attribute("Sdk") ?? string.Empty,
            TargetFramework: Prop("TargetFramework") ?? string.Empty,
            UseWpf: string.Equals(Prop("UseWPF"), "true", StringComparison.OrdinalIgnoreCase),
            UseWindowsForms: string.Equals(Prop("UseWindowsForms"), "true", StringComparison.OrdinalIgnoreCase),
            OutputType: Prop("OutputType") ?? string.Empty,
            ProjectReferences: refs,
            PackageReferences: packages);
    }
}
