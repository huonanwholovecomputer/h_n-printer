using System.Reflection;

namespace Hn.Update;

/// <summary>产品版本唯一来源：desktop_dotnet/version.txt → Directory.Build.props → 程序集元数据。</summary>
public static class BuildVersion
{
    public const string Required = "5.0.0";

    public static string Current { get; } = Resolve();

    private static string Resolve()
    {
        var info = typeof(BuildVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var cut = info.Split('+', 2)[0].Trim();
            if (cut.Length > 0) return cut;
        }
        var version = typeof(BuildVersion).Assembly.GetName().Version;
        return version is null ? Required : $"{version.Major}.{version.Minor}.{version.Build}";
    }
}
