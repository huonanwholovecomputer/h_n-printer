using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Hn.Cloud;
using Hn.Desktop.Preferences;
using Hn.Desktop.Interaction;
using Hn.Persistence;

namespace Hn.Desktop.Settings;

public sealed record LogFileRow(string FullPath, string Name, string Detail, string RemoteClientId = "", long SizeBytes = 0)
{
    public bool IsRemote => RemoteClientId.Length > 0;
}

/// <summary>日志窗设备下拉项：首项恒为本机，其余来自云端 /api/log/devices（在线/离线、是否支持日志协议）。</summary>
public sealed record LogDeviceOption(string Kind, string ClientId, string Display)
{
    public bool IsRemote => Kind == "remote";
    public override string ToString() => Display;
}

/// <summary>
/// 日志管理窗：列出每日桌面日志、查看内容（大文件取末尾 256KB）、打开日志目录、清理 30 天前日志；
/// 云端已配置时对齐 Python 日志管理窗：刷新设备列表，选择在线/离线设备后列出远端日志文件并按末尾字节分片拉取。
/// </summary>
public partial class LogsWindow : Window
{
    private const long MaxRemotePullBytes = 64L * 1024 * 1024;
    private const int RemoteChunkBytes = 48 * 1024;

    private readonly string _dataDirectory;
    private CloudHttpClient? _cloud;
    private HttpClient? _ownedHttp;
    private string _selfClientId = "";
    private readonly CancellationTokenSource _lifetimeCts = new();
    private bool _ready;
    private bool _suppressDeviceChange;
    private bool _closed;
    private int _devicesVersion;
    private int _filesVersion;
    private int _contentVersion;

    public LogsWindow() : this(AppPaths.DataDirectory)
    {
    }

    public LogsWindow(string dataDirectory, CloudHttpClient? cloud = null, string? selfClientId = null)
    {
        InitializeComponent();
        // 日志管理窗：日志文件列表启用平滑滚轮；右侧日志正文改用 TextBox 原生滚轮（即时逐行，避免平滑动画迟滞）。
        SmoothScroll.Attach(this);
        SmoothScroll.Enable(LogFilesList);
        _dataDirectory = Path.GetFullPath(dataDirectory);
        if (cloud is not null)
        {
            _cloud = cloud;
            _selfClientId = selfClientId ?? "";
        }
        else
        {
            TryCreateCloudClient();
        }

        _suppressDeviceChange = true;
        DeviceBox.ItemsSource = new List<LogDeviceOption> { MakeLocalOption() };
        DeviceBox.SelectedIndex = 0;
        _suppressDeviceChange = false;
        DeviceStateText.Text = _cloud is null ? "未连接云端（仅本机）" : "本机";
        RefreshDevicesButton.IsEnabled = _cloud is not null;
        _ready = true;
        Loaded += OnLoaded;
    }

    private LogDeviceOption MakeLocalOption() => new("self", _selfClientId, "本机（当前这台工具）");

    private void TryCreateCloudClient()
    {
        try
        {
            var configPath = Path.Combine(_dataDirectory, "print_config.json");
            var document = PrintConfigStore.Read(configPath);
            var options = CloudClientOptions.FromConfig(document.Root, _dataDirectory);
            if (!options.IsConfigured) return;
            var http = new HttpClient();
            var recovery = new CloudDeviceTokenRecovery(
                new CloudCredentials(options.DeviceToken, options.Token, options.ClientId),
                new CloudHttpDeviceTokenIssuer(http, options.ApiUrl, options.ClientId));
            _ownedHttp = http;
            _cloud = new CloudHttpClient(http, options.ApiUrl, options.ClientId, recovery);
            _selfClientId = options.ClientId;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException or UriFormatException)
        {
            _cloud = null;
        }
    }

    public IReadOnlyList<LogFileRow> Rows { get; private set; } = Array.Empty<LogFileRow>();

    internal bool HasCloudClient => _cloud is not null;

    internal Task RefreshDevicesForTestAsync() => RefreshDevicesAsync();

    internal async Task SelectDeviceForTestAsync(string clientId)
    {
        var match = (DeviceBox.ItemsSource as IEnumerable<LogDeviceOption>)?.FirstOrDefault(item => item.ClientId == clientId);
        if (match is null) throw new InvalidOperationException("未找到设备：" + clientId);
        _suppressDeviceChange = true;
        try
        {
            DeviceBox.SelectedItem = match;
        }
        finally
        {
            _suppressDeviceChange = false;
        }

        await RefreshForSelectedDeviceAsync().ConfigureAwait(true);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        try { _lifetimeCts.Cancel(); } catch (ObjectDisposedException) { }
        _ownedHttp?.Dispose();
        _lifetimeCts.Dispose();
        base.OnClosed(e);
    }

    internal void InitializeForDiagnostics() => Refresh();

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / 1048576.0:0.0} MB" : bytes >= 1024 ? $"{bytes / 1024.0:0.0} KB" : $"{bytes} B";

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        Refresh();
        if (_cloud is not null)
        {
            await RefreshDevicesAsync().ConfigureAwait(true);
        }
    }

    private Task RefreshForSelectedDeviceAsync()
    {
        var selected = DeviceBox.SelectedItem as LogDeviceOption;
        if (selected is { IsRemote: true }) return RefreshRemoteFilesAsync(selected);
        RefreshLocal();
        return Task.CompletedTask;
    }

    private void Refresh()
    {
        if (_closed) return;
        _ = RefreshForSelectedDeviceAsync();
    }

    private void RefreshLocal()
    {
        _filesVersion++;
        _contentVersion++;
        var infos = DesktopLog.ListLogs(_dataDirectory)
            .Select(path => new FileInfo(path))
            .OrderByDescending(info => info.LastWriteTimeUtc)
            .ToList();
        Rows = infos.Select(info => new LogFileRow(
                info.FullName,
                info.Name,
                $"{info.LastWriteTime:yyyy-MM-dd HH:mm}  {FormatSize(info.Length)}",
                SizeBytes: info.Length))
            .ToList();
        LogFilesList.ItemsSource = Rows;
        SummaryText.Text = $"日志目录：{DesktopLog.LogDirectory(_dataDirectory)}（共 {Rows.Count} 个文件，{FormatSize(DesktopLog.TotalBytes(_dataDirectory))}）";
        StatusText.Text = "日志仅保存在本机；不会上传到云端。";
        LogContentBox.Text = "";
        if (Rows.Count > 0)
        {
            LogFilesList.SelectedIndex = 0;
        }
        else
        {
            LogContentBox.Text = "暂无日志文件。";
        }
    }

    // ── 云端设备 / 远端日志 ─────────────────────────────────────────────

    private async Task RefreshDevicesAsync()
    {
        if (_closed) return;
        if (_cloud is null)
        {
            DeviceStateText.Text = "未连接云端（仅本机）";
            return;
        }

        var version = ++_devicesVersion;
        DeviceStateText.Text = "正在获取设备…";
        RefreshDevicesButton.IsEnabled = false;
        try
        {
            var (ok, status, root, error) = await _cloud.CallAuthorizedJsonAsync(
                HttpMethod.Get, "/api/log/devices", null, _lifetimeCts.Token).ConfigureAwait(true);
            if (_closed || version != _devicesVersion) return;

            var items = new List<LogDeviceOption> { MakeLocalOption() };
            string? err = null;
            var success = ok && root is not null && root["success"] is JsonValue sv && sv.TryGetValue<bool>(out var succeeded) && succeeded;
            if (!success)
            {
                err = RootMessage(root) ?? error ?? (status > 0 ? $"HTTP {status}" : "网络错误");
            }
            else
            {
                long protoLog = 0;
                if (root!["proto"] is JsonObject proto) protoLog = LongOf(proto["log"], 0);
                if (root["devices"] is JsonArray devices)
                {
                    foreach (var node in devices)
                    {
                        if (node is not JsonObject dev) continue;
                        var cid = StrOf(dev["client_id"]).Trim();
                        if (cid.Length == 0 || string.Equals(cid, _selfClientId, StringComparison.Ordinal)) continue;
                        var name = StrOf(dev["device_name"]).Trim();
                        if (name.Length == 0) name = cid;
                        var online = dev["online"] is JsonValue ov && ov.TryGetValue<bool>(out var on) && on;
                        // C# 后端在顶层 proto.log 声明协议版本，旧后端/设备行带 log_proto；两者都兼容。
                        var deviceProto = LongOf(dev["log_proto"], protoLog);
                        var suffix = deviceProto >= 2 ? "" : "（待升级）";
                        items.Add(new LogDeviceOption("remote", cid, $"{name}  {(online ? "● 在线" : "○ 离线")}{suffix}  {cid}"));
                    }
                }
            }

            var previousClientId = (DeviceBox.SelectedItem as LogDeviceOption)?.ClientId ?? "";
            _suppressDeviceChange = true;
            try
            {
                DeviceBox.ItemsSource = items;
                DeviceBox.SelectedItem = items.FirstOrDefault(item => string.Equals(item.ClientId, previousClientId, StringComparison.Ordinal)) ?? items[0];
            }
            finally
            {
                _suppressDeviceChange = false;
            }

            DeviceStateText.Text = err is null ? $"已获取 {items.Count} 个设备（含本机）" : $"获取失败：{err}（只能看本机日志）";
            RefreshDevicesButton.IsEnabled = true;
            await RefreshForSelectedDeviceAsync().ConfigureAwait(true);
            if (err is not null)
            {
                StatusText.Text = $"获取设备列表失败：{err}（只能看本机日志）";
            }
        }
        catch (OperationCanceledException) when (_closed)
        {
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or InvalidOperationException or JsonException or ArgumentException)
        {
            if (_closed || version != _devicesVersion) return;
            DeviceStateText.Text = "获取失败（只能看本机日志）";
            RefreshDevicesButton.IsEnabled = true;
            await RefreshForSelectedDeviceAsync().ConfigureAwait(true);
            StatusText.Text = "获取设备列表失败：" + exception.Message + "（只能看本机日志）";
        }
    }

    private async Task RefreshRemoteFilesAsync(LogDeviceOption device)
    {
        if (_closed) return;
        if (_cloud is null)
        {
            DeviceStateText.Text = "未连接云端（仅本机）";
            RefreshLocal();
            return;
        }

        var version = ++_filesVersion;
        _contentVersion++;
        Rows = Array.Empty<LogFileRow>();
        LogFilesList.ItemsSource = Rows;
        LogContentBox.Text = "";
        SummaryText.Text = $"设备：{device.Display}";
        StatusText.Text = $"正在列远端日志文件（{device.Display}）…";
        try
        {
            var body = new JsonObject
            {
                ["client_id"] = device.ClientId,
                ["action"] = "list",
            };
            var (ok, status, root, error) = await _cloud.CallAuthorizedJsonAsync(
                HttpMethod.Post, "/api/log/browse", body, _lifetimeCts.Token).ConfigureAwait(true);
            if (_closed || version != _filesVersion) return;

            var success = ok && root is not null && root["success"] is JsonValue sv && sv.TryGetValue<bool>(out var succeeded) && succeeded;
            if (!success)
            {
                var err = RootMessage(root) ?? error ?? (status > 0 ? $"HTTP {status}" : "网络错误");
                Rows = Array.Empty<LogFileRow>();
                LogFilesList.ItemsSource = Rows;
                LogContentBox.Text = "读取远端日志文件失败：" + err;
                StatusText.Text = "列文件失败：" + err;
                return;
            }

            var files = new List<(long SortTime, string Name, long Size)>();
            if (root!["files"] is JsonArray array)
            {
                foreach (var node in array)
                {
                    if (node is not JsonObject file) continue;
                    var name = StrOf(file["name"]).Trim();
                    if (name.Length == 0) continue;
                    files.Add((LongOf(file["mtime"], 0), name, LongOf(file["size"], 0)));
                }
            }

            Rows = files
                .OrderByDescending(file => file.SortTime)
                .ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .Select(file =>
                {
                    var time = file.SortTime > 0
                        ? DateTimeOffset.FromUnixTimeSeconds(file.SortTime).LocalDateTime.ToString("yyyy-MM-dd HH:mm") + "  "
                        : "";
                    return new LogFileRow("", file.Name, time + FormatSize(file.Size), device.ClientId, file.Size);
                })
                .ToList();
            LogFilesList.ItemsSource = Rows;
            SummaryText.Text = $"设备：{device.Display}（共 {Rows.Count} 个日志文件）";
            if (Rows.Count > 0)
            {
                LogFilesList.SelectedIndex = 0;
            }
            else
            {
                LogContentBox.Text = "该设备没有日志文件。";
                StatusText.Text = "该设备没有日志文件";
            }
        }
        catch (OperationCanceledException) when (_closed)
        {
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or InvalidOperationException or JsonException or ArgumentException)
        {
            if (_closed || version != _filesVersion) return;
            Rows = Array.Empty<LogFileRow>();
            LogFilesList.ItemsSource = Rows;
            LogContentBox.Text = "读取远端日志文件失败：" + exception.Message;
            StatusText.Text = "列文件失败：" + exception.Message;
        }
    }

    private async Task LoadRemoteLogContentAsync(LogFileRow row)
    {
        if (_cloud is null)
        {
            LogContentBox.Text = "云端未连接，无法拉取远端日志。";
            return;
        }

        var version = ++_contentVersion;
        var device = DeviceBox.SelectedItem as LogDeviceOption;
        var deviceLabel = device?.Display ?? row.RemoteClientId;
        var tailBytes = SelectedTailBytes();
        var startOffset = row.SizeBytes > 0 && tailBytes > 0 && row.SizeBytes > tailBytes ? row.SizeBytes - tailBytes : 0;
        var builder = new StringBuilder();
        long pulled = 0;
        long offset = startOffset;
        StatusText.Text = $"正在读取 {row.Name}（{deviceLabel}）…";
        LogContentBox.Text = "";
        try
        {
            while (pulled < MaxRemotePullBytes)
            {
                if (_closed || version != _contentVersion) return;
                var body = new JsonObject
                {
                    ["client_id"] = row.RemoteClientId,
                    ["action"] = "read",
                    ["name"] = row.Name,
                    ["offset"] = offset,
                    ["max_bytes"] = RemoteChunkBytes,
                };
                var (ok, status, root, error) = await _cloud.CallAuthorizedJsonAsync(
                    HttpMethod.Post, "/api/log/browse", body, _lifetimeCts.Token).ConfigureAwait(true);
                if (_closed || version != _contentVersion) return;

                var success = ok && root is not null && root["success"] is JsonValue sv && sv.TryGetValue<bool>(out var succeeded) && succeeded;
                if (!success)
                {
                    var err = RootMessage(root) ?? error ?? (status > 0 ? $"HTTP {status}" : "网络错误");
                    if (builder.Length > 0) LogContentBox.Text = builder.ToString();
                    else LogContentBox.Text = "拉取远端日志失败：" + err;
                    StatusText.Text = "拉取远端日志失败：" + err;
                    return;
                }

                var content = StrOf(root!["content"]);
                if (content.Length > 0)
                {
                    builder.Append(content);
                    var bytesInChunk = LongOf(root["bytes"], -1);
                    pulled += bytesInChunk >= 0 ? bytesInChunk : Encoding.UTF8.GetByteCount(content);
                }

                var eof = root["eof"] is JsonValue ev && ev.TryGetValue<bool>(out var end) && end;
                var next = LongOf(root["next_offset"], offset);
                if (eof || next <= offset) break;
                offset = next;
            }

            if (_closed || version != _contentVersion) return;
            var prefix = startOffset > 0
                ? $"…（仅显示末尾 {FormatSize(row.SizeBytes - startOffset)}，共 {FormatSize(row.SizeBytes)}）{Environment.NewLine}"
                : "";
            LogContentBox.Text = prefix + builder.ToString();
            StatusText.Text = $"已读取 {deviceLabel} · {row.Name}（{FormatSize(pulled)}）";
        }
        catch (OperationCanceledException) when (_closed)
        {
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or InvalidOperationException or JsonException or ArgumentException)
        {
            if (_closed || version != _contentVersion) return;
            LogContentBox.Text = "拉取远端日志失败：" + exception.Message;
            StatusText.Text = "拉取远端日志失败：" + exception.Message;
        }
    }

    private static string StrOf(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static long LongOf(JsonNode? node, long fallback)
    {
        if (node is not JsonValue value) return fallback;
        if (value.TryGetValue<long>(out var l)) return l;
        if (value.TryGetValue<int>(out var i)) return i;
        if (value.TryGetValue<double>(out var d)) return (long)d;
        if (value.TryGetValue<string>(out var s) && long.TryParse(s, out var parsed)) return parsed;
        return fallback;
    }

    private static string? RootMessage(JsonObject? root) =>
        root?["message"] is JsonValue value && value.TryGetValue<string>(out var message) && message.Length > 0 ? message : null;

    private int SelectedTailBytes()
    {
        if (RangeBox?.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag as string, out var bytes))
        {
            return Math.Max(0, bytes);
        }

        return 256 * 1024;
    }

    private void OnDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _suppressDeviceChange) return;
        _ = RefreshForSelectedDeviceAsync();
    }

    private void OnRefreshDevicesClick(object sender, RoutedEventArgs e)
    {
        if (_cloud is null || _closed)
        {
            DeviceStateText.Text = "未连接云端（仅本机）";
            StatusText.Text = "云端未连接：只能看本机日志";
            return;
        }

        _ = RefreshDevicesAsync();
    }

    private void OnRangeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && LogFilesList?.SelectedItem is LogFileRow)
        {
            LoadSelectedLogContent();
        }
    }

    private void OnLogSelectionChanged(object sender, SelectionChangedEventArgs e) => LoadSelectedLogContent();

    private void LoadSelectedLogContent()
    {
        if (LogFilesList.SelectedItem is not LogFileRow row)
        {
            return;
        }

        if (row.IsRemote)
        {
            _ = LoadRemoteLogContentAsync(row);
            return;
        }

        _contentVersion++;
        try
        {
            var tailBytes = SelectedTailBytes();
            using var stream = new FileStream(row.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (tailBytes > 0 && stream.Length > tailBytes)
            {
                stream.Seek(-tailBytes, SeekOrigin.End);
                var buffer = new byte[tailBytes];
                var read = stream.Read(buffer, 0, buffer.Length);
                LogContentBox.Text = $"…（仅显示末尾 {FormatSize(tailBytes)}，共 {FormatSize(stream.Length)}）" + Environment.NewLine + Encoding.UTF8.GetString(buffer, 0, read);
            }
            else
            {
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                LogContentBox.Text = reader.ReadToEnd();
            }

        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogContentBox.Text = "读取日志失败：" + exception.Message;
        }
    }

    private void OnCopyAllClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(LogContentBox.Text ?? "");
            StatusText.Text = $"已复制日志内容（{(LogContentBox.Text ?? "").Length} 字符）。";
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        {
            StatusText.Text = "复制失败（剪贴板被占用）：" + exception.Message;
        }
    }

    private void OnSaveAsClick(object sender, RoutedEventArgs e)
    {
        if (LogFilesList.SelectedItem is not LogFileRow row)
        {
            StatusText.Text = "请先选择一个日志文件。";
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "另存为日志文件",
            Filter = "日志文件 (*.log;*.txt)|*.log;*.txt|所有文件|*.*",
            FileName = row.Name,
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, LogContentBox.Text ?? "", new UTF8Encoding(false));
            StatusText.Text = "已另存为：" + dialog.FileName;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            StatusText.Text = "另存为失败：" + exception.Message;
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => Refresh();

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        var directory = DesktopLog.LogDirectory(_dataDirectory);
        Directory.CreateDirectory(directory);
        StatusText.Text = ControlledProcessLauncher.TryOpenDirectory(directory)
            ? "已打开日志目录：" + directory
            : "打开日志目录失败：" + directory;
    }

    private void OnCleanupClick(object sender, RoutedEventArgs e)
    {
        var removed = DesktopLog.Cleanup(_dataDirectory);
        StatusText.Text = removed > 0 ? $"已清理 {removed} 个超过 30 天的日志文件。" : "没有超过 30 天的日志文件需要清理。";
        Refresh();
        StatusText.Text = removed > 0 ? $"已清理 {removed} 个超过 30 天的日志文件。" : "没有超过 30 天的日志文件需要清理。";
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
