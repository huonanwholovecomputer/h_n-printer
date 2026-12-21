using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Hn.Cloud.Tests;

public class UserFontInstallerTests
{
    private sealed class FakeEnvironment : IUserFontInstallEnvironment
    {
        public string FontsDirectory { get; }
        public bool CopyShouldFail { get; set; }
        public HashSet<string> RegisterShouldFailFor { get; } = new(StringComparer.Ordinal);
        public int CopyCount { get; private set; }
        public int AddCount { get; private set; }
        public int RegisterCount { get; private set; }
        public int BroadcastCount { get; private set; }
        public List<string> Steps { get; } = new();

        public FakeEnvironment(string fontsDirectory) => FontsDirectory = fontsDirectory;

        public bool CopyFile(string source, string destination)
        {
            CopyCount++;
            Steps.Add("copy");
            if (CopyShouldFail) return false;
            File.Copy(source, destination, overwrite: true);
            return true;
        }

        public bool AddFontResource(string path)
        {
            AddCount++;
            Steps.Add("add");
            return true;
        }

        public bool Register(string path, string name)
        {
            RegisterCount++;
            Steps.Add("register:" + name);
            return !RegisterShouldFailFor.Contains(name);
        }

        public void BroadcastFontChange()
        {
            BroadcastCount++;
            Steps.Add("broadcast");
        }
    }

    private static byte[] BuildFont(string fullName)
    {
        var encoded = Encoding.BigEndianUnicode.GetBytes(fullName);
        var nameTable = new byte[6 + 12 + encoded.Length];
        var ns = nameTable.AsSpan();
        BinaryPrimitives.WriteUInt16BigEndian(ns.Slice(2, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(ns.Slice(4, 2), 18);
        BinaryPrimitives.WriteUInt16BigEndian(ns.Slice(6 + 0, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(ns.Slice(6 + 2, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(ns.Slice(6 + 4, 2), 0x0409);
        BinaryPrimitives.WriteUInt16BigEndian(ns.Slice(6 + 6, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(ns.Slice(6 + 8, 2), (ushort)encoded.Length);
        BinaryPrimitives.WriteUInt16BigEndian(ns.Slice(6 + 10, 2), 0);
        encoded.CopyTo(ns.Slice(18));
        var font = new byte[28 + nameTable.Length];
        var span = font.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(4, 2), 1);
        "name"u8.CopyTo(span.Slice(12));
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(20, 4), 28);
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(24, 4), (uint)nameTable.Length);
        nameTable.CopyTo(span.Slice(28));
        return font;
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
    public void DryRun_returns_planned_names_without_any_side_effect()
    {
        var dir = TempDir("hn-fontinstall-");
        try
        {
            var source = Path.Combine(dir, "source.ttf");
            File.WriteAllBytes(source, BuildFont("测试 全名"));
            var env = new FakeEnvironment(Path.Combine(dir, "Fonts"));
            var installer = new UserFontInstaller(env);
            var report = installer.Install(new[] { source, Path.Combine(dir, "missing.ttf") }, dryRun: true);
            Assert.True(report.DryRun);
            Assert.Equal(new[] { "测试 全名" }, report.Installed.ToArray());
            var skipped = Assert.Single(report.Skipped);
            Assert.Equal("文件不存在", skipped.Reason);
            Assert.Empty(report.Errors);
            Assert.Equal(0, env.CopyCount + env.AddCount + env.RegisterCount + env.BroadcastCount);
            Assert.False(Directory.Exists(env.FontsDirectory));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Install_copies_adds_registers_and_broadcasts_once_in_order()
    {
        var dir = TempDir("hn-fontinstall-");
        try
        {
            var source = Path.Combine(dir, "source.ttf");
            File.WriteAllBytes(source, BuildFont("测试 全名"));
            var env = new FakeEnvironment(Path.Combine(dir, "Fonts"));
            var installer = new UserFontInstaller(env);
            var report = installer.Install(new[] { source });
            Assert.False(report.DryRun);
            Assert.Equal(new[] { "测试 全名" }, report.Installed.ToArray());
            Assert.Empty(report.Skipped);
            Assert.Empty(report.Errors);
            Assert.Equal(1, env.CopyCount);
            Assert.Equal(1, env.AddCount);
            Assert.Equal(1, env.RegisterCount);
            Assert.Equal(1, env.BroadcastCount);
            Assert.Equal(new[] { "copy", "add", "register:测试 全名", "broadcast" }, env.Steps.ToArray());
            var dest = Path.Combine(env.FontsDirectory, "测试 全名.ttf");
            Assert.True(File.Exists(dest));
            Assert.Equal(new FileInfo(source).Length, new FileInfo(dest).Length);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Copy_failure_records_error_and_stops_before_add_register_broadcast()
    {
        var dir = TempDir("hn-fontinstall-");
        try
        {
            var source = Path.Combine(dir, "source.ttf");
            File.WriteAllBytes(source, BuildFont("失败字体"));
            var env = new FakeEnvironment(Path.Combine(dir, "Fonts")) { CopyShouldFail = true };
            var report = new UserFontInstaller(env).Install(new[] { source });
            Assert.Empty(report.Installed);
            Assert.Empty(report.Skipped);
            var error = Assert.Single(report.Errors);
            Assert.Equal(source, error.Path);
            Assert.Contains("复制字体文件失败", error.Reason);
            Assert.Equal(1, env.CopyCount);
            Assert.Equal(0, env.AddCount);
            Assert.Equal(0, env.RegisterCount);
            Assert.Equal(0, env.BroadcastCount);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Register_failure_is_skipped_and_successful_siblings_broadcast_once()
    {
        var dir = TempDir("hn-fontinstall-");
        try
        {
            var good = Path.Combine(dir, "good.ttf");
            var bad = Path.Combine(dir, "bad.ttf");
            File.WriteAllBytes(good, BuildFont("好字体"));
            File.WriteAllBytes(bad, BuildFont("坏注册字体"));
            var env = new FakeEnvironment(Path.Combine(dir, "Fonts"));
            env.RegisterShouldFailFor.Add("坏注册字体");
            var report = new UserFontInstaller(env).Install(new[] { good, bad });
            Assert.Equal(new[] { "好字体" }, report.Installed.ToArray());
            var skipped = Assert.Single(report.Skipped);
            Assert.Equal(bad, skipped.Path);
            Assert.Equal("复制成功但写注册表失败（本次会话可用，重启后失效）", skipped.Reason);
            Assert.Empty(report.Errors);
            Assert.Equal(2, env.AddCount);
            Assert.Equal(2, env.RegisterCount);
            Assert.Equal(1, env.BroadcastCount);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Existing_same_size_destination_is_reused_but_different_size_is_replaced()
    {
        var dir = TempDir("hn-fontinstall-");
        try
        {
            var source = Path.Combine(dir, "source.ttf");
            File.WriteAllBytes(source, BuildFont("已存在字体"));
            var env = new FakeEnvironment(Path.Combine(dir, "Fonts"));
            Directory.CreateDirectory(env.FontsDirectory);
            var installer = new UserFontInstaller(env);
            Assert.Single(installer.Install(new[] { source }).Installed);
            Assert.Equal(1, env.CopyCount);

            var second = installer.Install(new[] { source });
            Assert.Single(second.Installed);
            Assert.Equal(1, env.CopyCount); // 目标已存在且大小相同 → 不重复复制
            Assert.Equal(2, env.AddCount);
            Assert.Equal(2, env.RegisterCount);
            Assert.Equal(2, env.BroadcastCount);

            var dest = Path.Combine(env.FontsDirectory, "已存在字体.ttf");
            File.WriteAllBytes(dest, new byte[] { 1, 2 });
            var third = installer.Install(new[] { source });
            Assert.Single(third.Installed);
            Assert.Equal(2, env.CopyCount); // 大小不同 → 规划到 -2 新文件并复制
            var secondDest = Path.Combine(env.FontsDirectory, "已存在字体-2.ttf");
            Assert.True(File.Exists(secondDest));
            Assert.Equal(new FileInfo(source).Length, new FileInfo(secondDest).Length);
            Assert.Equal(2, new FileInfo(dest).Length);
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
