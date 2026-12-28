using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Update;

public sealed record UpdateCheckResult(
    bool Success,
    bool UpdateAvailable,
    string CurrentVersion,
    string? LatestVersion,
    ValidatedUpdateManifest? Manifest,
    string? Error);

public sealed record UpdatePrepareResult(
    bool Success,
    string? Error,
    string? Version,
    string? StagedPath,
    string? RollbackNotePath,
    string? SetupFilePath = null);

public sealed record DownloadGrantResult(
    bool Success,
    string? Url,
    string? Version,
    string? Sha256,
    string? Message);

/// <summary>
/// W5 更新编排（不启动安装器）：
///   · CheckAsync：UpdateManifestFetcher 拉清单 → 语义化数字段比较（IsNewerVersion，支持多段/后缀）判断是否有更新；
///   · PrepareAsync：UpdatePackageDownloader 下载校验到 updates/downloads/&lt;file&gt; → UpdateStager.StageFile 落位 ready（归档旧包）→
///     写回滚说明 → last_update.json（版本/路径/时间）；失败清理临时下载文件，返回 Failure+Error；
///   · WriteCommandForExplicitUserAction：只有显式调用才在 updatesRoot/update.cmd 写入 BuildUpdateCommand 文本（要求安装包已存在）；
///     本类不创建进程、不执行 cmd、不静默安装——真正执行必须由用户在界面明确点击。
/// </summary>
public sealed class UpdateService
{
    private readonly string _updatesRoot;
    private readonly HttpClient _http;
    private readonly UpdateManifestFetcher _fetcher;
    private readonly UpdatePackageDownloader _downloader;
    private readonly string _currentVersion;
    private readonly string _installDirectory;
    private readonly Func<DateTimeOffset> _clock;
    public Action<long, long?>? DownloadProgress { get; set; }

    public UpdateService(
        HttpClient http,
        string updatesRoot,
        string? publicKeyBase64 = null,
        string currentVersion = "",
        string installDirectory = UpdateStager.DefaultInstallDirectory,
        bool allowUnsigned = false,
        Func<DateTimeOffset>? clock = null,
        bool requireUrl = false)
    {
        if (string.IsNullOrWhiteSpace(updatesRoot)) throw new ArgumentException("updatesRoot 不能为空", nameof(updatesRoot));
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
        _updatesRoot = Path.GetFullPath(updatesRoot);
        _currentVersion = currentVersion ?? "";
        _installDirectory = string.IsNullOrWhiteSpace(installDirectory) ? UpdateStager.DefaultInstallDirectory : installDirectory;
        _clock = clock ?? (() => DateTimeOffset.Now);
        _fetcher = new UpdateManifestFetcher(http, publicKeyBase64, requireUrl: requireUrl, allowUnsigned: allowUnsigned);
        _downloader = new UpdatePackageDownloader(http);
    }

    /// <summary>数字段比较（忽略前缀 v/V 与 -/+ 后缀，逐段 int，缺失段按 0）：latest 比 current 新返回 true。</summary>
    public static bool IsNewerVersion(string? current, string? latest)
    {
        static int[] Parts(string? value)
        {
            var text = (value ?? "").Trim().TrimStart('v', 'V');
            var cut = text.IndexOfAny(new[] { '-', '+', ' ' });
            if (cut >= 0) text = text[..cut];
            return text.Split('.', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => int.TryParse(part, out var n) ? n : 0)
                .ToArray();
        }

        var latestParts = Parts(latest);
        if (latestParts.Length == 0) return false;
        var currentParts = Parts(current);
        if (currentParts.Length == 0) return true;
        var length = Math.Max(latestParts.Length, currentParts.Length);
        for (var i = 0; i < length; i++)
        {
            var l = i < latestParts.Length ? latestParts[i] : 0;
            var c = i < currentParts.Length ? currentParts[i] : 0;
            if (l != c) return l > c;
        }

        return false;
    }

    public async Task<UpdateCheckResult> CheckAsync(string manifestUrl = "https://hn-space.cn/updates/update.json", CancellationToken cancellationToken = default)
    {
        var fetched = await _fetcher.FetchAsync(manifestUrl, cancellationToken).ConfigureAwait(false);
        if (!fetched.Success || fetched.Manifest is null)
        {
            return new UpdateCheckResult(false, false, _currentVersion, null, null, fetched.Error ?? "清单不可用");
        }

        var available = IsNewerVersion(_currentVersion, fetched.Manifest.Version);
        return new UpdateCheckResult(true, available, _currentVersion, fetched.Manifest.Version, fetched.Manifest, null);
    }

    /// <summary>4.7.0+ 下载码授权：用 8 位下载码 + 本机硬件标识向后端 POST /api/dl/grant 换取 COS 短链。</summary>
    public async Task<DownloadGrantResult> RequestDownloadGrantAsync(
        string apiBaseUrl,
        string downloadCode,
        string hwid = "",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiBaseUrl)) return new DownloadGrantResult(false, null, null, null, "后端地址为空");
        var code = (downloadCode ?? "").Trim().ToUpperInvariant();
        if (code.Length == 0) return new DownloadGrantResult(false, null, null, null, "下载码不能为空");
        var uri = apiBaseUrl.TrimEnd('/') + "/api/dl/grant";
        var body = new JsonObject { ["code"] = code };
        if (!string.IsNullOrWhiteSpace(hwid)) body["hwid"] = hwid.Trim();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var json = JsonNode.Parse(text) as JsonObject;
            var url = json?["url"]?.GetValue<string>()?.Trim();
            var version = json?["version"]?.GetValue<string>()?.Trim();
            var sha = json?["sha256"]?.GetValue<string>()?.Trim();
            var msg = json?["message"]?.GetValue<string>()?.Trim();
            if (resp.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(url))
            {
                UpdateManifestValidator.ValidateDownloadUrl(url);
                return new DownloadGrantResult(true, url, version, sha, msg ?? "授权成功");
            }

            return new DownloadGrantResult(false, null, version, sha, msg ?? $"HTTP {(int)resp.StatusCode}");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            return new DownloadGrantResult(false, null, null, null, exception.Message);
        }
    }

    public async Task<UpdatePrepareResult> PrepareAsync(ValidatedUpdateManifest manifest, string? currentVersion = null, CancellationToken cancellationToken = default, string? overrideUrl = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var downloadUrl = !string.IsNullOrWhiteSpace(overrideUrl) ? overrideUrl.Trim() : manifest.Url;
        if (string.IsNullOrWhiteSpace(downloadUrl)) return new UpdatePrepareResult(false, "清单没有下载地址（4.7.0+ 请先通过下载码授权换取短链）", manifest.Version, null, null);
        var oldVersion = currentVersion ?? _currentVersion;
        _downloader.Progress = DownloadProgress;
        var fileName = UpdateStager.InferInstallerFileName(downloadUrl);
        var downloads = Path.Combine(_updatesRoot, "downloads");
        var temporaryPath = Path.Combine(downloads, fileName);
        try
        {
            Directory.CreateDirectory(downloads);
            var downloaded = await _downloader.DownloadAsync(downloadUrl, manifest.HashAlgorithm, manifest.ExpectedHash, temporaryPath, cancellationToken).ConfigureAwait(false);
            var staged = UpdateStager.StageFile(downloaded, manifest, _updatesRoot);
            var note = UpdateStager.WriteRollbackNote(_updatesRoot, oldVersion, manifest.Version, staged, _installDirectory, _clock());
            SaveLastUpdate(manifest.Version, oldVersion, staged, note);
            return new UpdatePrepareResult(true, null, manifest.Version, staged, note, staged);
        }
        catch (UpdateManifestException exception)
        {
            TryDelete(temporaryPath);
            return new UpdatePrepareResult(false, exception.Message, manifest.Version, null, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            TryDelete(temporaryPath);
            return new UpdatePrepareResult(false, exception.Message, manifest.Version, null, null);
        }
    }

    private void SaveLastUpdate(string version, string oldVersion, string staged, string? note)
    {
        try
        {
            var path = Path.Combine(_updatesRoot, "last_update.json");
            var tmp = path + ".tmp";
            var root = new JsonObject
            {
                ["version"] = version,
                ["previous_version"] = oldVersion,
                ["setup_path"] = staged,
                ["rollback_note"] = note ?? "",
                ["privacy"] = "仅存版本与安装包路径，不含店铺/顾客信息",
                ["prepared_at"] = _clock().ToString("yyyy-MM-dd HH:mm:ss"),
            };
            File.WriteAllText(tmp, root.ToJsonString(), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // 元数据写失败不影响已经校验落位的安装包。
        }
    }

    /// <summary>仅由用户明确点击升级后调用：写入 update.cmd 文本并返回路径；本方法不执行任何进程。</summary>
    public string WriteCommandForExplicitUserAction(string setupPath, string executablePath)
    {
        if (string.IsNullOrWhiteSpace(setupPath) || !File.Exists(setupPath)) throw new UpdateManifestException("安装包不存在，不能生成更新命令");
        if (string.IsNullOrWhiteSpace(executablePath)) throw new ArgumentException("executablePath 不能为空", nameof(executablePath));
        Directory.CreateDirectory(_updatesRoot);
        var cmdPath = Path.Combine(_updatesRoot, "update.cmd");
        var text = UpdateStager.BuildUpdateCommand(setupPath, executablePath, _installDirectory);
        File.WriteAllText(cmdPath, text, new UTF8Encoding(false));
        return cmdPath;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
