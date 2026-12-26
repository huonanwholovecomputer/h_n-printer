using System.IO;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Hn.Desktop.Preferences;

/// <summary>
/// W4a 系统托盘：托盘图标双击/菜单「显示主窗口」唤起主窗口；菜单「退出」真正关闭程序；
/// 最小化或点关闭按钮默认隐藏到托盘（由 MainWindow 控制 _allowClose 时放行真正关闭）。
/// 仅在真实窗口 Loaded 后创建（无头探针/渲染不会创建托盘图标）。
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ContextMenuStrip _menu;
    private bool _disposed;

    public TrayIconService(Action onShow, Action onExit, string tooltip = "HN 打印工具")
    {
        ArgumentNullException.ThrowIfNull(onShow);
        ArgumentNullException.ThrowIfNull(onExit);
        _menu = new Forms.ContextMenuStrip();
        var showItem = new Forms.ToolStripMenuItem("显示主窗口");
        showItem.Click += (_, _) => onShow();
        var exitItem = new Forms.ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => onExit();
        _menu.Items.Add(showItem);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(exitItem);

        _icon = new Forms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = tooltip.Length > 63 ? tooltip[..63] : tooltip,
            ContextMenuStrip = _menu,
            Visible = false,
        };
        _icon.DoubleClick += (_, _) => onShow();
        _icon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left) onShow();
        };
    }

    public bool IsVisible => !_disposed && _icon.Visible;

    public void Show() => _icon.Visible = true;

    public void Hide() => _icon.Visible = false;

    public void ShowBalloon(string title, string text, Forms.ToolTipIcon icon = Forms.ToolTipIcon.Info)
    {
        try
        {
            _icon.ShowBalloonTip(2500, title, text, icon);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _icon.Visible = false;
            _icon.Dispose();
            _menu.Dispose();
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    /// <summary>与主程序/窗口同一枚 HN_printer.ico（打包资源）；资源缺失时退回系统默认图标。</summary>
    private static Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var resource = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/HN_printer.ico"));
            if (resource?.Stream is not null)
            {
                using var stream = resource.Stream;
                return new Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
            }
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UriFormatException or NotSupportedException)
        {
        }

        return Drawing.SystemIcons.Application;
    }
}
