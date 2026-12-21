using System.IO;

namespace Hn.Cloud.Tests;

public class InstalledFontTableTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-installedfonts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Build_strips_registry_suffix_splits_ampersand_and_first_entry_wins()
    {
        var dir = TempDir();
        try
        {
            var winFonts = Path.Combine(dir, "winFonts");
            var userFonts = Path.Combine(dir, "userFonts");
            var root = Path.Combine(dir, "Windows");
            Directory.CreateDirectory(winFonts);
            Directory.CreateDirectory(userFonts);
            Directory.CreateDirectory(Path.Combine(root, "System32"));
            File.WriteAllBytes(Path.Combine(winFonts, "win.ttf"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(userFonts, "user.otf"), new byte[] { 2 });
            File.WriteAllBytes(Path.Combine(root, "System32", "sys.ttf"), new byte[] { 3 });
            var fullPath = Path.Combine(userFonts, "full.ttc");
            File.WriteAllBytes(fullPath, new byte[] { 4 });

            var table = InstalledFontTable.Build(new[]
            {
                ("Alpha & Beta (TrueType)", "win.ttf"),
                ("Alpha (OpenType)", "user.otf"),
                ("Gamma (TrueType Collection)", fullPath),
                ("Delta (Bitmap)", "sys.ttf"),
                ("Missing (TrueType)", "not-there.ttf"),
                ("SimSun (TrueType)", "win.ttf"),
                ("", "win.ttf"),
                ("EmptyValue (TrueType)", ""),
            }, winFonts, userFonts, root);

            Assert.Equal(5, table.Count);
            Assert.True(table.TryGetPath("Alpha", out var alpha));
            Assert.Equal(Path.GetFullPath(Path.Combine(winFonts, "win.ttf")), alpha);
            Assert.Equal(alpha, table.Paths["beta"]);
            Assert.True(table.TryGetPath("宋体", out var simsun));
            Assert.Equal(alpha, simsun);
            Assert.Equal(Path.GetFullPath(fullPath), table.Paths["gamma"]);
            Assert.Equal(Path.GetFullPath(Path.Combine(root, "System32", "sys.ttf")), table.Paths["delta"]);
            Assert.False(table.TryGetPath("Missing", out _));
            Assert.False(table.TryGetPath("EmptyValue", out _));
            Assert.False(table.TryGetPath("", out _));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void ResolvePath_tries_font_dirs_system32_and_root_and_only_uses_absolute_path_when_rooted()
    {
        var dir = TempDir();
        try
        {
            var winFonts = Path.Combine(dir, "win");
            var userFonts = Path.Combine(dir, "user");
            var root = Path.Combine(dir, "Windows");
            Directory.CreateDirectory(winFonts);
            Directory.CreateDirectory(userFonts);
            Directory.CreateDirectory(Path.Combine(root, "System32"));
            File.WriteAllBytes(Path.Combine(winFonts, "both.ttf"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(userFonts, "u.otf"), new byte[] { 2 });
            File.WriteAllBytes(Path.Combine(root, "System32", "s.ttf"), new byte[] { 3 });
            File.WriteAllBytes(Path.Combine(root, "r.ttf"), new byte[] { 4 });
            var absolute = Path.Combine(root, "abs.ttf");
            File.WriteAllBytes(absolute, new byte[] { 5 });

            Assert.Equal(Path.GetFullPath(Path.Combine(winFonts, "both.ttf")), InstalledFontTable.ResolvePath("both.ttf", winFonts, userFonts, root));
            Assert.Equal(Path.GetFullPath(Path.Combine(userFonts, "u.otf")), InstalledFontTable.ResolvePath("u.otf", winFonts, userFonts, root));
            Assert.Equal(Path.GetFullPath(Path.Combine(root, "System32", "s.ttf")), InstalledFontTable.ResolvePath("s.ttf", winFonts, userFonts, root));
            Assert.Equal(Path.GetFullPath(Path.Combine(root, "r.ttf")), InstalledFontTable.ResolvePath("r.ttf", winFonts, userFonts, root));
            Assert.Equal(Path.GetFullPath(absolute), InstalledFontTable.ResolvePath("\"" + absolute + "\"", winFonts, userFonts, root));
            Assert.Equal(Path.GetFullPath(absolute), InstalledFontTable.ResolvePath(absolute, winFonts, userFonts, root));

            var missingAbsolute = Path.Combine(dir, "no-such-dir", "both.ttf");
            Assert.Null(InstalledFontTable.ResolvePath(missingAbsolute, winFonts, userFonts, root));
            Assert.Null(InstalledFontTable.ResolvePath("none.ttf", winFonts, userFonts, root));
            Assert.Null(InstalledFontTable.ResolvePath(" ", winFonts, userFonts, root));
            Assert.Null(InstalledFontTable.ResolvePath(null, winFonts, userFonts, root));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Empty_input_produces_empty_table_and_keys_are_normalized_without_duplicates()
    {
        var dir = TempDir();
        try
        {
            var table = InstalledFontTable.Build(null, dir);
            Assert.Equal(0, table.Count);
            Assert.False(table.TryGetPath("任何字体", out _));
            Assert.Empty(table.Keys);

            var fontFile = Path.Combine(dir, "a.ttf");
            File.WriteAllBytes(fontFile, new byte[] { 1 });
            Directory.CreateDirectory(Path.Combine(dir, "sub.ttf"));
            var table2 = InstalledFontTable.Build(new[]
            {
                ("SimHei (TrueType)", "a.ttf"),
                ("黑体 (TrueType)", "a.ttf"),
                ("DirAsFont (TrueType)", "sub.ttf"),
            }, dir);
            Assert.Equal(1, table2.Count);
            Assert.Equal(new[] { "黑体" }, table2.Keys.ToArray());
            Assert.True(table2.TryGetPath("SimHei", out var path));
            Assert.Equal(Path.GetFullPath(fontFile), path);
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
