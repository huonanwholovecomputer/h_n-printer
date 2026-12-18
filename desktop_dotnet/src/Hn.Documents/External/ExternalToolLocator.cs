namespace Hn.Documents.External;

/// <summary>外部工具定位（LibreOffice / wkhtmltopdf）：显式路径 > 常见安装位置 > PATH。</summary>
public static class ExternalToolLocator
{
    public static string? FindLibreOffice(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return File.Exists(explicitPath) ? Path.GetFullPath(explicitPath) : null;
        }

        var programFiles = Environment.GetEnvironmentVariable("ProgramFiles");
        var programFilesX86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
        var candidates = new List<string>
        {
            Path.Combine(programFiles ?? @"C:\Program Files", "LibreOffice", "program", "soffice.exe"),
            Path.Combine(programFilesX86 ?? @"C:\Program Files (x86)", "LibreOffice", "program", "soffice.exe"),
            "/Applications/LibreOffice.app/Contents/MacOS/soffice",
            "/usr/bin/libreoffice",
            "/usr/bin/soffice",
            "/usr/lib/libreoffice/program/soffice",
            "/usr/lib64/libreoffice/program/soffice",
        };
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return FindOnPath(OperatingSystem.IsWindows() ? "soffice.exe" : "libreoffice")
               ?? FindOnPath(OperatingSystem.IsWindows() ? "soffice.exe" : "soffice");
    }

    public static string? FindWkhtmltopdf(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return File.Exists(explicitPath) ? Path.GetFullPath(explicitPath) : null;
        }

        var programFiles = Environment.GetEnvironmentVariable("ProgramFiles");
        var programFilesX86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
        var candidates = new List<string>
        {
            Path.Combine(programFiles ?? @"C:\Program Files", "wkhtmltopdf", "bin", "wkhtmltopdf.exe"),
            Path.Combine(programFilesX86 ?? @"C:\Program Files (x86)", "wkhtmltopdf", "bin", "wkhtmltopdf.exe"),
            "/usr/local/bin/wkhtmltopdf",
            "/opt/homebrew/bin/wkhtmltopdf",
            "/usr/bin/wkhtmltopdf",
        };
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return FindOnPath(OperatingSystem.IsWindows() ? "wkhtmltopdf.exe" : "wkhtmltopdf");
    }

    /// <summary>在给定 PATH 目录中找可执行文件（测试可注入 pathDirs；默认读进程 PATH）。</summary>
    public static string? FindOnPath(string executableName, IEnumerable<string>? pathDirs = null)
    {
        if (string.IsNullOrWhiteSpace(executableName))
        {
            return null;
        }

        var dirs = pathDirs ?? (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            string candidate;
            try
            {
                candidate = Path.Combine(dir.Trim('"'), executableName);
            }
            catch (ArgumentException)
            {
                continue;
            }

            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }

            if (OperatingSystem.IsWindows() && !Path.HasExtension(executableName))
            {
                var withExtension = candidate + ".exe";
                if (File.Exists(withExtension))
                {
                    return Path.GetFullPath(withExtension);
                }
            }
        }

        return null;
    }
}
