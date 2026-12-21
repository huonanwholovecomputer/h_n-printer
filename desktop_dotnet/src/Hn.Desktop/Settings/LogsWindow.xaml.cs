using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Hn.Desktop.Preferences;

namespace Hn.Desktop.Settings;

public sealed record LogFileRow(string FullPath, string Name, string Detail);

/// <summary>W4a 日志管理窗：列出每日桌面日志、查看内容（大文件取末尾 256KB）、打开日志目录、清理 30 天前日志。</summary>
public partial class LogsWindow : Window
{
    private readonly string _dataDirectory;

    public LogsWindow() : this(AppPaths.DataDirectory)
    {
    }

    public LogsWindow(string dataDirectory)
    {
        InitializeComponent();
        _dataDirectory = Path.GetFullPath(dataDirectory);
        Loaded += (_, _) => Refresh();
    }

    public IReadOnlyList<LogFileRow> Rows { get; private set; } = Array.Empty<LogFileRow>();

    internal void InitializeForDiagnostics() => Refresh();

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / 1048576.0:0.0} MB" : bytes >= 1024 ? $"{bytes / 1024.0:0.0} KB" : $"{bytes} B";

    private void Refresh()
    {
        var infos = DesktopLog.ListLogs(_dataDirectory)
            .Select(path => new FileInfo(path))
            .OrderByDescending(info => info.LastWriteTimeUtc)
            .ToList();
        Rows = infos.Select(info => new LogFileRow(
                info.FullName,
                info.Name,
                $"{info.LastWriteTime:yyyy-MM-dd HH:mm}  {FormatSize(info.Length)}"))
            .ToList();
        LogFilesList.ItemsSource = Rows;
        SummaryText.Text = $"日志目录：{DesktopLog.LogDirectory(_dataDirectory)}（共 {Rows.Count} 个文件，{FormatSize(DesktopLog.TotalBytes(_dataDirectory))}）";
        StatusText.Text = "日志仅保存在本机；不会上传到云端。";
        if (Rows.Count > 0)
        {
            LogFilesList.SelectedIndex = 0;
        }
        else
        {
            LogContentBox.Text = "暂无日志文件。";
        }
    }

    private void OnLogSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LogFilesList.SelectedItem is not LogFileRow row)
        {
            return;
        }

        try
        {
            const int tailBytes = 256 * 1024;
            var info = new FileInfo(row.FullPath);
            if (info.Length > tailBytes)
            {
                using var stream = new FileStream(row.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                stream.Seek(-tailBytes, SeekOrigin.End);
                var buffer = new byte[tailBytes];
                var read = stream.Read(buffer, 0, buffer.Length);
                LogContentBox.Text = "…（仅显示末尾 256 KB）" + Environment.NewLine + Encoding.UTF8.GetString(buffer, 0, read);
            }
            else
            {
                LogContentBox.Text = File.ReadAllText(row.FullPath, Encoding.UTF8);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogContentBox.Text = "读取日志失败：" + exception.Message;
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => Refresh();

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = DesktopLog.LogDirectory(_dataDirectory);
            Directory.CreateDirectory(directory);
            Clipboard.SetText(directory);
            StatusText.Text = "已复制日志目录：" + directory;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            StatusText.Text = "复制日志目录失败：" + exception.Message;
        }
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
