using System.IO;
using System.Text.Json.Nodes;
using Hn.LocalServer;
using Hn.Persistence;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// W5 升级演练探针：仅在隔离数据目录上验证旧 Python 数据快照可被 C# 读取/写回（可选 --mutate）。
/// 读取 print_config（含未知键）、printer_profiles、theme_settings、external_prints、printer-local.db，
/// 以及 DPAPI(HNDPAPI1) 保护的 finance_hmac.key + HMAC 完整性。不读写真实用户数据、不访问云端/打印队列。
/// </summary>
public static class UpgradeRehearsalCommand
{
    public static int Run(IReadOnlyList<string> args)
    {
        try
        {
            var dataDir = Value(args, "--data-dir") ?? Environment.GetEnvironmentVariable("HN_DESKTOP_DATA_DIR") ?? "";
            if (string.IsNullOrWhiteSpace(dataDir)) { Console.Error.WriteLine("UPGRADE USAGE: --data-dir 必填"); return 2; }
            dataDir = Path.GetFullPath(dataDir);
            var mutate = args.Contains("--mutate", StringComparer.OrdinalIgnoreCase);
            var configPath = Path.Combine(dataDir, "print_config.json");
            var config = PrintConfigStore.Read(configPath);
            var configUnknown = config.Root["unknown_legacy_key"] is JsonValue cu && cu.TryGetValue<string>(out var cus) ? cus : "";
            var profilesPath = Path.Combine(dataDir, "printer_profiles.json");
            var profiles = File.Exists(profilesPath) ? PrinterProfileStore.ReadFile(profilesPath) : null;
            var profilesOk = profiles is not null && profiles.Healthy && profiles.Profiles.Count > 0;
            var themePath = ThemeSettingsStore.PathForConfigDirectory(dataDir);
            var theme = ThemeSettingsStore.Read(themePath);
            var externalPath = Path.Combine(dataDir, "external_prints.json");
            var externalText = File.Exists(externalPath) ? File.ReadAllText(externalPath) : "";
            var externalCount = 0;
            if (!string.IsNullOrWhiteSpace(externalText))
            {
                var node = JsonNode.Parse(externalText);
                if (node is JsonArray arr) externalCount = arr.Count;
                else if (node is JsonObject obj && obj["records"] is JsonArray recs) externalCount = recs.Count;
                else if (node is JsonObject obj2) externalCount = obj2.Count;
            }
            var dbPath = Path.Combine(dataDir, "printer-local.db");
            var orders = File.Exists(dbPath) ? LocalOrdersProjection.Project(dbPath) : default;
            var orderCount = orders.Payload?["data"]?["orders"] is JsonArray orderArray ? orderArray.Count : 0;

            var dataFile = Path.Combine(dataDir, "print_data.json");
            var keyFile = Path.Combine(dataDir, "finance_hmac.key");
            var keyHashBefore = File.Exists(keyFile) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(keyFile))).ToLowerInvariant() : "";
            var finance = new FinanceSecurity(dataFile, Path.Combine(dataDir, "logs"), "local");
            var integrityBefore = finance.CheckIntegrity();
            var keyMode = finance.KeyMode;
            var loaded = finance.LoadData();
            var unknownBefore = loaded.Data?["unknown_legacy_key"]?.GetValue<string>() ?? "";
            var managerUnknownBefore = loaded.Data?["records"]?["TEST-MANAGER"]?["unknown_legacy_field"]?.GetValue<string>() ?? "";
            string integrityAfter = integrityBefore, unknownAfter = unknownBefore, managerUnknownAfter = managerUnknownBefore;
            var probeAfter = false;
            if (mutate && loaded.Exists && loaded.Data is not null)
            {
                var incoming = (JsonObject)loaded.Data.DeepClone();
                incoming["csharp_upgrade_probe"] = "TEST-KEEP";
                finance.WriteData(incoming);
                integrityAfter = finance.CheckIntegrity();
                var reread = finance.LoadData().Data;
                unknownAfter = reread?["unknown_legacy_key"]?.GetValue<string>() ?? "";
                managerUnknownAfter = reread?["records"]?["TEST-MANAGER"]?["unknown_legacy_field"]?.GetValue<string>() ?? "";
                probeAfter = reread?["csharp_upgrade_probe"]?.GetValue<string>() == "TEST-KEEP";
                // 配置写回同样保持未知字段（只写相同内容，不改变用户配置语义）
                PrintConfigStore.Save(configPath, config, createBackup: true);
                configUnknown = PrintConfigStore.Read(configPath).Root["unknown_legacy_key"]?.GetValue<string>() ?? "";
            }
            var keyHashAfter = File.Exists(keyFile) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(keyFile))).ToLowerInvariant() : "";
            var result = new JsonObject
            {
                ["success"] = true,
                ["data_dir"] = dataDir,
                ["config_unknown"] = configUnknown,
                ["profiles_ok"] = profilesOk,
                ["profile_count"] = profiles?.Profiles.Count ?? 0,
                ["theme_mode"] = theme.ThemeMode,
                ["external_count"] = externalCount,
                ["orders_count"] = orderCount,
                ["integrity_before"] = integrityBefore,
                ["integrity_after"] = integrityAfter,
                ["key_mode"] = keyMode,
                ["key_unchanged"] = keyHashBefore.Length > 0 && keyHashBefore == keyHashAfter,
                ["unknown_before"] = unknownBefore, ["unknown_after"] = unknownAfter,
                ["manager_unknown_before"] = managerUnknownBefore, ["manager_unknown_after"] = managerUnknownAfter,
                ["probe_after"] = probeAfter,
                ["read_only"] = finance.ReadOnly,
            };
            Console.Out.WriteLine(result.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return integrityBefore is "ok" or "sealed" && integrityAfter is "ok" or "sealed" && keyMode == "dpapi" && keyHashBefore == keyHashAfter ? 0 : 1;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Console.Error.WriteLine("UPGRADE PROBE FAILED: " + exception.GetType().Name + ": " + exception.Message);
            return 1;
        }
    }

    private static string? Value(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++)
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }
}
