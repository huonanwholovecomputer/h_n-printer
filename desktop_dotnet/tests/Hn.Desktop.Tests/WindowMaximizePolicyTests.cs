using System.IO;
using System.Xml.Linq;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 窗口最大化策略：工作台/可编辑表单/列表保持默认 CanResize（带最大化按钮）；
/// 内容少、只读或仅确认/选择的小弹窗固定尺寸（NoResize，不提供最大化按钮）。
/// 常驻主机控制台的主窗口与日志窗保持可最大化，其余确认/设置小弹窗固定尺寸。
/// </summary>
public sealed class WindowMaximizePolicyTests
{
    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "desktop_dotnet"))) return dir.FullName;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录");
    }

    private static string ResizeModeOf(string projectRelativePath)
    {
        var path = Path.Combine(RepoRoot(), "desktop_dotnet", "src", projectRelativePath.Replace('/', Path.DirectorySeparatorChar));
        var root = XDocument.Load(path).Root;
        Assert.Equal("Window", root!.Name.LocalName);
        return (string?)root.Attribute("ResizeMode") ?? string.Empty;
    }

    [Fact]
    public void Small_popups_forbid_maximize_while_work_and_editing_windows_keep_it()
    {
        // 小弹窗：不允许放大、不显示最大化按钮（ResizeMode=NoResize）。
        foreach (var rel in new[]
                 {
                     "Hn.Desktop/Interaction/ManualDuplexWindow.xaml",       // 双面打印指示器 / 翻纸确认
                     "Hn.Desktop/Interaction/SplitPrintDialog.xaml",           // 大订单拆单 / 空白页拆单
                     "Hn.Desktop/Interaction/DownloadCodeDialog.xaml",         // 安装包下载码
                     "Hn.Desktop/Interaction/PrevOrderDialog.xaml",            // 上一单还在出纸（确认）
                     "Hn.Desktop/Interaction/PrintConfirmWindow.xaml",         // 受控打印确认
                     "Hn.Desktop/Interaction/PagePickerDialog.xaml",           // 选择页数
                     "Hn.Desktop/Interaction/FontHelpDialog.xaml",             // 字体缺失详情
                     "Hn.Desktop/Interaction/FlipSimulatorWindow.xaml",        // 翻纸窗预演
                     "Hn.Desktop/Interaction/ShortcutsDialog.xaml",            // 快捷键说明
                     "Hn.Desktop/Interaction/TabManagerDialog.xaml",           // 标签页管理
                     "Hn.Desktop/Settings/UpdateWindow.xaml",                  // 检查更新
                     "Hn.Desktop/Interaction/SelfCheckDialog.xaml",            // 自检（只读状态窗）
                     "Hn.Desktop/Settings/UnsavedSettingsDialog.xaml",         // 未保存修改确认（三选一）
                     "Hn.Desktop/Interaction/AppMessageDialog.xaml",           // 统一自绘消息/确认框
                     "Hn.Desktop/Interaction/AboutDialog.xaml",               // 关于（主题化说明窗）
                     "Hn.Station.Console/Views/ConfirmDialog.xaml",
                     "Hn.Station.Console/Views/PauseReasonDialog.xaml",
                     "Hn.Station.Console/Views/StationSettingsDialog.xaml",
                 })
        {
            Assert.Equal("NoResize", ResizeModeOf(rel));
        }

        // 工作窗 / 可编辑表单 / 数据列表：默认 CanResize（支持最大化并显示最大化按钮）。
        foreach (var rel in new[]
                 {
                     "Hn.Desktop/MainWindow.xaml",
                     "Hn.Desktop/Agent/AgentWindow.xaml",
                     "Hn.Desktop/Cloud/CloudTasksWindow.xaml",
                     "Hn.Desktop/Cloud/PublisherSubmitWindow.xaml",
                     "Hn.Desktop/Cloud/PublisherTrackerWindow.xaml",
                     "Hn.Desktop/Fonts/CloudFontsWindow.xaml",
                     "Hn.Desktop/Interaction/StackWindow.xaml",
                     "Hn.Desktop/Interaction/DuplexRemedyDialog.xaml",
                     "Hn.Desktop/Interaction/ExternalPrintDialog.xaml",
                     "Hn.Desktop/Interaction/OfflineOrdersDialog.xaml",
                     "Hn.Desktop/Interaction/PauseScheduleDialog.xaml",
                     "Hn.Desktop/Interaction/PrinterCalibrationWizardDialog.xaml",
                     "Hn.Desktop/Settings/SettingsWindow.xaml",
                     "Hn.Desktop/Settings/DefaultTaskOptionsWindow.xaml",
                     "Hn.Desktop/Settings/PrinterProfilesWindow.xaml",
                     "Hn.Desktop/Settings/LogsWindow.xaml",
                     "Hn.Station.Console/MainWindow.xaml",
                     "Hn.Station.Console/Views/StationLogDialog.xaml",
                 })
        {
            var mode = ResizeModeOf(rel);
            Assert.True(mode.Length == 0 || mode == "CanResize", rel + " ResizeMode=" + mode);
        }
    }
}
