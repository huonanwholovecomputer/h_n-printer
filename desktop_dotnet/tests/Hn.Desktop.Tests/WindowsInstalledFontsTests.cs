using System.IO;
using Hn.Desktop.Preferences;

namespace Hn.Desktop.Tests;

public class WindowsInstalledFontsTests
{
    [Fact]
    public void Collect_reads_registry_fonts_and_only_returns_existing_files()
    {
        var table = WindowsInstalledFonts.Collect();
        Assert.NotNull(table);
        Assert.True(table.Count > 0, "expected at least one installed Windows font");
        Assert.NotEmpty(table.Keys);
        Assert.All(table.Paths.Values, path => Assert.True(File.Exists(path), path));
        Assert.All(table.Keys, key => Assert.False(string.IsNullOrWhiteSpace(key)));
    }
}
