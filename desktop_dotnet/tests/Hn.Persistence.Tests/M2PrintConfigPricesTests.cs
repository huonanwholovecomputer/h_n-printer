using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Persistence.Tests;

public class M2PrintConfigPricesTests
{
    private static string TempConfigPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "hn-m2-prices-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "print_config.json");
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
    public void Missing_config_uses_python_default_prices_without_creating_file()
    {
        var path = TempConfigPath(out var dir);
        try
        {
            var prices = PrintConfigPrices.ReadPrices(path);
            Assert.Equal((0.2m, 0.3m, 0.4m, 0.6m), prices);
            Assert.False(File.Exists(path));

            var settings = PrintConfigSettings.Read(PrintConfigStore.Read(path));
            Assert.Equal(0.2m, settings.SimplexPrice);
            Assert.Equal(0.3m, settings.DuplexPrice);
            Assert.Equal(0.4m, settings.ColorSimplexPrice);
            Assert.Equal(0.6m, settings.ColorDuplexPrice);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Reads_python_print_config_prices_and_unknown_fields_remain_untouched()
    {
        var path = TempConfigPath(out var dir);
        try
        {
            const string raw = """
            {
              "simplex_price": 0.3,
              "duplex_price": 0.4,
              "color_simplex_price": 0.45,
              "color_duplex_price": 0.75,
              "unknown_top": {"keep": [1, 2, 3]},
              "default_task_options": {"unknown": {"y": 2}},
              "paper_size": "A4"
            }
            """;
            File.WriteAllText(path, raw, new UTF8Encoding(false));

            var prices = PrintConfigPrices.ReadPrices(path);
            Assert.Equal((0.3m, 0.4m, 0.45m, 0.75m), prices);

            var doc = PrintConfigStore.Read(path);
            Assert.Equal(0.3m, doc.SimplexPrice);
            Assert.Equal(0.4m, doc.DuplexPrice);
            Assert.Equal(0.45m, doc.ColorSimplexPrice);
            Assert.Equal(0.75m, doc.ColorDuplexPrice);
            Assert.Equal(0.45m, doc.GetDecimal("color_simplex_price"));
            Assert.Equal(0.75, doc.GetDouble("color_duplex_price"));

            var settings = PrintConfigSettings.Read(doc);
            Assert.Equal(0.3m, settings.SimplexPrice);
            Assert.Equal(0.4m, settings.DuplexPrice);
            Assert.Equal(0.45m, settings.ColorSimplexPrice);
            Assert.Equal(0.75m, settings.ColorDuplexPrice);
            Assert.Equal(raw, File.ReadAllText(path, Encoding.UTF8));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Theory]
    [InlineData("0.55", 0.55)]
    [InlineData("\"0.55\"", 0.55)]
    [InlineData("\" 0.55 \"", 0.55)]
    [InlineData("\"1e-1\"", 0.1)]
    [InlineData("1", 1)]
    [InlineData("1.5", 1.5)]
    [InlineData("true", 1)]
    [InlineData("false", 0)]
    [InlineData("0", 0)]
    [InlineData("-0.5", -0.5)]
    [InlineData("null", 0.4)]
    [InlineData("\"bad\"", 0.4)]
    [InlineData("\"\"", 0.4)]
    [InlineData("\"NaN\"", 0.4)]
    [InlineData("\"Infinity\"", 0.4)]
    [InlineData("[]", 0.4)]
    [InlineData("{}", 0.4)]
    public void NormalizePrice_matches_python_num_or_default(string rawJson, double expected)
    {
        var node = JsonNode.Parse(rawJson);
        Assert.Equal((decimal)expected, PrintConfigNormalizer.NormalizePrice(node, 0.4m));
    }

    [Fact]
    public void NormalizePrice_accepts_clr_backed_json_values()
    {
        Assert.Equal(0.45m, PrintConfigNormalizer.NormalizePrice(JsonValue.Create(0.45m), 0.4m));
        Assert.Equal(0.45m, PrintConfigNormalizer.NormalizePrice(JsonValue.Create(0.45), 0.4m));
        Assert.Equal(2m, PrintConfigNormalizer.NormalizePrice(JsonValue.Create(2), 0.4m));
        Assert.Equal(0.6m, PrintConfigNormalizer.NormalizePrice(null, 0.6m));
    }

    [Fact]
    public void Settings_read_normalizes_broken_price_values_but_writer_only_writes_dirty_keys()
    {
        var path = TempConfigPath(out var dir);
        try
        {
            const string raw = """
            {
              "simplex_price": 0.25,
              "duplex_price": 0.35,
              "color_simplex_price": "0.45",
              "color_duplex_price": "bad",
              "unknown_top": {"keep": [1, 2, 3]}
            }
            """;
            File.WriteAllText(path, raw, new UTF8Encoding(false));
            var doc = PrintConfigStore.Read(path);
            var loaded = PrintConfigSettings.Read(doc);
            Assert.Equal(0.25m, loaded.SimplexPrice);
            Assert.Equal(0.35m, loaded.DuplexPrice);
            Assert.Equal(0.45m, loaded.ColorSimplexPrice);
            Assert.Equal(0.6m, loaded.ColorDuplexPrice); // "bad" -> 默认 0.6

            var edited = loaded with
            {
                SimplexPrice = 0.28m,
                ColorSimplexPrice = 0.55m,
                ColorDuplexPrice = 0.75m,
            };
            var written = PrintConfigSettingsWriter.ApplyTo(
                doc, edited, new[] { SettingKeys.ColorDuplexPrice, SettingKeys.ColorSimplexPrice, "not_a_setting" });
            Assert.Equal(new[] { SettingKeys.ColorDuplexPrice, SettingKeys.ColorSimplexPrice }, written);

            using (var after = JsonDocument.Parse(doc.Root.ToJsonString()))
            {
                var root = after.RootElement;
                Assert.Equal(0.75, root.GetProperty("color_duplex_price").GetDouble());
                Assert.Equal(0.55, root.GetProperty("color_simplex_price").GetDouble());
                Assert.Equal(0.25, root.GetProperty("simplex_price").GetDouble()); // 未脏，原文保留
                Assert.Equal(0.35, root.GetProperty("duplex_price").GetDouble());
                Assert.Equal(3, root.GetProperty("unknown_top").GetProperty("keep")[2].GetInt32());
            }

            var backup = PrintConfigStore.Save(path, doc);
            Assert.NotNull(backup);
            Assert.Equal(raw, File.ReadAllText(backup!, Encoding.UTF8));
            var reloaded = PrintConfigSettings.Read(PrintConfigStore.Read(path));
            Assert.Equal(0.25m, reloaded.SimplexPrice); // simplex 仍未写
            Assert.Equal(0.55m, reloaded.ColorSimplexPrice);
            Assert.Equal(0.75m, reloaded.ColorDuplexPrice);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Document_decimal_properties_write_numbers_and_preserve_unknown_keys()
    {
        var path = TempConfigPath(out var dir);
        try
        {
            File.WriteAllText(path, "{\"unknown_keep\":{\"x\":1}}", new UTF8Encoding(false));
            var doc = PrintConfigStore.Read(path);
            doc.SimplexPrice = 0.21m;
            doc.DuplexPrice = 0.31m;
            doc.ColorSimplexPrice = 0.41m;
            doc.ColorDuplexPrice = 0.61m;
            using (var json = JsonDocument.Parse(doc.Root.ToJsonString()))
            {
                Assert.Equal(JsonValueKind.Number, json.RootElement.GetProperty("color_simplex_price").ValueKind);
                Assert.Equal(JsonValueKind.Number, json.RootElement.GetProperty("color_duplex_price").ValueKind);
            }

            PrintConfigStore.Save(path, doc);
            var again = PrintConfigStore.Read(path);
            Assert.Equal(0.21m, again.SimplexPrice);
            Assert.Equal(0.31m, again.DuplexPrice);
            Assert.Equal(0.41m, again.ColorSimplexPrice);
            Assert.Equal(0.61m, again.ColorDuplexPrice);
            Assert.Equal(1, again.GetNode("unknown_keep")!["x"]!.GetValue<int>());
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void PrintConfigPrices_write_updates_four_prices_keeps_unknown_and_backs_up()
    {
        var path = TempConfigPath(out var dir);
        try
        {
            const string original = """
            {
              "simplex_price": 0.2,
              "duplex_price": 0.3,
              "color_simplex_price": 0.4,
              "color_duplex_price": 0.6,
              "unknown_top": {"keep": [1, 2, 3]},
              "default_task_options": {"paper": "A4", "unknown": {"y": 2}}
            }
            """;
            File.WriteAllText(path, original, new UTF8Encoding(false));

            PrintConfigPrices.WritePrices(path, 0.31m, 0.41m, 0.51m, 0.71m);
            Assert.Equal((0.31m, 0.41m, 0.51m, 0.71m), PrintConfigPrices.ReadPrices(path));

            using (var saved = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8)))
            {
                var root = saved.RootElement;
                Assert.Equal(0.31, root.GetProperty("simplex_price").GetDouble());
                Assert.Equal(0.41, root.GetProperty("duplex_price").GetDouble());
                Assert.Equal(0.51, root.GetProperty("color_simplex_price").GetDouble());
                Assert.Equal(0.71, root.GetProperty("color_duplex_price").GetDouble());
                Assert.Equal(3, root.GetProperty("unknown_top").GetProperty("keep")[2].GetInt32());
                Assert.Equal(2, root.GetProperty("default_task_options").GetProperty("unknown").GetProperty("y").GetInt32());
            }

            var backup = PrintConfigStore.BackupPathFor(path);
            Assert.True(File.Exists(backup));
            Assert.Equal(original, File.ReadAllText(backup, Encoding.UTF8));

            // 新文件写入无需备份
            var newPath = Path.Combine(dir, "new", "print_config.json");
            PrintConfigPrices.WritePrices(newPath, 0.22m, 0.32m, 0.42m, 0.62m);
            Assert.Equal((0.22m, 0.32m, 0.42m, 0.62m), PrintConfigPrices.ReadPrices(newPath));
            Assert.False(File.Exists(PrintConfigStore.BackupPathFor(newPath)));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void PrintConfigPrices_reject_corrupt_config_without_overwriting()
    {
        var path = TempConfigPath(out var dir);
        try
        {
            File.WriteAllText(path, "{ broken", new UTF8Encoding(false));
            Assert.Throws<InvalidDataException>(() => PrintConfigPrices.ReadPrices(path));
            Assert.Throws<InvalidDataException>(() =>
                PrintConfigPrices.WritePrices(path, 0.3m, 0.4m, 0.5m, 0.7m));
            Assert.Equal("{ broken", File.ReadAllText(path, Encoding.UTF8));
            Assert.False(File.Exists(PrintConfigStore.BackupPathFor(path)));
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
