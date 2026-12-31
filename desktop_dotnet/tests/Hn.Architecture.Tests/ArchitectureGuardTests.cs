namespace Hn.Architecture.Tests;

public class ArchitectureGuardTests
{
    private static readonly string RepoRoot = ProjectLoader.LocateRepoRoot();
    private static readonly IReadOnlyList<ProjectModel> Actual = ProjectLoader.LoadAll(RepoRoot);

    [Fact]
    public void Actual_projects_satisfy_dependency_direction()
    {
        var violations = ArchitectureRules.EvaluateProjects(Actual);
        Assert.True(violations.Count == 0, "架构违规：\n" + string.Join('\n', violations));
    }

    [Fact]
    public void Actual_sources_satisfy_source_rules()
    {
        var violations = SourceRules.EvaluateSources(RepoRoot);
        Assert.True(violations.Count == 0, "源码违规：\n" + string.Join('\n', violations));
    }

    [Fact]
    public void Required_skeleton_projects_exist_and_are_built()
    {
        var names = Actual.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var required in ArchitectureRules.RequiredSkeletons)
        {
            Assert.Contains(required, names);
        }
    }

    // ---------- 变异自证：同一个规则函数喂“故意违规”的合成清单必须报错 ----------

    private static ProjectModel Base(string name, string tfm = "net10.0", bool useWpf = false, string[]? refs = null) =>
        new(
            Name: name,
            RelativePath: (name == "Hn.Desktop" ? "src/Hn.Desktop" : "tests/" + name) + "/" + name + ".csproj",
            Sdk: "Microsoft.NET.Sdk",
            TargetFramework: tfm,
            UseWpf: useWpf,
            UseWindowsForms: false,
            OutputType: "Library",
            ProjectReferences: refs ?? Array.Empty<string>(),
            PackageReferences: Array.Empty<string>());

    private static ProjectModel Prod(string name, string tfm = "net10.0", bool useWpf = false, string[]? refs = null) =>
        Base(name, tfm, useWpf, refs) with
        {
            RelativePath = "src/" + name + "/" + name + ".csproj",
            OutputType = name is "Hn.Desktop" or "Hn.Backend" ? "Exe" : "Library",
        };

    private static List<ProjectModel> ValidSyntheticSet()
    {
        var list = new List<ProjectModel>();
        foreach (var name in ArchitectureRules.RequiredSkeletons)
        {
            list.Add(name switch
            {
                "Hn.Desktop" => Prod("Hn.Desktop", "net10.0-windows", useWpf: true,
                    refs: new[] { "Hn.Core", "Hn.Desktop.ViewModels", "Hn.Contracts" }),
                "Hn.Backend" => Prod("Hn.Backend", refs: new[] { "Hn.Contracts" }),
                "Hn.Desktop.ViewModels" => Prod("Hn.Desktop.ViewModels", refs: new[] { "Hn.Core" }),
                _ => Prod(name),
            });
        }

        list.Add(Prod("Hn.Engine.Client"));
        return list;
    }

    [Fact]
    public void Valid_synthetic_set_has_no_violations()
    {
        Assert.Empty(ArchitectureRules.EvaluateProjects(ValidSyntheticSet()));
    }

    [Fact]
    public void Mutation_viewmodels_referencing_wpf_is_red()
    {
        var set = ValidSyntheticSet();
        var idx = set.FindIndex(p => p.Name == "Hn.Desktop.ViewModels");
        set[idx] = set[idx] with { UseWpf = true, TargetFramework = "net10.0-windows" };
        var violations = ArchitectureRules.EvaluateProjects(set);
        Assert.Contains(violations, v => v.Contains("Hn.Desktop.ViewModels") && v.Contains("WPF"));
    }

    [Fact]
    public void Mutation_core_referencing_desktop_is_red()
    {
        var set = ValidSyntheticSet();
        var idx = set.FindIndex(p => p.Name == "Hn.Core");
        set[idx] = set[idx] with { ProjectReferences = new[] { "Hn.Desktop" } };
        var violations = ArchitectureRules.EvaluateProjects(set);
        Assert.Contains(violations, v => v.Contains("Hn.Core") && v.Contains("不得引用"));
    }

    [Fact]
    public void Mutation_printing_referencing_engine_client_is_red()
    {
        var set = ValidSyntheticSet();
        var idx = set.FindIndex(p => p.Name == "Hn.Printing");
        set[idx] = set[idx] with { ProjectReferences = new[] { "Hn.Engine.Client" } };
        var violations = ArchitectureRules.EvaluateProjects(set);
        Assert.Contains(violations, v => v.Contains("Hn.Printing") && v.Contains("Hn.Engine.Client"));
    }

    [Fact]
    public void Mutation_desktop_referencing_engine_client_is_red_after_p1_05()
    {
        var set = ValidSyntheticSet();
        var idx = set.FindIndex(p => p.Name == "Hn.Desktop");
        set[idx] = set[idx] with { ProjectReferences = new[] { "Hn.Core", "Hn.Engine.Client" } };
        var violations = ArchitectureRules.EvaluateProjects(set);
        Assert.Contains(violations, v => v.Contains("Hn.Desktop") && v.Contains("Hn.Engine.Client") && v.Contains("P1-05"));
    }

    [Fact]
    public void Mutation_backend_referencing_desktop_is_red()
    {
        var set = ValidSyntheticSet();
        var idx = set.FindIndex(p => p.Name == "Hn.Backend");
        set[idx] = set[idx] with { ProjectReferences = new[] { "Hn.Contracts", "Hn.Desktop" } };
        var violations = ArchitectureRules.EvaluateProjects(set);
        Assert.Contains(violations, v => v.Contains("Backend") && v.Contains("Hn.Desktop"));
    }

    [Fact]
    public void Mutation_raster_referencing_printing_is_red()
    {
        var set = ValidSyntheticSet();
        var idx = set.FindIndex(p => p.Name == "Hn.Raster");
        set[idx] = set[idx] with { ProjectReferences = new[] { "Hn.Printing" } };
        var violations = ArchitectureRules.EvaluateProjects(set);
        Assert.Contains(violations, v => v.Contains("Raster") && v.Contains("Hn.Printing"));
    }

    [Fact]
    public void Mutation_product_referencing_tests_is_red()
    {
        var set = ValidSyntheticSet();
        var idx = set.FindIndex(p => p.Name == "Hn.Core");
        set[idx] = set[idx] with { ProjectReferences = new[] { "Hn.Core.Tests" } };
        var violations = ArchitectureRules.EvaluateProjects(set);
        Assert.Contains(violations, v => v.Contains("Hn.Core") && v.Contains("测试资产"));
    }

    [Fact]
    public void Source_rule_mutations_are_red()
    {
        var desktop = "D:\\repo\\desktop_dotnet";
        var cases = new (string Rel, string Content)[]
        {
            ("src/Hn.Core/Bad.cs", "using System.IO;\nclass Bad { }"),
            ("src/Hn.Desktop.ViewModels/Bad.cs", "using System.Windows;\nclass Bad { }"),
            ("src/Hn.Desktop/Engine/Bad.cs", "class Bad { void F() { var p = new System.Diagnostics.ProcessStartInfo(); } }"),
            ("src/Hn.Desktop/Diagnostics/Bad.cs", "class Bad { void F() { var p = new System.Diagnostics.ProcessStartInfo(); } }"),
            ("src/Hn.Documents/Generation/Bad.cs", "class Bad { void F() { var p = new System.Diagnostics.ProcessStartInfo(); } }"),
            ("src/Hn.Desktop/SelfTest/SelfTestRunner.cs", "class X { }"),
            ("src/Hn.Printing/Bad.cs", "class Bad { const string P = \"local_print_tool/engine_cli.py\"; }"),
        };
        foreach (var (rel, content) in cases)
        {
            var full = Path.Combine(desktop, rel);
            Assert.False(File.Exists(full), "合成用例不应写到真实仓库：" + full);
        }

        // 纯函数级验证：把每条源码放到独立临时目录跑 EvaluateSources。
        var temp = Path.Combine(Path.GetTempPath(), "hn-arch-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var (rel, content) in cases)
            {
                var file = Path.Combine(temp, "desktop_dotnet", rel);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, content);
            }

            // 仅 Python 对照客户端 Hn.Engine.Client 允许 ProcessStartInfo + engine_cli 引用。
            var allowed = Path.Combine(temp, "desktop_dotnet", "src", "Hn.Engine.Client", "EngineClient.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(allowed)!);
            File.WriteAllText(allowed, "using System.Diagnostics;\nclass G { void F() { var p = new ProcessStartInfo(\"python\", \"local_print_tool/engine_cli.py\"); } }");
            var allowedDocuments = Path.Combine(temp, "desktop_dotnet", "src", "Hn.Documents", "External", "ExternalProcess.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(allowedDocuments)!);
            File.WriteAllText(allowedDocuments, "using System.Diagnostics;\nclass E { void F() { var p = new ProcessStartInfo(\"wkhtmltopdf\"); } }");
            var allowedLauncher = Path.Combine(temp, "desktop_dotnet", "src", "Hn.Desktop", "Preferences", "ControlledProcessLauncher.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(allowedLauncher)!);
            File.WriteAllText(allowedLauncher, "using System.Diagnostics;\nclass L { void F() { var p = new ProcessStartInfo(\"explorer.exe\"); } }");
            var allowedStationConsole = Path.Combine(temp, "desktop_dotnet", "src", "Hn.Station.Console", "MainWindow.xaml.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(allowedStationConsole)!);
            File.WriteAllText(allowedStationConsole, "using System.Windows;\nclass C { }");

            var violations = SourceRules.EvaluateSources(temp);
            Assert.Contains(violations, v => v.Contains("src/Hn.Core/Bad.cs"));
            Assert.Contains(violations, v => v.Contains("src/Hn.Desktop.ViewModels/Bad.cs") && v.Contains("WPF"));
            Assert.Contains(violations, v => v.Contains("SelfTestRunner.cs") && v.Contains("独立宿主"));
            Assert.Contains(violations, v => v.Contains("src/Hn.Printing/Bad.cs") && v.Contains("engine_cli.py"));
            Assert.Contains(violations, v => v.Contains("Diagnostics/Bad.cs"));
            Assert.Contains(violations, v => v.Contains("Hn.Documents/Generation/Bad.cs"));
            Assert.DoesNotContain(violations, v => v.Contains("Hn.Documents/External/ExternalProcess.cs"));
            Assert.DoesNotContain(violations, v => v.Contains("ControlledProcessLauncher.cs"));
            Assert.DoesNotContain(violations, v => v.Contains("Hn.Engine.Client/EngineClient.cs"));
            Assert.DoesNotContain(violations, v => v.Contains("Hn.Station.Console/MainWindow.xaml.cs"));
            Assert.Contains(violations, v => v.Contains("Engine/Bad.cs"));
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, recursive: true);
            }
        }
    }
}
