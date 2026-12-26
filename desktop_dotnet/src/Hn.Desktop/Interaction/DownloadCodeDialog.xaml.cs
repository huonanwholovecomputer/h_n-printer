using System.Runtime.InteropServices;
using System.Windows;
using Hn.Cloud;

namespace Hn.Desktop.Interaction;

/// <summary>
/// D-12 安装包下载码只读窗：通过 CloudDesktopRuntime.FetchDownloadCodeAsync → GET /api/printer/dl/code
/// 读取当前内部下载码（不创建/不轮换）；支持复制；失败（未连接/无 admin scope/服务器未配 COS）如实说明，
/// 不弹错误框、不阻断主流程（普通用户可直接从 GitHub Release 下载安装包）。
/// </summary>
public partial class DownloadCodeDialog : Window
{
    private readonly MainWindow? _window;
    private CloudDownloadCodeResult? _result;
    private bool _loading;

    public DownloadCodeDialog(MainWindow? ownerWindow = null, CloudDownloadCodeResult? previewResult = null)
    {
        _window = ownerWindow;
        InitializeComponent();
        if (previewResult is not null)
        {
            ApplyResult(previewResult);
        }
        else
        {
            CloudAvailabilityText.Text = "提示：读取下载码需要云端已连接且令牌具备管理员 scope；取不到时可直接到 GitHub Release 下载安装包。";
            Loaded += OnLoaded;
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_window?.CloudRuntimeForTest is { IsRunning: true })
        {
            await LoadAsync().ConfigureAwait(true);
        }
        else
        {
            StatusText.Text = "云端尚未连接，暂时取不到下载码。请先到「选项 → 设置… → 云端连接」配置并连接云端后点「读取下载码」。";
        }
    }

    private void ApplyResult(CloudDownloadCodeResult result)
    {
        _result = result;
        if (result.Success && result.Code.Length > 0)
        {
            CodeText.Text = result.Code;
            ValidityText.Text = result.ValidityText;
            CopyButton.IsEnabled = true;
            StatusText.Text = result.CosReady
                ? "已读取当前安装包下载码（只读）；可在需要更新的机器上填入。"
                : "已读取当前安装包下载码，但服务器尚未配置 COS 下载通道，更新仍可能需要管理员处理。";
            CloudAvailabilityText.Text = result.GithubUrl.Length > 0
                ? "公开安装包地址：" + result.GithubUrl
                : "";
        }
        else
        {
            CodeText.Text = "取不到下载码";
            ValidityText.Text = "";
            CopyButton.IsEnabled = false;
            StatusText.Text = "暂时取不到下载码：" + (result.Message.Length > 0 ? result.Message : "未知原因");
            CloudAvailabilityText.Text = "（这一项只有超级管理员在管理端可见；普通用户请直接从 GitHub Release 下载安装包。）";
        }
    }

    private async Task LoadAsync()
    {
        if (_loading) return;
        if (_window is null) return;
        _loading = true;
        RefreshButton.IsEnabled = false;
        StatusText.Text = "正在从云端只读读取下载码…";
        try
        {
            await _window.EnsureCloudRuntimeAsync().ConfigureAwait(true);
            var runtime = _window.CloudRuntimeForTest;
            if (runtime is null || !runtime.IsRunning)
            {
                ApplyResult(new CloudDownloadCodeResult(false, "", "", "", false, "", "云端未配置或运行时未启动"));
                return;
            }

            var result = await runtime.FetchDownloadCodeAsync().ConfigureAwait(true);
            ApplyResult(result);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ApplyResult(new CloudDownloadCodeResult(false, "", "", "", false, "", exception.Message));
        }
        finally
        {
            _loading = false;
            RefreshButton.IsEnabled = true;
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await LoadAsync().ConfigureAwait(true);

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (_result is not { Success: true } result || result.Code.Length == 0)
        {
            StatusText.Text = "当前没有可复制的下载码。";
            return;
        }

        try
        {
            Clipboard.SetText(result.Code);
            StatusText.Text = $"已复制下载码：{result.Code}";
        }
        catch (Exception exception) when (exception is COMException or ExternalException or InvalidOperationException)
        {
            StatusText.Text = "复制失败（剪贴板被占用）：" + exception.Message;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
