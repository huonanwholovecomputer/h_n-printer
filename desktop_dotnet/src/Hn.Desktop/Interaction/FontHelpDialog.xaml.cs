using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Hn.Cloud;
using Hn.Desktop.Batch;
using Hn.Desktop.Preferences;
using Microsoft.Win32;

namespace Hn.Desktop.Interaction;

/// <summary>
/// D-10 字体缺失详情窗（文件表格右键「🖋 字体缺失详情…」进入）：
///   · 列出该文件检查出的缺失/未嵌入字体（来自 PdfFontInspector 逐行结果）；
///   · 一键复制选中字体名 / 全部字体名；浏览本地 .ttf/.otf/.ttc 并安装到当前用户；
///   · 「打开云端字体库」跳转到主窗口云端字体库（未接入回调时提示）。
/// </summary>
public partial class FontHelpDialog : Window
{
    private readonly FileRow _row;
    private readonly UserFontInstaller _installer;
    private readonly Action? _openCloudFonts;

    public FontHelpDialog(FileRow row, Action? openCloudFonts = null, UserFontInstaller? installer = null)
    {
        _row = row ?? throw new ArgumentNullException(nameof(row));
        _openCloudFonts = openCloudFonts;
        _installer = installer ?? new UserFontInstaller(new WindowsFontInstallEnvironment());
        InitializeComponent();
        FileNameText.Text = $"文件：{_row.Label}";
        var missing = _row.MissingFonts;
        FontList.ItemsSource = missing;
        if (missing.Count > 0) FontList.SelectedIndex = 0;
        SummaryText.Text = missing.Count > 0
            ? $"检测到 {missing.Count} 个缺失/未嵌入字体；打印/转换时这些字体可能被替换。"
            : "未发现缺失字体（或该文件尚未完成字体检查）。";
        CopyButton.IsEnabled = missing.Count > 0;
        CopyAllButton.IsEnabled = missing.Count > 0;
    }

    private string? SelectedFont => FontList.SelectedItem as string;

    private void OnFontListDoubleClick(object sender, MouseButtonEventArgs e) => CopySelectedFont();

    private void OnCopyClick(object sender, RoutedEventArgs e) => CopySelectedFont();

    private void CopySelectedFont()
    {
        var name = SelectedFont ?? _row.MissingFonts.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(name))
        {
            StatusText.Text = "列表为空，没有可复制的字体名。";
            return;
        }

        try
        {
            Clipboard.SetText(name);
            StatusText.Text = $"已复制字体名：{name}";
        }
        catch (Exception exception) when (exception is COMException or ExternalException or InvalidOperationException)
        {
            StatusText.Text = "复制失败（剪贴板被占用）：" + exception.Message;
        }
    }

    private void OnCopyAllClick(object sender, RoutedEventArgs e)
    {
        if (_row.MissingFonts.Count == 0)
        {
            StatusText.Text = "列表为空，没有可复制的字体名。";
            return;
        }

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, _row.MissingFonts));
            StatusText.Text = $"已复制全部 {_row.MissingFonts.Count} 个字体名。";
        }
        catch (Exception exception) when (exception is COMException or ExternalException or InvalidOperationException)
        {
            StatusText.Text = "复制失败（剪贴板被占用）：" + exception.Message;
        }
    }

    private void OnInstallLocalClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要安装的本地字体文件",
            Filter = "字体文件 (*.ttf;*.otf;*.ttc)|*.ttf;*.otf;*.ttc|所有文件 (*.*)|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var report = _installer.Install(dialog.FileNames);
            var parts = new List<string>();
            if (report.Installed.Count > 0) parts.Add($"已安装 {report.Installed.Count} 个：" + string.Join("、", report.Installed));
            if (report.Skipped.Count > 0) parts.Add($"跳过 {report.Skipped.Count} 个：" + string.Join("；", report.Skipped.Select(s => s.Reason)));
            if (report.Errors.Count > 0) parts.Add($"失败 {report.Errors.Count} 个：" + string.Join("；", report.Errors.Select(x => x.Reason)));
            StatusText.Text = parts.Count == 0 ? "安装未产生结果。" : string.Join(" | ", parts);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            StatusText.Text = "安装字体失败：" + exception.Message;
        }
    }

    private void OnCloudClick(object sender, RoutedEventArgs e)
    {
        if (_openCloudFonts is null)
        {
            StatusText.Text = "当前窗口未接入云端字体库跳转；可在主窗口「帮助 → ☁ 云端字体库…」打开。";
            return;
        }

        _openCloudFonts();
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
