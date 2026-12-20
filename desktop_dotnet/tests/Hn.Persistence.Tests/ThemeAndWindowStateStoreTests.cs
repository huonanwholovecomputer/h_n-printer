using System.IO;
using System.Text;
using System.Text.Json;

namespace Hn.Persistence.Tests;

public class ThemeAndWindowStateStoreTests
{
    private static string TempPath(string prefix, string fileName, out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, fileName);
    }

    private static void Cleanup(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Theme_missing_defaults_to_system_and_save_creates_python_compatible_file()
    {
        var path = TempPath("hn-theme-missing-", "theme_settings.json", out var dir);
        try
        {
            var doc = ThemeSettingsStore.Read(path);
            Assert.False(doc.Exists);
            Assert.Null(doc.StoredMode);
            Assert.Equal("system", doc.ThemeMode);
            Assert.Equal(path, ThemeSettingsStore.PathForConfigDirectory(dir));

            doc.ThemeMode = "dark";
            Assert.Equal("dark", doc.StoredMode);
            var backup = ThemeSettingsStore.Save(path, doc);
            Assert.Null(backup);
            Assert.True(doc.Exists);
            Assert.False(File.Exists(ThemeSettingsStore.BackupPathFor(path)));
            using var json = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            Assert.Equal("dark", json.RootElement.GetProperty("theme_mode").GetString());

            var again = ThemeSettingsStore.Read(path);
            Assert.True(again.Exists);
            Assert.Equal("dark", again.ThemeMode);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Theme_preserves_unknown_keys_creates_backup_and_restores()
    {
        var path = TempPath("hn-theme-roundtrip-", "theme_settings.json", out var dir);
        try
        {
            const string original = "{\n  \"theme_mode\": \"dark\",\n  \"custom_palette\": { \"accent\": \"#112233\", \"list\": [1, true, \"中文\"] },\n  \"_future_theme_v2\": 7\n}";
            File.WriteAllText(path, original, new UTF8Encoding(false));
            var doc = ThemeSettingsStore.Read(path);
            Assert.Equal("dark", doc.ThemeMode);
            doc.ThemeMode = "light";
            var backup = ThemeSettingsStore.Save(path, doc);
            Assert.NotNull(backup);
            Assert.Equal(original, File.ReadAllText(backup!, Encoding.UTF8));

            using (var json = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8)))
            {
                Assert.Equal("light", json.RootElement.GetProperty("theme_mode").GetString());
                Assert.Equal("#112233", json.RootElement.GetProperty("custom_palette").GetProperty("accent").GetString());
                Assert.Equal("中文", json.RootElement.GetProperty("custom_palette").GetProperty("list")[2].GetString());
                Assert.Equal(7, json.RootElement.GetProperty("_future_theme_v2").GetInt32());
            }

            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            ThemeSettingsStore.RestoreBackup(path);
            Assert.Equal(original, File.ReadAllText(path, Encoding.UTF8));
            Assert.Equal("dark", ThemeSettingsStore.Read(path).ThemeMode);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Theme_invalid_stored_mode_falls_back_to_system_but_raw_file_is_not_rewritten_until_explicit_save()
    {
        var path = TempPath("hn-theme-invalid-mode-", "theme_settings.json", out var dir);
        try
        {
            File.WriteAllText(path, "{\"theme_mode\":\"neon\",\"unknown_keep\":[1,2]}", new UTF8Encoding(false));
            var doc = ThemeSettingsStore.Read(path);
            Assert.Null(doc.StoredMode);
            Assert.Equal("system", doc.ThemeMode);
            Assert.Equal("neon", doc.GetNode("theme_mode")!.GetValue<string>());
            Assert.Throws<ArgumentException>(() => doc.ThemeMode = "blue");
            Assert.Equal("neon", doc.GetNode("theme_mode")!.GetValue<string>());

            doc.ThemeMode = "dark";
            ThemeSettingsStore.Save(path, doc);
            var raw = ThemeSettingsStore.Read(path);
            Assert.Equal("dark", raw.ThemeMode);
            Assert.Equal(2, raw.GetNode("unknown_keep")![1]!.GetValue<int>());
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Theme_corrupt_config_is_rejected_without_overwriting_and_missing_backup_throws()
    {
        var path = TempPath("hn-theme-corrupt-", "theme_settings.json", out var dir);
        try
        {
            var bad = Encoding.UTF8.GetBytes("{\"theme_mode\": \"dark\", broken");
            File.WriteAllBytes(path, bad);
            Assert.Throws<InvalidDataException>(() => ThemeSettingsStore.Read(path));
            Assert.Throws<InvalidDataException>(() => ThemeSettingsStore.Update(path, d => d.ThemeMode = "light"));
            Assert.Equal(bad, File.ReadAllBytes(path));
            Assert.False(File.Exists(ThemeSettingsStore.BackupPathFor(path)));

            File.WriteAllText(path, "[1,2,3]", new UTF8Encoding(false));
            Assert.Throws<InvalidDataException>(() => ThemeSettingsStore.Read(path));
            Assert.Equal("[1,2,3]", File.ReadAllText(path, Encoding.UTF8));

            File.Delete(path);
            Assert.Throws<FileNotFoundException>(() => ThemeSettingsStore.RestoreBackup(path));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Window_state_roundtrips_placement_preserves_unknowns_and_restores_backup()
    {
        var path = TempPath("hn-window-roundtrip-", "window_state.json", out var dir);
        try
        {
            var missing = WindowStateStore.Read(path);
            Assert.False(missing.Exists);
            Assert.Null(missing.MainWindow);

            const string original = "{\n  \"main_window\": { \"left\": 10, \"top\": 20, \"width\": 1200, \"height\": 800, \"maximized\": true, \"monitor\": \"keep-monitor\" },\n  \"sidebar\": { \"width\": 240 }\n}";
            File.WriteAllText(path, original, new UTF8Encoding(false));
            var doc = WindowStateStore.Read(path);
            Assert.Equal(new WindowPlacement(10, 20, 1200, 800, true), doc.MainWindow);
            doc.SetMainWindow(new WindowPlacement(-50, 0, 1600, 900, false));
            var backup = WindowStateStore.Save(path, doc);
            Assert.Equal(original, File.ReadAllText(backup!, Encoding.UTF8));
            Assert.Equal(new WindowPlacement(-50, 0, 1600, 900, false), WindowStateStore.Read(path).MainWindow);
            using (var json = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8)))
            {
                Assert.Equal("keep-monitor", json.RootElement.GetProperty("main_window").GetProperty("monitor").GetString());
                Assert.Equal(240, json.RootElement.GetProperty("sidebar").GetProperty("width").GetInt32());
            }

            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            WindowStateStore.RestoreBackup(path);
            Assert.Equal(original, File.ReadAllText(path, Encoding.UTF8));
            Assert.Equal(new WindowPlacement(10, 20, 1200, 800, true), WindowStateStore.Read(path).MainWindow);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Window_state_handles_bad_values_and_rejects_corrupt_documents()
    {
        var path = TempPath("hn-window-bad-", "window_state.json", out var dir);
        try
        {
            File.WriteAllText(path, "{\"main_window\":{\"left\":0,\"top\":0,\"width\":-1,\"height\":100}}", new UTF8Encoding(false));
            var doc = WindowStateStore.Read(path);
            Assert.Null(doc.MainWindow);
            Assert.Throws<ArgumentOutOfRangeException>(() => doc.SetMainWindow(new WindowPlacement(0, 0, 0, 800, false)));
            Assert.Throws<ArgumentOutOfRangeException>(() => doc.SetMainWindow(new WindowPlacement(0, 0, 800, -5, false)));

            var bad = Encoding.UTF8.GetBytes("{broken window json");
            File.WriteAllBytes(path, bad);
            Assert.Throws<InvalidDataException>(() => WindowStateStore.Read(path));
            Assert.Throws<InvalidDataException>(() => WindowStateStore.Update(path, d => d.SetMainWindow(new WindowPlacement(1, 2, 800, 600, false))));
            Assert.Equal(bad, File.ReadAllBytes(path));

            File.WriteAllText(path, "null", new UTF8Encoding(false));
            Assert.Throws<InvalidDataException>(() => WindowStateStore.Read(path));
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
