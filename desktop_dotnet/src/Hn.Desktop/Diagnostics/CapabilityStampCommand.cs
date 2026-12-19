using System.Globalization;
using System.IO;
using Hn.Persistence;
using Hn.Printing.Capabilities;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// <c>--stamp-capability &lt;printer_profiles.json&gt; --printer &lt;队列名&gt; --auto-duplex true|false
/// --verified-by &lt;人/来源&gt; [--note &lt;备注&gt;] [--at "yyyy-MM-dd HH:mm:ss"]</c>
/// 按打印队列写入人工能力章（source=manual、manual_duplex=!autoDuplex、verified_at/by）。
///   · 只改指定队列的档案，其它队列、顶层未知字段、档案未知字段全部原样保留；
///   · 文件存在但损坏/读不健康时拒绝覆盖（返回 1），避免抹掉机器能力事实；
///   · 配合 --print-file 的 --profiles 使用（auto 真机必须 manual + auto_duplex=true 才放行）。
/// 退出码：0 成功；1 读取/写入失败；2 用法错误。
/// </summary>
public static class CapabilityStampCommand
{
    private const string Usage =
        "用法：--stamp-capability <printer_profiles.json> --printer <队列名> --auto-duplex true|false "
        + "--verified-by <人/来源> [--note <备注>] [--at \"yyyy-MM-dd HH:mm:ss\"]";

    public static int Run(IReadOnlyList<string> args, TextWriter? output = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        var writer = output ?? Console.Out;
        var profilesPath = Value(args, "--stamp-capability");
        var printer = Value(args, "--printer");
        var autoText = Value(args, "--auto-duplex");
        var verifiedBy = Value(args, "--verified-by");
        if (string.IsNullOrWhiteSpace(profilesPath) || string.IsNullOrWhiteSpace(printer)
            || string.IsNullOrWhiteSpace(autoText) || string.IsNullOrWhiteSpace(verifiedBy))
        {
            writer.WriteLine(Usage);
            return 2;
        }

        bool autoDuplex;
        switch (autoText.Trim().ToLowerInvariant())
        {
            case "true" or "1" or "yes" or "y":
                autoDuplex = true;
                break;
            case "false" or "0" or "no" or "n":
                autoDuplex = false;
                break;
            default:
                writer.WriteLine($"STAMP USAGE: --auto-duplex 只能是 true/false，收到 '{autoText}'");
                return 2;
        }

        var note = Value(args, "--note");
        var atText = Value(args, "--at");
        DateTime at;
        if (string.IsNullOrWhiteSpace(atText))
        {
            at = DateTime.Now;
        }
        else if (!DateTime.TryParseExact(atText, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out at))
        {
            writer.WriteLine($"STAMP USAGE: --at 需为 yyyy-MM-dd HH:mm:ss，收到 '{atText}'");
            return 2;
        }

        try
        {
            var fullPath = Path.GetFullPath(profilesPath);
            var existed = File.Exists(fullPath);
            var read = existed
                ? PrinterProfileStore.ReadFile(fullPath)
                : new ProfilesReadResult(new Dictionary<string, PrinterProfile>(), true, new Dictionary<string, System.Text.Json.JsonElement>());
            if (!read.Healthy)
            {
                writer.WriteLine($"STAMP FAILED error=能力档案不可读或损坏，拒绝覆盖：{fullPath}");
                return 1;
            }

            var profiles = read.Profiles;
            if (!profiles.TryGetValue(printer, out var profile))
            {
                profile = new PrinterProfile();
                profiles[printer] = profile;
            }

            CapabilityResolver.ApplyManual(profile, autoDuplex, verifiedBy, at.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), note);
            PrinterProfileStore.WriteFile(fullPath, profiles, read.TopLevelExtra);

            var verify = PrinterProfileStore.ReadFile(fullPath);
            if (!verify.Healthy || !verify.Profiles.TryGetValue(printer, out var saved)
                || saved.AutoDuplex != autoDuplex
                || !string.Equals(saved.CapabilitySource, CapabilityResolver.Manual, StringComparison.Ordinal))
            {
                writer.WriteLine($"STAMP FAILED error=写入后回读校验失败：{fullPath}");
                return 1;
            }

            writer.WriteLine(
                $"STAMP OK path=\"{fullPath}\" printer=\"{printer}\" auto_duplex={saved.AutoDuplex} "
                + $"capability_source={saved.CapabilitySource} manual_duplex={saved.ManualDuplex} "
                + $"verified_by=\"{saved.VerifiedBy}\" verified_at=\"{saved.VerifiedAt}\"");
            return 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            writer.WriteLine("STAMP FAILED error=" + exception.Message.Replace('\r', ' ').Replace('\n', ' '));
            return 1;
        }
    }

    private static string? Value(IReadOnlyList<string> args, string name)
    {
        var prefix = name + "=";
        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return token[prefix.Length..];
            }

            if (!string.Equals(token, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (i + 1 >= args.Count)
            {
                return null;
            }

            var next = args[i + 1];
            return next.StartsWith("--", StringComparison.Ordinal) ? null : next;
        }

        return null;
    }
}
