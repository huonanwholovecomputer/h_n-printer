using System.IO;
using System.Text;

namespace Hn.Persistence.Tests;

public class LegacyDataMigratorTests
{
    private static void WriteText(string path, string text)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(path, text, new UTF8Encoding(false));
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
    public void Migrate_copies_legacy_data_idempotently_keeps_sources_and_new_data_wins()
    {
        var root = Path.Combine(Path.GetTempPath(), "hn-legacy-migrate-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "legacy-app");
        var destination = Path.Combine(root, "appdata");
        try
        {
            Directory.CreateDirectory(root);
            WriteText(Path.Combine(source, "print_config.json"), "legacy-config");
            WriteText(Path.Combine(source, "theme_settings.json"), "{\"theme_mode\":\"dark\"}");
            WriteText(Path.Combine(source, "finance", "print_data.json"), "legacy-finance");
            WriteText(Path.Combine(source, "logs", "a.log"), "legacy-a");
            WriteText(Path.Combine(source, "logs", "sub", "b.log"), "legacy-b");

            WriteText(Path.Combine(destination, "print_config.json"), "new-config");
            WriteText(Path.Combine(destination, "logs", "a.log"), "new-a");

            var first = LegacyDataMigrator.Migrate(source, destination);
            var byPath = first.Items.ToDictionary(i => i.RelativePath.Replace('\\', '/'), i => i.Outcome, StringComparer.Ordinal);
            Assert.Equal("skipped-destination-exists", byPath["print_config.json"]);
            Assert.Equal("copied", byPath["theme_settings.json"]);
            Assert.Equal("missing-source", byPath["user_bindings.json"]);
            Assert.Equal("missing-source", byPath["printer-local.db"]);
            Assert.Equal("missing-source", byPath[".processed_tasks.json"]);
            Assert.Equal("copied", byPath["finance/print_data.json"]);
            Assert.Equal("skipped-destination-exists", byPath["logs/a.log"]);
            Assert.Equal("copied", byPath["logs/sub/b.log"]);
            Assert.Equal(3, first.Copied);
            Assert.Equal(2, first.Skipped);
            Assert.Equal(3, first.Missing);

            // 目标已存在的新数据优先；源文件保留兜底
            Assert.Equal("new-config", File.ReadAllText(Path.Combine(destination, "print_config.json")));
            Assert.Equal("{\"theme_mode\":\"dark\"}", File.ReadAllText(Path.Combine(destination, "theme_settings.json")));
            Assert.Equal("legacy-finance", File.ReadAllText(Path.Combine(destination, "print_data.json")));
            Assert.False(File.Exists(Path.Combine(destination, "finance", "print_data.json")));
            Assert.Equal("new-a", File.ReadAllText(Path.Combine(destination, "logs", "a.log")));
            Assert.Equal("legacy-b", File.ReadAllText(Path.Combine(destination, "logs", "sub", "b.log")));
            Assert.Equal("legacy-config", File.ReadAllText(Path.Combine(source, "print_config.json")));
            Assert.Equal("legacy-b", File.ReadAllText(Path.Combine(source, "logs", "sub", "b.log")));

            // 幂等：第二次不复制任何文件、不覆盖已迁移内容
            var second = LegacyDataMigrator.Migrate(source, destination);
            Assert.Equal(0, second.Copied);
            Assert.Equal(5, second.Skipped);
            Assert.Equal(3, second.Missing);
            Assert.Equal("new-config", File.ReadAllText(Path.Combine(destination, "print_config.json")));
            Assert.Equal("legacy-b", File.ReadAllText(Path.Combine(destination, "logs", "sub", "b.log")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void Migrate_with_empty_source_creates_destination_and_reports_missing_files_without_throwing()
    {
        var root = Path.Combine(Path.GetTempPath(), "hn-legacy-empty-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "empty-source");
        var destination = Path.Combine(root, "appdata");
        try
        {
            Directory.CreateDirectory(source);
            var result = LegacyDataMigrator.Migrate(source, destination);
            Assert.Equal(0, result.Copied);
            Assert.Equal(0, result.Skipped);
            Assert.Equal(6, result.Missing);
            Assert.True(Directory.Exists(destination));
            Assert.Empty(Directory.GetFileSystemEntries(destination));
        }
        finally
        {
            Cleanup(root);
        }
    }
}
