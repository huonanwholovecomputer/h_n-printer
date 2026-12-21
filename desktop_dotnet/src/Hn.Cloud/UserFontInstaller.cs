namespace Hn.Cloud;

public sealed record FontInstallFailure(string Path, string Reason);

public sealed record UserFontInstallReport(
    bool DryRun,
    IReadOnlyList<string> Installed,
    IReadOnlyList<FontInstallFailure> Skipped,
    IReadOnlyList<FontInstallFailure> Errors);

/// <summary>
/// 安装执行环境（系统副作用抽象，便于测试与无头验收）：
///   CopyFile 复制源字体到目标（目标已存在且大小相同可不复制）；AddFontResource 让本次会话可用；
///   Register 写 HKCU Fonts；Broadcast 广播 WM_FONTCHANGE；FontsDirectory 目标目录。
/// </summary>
public interface IUserFontInstallEnvironment
{
    string FontsDirectory { get; }
    bool CopyFile(string source, string destination);
    bool AddFontResource(string path);
    bool Register(string path, string name);
    void BroadcastFontChange();
}

/// <summary>
/// W4a 用户级字体安装执行层（对齐 Python font_install.install）：
///   · dryRun 只返回规划结果（installed 记显示名），绝不调用任何环境副作用；
///   · 实际安装按规划逐项：目标已存在且大小相同不重复复制，否则 CopyFile（false 当 IO 错误记 errors）；
///     随后 AddFontResource（结果不影响成败）→ Register 失败记 skipped「复制成功但写注册表失败（本次会话可用，重启后失效）」；
///     成功记 installed（显示名或目标文件名）；异常 IOException/UnauthorizedAccessException 记 errors；
///   · 有 installed 且非 dryRun 才调用 BroadcastFontChange（一次）。
///   · 不判断字体来源/授权；不做 HKLM/UAC。
/// </summary>
public sealed class UserFontInstaller
{
    private readonly IUserFontInstallEnvironment _environment;

    public UserFontInstaller(IUserFontInstallEnvironment environment)
    {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
    }

    public UserFontInstallReport Install(IEnumerable<string?>? paths, bool dryRun = false)
    {
        var installed = new List<string>();
        var skipped = new List<FontInstallFailure>();
        var errors = new List<FontInstallFailure>();
        foreach (var plan in FontInstallPlanner.PlanInstall(paths, _environment.FontsDirectory))
        {
            if (!plan.Ok || plan.Dest is null)
            {
                skipped.Add(new FontInstallFailure(plan.Path, plan.Reason ?? "无法安装"));
                continue;
            }

            if (dryRun)
            {
                installed.Add(string.IsNullOrEmpty(plan.Name) ? Path.GetFileName(plan.Dest) : plan.Name!);
                continue;
            }

            try
            {
                var dest = plan.Dest;
                var destDirectory = Path.GetDirectoryName(dest);
                if (!string.IsNullOrWhiteSpace(destDirectory)) Directory.CreateDirectory(destDirectory);
                var alreadySame = File.Exists(dest) && new FileInfo(dest).Length == plan.Size;
                if (!alreadySame)
                {
                    if (!_environment.CopyFile(plan.Path, dest))
                    {
                        errors.Add(new FontInstallFailure(plan.Path, "复制字体文件失败"));
                        continue;
                    }
                }

                _environment.AddFontResource(dest);
                var name = string.IsNullOrEmpty(plan.Name) ? Path.GetFileNameWithoutExtension(dest) : plan.Name!;
                if (!_environment.Register(dest, name))
                {
                    skipped.Add(new FontInstallFailure(plan.Path, "复制成功但写注册表失败（本次会话可用，重启后失效）"));
                    continue;
                }

                installed.Add(name);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
            {
                errors.Add(new FontInstallFailure(plan.Path, exception.Message));
            }
        }

        if (installed.Count > 0 && !dryRun)
        {
            try
            {
                _environment.BroadcastFontChange();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // 广播失败不影响已经复制/注册成功的字体，重启后仍可用。
            }
        }

        return new UserFontInstallReport(dryRun, installed, skipped, errors);
    }
}
