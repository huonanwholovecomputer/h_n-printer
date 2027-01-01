using System.IO;
using System.Text;
using System.Text.Json;
using Hn.Desktop.Preferences;
using Hn.Desktop.Themes;
using Hn.Persistence;

namespace Hn.Desktop.Tests;

public class UiPreferencesTests
{
    private static string TempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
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
    public void Theme_mode_loads_saves_via_store_and_preserves_unknown_keys_and_backup()
    {
        var dir = TempDir("hn-ui-theme-");
        try
        {
            Assert.Equal(ThemeSettingsStore.ModeSystem, UiPreferences.LoadThemeMode(dir));
            Assert.False(File.Exists(ThemeSettingsStore.PathForConfigDirectory(dir)));

            var path = ThemeSettingsStore.PathForConfigDirectory(dir);
            const string original = "{\"theme_mode\":\"dark\",\"future_theme_key\":{\"accent\":\"#123456\"}}";
            File.WriteAllText(path, original, new UTF8Encoding(false));
            Assert.Equal("dark", UiPreferences.LoadThemeMode(dir));

            var backup = UiPreferences.SaveThemeMode(dir, ThemeSettingsStore.ModeLight);
            Assert.NotNull(backup);
            Assert.Equal(original, File.ReadAllText(backup!, Encoding.UTF8));
            Assert.Equal("light", UiPreferences.LoadThemeMode(dir));
            using var json = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            Assert.Equal("light", json.RootElement.GetProperty("theme_mode").GetString());
            Assert.Equal("#123456", json.RootElement.GetProperty("future_theme_key").GetProperty("accent").GetString());

            // 非法模式不写入（值校验在文档属性层）
            Assert.Throws<ArgumentException>(() => UiPreferences.SaveThemeMode(dir, "neon"));
            Assert.Equal("light", UiPreferences.LoadThemeMode(dir));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Theory]
    [InlineData("system", false, false)]
    [InlineData("system", true, true)]
    [InlineData("light", true, false)]
    [InlineData("dark", false, true)]
    [InlineData("weird", true, true)]
    [InlineData("weird", false, false)]
    public void ResolveDark_combines_mode_and_system(string mode, bool systemDark, bool wantDark)
    {
        Assert.Equal(wantDark, UiPreferences.ResolveDark(mode, systemDark));
    }

    [Fact]
    public void ThemeManager_ApplyMode_honors_system_injection_and_fallback()
    {
        try
        {
            Assert.True(ThemeManager.ApplyMode(null, ThemeSettingsStore.ModeSystem, systemDark: true));
            Assert.False(ThemeManager.ApplyMode(null, ThemeSettingsStore.ModeSystem, systemDark: false));
            Assert.False(ThemeManager.ApplyMode(null, ThemeSettingsStore.ModeLight, systemDark: true));
            Assert.True(ThemeManager.ApplyMode(null, ThemeSettingsStore.ModeDark, systemDark: false));
            Assert.False(ThemeManager.ApplyMode(null, "not-a-mode", systemDark: false));
            Assert.True(ThemeManager.ApplyMode(null, "not-a-mode", systemDark: true));
        }
        finally
        {
            ThemeManager.ApplyDark(null, false);
        }
    }

    [Fact]
    public void Window_placement_roundtrips_and_load_missing_returns_null()
    {
        var dir = TempDir("hn-ui-window-");
        try
        {
            Assert.Null(UiPreferences.LoadWindowPlacement(dir));
            Assert.False(File.Exists(WindowStateStore.PathForConfigDirectory(dir)));

            var placement = new WindowPlacement(120, 80, 1280, 860, false);
            UiPreferences.SaveWindowPlacement(dir, placement);
            Assert.Equal(placement, UiPreferences.LoadWindowPlacement(dir));
            Assert.True(File.Exists(WindowStateStore.PathForConfigDirectory(dir)));

            var maximized = new WindowPlacement(-40, 20, 1400, 900, true);
            UiPreferences.SaveWindowPlacement(dir, maximized);
            Assert.Equal(maximized, UiPreferences.LoadWindowPlacement(dir));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void ClampToVirtualScreen_keeps_window_inside_screen_and_preserves_maximized_flag()
    {
        var offscreen = new WindowPlacement(3000, -500, 800, 600, true);
        var clamped = UiPreferences.ClampToVirtualScreen(offscreen, 0, 0, 1920, 1080);
        Assert.Equal(new WindowPlacement(1120, 0, 800, 600, true), clamped);

        var oversized = new WindowPlacement(-100, -100, 3000, 2000, false);
        var clampedSize = UiPreferences.ClampToVirtualScreen(oversized, 0, 0, 1920, 1080);
        Assert.Equal(new WindowPlacement(0, 0, 1920, 1080, false), clampedSize);

        var alreadyInside = new WindowPlacement(50, 60, 1024, 768, false);
        Assert.Equal(alreadyInside, UiPreferences.ClampToVirtualScreen(alreadyInside, 0, 0, 1920, 1080));

        // 左侧负坐标副屏
        var leftMonitor = new WindowPlacement(-2600, 100, 1000, 800, false);
        var clampedLeft = UiPreferences.ClampToVirtualScreen(leftMonitor, -1920, 0, 1920, 1080);
        Assert.Equal(new WindowPlacement(-1920, 100, 1000, 800, false), clampedLeft);

        // 非法屏幕尺寸原样返回
        Assert.Equal(alreadyInside, UiPreferences.ClampToVirtualScreen(alreadyInside, 0, 0, 0, 0));
        Assert.Equal(alreadyInside, UiPreferences.ClampToVirtualScreen(alreadyInside, 0, 0, double.NaN, 1080));
    }

    [Fact]
    public void PlacementIntersectsScreen_rejects_offscreen_sentinel_and_accepts_visible_rectangles()
    {
        // 诊断/测试写下的 -20000,-20000 不曾在任何屏幕上，必须忽略（窗口回默认居中）。
        Assert.False(UiPreferences.PlacementIntersectsScreen(new WindowPlacement(-20000, -20000, 1220, 900, false), 0, 0, 1920, 1080));
        // 完全在主屏右侧/上方的旧位置也不相交。
        Assert.False(UiPreferences.PlacementIntersectsScreen(new WindowPlacement(3000, 100, 800, 600, false), 0, 0, 1920, 1080));
        Assert.False(UiPreferences.PlacementIntersectsScreen(new WindowPlacement(100, -900, 800, 600, false), 0, 0, 1920, 1080));
        // 正常屏幕内 / 跨屏右下角部分可见 → 保留（再交给 ClampToVirtualScreen 夹回）。
        Assert.True(UiPreferences.PlacementIntersectsScreen(new WindowPlacement(50, 60, 1220, 900, false), 0, 0, 1920, 1080));
        Assert.True(UiPreferences.PlacementIntersectsScreen(new WindowPlacement(-2600, 100, 1000, 800, false), -1920, 0, 3840, 1080));
        Assert.True(UiPreferences.PlacementIntersectsScreen(new WindowPlacement(1800, 1000, 800, 600, false), 0, 0, 1920, 1080));
        // 非法屏幕尺寸视为不可用。
        Assert.False(UiPreferences.PlacementIntersectsScreen(new WindowPlacement(50, 60, 800, 600, false), 0, 0, 0, 0));
        Assert.False(UiPreferences.PlacementIntersectsScreen(new WindowPlacement(50, 60, 800, 600, false), 0, 0, double.NaN, 1080));
    }

    [Fact]
    public void AppPaths_reads_explicit_env_override_without_touching_real_appdata()
    {
        var old = Environment.GetEnvironmentVariable(AppPaths.DataDirOverrideEnv);
        var dir = TempDir("hn-ui-apppaths-");
        try
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirOverrideEnv, dir);
            Assert.Equal(Path.GetFullPath(dir), AppPaths.DataDirectory);
            Assert.Equal(Path.Combine(Path.GetFullPath(dir), "theme_settings.json"), AppPaths.ThemeSettingsPath);
            Assert.Equal(Path.Combine(Path.GetFullPath(dir), "window_state.json"), AppPaths.WindowStatePath);
            Assert.Equal(Path.Combine(Path.GetFullPath(dir), "print_config.json"), AppPaths.PrintConfigPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirOverrideEnv, old);
            Cleanup(dir);
        }
    }
}
