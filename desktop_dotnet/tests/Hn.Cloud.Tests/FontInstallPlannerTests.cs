using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Hn.Cloud.Tests;

public class FontInstallPlannerTests
{
    private static byte[] BuildNameTable(IReadOnlyDictionary<int, string> names, ushort platform = 3)
    {
        var encoded = names.Select(pair => (pair.Key, Bytes: platform == 3 ? Encoding.BigEndianUnicode.GetBytes(pair.Value) : Encoding.Latin1.GetBytes(pair.Value))).ToList();
        var headerLength = 6 + encoded.Count * 12;
        var total = headerLength + encoded.Sum(e => e.Bytes.Length);
        var buffer = new byte[total];
        var span = buffer.AsSpan();
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(0, 2), 0); // format
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(2, 2), (ushort)encoded.Count);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(4, 2), (ushort)headerLength);
        var stringOffset = 0;
        for (var i = 0; i < encoded.Count; i++)
        {
            var record = 6 + i * 12;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(record + 0, 2), platform);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(record + 2, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(record + 4, 2), 0x0409);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(record + 6, 2), (ushort)encoded[i].Key);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(record + 8, 2), (ushort)encoded[i].Bytes.Length);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(record + 10, 2), (ushort)stringOffset);
            encoded[i].Bytes.CopyTo(span.Slice(headerLength + stringOffset));
            stringOffset += encoded[i].Bytes.Length;
        }

        return buffer;
    }

    private static byte[] BuildSfnt(IReadOnlyDictionary<int, string> names, ushort platform = 3, bool ttcf = false)
    {
        var nameTable = BuildNameTable(names, platform);
        var tableOffset = 12 + 16;
        var sfnt = new byte[tableOffset + nameTable.Length];
        var span = sfnt.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(4, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(12, 4), 0x6E616D65); // 'name'
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(20, 4), (uint)tableOffset);
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(24, 4), (uint)nameTable.Length);
        nameTable.CopyTo(span.Slice(tableOffset));
        if (!ttcf) return sfnt;

        var collection = new byte[16 + sfnt.Length];
        var cspan = collection.AsSpan();
        "ttcf"u8.CopyTo(cspan);
        BinaryPrimitives.WriteUInt32BigEndian(cspan.Slice(4, 4), 0x00010000);
        BinaryPrimitives.WriteUInt32BigEndian(cspan.Slice(8, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(cspan.Slice(12, 4), 16);
        sfnt.CopyTo(cspan.Slice(16));
        BinaryPrimitives.WriteUInt32BigEndian(cspan.Slice(16 + 20, 4), (uint)(16 + tableOffset));
        return collection;
    }

    private static string TempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void ReadNameTable_parses_unicode_ttc_latin_and_falls_back_on_broken_fonts()
    {
        var dir = TempDir("hn-fontname-");
        try
        {
            var ttf = Path.Combine(dir, "TEST-font.ttf");
            File.WriteAllBytes(ttf, BuildSfnt(new Dictionary<int, string> { [1] = "测试字体", [4] = "测试字体 全名", [6] = "TestFont-Regular" }));
            var names = FontInstallPlanner.ReadNameTable(ttf);
            Assert.Equal("测试字体", names[1]);
            Assert.Equal("测试字体 全名", names[4]);
            Assert.Equal("TestFont-Regular", names[6]);
            Assert.Equal("测试字体 全名", FontInstallPlanner.DisplayName(ttf));

            var ttc = Path.Combine(dir, "TEST-pack.ttc");
            File.WriteAllBytes(ttc, BuildSfnt(new Dictionary<int, string> { [1] = "集合族", [4] = "集合全名" }, ttcf: true));
            Assert.Equal("集合全名", FontInstallPlanner.DisplayName(ttc));

            var mac = Path.Combine(dir, "TEST-mac.ttf");
            File.WriteAllBytes(mac, BuildSfnt(new Dictionary<int, string> { [1] = "Mac Family", [6] = "MacPS" }, platform: 1));
            Assert.Equal("Mac Family", FontInstallPlanner.DisplayName(mac));

            var familyOnly = Path.Combine(dir, "TEST-family.ttf");
            File.WriteAllBytes(familyOnly, BuildSfnt(new Dictionary<int, string> { [1] = "Only Family" }));
            Assert.Equal("Only Family", FontInstallPlanner.DisplayName(familyOnly));

            var broken = Path.Combine(dir, "TEST-Fallback Name.ttf");
            File.WriteAllBytes(broken, new byte[] { 1, 2, 3, 4, 5 });
            Assert.Empty(FontInstallPlanner.ReadNameTable(broken));
            Assert.Equal("TEST-Fallback Name", FontInstallPlanner.DisplayName(broken));
            Assert.Empty(FontInstallPlanner.ReadNameTable(Path.Combine(dir, "missing.ttf")));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void PlanInstall_uses_full_name_extension_size_and_subset_hint()
    {
        var dir = TempDir("hn-fontplan-");
        try
        {
            var fontsDir = Path.Combine(dir, "Fonts");
            var source = Path.Combine(dir, "TEST-source.ttf");
            var bytes = BuildSfnt(new Dictionary<int, string> { [1] = "测试族", [4] = "测试 全名" });
            File.WriteAllBytes(source, bytes);
            var plan = Assert.Single(FontInstallPlanner.PlanInstall(new[] { source }, fontsDir));
            Assert.True(plan.Ok);
            Assert.Null(plan.Reason);
            Assert.Equal("测试 全名", plan.Name);
            Assert.Equal(Path.Combine(fontsDir, "测试 全名.ttf"), plan.Dest);
            Assert.Equal(bytes.Length, plan.Size);
            Assert.True(plan.Subset);

            var large = Path.Combine(dir, "large.otf");
            File.WriteAllBytes(large, bytes.Concat(new byte[FontInstallPlanner.SubsetHintBytes]).ToArray());
            var largePlan = Assert.Single(FontInstallPlanner.PlanInstall(new[] { large }, fontsDir));
            Assert.True(largePlan.Ok);
            Assert.EndsWith(".otf", largePlan.Dest);
            Assert.False(largePlan.Subset);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void PlanInstall_reports_missing_and_non_font_files()
    {
        var dir = TempDir("hn-fontbad-");
        try
        {
            var notFont = Path.Combine(dir, "TEST-readme.txt");
            File.WriteAllText(notFont, "not a font");
            var directoryWithFontExt = Path.Combine(dir, "dir.ttf");
            Directory.CreateDirectory(directoryWithFontExt);
            var plans = FontInstallPlanner.PlanInstall(new[]
            {
                Path.Combine(dir, "missing.ttf"), notFont, directoryWithFontExt, "", null,
            }, Path.Combine(dir, "Fonts"));
            Assert.Equal(5, plans.Count);
            Assert.All(plans, p => Assert.False(p.Ok));
            Assert.Equal("文件不存在", plans[0].Reason);
            Assert.Equal("不是字体文件（.ttf/.otf/.ttc）", plans[1].Reason);
            Assert.Equal("文件不存在", plans[2].Reason);
            Assert.Equal("文件不存在", plans[3].Reason);
            Assert.Equal("文件不存在", plans[4].Reason);
            Assert.Empty(FontInstallPlanner.PlanInstall(null));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void SafeDestination_sanitizes_name_keeps_ext_and_avoids_different_size_conflicts()
    {
        var dir = TempDir("hn-fontdest-");
        try
        {
            var fontsDir = Path.Combine(dir, "Fonts");
            Directory.CreateDirectory(fontsDir);
            var source = Path.Combine(dir, "TEST.otf");
            File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4 });

            var first = FontInstallPlanner.SafeDestination(" Bad< Name>|?*. ", source, fontsDir);
            var fileName = Path.GetFileName(first);
            Assert.EndsWith(".otf", fileName);
            Assert.DoesNotContain('<', fileName);
            Assert.DoesNotContain('>', fileName);
            Assert.DoesNotContain('|', fileName);
            Assert.DoesNotContain('?', fileName);
            Assert.DoesNotContain('*', fileName);
            Assert.Equal(fileName.Trim(' ', '.'), fileName);
            Assert.NotEqual(" ", Path.GetFileNameWithoutExtension(first));

            File.WriteAllBytes(Path.Combine(fontsDir, fileName), new byte[] { 9, 9, 9 });
            var second = FontInstallPlanner.SafeDestination(" Bad< Name>|?*. ", source, fontsDir);
            Assert.EndsWith("-2.otf", second);
            File.WriteAllBytes(second, new byte[] { 7, 7 });
            var third = FontInstallPlanner.SafeDestination(" Bad< Name>|?*. ", source, fontsDir);
            Assert.EndsWith("-3.otf", third);
            File.WriteAllBytes(third, new byte[] { 1, 2, 3, 4 });
            var fourth = FontInstallPlanner.SafeDestination(" Bad< Name>|?*. ", source, fontsDir);
            Assert.Equal(third, fourth);

            Assert.EndsWith("font.otf", FontInstallPlanner.SafeDestination(" ... ", source, fontsDir));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Subset_threshold_and_font_extension_checks_match_reference_boundaries()
    {
        var dir = TempDir("hn-fontsize-");
        try
        {
            string Make(string name, int size)
            {
                var path = Path.Combine(dir, name);
                File.WriteAllBytes(path, new byte[size]);
                return path;
            }

            Assert.False(FontInstallPlanner.IsSubsetCandidate(Make("zero.ttf", 0)));
            Assert.True(FontInstallPlanner.IsSubsetCandidate(Make("one.ttf", 1)));
            Assert.True(FontInstallPlanner.IsSubsetCandidate(Make("under.ttf", (int)FontInstallPlanner.SubsetHintBytes - 1)));
            Assert.False(FontInstallPlanner.IsSubsetCandidate(Make("exact.ttf", (int)FontInstallPlanner.SubsetHintBytes)));
            Assert.False(FontInstallPlanner.IsSubsetCandidate(Path.Combine(dir, "missing.ttf")));

            foreach (var ext in new[] { ".ttf", ".TTF", ".otf", ".Otf", ".ttc", ".otc", ".fon" })
            {
                Assert.True(FontInstallPlanner.IsFontFile("x" + ext));
            }

            Assert.False(FontInstallPlanner.IsFontFile("x.txt"));
            Assert.False(FontInstallPlanner.IsFontFile(""));
            Assert.False(FontInstallPlanner.IsFontFile(null));
            Assert.Equal(Path.Combine("C:\\Data\\LocalAppData", "Microsoft", "Windows", "Fonts"),
                FontInstallPlanner.DefaultFontsDirectory(@"C:\Data\LocalAppData"));
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
