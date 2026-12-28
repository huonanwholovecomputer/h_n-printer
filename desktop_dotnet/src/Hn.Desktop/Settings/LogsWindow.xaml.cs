using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Hn.Desktop.Preferences;
using Hn.Desktop.Interaction;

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
        // 日志管理窗：日志文件列表与右侧日志正文（TextBox 内部 ScrollViewer）都显式启用平滑滚轮。
        SmoothScroll.Attach(this);
        SmoothScroll.Enable(LogFilesList);
        SmoothScroll.Enable(LogContentBox);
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

    private int SelectedTailBytes()
    {
        if (RangeBox?.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag as string, out var bytes))
        {
            return Math.Max(0, bytes);
        }

        return 256 * 1024;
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
