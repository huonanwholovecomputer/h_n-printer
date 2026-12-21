using System.Text;

namespace Hn.Persistence;

/// <summary>
/// W5 更新安装包落位与回滚辅助（对齐 Python updater 的 ready/previous 语义；不启动安装器、不执行脚本）：
///   · StageFile：先验证 manifest.Url 并推导安全文件名（URL 最后一段，去掉目录/非法字符/query），
///     再按 manifest 期望哈希复算下载文件（不符拒绝），准备 root/ready 与 root/previous；
///     ready 里其它 .exe 归档到 previous（previous 旧包清理只留这一份，异常忽略，与 Python _archive_previous 同）；
///     把下载文件移动/覆盖到 ready/&lt;name&gt;，落盘后再复算一次哈希（不符删掉并拒绝）；
///   · WriteRollbackNote：在更新根目录写 update_rollback_note.txt，记录旧/新版本、安装包、安装目录、previous 位置与手动回滚步骤；
///   · BuildUpdateCommand：生成等待当前程序退出后静默运行安装包的 cmd 文本（/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /DIR="…"），
///     只返回文本，不写文件不执行（用户明确点击后才触发是上层责任）。
/// </summary>
public static class UpdateStager
{
    public const string RollbackNoteName = "update_rollback_note.txt";
    public const string DefaultInstallDirectory = @"C:\Program Files\h_n printer";
    public const string SilentSetupSwitches = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-";

    public static (string Ready, string Previous) PrepareDirectories(string updatesRoot)
    {
        if (string.IsNullOrWhiteSpace(updatesRoot)) throw new UpdateManifestException("缺少更新目录");
        var root = Path.GetFullPath(updatesRoot);
        var ready = Path.Combine(root, "ready");
        var previous = Path.Combine(root, "previous");
        Directory.CreateDirectory(ready);
        Directory.CreateDirectory(previous);
        return (ready, previous);
    }

    public static string InferInstallerFileName(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "h_n_printer_setup.exe";
        string segment;
        try
        {
            if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) segment = uri.AbsolutePath;
            else segment = url;
        }
        catch (UriFormatException)
        {
            segment = url;
        }

        try { segment = Uri.UnescapeDataString(segment); } catch (UriFormatException) { }
        segment = segment.Replace('\\', '/');
        var last = segment[(segment.LastIndexOf('/') + 1)..];
        var builder = new StringBuilder();
        foreach (var ch in last)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_') builder.Append(ch);
            else builder.Append('_');
        }

        var name = builder.ToString().Trim(' ', '.');
        if (name.Length == 0 || name is "." or "..") name = "h_n_printer_setup.exe";
        if (!name.Contains('.')) name += ".exe";
        if (name.Length > 120) name = name[^120..].TrimStart('.');
        if (name.Length == 0) name = "h_n_printer_setup.exe";
        return name;
    }

    public static string StageFile(string downloadedPath, ValidatedUpdateManifest manifest, string updatesRoot)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (string.IsNullOrWhiteSpace(manifest.Url)) throw new UpdateManifestException("清单没有下载地址，不能落位安装包");
        if (string.IsNullOrWhiteSpace(downloadedPath) || !File.Exists(downloadedPath)) throw new UpdateManifestException("下载文件不存在");
        var source = Path.GetFullPath(downloadedPath);
        var fileName = InferInstallerFileName(manifest.Url);
        if (!UpdateManifestValidator.VerifyFileHash(source, manifest.HashAlgorithm, manifest.ExpectedHash))
        {
            throw new UpdateManifestException("安装包哈希校验失败（落位前复算不一致）");
        }
        var (ready, previous) = PrepareDirectories(updatesRoot);
        var finalPath = Path.Combine(ready, fileName);

        try
        {
            foreach (var existing in Directory.GetFiles(ready, "*.exe").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (string.Equals(Path.GetFileName(existing), fileName, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    foreach (var old in Directory.GetFiles(previous))
                    {
                        if (string.Equals(Path.GetFileName(old), Path.GetFileName(existing), StringComparison.OrdinalIgnoreCase)) continue;
                        try { File.Delete(old); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                    }

                    File.Move(existing, Path.Combine(previous, Path.GetFileName(existing)), overwrite: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // 归档旧包失败不阻断新包就绪（与 Python 一致）。
                }
            }

            if (string.Equals(source, finalPath, StringComparison.OrdinalIgnoreCase))
            {
                // 已在目标位置，无需移动。
            }
            else if (File.Exists(finalPath))
            {
                var temp = finalPath + ".tmp";
                File.Copy(source, temp, overwrite: true);
                File.Move(temp, finalPath, overwrite: true);
                File.Delete(source);
            }
            else
            {
                File.Move(source, finalPath);
            }

            if (!UpdateManifestValidator.VerifyFileHash(finalPath, manifest.HashAlgorithm, manifest.ExpectedHash))
            {
                try { File.Delete(finalPath); } catch (IOException) { }
                throw new UpdateManifestException("安装包落盘后哈希不一致（疑似被替换），已删除");
            }

            return finalPath;
        }
        catch (UpdateManifestException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new UpdateManifestException("保存安装包到 ready 失败：" + exception.Message);
        }
    }

    public static string WriteRollbackNote(
        string updatesRoot,
        string? oldVersion,
        string newVersion,
        string setupPath,
        string installDirectory = DefaultInstallDirectory,
        DateTimeOffset? now = null)
    {
        try
        {
            var root = Path.GetFullPath(updatesRoot);
            Directory.CreateDirectory(root);
            var previous = Path.Combine(root, "previous");
            var stamp = (now ?? DateTimeOffset.Now).ToString("yyyy-MM-dd HH:mm:ss");
            var target = string.IsNullOrWhiteSpace(installDirectory) ? DefaultInstallDirectory : installDirectory;
            var text = new StringBuilder()
                .AppendLine("HN 打印工具 · 本次更新的回滚说明")
                .AppendLine("====================================================")
                .AppendLine($"更新时间：{stamp}")
                .AppendLine($"从版本：{(string.IsNullOrWhiteSpace(oldVersion) ? "（未知）" : oldVersion)}  →  目标版本：{(string.IsNullOrWhiteSpace(newVersion) ? "（未知）" : newVersion)}")
                .AppendLine($"安装包：{setupPath}")
                .AppendLine($"安装目录：{target}")
                .AppendLine($"上一版安装包目录：{previous}")
                .AppendLine()
                .AppendLine("如果更新之后程序打不开 / 图标消失 / 报错：")
                .AppendLine($"  1. 打开这个目录：{previous}")
                .AppendLine($"     （里面是上一版 {oldVersion ?? "旧版本"} 的安装包，只保留 1 份）")
                .AppendLine("  2. 手动运行那个安装包，安装位置选上面的「安装目录」：")
                .AppendLine($"     h_n-printer_setup_*.exe {SilentSetupSwitches} /DIR=\"{target}\"")
                .AppendLine("  3. 装完再打开程序；联网后它会重新提示升级（更新器只升不降，这是正常的）。")
                .AppendLine()
                .AppendLine("如果没有上一版安装包（previous\\ 为空），就用发布者提供的旧版安装包重装，并把本文件一起发给发布者。")
                .ToString();
            var path = Path.Combine(root, RollbackNoteName);
            File.WriteAllText(path, text, new UTF8Encoding(false));
            return path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "";
        }
    }

    public static string BuildUpdateCommand(string setupPath, string exePath, string installDirectory = DefaultInstallDirectory)
    {
        if (string.IsNullOrWhiteSpace(setupPath) || string.IsNullOrWhiteSpace(exePath)) throw new ArgumentException("setupPath/exePath 不能为空");
        var target = string.IsNullOrWhiteSpace(installDirectory) ? DefaultInstallDirectory : installDirectory;
        var exeName = Path.GetFileName(exePath.Replace('/', '\\'));
        var lines = new[]
        {
            "@echo off",
            "chcp 65001 >nul",
            $"set \"SETUP={setupPath}\"",
            $"set \"EXE={exePath}\"",
            ":wait",
            $"tasklist /FI \"IMAGENAME eq {exeName}\" 2>nul | find /I \"{exeName}\" >nul",
            "if not errorlevel 1 (",
            "  timeout /t 1 /nobreak >nul",
            "  goto wait",
            ")",
            $"start \"\" \"%SETUP%\" {SilentSetupSwitches} /DIR=\"{target}\"",
            "exit /b %errorlevel%",
        };
        return string.Join("\r\n", lines) + "\r\n";
    }
}
