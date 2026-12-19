using System.IO;
using Hn.Desktop.Diagnostics;
using Hn.Persistence;
using Hn.Printing.Capabilities;

namespace Hn.Desktop.Tests;

public class CapabilityStampCommandTests
{
    [Fact]
    public void Stamp_creates_and_updates_manual_capability_while_preserving_other_profiles_and_unknown_fields()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-stamp-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "printer_profiles.json");
            var original = "{\"version\":1,\"custom_top\":\"keep-me\",\"profiles\":{"
                + "\"Q-OTHER\":{\"auto_duplex\":true,\"capability_source\":\"probe\",\"manual_duplex\":false,\"custom_field\":{\"a\":1}},"
                + "\"Q-1020\":{\"auto_duplex\":true,\"capability_source\":\"probe\",\"manual_duplex\":false,\"custom_keep\":42}}}";
            File.WriteAllText(path, original);

            using var writer = new StringWriter();
            var code = CapabilityStampCommand.Run(
                new[]
                {
                    "--stamp-capability", path,
                    "--printer", "Q-1020",
                    "--auto-duplex", "false",
                    "--verified-by", "tester",
                    "--note", "manual only",
                    "--at", "2026-12-19 22:10:00",
                },
                writer);
            var output = writer.ToString();
            Assert.Equal(0, code);
            Assert.Contains("STAMP OK path=", output);
            Assert.Contains("printer=\"Q-1020\" auto_duplex=False capability_source=manual manual_duplex=True", output);
            Assert.Contains("verified_by=\"tester\" verified_at=\"2026-12-19 22:10:00\"", output);

            var read = PrinterProfileStore.ReadFile(path);
            Assert.True(read.Healthy);
            Assert.True(read.TopLevelExtra.ContainsKey("custom_top"));
            Assert.Equal("probe", read.Profiles["Q-OTHER"].CapabilitySource);
            Assert.True(read.Profiles["Q-OTHER"].AutoDuplex);
            Assert.True(read.Profiles["Q-OTHER"].ExtensionData.ContainsKey("custom_field"));
            var stamped = read.Profiles["Q-1020"];
            Assert.False(stamped.AutoDuplex);
            Assert.Equal(CapabilityResolver.Manual, stamped.CapabilitySource);
            Assert.True(stamped.ManualDuplex);
            Assert.Equal("tester", stamped.VerifiedBy);
            Assert.Equal("2026-12-19 22:10:00", stamped.VerifiedAt);
            Assert.Equal("manual only", stamped.Note);
            Assert.True(stamped.ExtensionData.ContainsKey("custom_keep"));

            using var writer2 = new StringWriter();
            var code2 = CapabilityStampCommand.Run(
                new[] { "--stamp-capability", path, "--printer", "Q-1020", "--auto-duplex", "true", "--verified-by", "tester2" },
                writer2);
            Assert.Equal(0, code2);
            var updated = PrinterProfileStore.ReadFile(path).Profiles["Q-1020"];
            Assert.True(updated.AutoDuplex);
            Assert.False(updated.ManualDuplex);
            Assert.Equal(CapabilityResolver.Manual, updated.CapabilitySource);
            Assert.Equal("tester2", updated.VerifiedBy);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void Stamp_creates_a_new_file_when_missing_and_reports_usage_errors()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-stamp-new-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "new_profiles.json");
            using var writer = new StringWriter();
            var code = CapabilityStampCommand.Run(
                new[] { "--stamp-capability", path, "--printer", "Q-NEW", "--auto-duplex", "false", "--verified-by", "tester" },
                writer);
            Assert.Equal(0, code);
            Assert.True(File.Exists(path));
            var saved = PrinterProfileStore.ReadFile(path).Profiles["Q-NEW"];
            Assert.False(saved.AutoDuplex);
            Assert.Equal(CapabilityResolver.Manual, saved.CapabilitySource);

            using var usageWriter = new StringWriter();
            Assert.Equal(2, CapabilityStampCommand.Run(new[] { "--stamp-capability", path }, usageWriter));
            using var badBool = new StringWriter();
            Assert.Equal(2, CapabilityStampCommand.Run(
                new[] { "--stamp-capability", path, "--printer", "Q-NEW", "--auto-duplex", "maybe", "--verified-by", "t" },
                badBool));
            using var badAt = new StringWriter();
            Assert.Equal(2, CapabilityStampCommand.Run(
                new[] { "--stamp-capability", path, "--printer", "Q-NEW", "--auto-duplex", "false", "--verified-by", "t", "--at", "yesterday" },
                badAt));
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void Stamp_refuses_to_overwrite_a_corrupt_profiles_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-stamp-corrupt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "printer_profiles.json");
            File.WriteAllText(path, "{ definitely not json");
            using var writer = new StringWriter();
            var code = CapabilityStampCommand.Run(
                new[] { "--stamp-capability", path, "--printer", "Q", "--auto-duplex", "false", "--verified-by", "t" },
                writer);
            Assert.Equal(1, code);
            Assert.Contains("STAMP FAILED", writer.ToString());
            Assert.Equal("{ definitely not json", File.ReadAllText(path));
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
