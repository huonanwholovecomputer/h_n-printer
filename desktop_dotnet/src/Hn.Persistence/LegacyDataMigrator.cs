namespace Hn.Persistence;

/// <summary>旧版（绿色版/程序目录）数据迁移的单条结果；Outcome: copied / skipped-destination-exists / missing-source。</summary>
public sealed record LegacyMigrationItem(string RelativePath, string Outcome);

public sealed record LegacyMigrationResult(
    IReadOnlyList<LegacyMigrationItem> Items,
    int Copied,
    int Skipped,
    int Missing);

/// <summary>
/// W1 设置与数据：旧版（绿色版/程序目录）用户数据 → 新数据目录的幂等迁移（对齐 local_print_tool/paths.py migrate_legacy_data）。
///   · 普通文件：print_config.json / theme_settings.json / user_bindings.json / printer-local.db / .processed_tasks.json；
///     旧版 finance/print_data.json → 新目录 print_data.json（新位置在数据根目录）；
///   · logs/ 目录递归合并；目标已存在的文件一律跳过（新数据优先）、源文件保留兜底不删除；
///   · 幂等：第二次运行全部 skipped；调用方显式传 source/destination（测试/安装器），不直接操作真实 %APPDATA%；
///   · 复制失败（IO）向上抛出，不静默吞掉；已复制的文件保留，修复后重跑不会覆盖。
/// </summary>
public static class LegacyDataMigrator
{
    private static readonly string[] SameNameFiles =
    {
        "print_config.json",
        "theme_settings.json",
        "user_bindings.json",
        "printer-local.db",
        ".processed_tasks.json",
    };

    private static readonly (string Source, string Destination)[] RenamedFiles =
    {
        (Path.Combine("finance", "print_data.json"), "print_data.json"),
    };

    public static LegacyMigrationResult Migrate(string sourceDirectory, string destinationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        var source = Path.GetFullPath(sourceDirectory);
        var destination = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(destination);

        var items = new List<LegacyMigrationItem>();
        foreach (var name in SameNameFiles)
        {
            MigrateFile(Path.Combine(source, name), Path.Combine(destination, name), name, items);
        }

        foreach (var (sourceRel, destinationRel) in RenamedFiles)
        {
            MigrateFile(
                Path.Combine(source, sourceRel),
                Path.Combine(destination, destinationRel),
                sourceRel.Replace('\\', '/'),
                items);
        }

        var sourceLogs = Path.Combine(source, "logs");
        if (Directory.Exists(sourceLogs))
        {
            MergeDirectory(sourceLogs, Path.Combine(destination, "logs"), "logs", items);
        }

        return new LegacyMigrationResult(
            items,
            items.Count(i => i.Outcome == "copied"),
            items.Count(i => i.Outcome == "skipped-destination-exists"),
            items.Count(i => i.Outcome == "missing-source"));
    }

    private static void MigrateFile(string sourcePath, string destinationPath, string relativePath, List<LegacyMigrationItem> items)
    {
        if (!File.Exists(sourcePath))
        {
            items.Add(new LegacyMigrationItem(relativePath, "missing-source"));
            return;
        }

        if (File.Exists(destinationPath))
        {
            items.Add(new LegacyMigrationItem(relativePath, "skipped-destination-exists"));
            return;
        }

        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.Copy(sourcePath, destinationPath, overwrite: false);
        items.Add(new LegacyMigrationItem(relativePath, "copied"));
    }

    private static void MergeDirectory(string sourceDir, string destinationDir, string relativePrefix, List<LegacyMigrationItem> items)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var directory in Directory.GetDirectories(sourceDir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(directory);
            MergeDirectory(
                directory,
                Path.Combine(destinationDir, name),
                relativePrefix + "/" + name,
                items);
        }

        foreach (var file in Directory.GetFiles(sourceDir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(file);
            MigrateFile(file, Path.Combine(destinationDir, name), relativePrefix + "/" + name, items);
        }
    }
}
