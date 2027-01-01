using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Hn.Cloud;
using Hn.Desktop.Preferences;

namespace Hn.Desktop.Fonts;

/// <summary>
/// 云端字体库的一行（对齐 Python cloud_font_dialog 的表格行）：
///   · 可一键装 = 云端完整字体且本机未安装；子集/名称不符/缺失一律不可装；
///   · 勾选框默认只勾「可一键装」的行；IsChecked 变更会通知界面与统计；
///   · 大小/来源/状态文案全部人话，绝不把 available/subset/mismatch 原样暴露给用户。
/// </summary>
public sealed class CloudFontRow : INotifyPropertyChanged
{
    // 与 Python cloud_font_dialog._STATUS_STYLE 同色：可用蓝 / 子集琥珀 / 冒充橙 / 缺或豁免灰 / 失败红 / 已装绿。
    private static readonly SolidColorBrush AvailableBrush = FrozenBrush(0x2F, 0x6F, 0xD0);
    private static readonly SolidColorBrush SubsetBrush = FrozenBrush(0xB7, 0x79, 0x1F);
    private static readonly SolidColorBrush MismatchBrush = FrozenBrush(0xC0, 0x56, 0x21);
    private static readonly SolidColorBrush MutedBrush = FrozenBrush(0x6B, 0x72, 0x80);
    private static readonly SolidColorBrush DangerBrush = FrozenBrush(0xC5, 0x30, 0x30);
    private static readonly SolidColorBrush InstalledBrush = FrozenBrush(0x2F, 0x85, 0x5A);

    private bool _isChecked;
    private string _status;
    private string _detail;
    private bool _installed;
    private bool _installable;
    private bool _justInstalled;

    public CloudFontRow(
        string Id,
        string Family,
        string Status,
        string Detail,
        string Sha256,
        string Ext,
        long SizeBytes = 0,
        string SourceKind = "",
        int Glyphs = 0,
        bool Installed = false,
        bool? Installable = null)
    {
        this.Id = Id;
        this.Family = Family;
        _status = Status;
        _detail = Detail;
        this.Sha256 = Sha256;
        this.Ext = Ext;
        this.SizeBytes = SizeBytes;
        this.SourceKind = SourceKind;
        this.Glyphs = Glyphs;
        _installed = Installed;
        _installable = Installable ?? (Status is "available" or "ok" && !Installed);
        _isChecked = _installable && !_installed;
    }

    public string Id { get; }
    public string Family { get; }
    public string Status => _status;
    public string Detail => _detail;
    public string Sha256 { get; }
    public string Ext { get; }
    public long SizeBytes { get; }
    public string SourceKind { get; }
    public int Glyphs { get; }
    public bool Installed => _installed;
    public bool Installable => _installable;

    /// <summary>可立即下载安装：云端完整字体、本机未装、带 SHA-256。</summary>
    public bool CanInstall => _installable && !_installed;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            OnPropertyChanged();
        }
    }

    public string StatusBadge => Status switch
    {
        "available" or "ok" => Installed ? "本机已装": "可一键装",
        "installed" => "本机已装",
        "subset" => "只有子集字体",
        "mismatch" => "名称与内容不符",
        "missing" => "云端还没有",
        "exempt" => "Word 云字体",
        "unfixable" => "无法修复",
        "failed" => "失败",
        _ => Installed ? "本机已装": Status,
    };

    private string EffectiveStatus => _status is "available" or "ok" && _installed ? "installed" : _status;

    /// <summary>状态图标（对齐 Python _STATUS_STYLE：⬇ 可下载 / ◐ 只有子集 / ⚠ 名字对不上 / ⌛ 云端还没有 / ☁ Word 云字体 / ✗ 无法修复或失败 / ✅ 已装）。</summary>
    public string StatusIcon => EffectiveStatus switch
    {
        "available" or "ok" => "⬇",
        "subset" => "◐",
        "mismatch" => "⚠",
        "missing" => "⌛",
        "exempt" => "☁",
        "unfixable" => "✗",
        "installed" => "✅",
        "failed" => "✗",
        _ => "•",
    };

    /// <summary>状态说明正文（对齐 Python build_rows / match_names 的 reason；子集带具体字形数）。</summary>
    public string StatusReason => EffectiveStatus switch
    {
        "available" or "ok" => "名字对得上，可一键安装",
        "installed" => _justInstalled ? "安装成功" : "本机已经装了这个字体，不用再下",
        "subset" => Glyphs > 0
            ? $"只有 {Glyphs} 个字形（从 PDF 抽的子集），装了可能仍缺字"
            : "只有子集，装了可能仍缺字",
        "mismatch" => $"名字对不上（实为 {(string.IsNullOrWhiteSpace(Family) ? "别的字体" : Family)}），装上也救不了",
        "missing" => string.IsNullOrWhiteSpace(_detail) ? "云端还没有" : _detail,
        "exempt" => "Word 云字体，不需要安装",
        "unfixable" => "云端标记为无法修复",
        "failed" => string.IsNullOrWhiteSpace(_detail) ? "失败" : _detail,
        _ => string.IsNullOrWhiteSpace(_detail) ? StatusBadge : _detail,
    };

    /// <summary>表格「状态说明」列实际显示文字：与 Python reason_text 一致（图标 + 空格 + 原因；刚装好为「✅ 已装好」）。</summary>
    public string StatusDisplayText => _justInstalled && EffectiveStatus == "installed"
        ? "✅ 已装好"
        : $"{StatusIcon} {StatusReason}";

    /// <summary>状态说明颜色（与 Python _STATUS_STYLE 精确同色，浅/深主题一致）。</summary>
    public string StatusColorHex => EffectiveStatus switch
    {
        "available" or "ok" => "#2F6FD0",
        "subset" => "#B7791F",
        "mismatch" => "#C05621",
        "missing" or "exempt" => "#6B7280",
        "unfixable" or "failed" => "#C53030",
        "installed" => "#2F855A",
        _ => "#6B7280",
    };

    public Brush StatusBrush => EffectiveStatus switch
    {
        "available" or "ok" => AvailableBrush,
        "subset" => SubsetBrush,
        "mismatch" => MismatchBrush,
        "missing" or "exempt" => MutedBrush,
        "unfixable" or "failed" => DangerBrush,
        "installed" => InstalledBrush,
        _ => MutedBrush,
    };

    public string SizeText
    {
        get
        {
            if (SizeBytes <= 0) return "—";
            if (SizeBytes >= 1024 * 1024) return (SizeBytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
            if (SizeBytes >= 1024) return (SizeBytes / 1024.0).ToString("0") + " KB";
            return SizeBytes + " B";
        }
    }

    // 对齐 Python build_rows："种子" 仅看 source_kind=="seed"；其余只要行对应云端确有字体对象即“用户上传”（旧接口缺 source_kind 也不显示 —）。
    public string SourceText => SourceKind == "seed" ? "种子" : (!string.IsNullOrEmpty(Id) ? "用户上传" : "—");

    public string CheckTooltip => CanInstall ? "勾选后安装" : StatusReason;

    /// <summary>安装成功（对齐 Python _on_row_done）：状态转已装、原因「安装成功」、显示「✅ 已装好」，取消勾选。</summary>
    internal void MarkInstallSucceeded()
    {
        _status = "installed";
        _detail = "安装成功";
        _installed = true;
        _installable = false;
        _justInstalled = true;
        IsChecked = false;
        NotifyStatusChanged();
    }

    /// <summary>安装失败：状态转 failed，显示「✗ 原因」并用红色；保留可再次勾选重试。</summary>
    internal void MarkInstallFailed(string reason)
    {
        _status = "failed";
        _detail = string.IsNullOrWhiteSpace(reason) ? "失败" : reason;
        _justInstalled = false;
        NotifyStatusChanged();
    }

    private void NotifyStatusChanged()
    {
        foreach (var name in new[]
                 {
                     nameof(Status), nameof(Detail), nameof(Installed), nameof(Installable), nameof(CanInstall),
                     nameof(StatusBadge), nameof(StatusIcon), nameof(StatusReason), nameof(StatusDisplayText),
                     nameof(StatusColorHex), nameof(StatusBrush), nameof(CheckTooltip),
                 })
        {
            OnPropertyChanged(name);
        }
    }

    private static SolidColorBrush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 云端字体库窗口（对齐 Python cloud_font_dialog）：
///   · 筛选下拉（全部 / 本机缺的 / 可一键装 / 已装）+ Ctrl+F 实时搜索 + 只看可一键装；
///   · 多选复选框 + 「全选可装」+「安装选中字体」（串行下载、校验 SHA-256、安装到当前用户）；
///   · 缺失字体名查询并上报；刷新云端清单（缓存/网络）。
/// 未配置时禁用联网按钮、不建任何网络客户端；探针可通过 LoadDiagnosticRows 注入行以无头验证渲染。
/// </summary>
public partial class CloudFontsWindow : Window
{
    private readonly string _dataDirectory;
    private readonly CloudFontClient? _client;
    private readonly CloudFontService? _service;
    private readonly UserFontInstaller _installer;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly object _pendingGate = new();
    private readonly List<Task> _pendingOperations = new();
    private bool _busy;
    private bool _diagnostic;
    private bool _filtersReady;
    private bool _closed;
    private Task? _drainTask;

    public CloudFontsWindow(CloudClientOptions options, string dataDirectory, CloudFontClient? client = null, CloudFontService? service = null, UserFontInstaller? installer = null)
    {
        InitializeComponent();
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _installer = installer ?? new UserFontInstaller(new WindowsFontInstallEnvironment());
        if (client is not null)
        {
            _client = client;
            _service = service ?? new CloudFontService(client,
                new CloudFontWantQueue(Path.Combine(_dataDirectory, "font_wants_queue.json")),
                Path.Combine(_dataDirectory, "font_state.json"));
        }
        else if (options?.IsConfigured == true)
        {
            try
            {
                var http = new HttpClient();
                var recovery = new CloudDeviceTokenRecovery(
                    new CloudCredentials(options.DeviceToken, options.Token, options.ClientId),
                    new CloudHttpDeviceTokenIssuer(http, options.ApiUrl, options.ClientId));
                _client = new CloudFontClient(http, options.ApiUrl, options.ClientId, recovery, Path.Combine(_dataDirectory, "font_catalog.json"));
                _service = service ?? new CloudFontService(_client,
                    new CloudFontWantQueue(Path.Combine(_dataDirectory, "font_wants_queue.json")),
                    Path.Combine(_dataDirectory, "font_state.json"));
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or UriFormatException)
            {
                _client = null;
                _service = null;
                ConnectionText.Text = "云端配置无效：" + exception.Message;
            }
        }

        if (_client is null && !ConnectionText.Text.StartsWith("云端配置无效", StringComparison.Ordinal))
        {
            ConnectionText.Text = "云端未配置或已禁用：请在设置的云端配置中填写地址与令牌后重新打开；未发起任何网络请求。";
        }

        _filtersReady = true;
        if (_client is null)
        {
            RefreshButton.IsEnabled = false;
            InstallButton.IsEnabled = false;
            ReportButton.IsEnabled = false;
        }

        Loaded += OnLoaded;
        PreviewKeyDown += OnWindowPreviewKeyDown;
    }

    public IReadOnlyList<CloudFontRow> Rows { get; private set; } = Array.Empty<CloudFontRow>();

    internal bool IsClosedForWork => _closed;

    protected override void OnClosing(CancelEventArgs e)
    {
        _closed = true;
        try
        {
            _lifetimeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已排空释放：关闭幂等
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _ = WaitForPendingOperationsAsync();
    }

    /// <summary>关闭后等待已登记的在飞异步任务结束（最多 2 秒），随后释放取消令牌源；晚到回调只做防护不再触碰 UI。</summary>
    internal Task WaitForPendingOperationsAsync()
    {
        lock (_pendingGate)
        {
            return _drainTask ??= DrainPendingOperationsAsync();
        }
    }

    private async Task DrainPendingOperationsAsync()
    {
        Task[] pending;
        lock (_pendingGate)
        {
            pending = _pendingOperations.ToArray();
        }

        try
        {
            if (pending.Length > 0)
            {
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 取消/超时/异常都不阻塞窗口关闭；任务自身已做窗口状态防护
        }

        try
        {
            _lifetimeCts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private Task TrackAsync(Task task)
    {
        lock (_pendingGate)
        {
            if (!task.IsCompleted)
            {
                _pendingOperations.Add(task);
                _ = task.ContinueWith(
                    completed =>
                    {
                        lock (_pendingGate)
                        {
                            _pendingOperations.Remove(completed);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        return task;
    }

    internal Task RefreshForTestAsync(bool force = false) => TrackAsync(RefreshAsync(force));

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_closed || _diagnostic || _client is null) return;
        try
        {
            await TrackAsync(RefreshAsync(force: false)).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_closed)
        {
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private async Task RefreshAsync(bool force)
    {
        if (_closed || _client is null || _busy) return;
        var token = _lifetimeCts.Token;
        _busy = true;
        StatusText.Text = "正在读取云端字体清单…";
        try
        {
            var catalog = await _client.CatalogAsync(force, cancellationToken: token).ConfigureAwait(true);
            if (_closed || token.IsCancellationRequested)
            {
                return;
            }

            if (!catalog.Success)
            {
                Rows = Array.Empty<CloudFontRow>();
                ApplyFilter();
                StatusText.Text = "读取清单失败：" + (catalog.Message ?? "未知错误");
                return;
            }

            var installedTable = WindowsInstalledFonts.Collect();
            if (_closed || token.IsCancellationRequested)
            {
                return;
            }

            var rows = new List<CloudFontRow>();
            foreach (var node in catalog.Fonts)
            {
                if (node is not JsonObject font) continue;
                var id = TextOf(font["id"]);
                if (id.Length == 0) continue;
                var fullName = TextOf(font["full_name"]);
                var family = TextOf(font["family"]);
                if (family.Length == 0) family = fullName;
                if (family.Length == 0) family = id;
                var installed = installedTable.TryGetPath(family, out _)
                    || (fullName.Length > 0 && installedTable.TryGetPath(fullName, out _));
                var status = TextOf(font["status"]);
                if (status.Length == 0) status = "ok";
                var glyphs = IntOf(font["glyphs"]);
                var normalizedStatus = (status is "available" or "ok") && installed ? "installed" : status;
                var detail = normalizedStatus switch
                {
                    "subset" => glyphs > 0
                        ? $"只有 {glyphs} 个字形（从 PDF 抽的子集），装了可能仍缺字"
                        : "只有子集，装了可能仍缺字",
                    "mismatch" => $"名字对不上（实为 {(family.Length > 0 ? family : "别的字体")}），装上也救不了",
                    "installed" => "本机已经装了这个字体，不用再下",
                    "available" or "ok" => "名字对得上，可一键安装",
                    "exempt" => "Word 云字体，不需要安装",
                    "unfixable" => "云端标记为无法修复",
                    "missing" => "云端还没有",
                    _ => status,
                };
                rows.Add(new CloudFontRow(
                    id,
                    family,
                    normalizedStatus,
                    detail,
                    TextOf(font["sha256"]),
                    TextOf(font["ext"]),
                    LongOf(font["size"]),
                    TextOf(font["source_kind"]),
                    glyphs,
                    installed));
            }

            // 排序组：可一键装 → 只有子集 → 名称不符 → 云端没有 → 已装（与 Python _GROUP 一致）
            var orderedRows = rows
                .OrderBy(r => r.Status switch
                {
                    "available" or "ok" or "installed" when !r.Installed => 0,
                    "subset" => 1,
                    "mismatch" => 2,
                    "installed" or "available" or "ok" => 4,
                    _ => 3,
                })
                .ThenBy(r => r.Family, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (_closed || token.IsCancellationRequested)
            {
                return;
            }

            Rows = orderedRows;
            ApplyFilter();
            var installedCount = installedTable.Count;
            var sourceLabel = catalog.Source switch { "network" => "网络", "cache" => "缓存", "stale" => "离线缓存", _ => catalog.Source };
            var installable = Rows.Count(r => r.CanInstall);
            ConnectionText.Text = $"清单来源：{sourceLabel}，共 {Rows.Count} 个字体（{installable} 个可一键装）；本机已装 {installedCount} 个字体。";
            StatusText.Text = string.IsNullOrEmpty(catalog.Message) ? "就绪。": catalog.Message;
        }
        catch (OperationCanceledException) when (_closed || token.IsCancellationRequested)
        {
            // 窗口关闭：取消在飞请求后直接返回，不再更新已关窗 UI
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or InvalidOperationException or ArgumentException)
        {
            if (!_closed && !token.IsCancellationRequested)
            {
                StatusText.Text = "读取清单异常：" + exception.Message;
            }
        }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                UpdateActionAvailability();
            }
        }
    }

    private static string TextOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static long LongOf(JsonNode? node)
    {
        if (node is not JsonValue value) return 0;
        if (value.TryGetValue<long>(out var l)) return l;
        if (value.TryGetValue<int>(out var i)) return i;
        if (value.TryGetValue<string>(out var s) && long.TryParse(s, out var parsed)) return parsed;
        return 0;
    }

    private static int IntOf(JsonNode? node)
    {
        var value = LongOf(node);
        return value is > int.MaxValue ? int.MaxValue : value is < int.MinValue ? int.MinValue : (int)value;
    }

    // ── 筛选 / 搜索 ─────────────────────────────────────────────

    private string FilterMode => (FilterBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_filtersReady) ApplyFilter();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchHint is not null)
        {
            SearchHint.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_filtersReady) ApplyFilter();
    }

    private void OnOnlyInstallableChanged(object sender, RoutedEventArgs e)
    {
        if (_filtersReady) ApplyFilter();
    }

    private void ApplyFilter()
    {
        var mode = FilterMode;
        var query = (SearchBox?.Text ?? "").Trim();
        var onlyInstallable = OnlyInstallableCheck?.IsChecked == true;
        IEnumerable<CloudFontRow> visible = Rows;
        visible = mode switch
        {
            "missing" => visible.Where(r => !r.Installed),
            "installable" => visible.Where(r => r.CanInstall),
            "installed" => visible.Where(r => r.Installed),
            _ => visible,
        };
        if (onlyInstallable) visible = visible.Where(r => r.CanInstall);
        if (query.Length > 0)
        {
            visible = visible.Where(r =>
                r.Family.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.Detail.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.StatusBadge.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var list = visible.ToList();
        FontsGrid.ItemsSource = list;
        if (list.Count > 0) FontsGrid.SelectedIndex = 0;
        CountText.Text = $"共 {Rows.Count} 个字体（显示 {list.Count} 个）";
    }

    private void UpdateActionAvailability()
    {
        var hasBackend = _client is not null || _diagnostic;
        RefreshButton.IsEnabled = !_busy && hasBackend;
        InstallButton.IsEnabled = !_busy && hasBackend;
        ReportButton.IsEnabled = !_busy && (_service is not null || _diagnostic);
    }

    // ── 操作 ───────────────────────────────────────────────────

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_closed || _diagnostic || _client is null || _busy) return;
        try
        {
            await TrackAsync(RefreshAsync(force: true)).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_closed)
        {
        }
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        var targets = Rows.Where(r => r.CanInstall).ToList();
        foreach (var row in targets) row.IsChecked = true;
        StatusText.Text = targets.Count == 0
            ? "当前清单里没有可一键装的字体（子集/名称不符/已装不可选）。"
            : $"已勾选 {targets.Count} 个可一键装的字体；点「安装选中字体」开始下载校验并安装。";
    }

    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        if (_closed || _busy) return;
        if (_client is null)
        {
            StatusText.Text = _diagnostic
                ? "诊断模式：未连接云端，不执行下载安装。"
                : "云端未配置，无法安装字体。";
            return;
        }

        var checkedRows = Rows.Where(r => r.IsChecked).ToList();
        var targets = checkedRows.Where(r => r.CanInstall).ToList();
        if (targets.Count == 0)
        {
            StatusText.Text = checkedRows.Count == 0
                ? "请先勾选要安装的字体（可点「全选可装」）。"
                : "勾选的字体不可安装（仅云端完整字体可安装：子集/名称不符/已装会被拒绝）。";
            return;
        }

        _busy = true;
        UpdateActionAvailability();
        try
        {
            await TrackAsync(InstallSelectedAsync(targets)).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_closed)
        {
        }
    }

    private async Task InstallSelectedAsync(List<CloudFontRow> targets)
    {
        var token = _lifetimeCts.Token;
        var installed = new List<string>();
        var failed = new List<string>();
        try
        {
            for (var index = 0; index < targets.Count; index++)
            {
                if (_closed || token.IsCancellationRequested)
                {
                    return;
                }

                var row = targets[index];
                StatusText.Text = $"正在下载并安装（{index + 1}/{targets.Count}）「{row.Family}」…";
                if (string.IsNullOrWhiteSpace(row.Sha256))
                {
                    const string missingSha = "缺少 sha256，已拒绝";
                    failed.Add($"{row.Family}（{missingSha}）");
                    row.MarkInstallFailed(missingSha);
                    continue;
                }

                try
                {
                    var downloadDir = Path.Combine(_dataDirectory, "font_downloads");
                    var path = await _client!.DownloadFontAsync(row.Id, row.Sha256, row.Ext, downloadDir, token).ConfigureAwait(true);
                    if (_closed || token.IsCancellationRequested)
                    {
                        return;
                    }

                    var report = _installer.Install(new[] { path });
                    if (report.Installed.Count > 0)
                    {
                        installed.Add(row.Family);
                        row.MarkInstallSucceeded();
                    }
                    else
                    {
                        var reason = report.Errors.Count > 0 ? report.Errors[0].Reason
                            : report.Skipped.Count > 0 ? report.Skipped[0].Reason
                            : "安装未产生结果";
                        failed.Add($"{row.Family}（{reason}）");
                        row.MarkInstallFailed(reason);
                    }
                }
                catch (OperationCanceledException) when (_closed || token.IsCancellationRequested)
                {
                    return;
                }
                catch (CloudFontException exception)
                {
                    failed.Add($"{row.Family}（{exception.Message}）");
                    row.MarkInstallFailed(exception.Message);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    failed.Add($"{row.Family}（{exception.Message}）");
                    row.MarkInstallFailed(exception.Message);
                }
            }

            if (_closed || token.IsCancellationRequested)
            {
                return;
            }

            var parts = new List<string>();
            if (installed.Count > 0)
            {
                parts.Add($"已安装 {installed.Count} 个：" + string.Join("、", installed));
            }

            if (failed.Count > 0)
            {
                parts.Add($"失败 {failed.Count} 个：" + string.Join("；", failed));
            }

            StatusText.Text = parts.Count == 0 ? "安装未产生结果。": string.Join(" | ", parts);
            foreach (var name in installed)
            {
                var row = Rows.FirstOrDefault(r => r.Family == name);
                if (row is not null) row.IsChecked = false;
            }
        }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                UpdateActionAvailability();
                ApplyFilter();
            }
        }
    }

    private async void OnReportClick(object sender, RoutedEventArgs e)
    {
        if (_closed || _busy) return;
        if (_service is null)
        {
            StatusText.Text = _diagnostic
                ? "诊断模式：未连接云端，不上报缺失字体。"
                : "云端未配置，无法上报缺失字体。";
            return;
        }

        var names = MissingNamesBox.Text.Split(new[] { ',', '，', ';', '；', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(n => n.Length > 0).ToList();
        if (names.Count == 0)
        {
            StatusText.Text = "请先输入缺失字体名（逗号或换行分隔）。";
            return;
        }

        _busy = true;
        UpdateActionAvailability();
        try
        {
            await TrackAsync(ReportMissingAsync(names)).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_closed)
        {
        }
    }

    private async Task ReportMissingAsync(List<string> names)
    {
        var token = _lifetimeCts.Token;
        try
        {
            var result = await _service!.LookupAsync(names, force: false, reportMissing: true, flush: true, cancellationToken: token).ConfigureAwait(true);
            if (_closed || token.IsCancellationRequested)
            {
                return;
            }

            if (!result.Success)
            {
                StatusText.Text = "查询失败：" + (result.Message ?? "云端清单不可用");
                return;
            }

            var available = result.Matches.Count(m => m.Status == "available");
            var missing = result.Matches.Count(m => m.Status == "missing");
            var queuedText = result.Flush is null
                ? $"已入队 {result.Queued} 条（未立即上报）"
                : result.Flush.Ok
                    ? $"已提交 {result.Flush.Sent} 条，队列剩余 {result.Flush.Remaining} 条"
                    : $"已离线保存 {result.Flush.Remaining} 条，稍后重试：{result.Flush.Message}";
            StatusText.Text = $"匹配 {result.Matches.Count} 个：可安装 {available}、云端缺失 {missing}；{queuedText}。";
            MissingNamesBox.Text = "";
        }
        catch (OperationCanceledException) when (_closed || token.IsCancellationRequested)
        {
        }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                UpdateActionAvailability();
            }
        }
    }

    private async void OnUploadClick(object sender, RoutedEventArgs e)
    {
        if (_closed || _busy) return;
        if (_client is null)
        {
            StatusText.Text = "云端未配置，无法上传字体。";
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要上传到云端字体库的字体文件",
            Filter = "字体文件 (*.ttf;*.otf;*.ttc)|*.ttf;*.otf;*.ttc|所有文件|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) != true || dialog.FileNames.Length == 0) return;

        _busy = true;
        UploadButton.IsEnabled = false;
        UpdateActionAvailability();
        try
        {
            await TrackAsync(UploadFilesAsync(dialog.FileNames)).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_closed)
        {
        }
    }

    private async Task UploadFilesAsync(string[] files)
    {
        var token = _lifetimeCts.Token;
        try
        {
            var ok = 0;
            var fail = 0;
            string lastMsg = "";
            foreach (var file in files)
            {
                if (_closed || token.IsCancellationRequested)
                {
                    return;
                }

                StatusText.Text = $"正在上传：{Path.GetFileName(file)}…";
                var res = await _client!.UploadFontAsync(file, token).ConfigureAwait(true);
                if (_closed || token.IsCancellationRequested)
                {
                    return;
                }

                if (res.Success) ok++;
                else { fail++; lastMsg = res.Message ?? "上传失败"; }
            }

            if (_closed || token.IsCancellationRequested)
            {
                return;
            }

            StatusText.Text = fail == 0
                ? $"字体上传完成：成功 {ok} 个，正在刷新清单…"
                : $"字体上传完成：成功 {ok} 个，失败 {fail} 个（{lastMsg}）。";
            if (ok > 0)
            {
                _busy = false;
                if (!_closed)
                {
                    UploadButton.IsEnabled = _client is not null;
                    UpdateActionAvailability();
                    await RefreshAsync(force: true).ConfigureAwait(true);
                }
            }
        }
        catch (OperationCanceledException) when (_closed || token.IsCancellationRequested)
        {
        }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                UploadButton.IsEnabled = _client is not null;
                UpdateActionAvailability();
            }
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    internal void LoadDiagnosticRows(IReadOnlyList<CloudFontRow> rows, string summary)
    {
        _diagnostic = true;
        Rows = rows;
        ApplyFilter();
        if (Rows.Count > 0) FontsGrid.SelectedIndex = 0;
        ConnectionText.Text = summary;
        StatusText.Text = "诊断模式：演示数据，未联网、未改本机字体。";
        RefreshButton.IsEnabled = true;
        InstallButton.IsEnabled = true;
        ReportButton.IsEnabled = true;
    }
}
