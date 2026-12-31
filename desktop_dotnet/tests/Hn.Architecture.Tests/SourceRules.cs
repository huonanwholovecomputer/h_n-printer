using System.Text.RegularExpressions;

namespace Hn.Architecture.Tests;

/// <summary>源码级守卫：Core 无 IO/UI/原生；非 Desktop 不用 WPF；产品路径不 spawn Python。</summary>
public static class SourceRules
{
    private static readonly Regex CoreForbidden = new(
        @"^\s*using\s+(static\s+)?(System\.(IO|Net|Windows|Drawing|Diagnostics)|Microsoft\.Win32)\b|\bDllImport\b|\bProcessStartInfo\b",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex MutableProcessStartInfo = new(@"\bProcessStartInfo\b", RegexOptions.Compiled);
    private static readonly Regex EngineCliReference = new(@"engine_cli\.py", RegexOptions.Compiled);
    private static readonly Regex WpfUsing = new(@"^\s*using\s+System\.Windows\b", RegexOptions.Multiline | RegexOptions.Compiled);

    public static List<string> EvaluateSources(string repoRoot)
    {
        var desktop = Path.Combine(repoRoot, "desktop_dotnet");
        var src = Path.Combine(desktop, "src");
        var violations = new List<string>();
        foreach (var path in Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(path);
            if (ext != ".cs" && ext != ".xaml")
            {
                continue;
            }

            var rel = Path.GetRelativePath(desktop, path).Replace('\\', '/');
            if (rel.Contains("/bin/", StringComparison.Ordinal) || rel.Contains("/obj/", StringComparison.Ordinal))
            {
                continue;
            }

            var isDesktop = rel.StartsWith("src/Hn.Desktop/", StringComparison.Ordinal);
            var isStationConsole = rel.StartsWith("src/Hn.Station.Console/", StringComparison.Ordinal);
            var isEngine = rel.StartsWith("src/Hn.Engine.Client/", StringComparison.Ordinal);
            var isDocumentsExternal = rel.StartsWith("src/Hn.Documents/External/", StringComparison.Ordinal);
            var isBackend = rel.StartsWith("src/Hn.Backend/", StringComparison.Ordinal);
            var isControlledLauncher = string.Equals(rel, "src/Hn.Desktop/Preferences/ControlledProcessLauncher.cs", StringComparison.Ordinal);
            var text = File.ReadAllText(path);
            var code = StripLineComments(text);

            if (rel.StartsWith("src/Hn.Core/", StringComparison.Ordinal) && CoreForbidden.IsMatch(code))
            {
                violations.Add($"[{rel}] Core 出现 UI/IO/网络/原生进程引用");
            }

            // WPF 仅允许 M1 主桌面与 M5b 主机控制台（Hn.Station 核心仍保持纯 net10.0，不引用 WPF）。
            if (!(isDesktop || isStationConsole) && WpfUsing.IsMatch(code))
            {
                violations.Add($"[{rel}] 非 Desktop / Station.Console 项目引用 System.Windows（WPF）");
            }

            if (rel.Contains("src/Hn.Desktop/SelfTest/", StringComparison.Ordinal) ||
                Regex.IsMatch(Path.GetFileName(rel), @"^SelfTestRunner\.cs$", RegexOptions.IgnoreCase))
            {
                violations.Add($"[{rel}] 自检代码必须在独立宿主 tests/Hn.SelfTestHost，不得进入发布程序集");
            }

            // P1-05：产品路径（Desktop 等）已进程内化；仅 Python 对照客户端、文档转换对外部工具目录（P1-03）
            // 与 Desktop 的受控外部启动器（只打开目录/URL，不接受任意命令）允许 ProcessStartInfo。
            var spawnAllowed = isEngine || isDocumentsExternal || isControlledLauncher;
            if (!spawnAllowed && !isBackend && MutableProcessStartInfo.IsMatch(code))
            {
                violations.Add($"[{rel}] 产品路径出现 ProcessStartInfo（只允许 Hn.Engine.Client、Hn.Documents/External 与受控系统启动器）");
            }

            if (!(isEngine || isDocumentsExternal) && EngineCliReference.IsMatch(code))
            {
                violations.Add($"[{rel}] 产品路径引用 engine_cli.py");
            }
        }

        return violations;
    }

    /// <summary>去掉 // 行注释（含 XML 文档注释），保留字符串与代码；足够本守卫的关键字扫描用。</summary>
    public static string StripLineComments(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var inString = false;
            for (var j = 0; j < line.Length; j++)
            {
                if (line[j] == '"' && (j == 0 || line[j - 1] != '\\'))
                {
                    inString = !inString;
                }

                if (!inString && line[j] == '/' && j + 1 < line.Length && line[j + 1] == '/')
                {
                    lines[i] = line[..j];
                    break;
                }
            }
        }

        return string.Join('\n', lines);
    }
}
