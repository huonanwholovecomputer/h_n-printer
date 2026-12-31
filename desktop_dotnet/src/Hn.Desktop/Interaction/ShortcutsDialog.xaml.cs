using System.Runtime.InteropServices;
using System.Windows;

namespace Hn.Desktop.Interaction;

/// <summary>快捷键说明一行。</summary>
public sealed record ShortcutItem(string Group, string Keys, string Description);

/// <summary>D-12 快捷键说明窗：只读列出主窗口全部全局快捷键与右键菜单能力，支持复制。</summary>
public partial class ShortcutsDialog : Window
{
    public static IReadOnlyList<ShortcutItem> Items { get; } = new[]
    {
        new ShortcutItem("文件", "Ctrl+O", "打开/添加文件（可多选，也可直接拖入窗口）"),
        new ShortcutItem("文件", "Ctrl+V", "粘贴剪贴板里的文件/文件路径"),
        new ShortcutItem("编辑", "Ctrl+C", "复制当前订单合计金额（页数未确认时拦截）"),
        new ShortcutItem("编辑", "Ctrl+Shift+C", "复制当前订单计费明细（页数未确认时拦截）"),
        new ShortcutItem("编辑", "Ctrl+Z", "撤销 5 分钟内的文件添加/删除"),
        new ShortcutItem("编辑", "Ctrl+Y", "重做刚才撤销的文件增删"),
        new ShortcutItem("编辑", "Delete / Ctrl+D", "删除表格里选中的文件"),
        new ShortcutItem("编辑", "Ctrl+↑ / Ctrl+↓", "选中单行或整块上移/下移 1 行"),
        new ShortcutItem("编辑", "鼠标拖拽行", "拖拽选中文件块到目标位置排序"),
        new ShortcutItem("编辑", "双击文件行", "用系统默认程序打开/预览原文件"),
        new ShortcutItem("编辑", "回车", "用默认程序打开选中的全部文件（多选逐个打开，原件优先）"),
        new ShortcutItem("编辑", "Ctrl+= / Ctrl++", "选中文件的份数各 +1（到 99 份停住）"),
        new ShortcutItem("编辑", "Ctrl+-", "选中文件的份数各 −1（到 1 份停住）"),
        new ShortcutItem("标签页", "Ctrl+T / Ctrl+N", "新建并切换到新标签页"),
        new ShortcutItem("标签页", "Ctrl+W", "关闭当前标签页（有文件先确认）"),
        new ShortcutItem("标签页", "Ctrl+Shift+T", "打开标签页管理窗（切换/重命名/清理空页/删除）"),
        new ShortcutItem("标签页", "← / →", "切换到上一个/下一个标签页"),
        new ShortcutItem("打印", "Ctrl+Enter", "开始打印：发往顶栏已选打印机（真实出纸）"),
        new ShortcutItem("设置", "菜单 选项 → 设置…", "八分类设置：常规/云端连接/默认任务/缩放/拆单/大作业/打印速度/双面能力"),
    };

    public ShortcutsDialog()
    {
        InitializeComponent();
        ShortcutGrid.ItemsSource = Items;
        ShortcutGrid.SelectedIndex = 0;
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        var text = string.Join(Environment.NewLine, Items.Select(i => $"{i.Group}\t{i.Keys}\t{i.Description}"));
        try
        {
            Clipboard.SetText(text);
            StatusText.Text = $"已复制全部 {Items.Count} 条快捷键说明。";
        }
        catch (Exception exception) when (exception is COMException or ExternalException or InvalidOperationException)
        {
            StatusText.Text = "复制失败（剪贴板被占用）：" + exception.Message;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
