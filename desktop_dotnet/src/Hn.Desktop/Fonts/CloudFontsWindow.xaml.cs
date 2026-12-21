using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using Hn.Cloud;
using Hn.Desktop.Preferences;

namespace Hn.Desktop.Fonts;

public sealed record CloudFontRow(string Id, string Family, string Status, string Detail, string Sha256, string Ext);

/// <summary>
/// W4a 云端字体库窗口：查看云端清单（缓存/网络）、按输入的缺失字体名查询并上报需求、下载校验 SHA-256 并安装到当前用户。
/// 未配置时禁用联网按钮、不建任何网络客户端；探针可通过 LoadDiagnosticRows 注入行以无头验证渲染。
/// </summary>
public partial class CloudFontsWindow : Window
{
    private readonly string _dataDirectory;
    private readonly CloudFontClient? _client;
    private readonly CloudFontService? _service;
    private readonly UserFontInstaller _installer;
    private bool _busy;
    private bool _diagnostic;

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

        if (_client is null && string.IsNullOrEmpty(ConnectionText.Text) || _client is null && ConnectionText.Text.StartsWith("从云端清单"))
        {
            ConnectionText.Text = "云端未配置或已禁用：请在设置的云端配置中填写地址与令牌后重新打开；未发起任何网络请求。";
        }

        if (_client is null)
        {
            RefreshButton.IsEnabled = false;
            InstallButton.IsEnabled = false;
            ReportButton.IsEnabled = false;
        }

        Loaded += OnLoaded;
    }

    public IReadOnlyList<CloudFontRow> Rows { get; private set; } = Array.Empty<CloudFontRow>();

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_diagnostic || _client is null) return;
        await RefreshAsync(force: false);
    }

    private async Task RefreshAsync(bool force)
    {
        if (_client is null || _busy) return;
        _busy = true;
        StatusText.Text = "正在读取云端字体清单…";
        try
        {
            var catalog = await _client.CatalogAsync(force);
            if (!catalog.Success)
            {
                Rows = Array.Empty<CloudFontRow>();
                FontsGrid.ItemsSource = Rows;
                StatusText.Text = "读取清单失败：" + (catalog.Message ?? "未知错误");
                return;
            }

            var rows = new List<CloudFontRow>();
            foreach (var node in catalog.Fonts)
            {
                if (node is not JsonObject font) continue;
                var id = TextOf(font["id"]);
                if (id.Length == 0) continue;
                var family = TextOf(font["family"]);
                if (family.Length == 0) family = TextOf(font["full_name"]);
                if (family.Length == 0) family = id;
                var status = TextOf(font["status"]);
                if (status.Length == 0) status = "ok";
                var detail = status switch
                {
                    "subset" => "子集字体，仅含 " + (font["glyphs"] is JsonValue g && g.TryGetValue<int>(out var glyphs) ? glyphs.ToString() : "少量") + " 个字形（不可安装）",
                    "mismatch" => "名称与内容不符（不可安装）",
                    "available" or "ok" => "可安装到当前用户",
                    _ => status,
                };
                rows.Add(new CloudFontRow(id, family, status, detail,
                    TextOf(font["sha256"]), TextOf(font["ext"])));
            }

            Rows = rows;
            FontsGrid.ItemsSource = Rows;
            if (Rows.Count > 0) FontsGrid.SelectedIndex = 0;
            var installed = WindowsInstalledFonts.Collect().Count;
            var sourceLabel = catalog.Source switch { "network" => "网络", "cache" => "缓存", "stale" => "离线缓存", _ => catalog.Source };
            ConnectionText.Text = $"清单来源：{sourceLabel}，共 {Rows.Count} 个字体；本机已装 {installed} 个字体族。";
            StatusText.Text = string.IsNullOrEmpty(catalog.Message) ? "就绪。" : catalog.Message;
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or InvalidOperationException or ArgumentException)
        {
            StatusText.Text = "读取清单异常：" + exception.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private static string TextOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync(force: true);

    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        if (_client is null || _busy) return;
        if (FontsGrid.SelectedItem is not CloudFontRow row)
        {
            StatusText.Text = "请先选择要安装的字体。";
            return;
        }

        if (row.Status is not ("available" or "ok"))
        {
            StatusText.Text = "该字体不可安装（仅完整字体可安装）。";
            return;
        }

        if (string.IsNullOrWhiteSpace(row.Sha256))
        {
            StatusText.Text = "字体条目缺少 sha256，无法校验，已拒绝安装。";
            return;
        }

        _busy = true;
        InstallButton.IsEnabled = false;
        StatusText.Text = $"正在下载并安装「{row.Family}」…";
        try
        {
            var downloadDir = Path.Combine(_dataDirectory, "font_downloads");
            var path = await _client.DownloadFontAsync(row.Id, row.Sha256, row.Ext, downloadDir);
            var report = _installer.Install(new[] { path });
            var parts = new List<string>();
            if (report.Installed.Count > 0) parts.Add("已安装：" + string.Join("、", report.Installed));
            if (report.Skipped.Count > 0) parts.Add("跳过：" + string.Join("；", report.Skipped.Select(s => s.Reason)));
            if (report.Errors.Count > 0) parts.Add("失败：" + string.Join("；", report.Errors.Select(x => x.Reason)));
            StatusText.Text = parts.Count == 0 ? "安装未产生结果。" : string.Join(" | ", parts);
        }
        catch (CloudFontException exception)
        {
            StatusText.Text = "安装失败：" + exception.Message;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            StatusText.Text = "安装异常：" + exception.Message;
        }
        finally
        {
            _busy = false;
            InstallButton.IsEnabled = _client is not null;
        }
    }

    private async void OnReportClick(object sender, RoutedEventArgs e)
    {
        if (_service is null || _busy) return;
        var names = MissingNamesBox.Text.Split(new[] { ',', '，', ';', '；', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(n => n.Length > 0).ToList();
        if (names.Count == 0)
        {
            StatusText.Text = "请先输入缺失字体名（逗号或换行分隔）。";
            return;
        }

        _busy = true;
        ReportButton.IsEnabled = false;
        try
        {
            var result = await _service.LookupAsync(names, force: false, reportMissing: true, flush: true);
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
        finally
        {
            _busy = false;
            ReportButton.IsEnabled = _service is not null;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    internal void LoadDiagnosticRows(IReadOnlyList<CloudFontRow> rows, string summary)
    {
        _diagnostic = true;
        Rows = rows;
        FontsGrid.ItemsSource = Rows;
        if (Rows.Count > 0) FontsGrid.SelectedIndex = 0;
        ConnectionText.Text = summary;
        StatusText.Text = "诊断模式：演示数据，未联网、未改本机字体。";
        RefreshButton.IsEnabled = true;
        InstallButton.IsEnabled = true;
        ReportButton.IsEnabled = true;
    }
}
