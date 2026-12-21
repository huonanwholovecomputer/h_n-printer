namespace Hn.Architecture.Tests;

/// <summary>
/// 依赖方向守卫（路线图 §2 依赖规则）。纯函数输入输出，便于用合成项目清单证明“违反时必红”。
/// </summary>
public static class ArchitectureRules
{
    public const string Desktop = "Hn.Desktop";
    public const string EngineClient = "Hn.Engine.Client";
    public const string Backend = "Hn.Backend";

    public static readonly string[] BusinessLibraries =
    {
        "Hn.Contracts", "Hn.Core", "Hn.Raster", "Hn.Documents", "Hn.Printing", "Hn.Persistence", "Hn.Update",
        "Hn.Cloud", "Hn.LocalServer", "Hn.PrintWatch", "Hn.Agent", "Hn.Station", "Hn.Desktop.ViewModels",
    };

    /// <summary>P0-03 要求已落位的最小骨架（Hn.Station 取决于 P0-05 拍板，暂不强制）。</summary>
    public static readonly string[] RequiredSkeletons =
    {
        "Hn.Contracts", "Hn.Core", "Hn.Raster", "Hn.Documents", "Hn.Printing", "Hn.Persistence", "Hn.Update",
        "Hn.Cloud", "Hn.LocalServer", "Hn.PrintWatch", "Hn.Agent", "Hn.Desktop.ViewModels", "Hn.Desktop", "Hn.Backend",
    };

    public static List<string> EvaluateProjects(IEnumerable<ProjectModel> projects)
    {
        var list = projects.ToList();
        var byName = list.ToDictionary(p => p.Name, StringComparer.Ordinal);
        var violations = new List<string>();

        void Violation(ProjectModel p, string message) => violations.Add($"[{p.RelativePath}] {message}");

        foreach (var required in RequiredSkeletons)
        {
            if (!byName.ContainsKey(required))
            {
                violations.Add($"[skeleton] 缺少必需项目 {required}");
            }
        }

        if (!byName.ContainsKey("Hn.Desktop.ViewModels"))
        {
            violations.Add("[skeleton] 缺少 Hn.Desktop.ViewModels（防 gui.py 化）");
        }

        foreach (var p in list)
        {
            if (p.Name == "Hn.Core")
            {
                if (p.TargetFramework != "net10.0")
                    Violation(p, $"Core 必须是纯 net10.0，实际 {p.TargetFramework}");
                if (p.UseWpf || p.UseWindowsForms)
                    Violation(p, "Core 不得引用 WPF/WinForms");
                if (p.ProjectReferences.Count > 0)
                    Violation(p, "Core 不得引用其他项目：" + string.Join(",", p.ProjectReferences));
                if (p.PackageReferences.Count > 0)
                    Violation(p, "Core 不得引入包依赖：" + string.Join(",", p.PackageReferences));
                if (p.OutputType.Length > 0 && !string.Equals(p.OutputType, "Library", StringComparison.OrdinalIgnoreCase))
                    Violation(p, $"Core 必须是类库，实际 OutputType={p.OutputType}");
            }

            if (p.Name == "Hn.Raster")
            {
                if (p.UseWpf || p.UseWindowsForms)
                    Violation(p, "Raster 不得引用 WPF/WinForms");
                foreach (var forbidden in new[] { "Hn.Printing", "Hn.Documents", Desktop, EngineClient })
                {
                    if (p.ProjectReferences.Contains(forbidden))
                        Violation(p, $"Raster 不得引用 {forbidden}");
                }
            }

            if (p.Name == Desktop)
            {
                if (p.TargetFramework != "net10.0-windows")
                    Violation(p, $"Desktop 目标必须是 net10.0-windows，实际 {p.TargetFramework}");
                if (!p.UseWpf)
                    Violation(p, "Desktop 必须启用 UseWPF");
                foreach (var refName in p.ProjectReferences)
                {
                    if (refName.StartsWith("tests", StringComparison.Ordinal) || refName == "Hn.SelfTestHost")
                        Violation(p, $"Desktop 不得引用测试/自检宿主 {refName}");
                }
            }

            if (p.Name == Backend)
            {
                if (p.TargetFramework != "net10.0")
                    Violation(p, $"Backend 目标必须是 net10.0，实际 {p.TargetFramework}");
                if (p.UseWpf || p.UseWindowsForms)
                    Violation(p, "Backend 不得引用 WPF/WinForms");
                foreach (var forbidden in new[]
                         {
                             Desktop, "Hn.Desktop.ViewModels", EngineClient, "Hn.Agent.Client",
                             "Hn.Raster", "Hn.Printing", "Hn.Documents", "Hn.LocalServer",
                         })
                {
                    if (p.ProjectReferences.Contains(forbidden))
                        Violation(p, $"Backend 不得引用 {forbidden}");
                }
            }

            if (p.IsTestProject && !p.RelativePath.StartsWith("tests/", StringComparison.Ordinal))
            {
                Violation(p, "测试/自检项目必须位于 tests/ 下");
            }

            if (!p.IsTestProject)
            {
                // 依赖方向：任何 src 下的产品项目都不得引用 tests/ 或自检宿主。
                foreach (var refName in p.ProjectReferences)
                {
                    if (refName == "Hn.SelfTestHost" || refName.EndsWith(".Tests", StringComparison.Ordinal))
                        Violation(p, $"产品项目不得引用测试资产 {refName}");
                }

                // 业务类库 / ViewModels 不得引用 WPF/WinForms，也不得是 -windows 目标。
                if (BusinessLibraries.Contains(p.Name))
                {
                    if (p.TargetFramework.EndsWith("-windows", StringComparison.Ordinal))
                        Violation(p, $"{p.Name} 不得使用 windows 目标框架（实际 {p.TargetFramework}）");
                    if (p.UseWpf || p.UseWindowsForms)
                        Violation(p, $"{p.Name} 不得引用 WPF/WinForms");
                    foreach (var forbidden in new[] { Desktop, EngineClient, "Hn.Agent.Client", Backend })
                    {
                        if (p.ProjectReferences.Contains(forbidden))
                            Violation(p, $"{p.Name} 不得引用 {forbidden}");
                    }
                }

                // P1-05 后产品路径不再引用 Python 引擎客户端：Desktop 与其它产品项目一律不行（仅测试/对照可引）。
                if (p.ProjectReferences.Contains(EngineClient))
                {
                    Violation(p, $"产品项目 {p.Name} 不得引用 {EngineClient}（P1-05：仅测试/对照允许）");
                }

                // 除 ViewModels/Desktop 以外的产品项目不得反向引用 Desktop/ViewModels。
                if (p.Name != Desktop && p.ProjectReferences.Contains(Desktop))
                {
                    Violation(p, $"产品项目 {p.Name} 不得引用 Desktop");
                }

                if (p.Name != Desktop && p.Name != "Hn.Desktop.ViewModels" && p.ProjectReferences.Contains("Hn.Desktop.ViewModels"))
                {
                    Violation(p, $"只有 Desktop 可以引用 ViewModels；{p.Name} 越界");
                }
            }
        }

        return violations;
    }
}
