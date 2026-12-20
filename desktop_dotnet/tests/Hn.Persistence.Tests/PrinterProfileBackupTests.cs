using System.IO;
using System.Text;
using System.Text.Json;

namespace Hn.Persistence.Tests;

public class PrinterProfileBackupTests
{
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
    public void WriteFileWithBackup_creates_bak_equal_original_and_new_file_preserves_unknown_fields()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-profile-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "printer_profiles.json");
            const string original = """
            {
              "version": 1,
              "top_unknown": { "keep": [1, 2] },
              "profiles": {
                "测试队列": {
                  "auto_duplex": false,
                  "capability_source": "manual",
                  "manual_duplex": true,
                  "note": "old",
                  "unknown_profile": { "k": "v" }
                }
              }
            }
            """;
            File.WriteAllText(path, original, new UTF8Encoding(false));
            var read = PrinterProfileStore.ReadFile(path);
            Assert.True(read.Healthy);
            var profile = read.Profiles["测试队列"];
            profile.Note = "new";
            var backup = PrinterProfileStore.WriteFileWithBackup(path, read.Profiles, read.TopLevelExtra);
            Assert.Equal(path + ".bak", backup);
            Assert.Equal(original, File.ReadAllText(backup!, Encoding.UTF8));

            var again = PrinterProfileStore.ReadFile(path);
            Assert.True(again.Healthy);
            Assert.Equal("new", again.Profiles["测试队列"].Note);
            Assert.Equal("v", again.Profiles["测试队列"].ExtensionData["unknown_profile"].GetProperty("k").GetString());
            Assert.Equal(2, again.TopLevelExtra["top_unknown"].GetProperty("keep")[1].GetInt32());
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void WriteFileWithBackup_for_missing_file_returns_null_and_creates_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-profile-backup-new-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "printer_profiles.json");
            var profiles = new Dictionary<string, PrinterProfile>
            {
                ["队列A"] = new() { ManualDuplex = true, CapabilitySource = "manual", AutoDuplex = false },
            };
            var backup = PrinterProfileStore.WriteFileWithBackup(path, profiles);
            Assert.Null(backup);
            Assert.False(File.Exists(path + ".bak"));
            var read = PrinterProfileStore.ReadFile(path);
            Assert.True(read.Healthy);
            Assert.True(read.Profiles["队列A"].ManualDuplex);
            Assert.Equal("manual", read.Profiles["队列A"].CapabilitySource);
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
