using System.IO;
using Hn.Desktop.Themes;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Hn.Desktop.Preferences;

/// <summary>
/// W4a 系统托盘：托盘图标双击/菜单「显示主窗口」唤起主窗口；菜单「退出」真正关闭程序；
/// 点关闭按钮默认隐藏到托盘（由 MainWindow 控制 _allowClose 时放行真正关闭）；
/// 最小化（标题栏按钮 / Win+D / Win+M）始终保持普通最小化留在任务栏，不隐藏到托盘。
/// 仅在真实窗口 Loaded 后创建（无头探针/渲染不会创建托盘图标）。
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Drawing.Font _menuFont;
    private readonly Forms.ToolStripMenuItem _watchItem;
    private readonly Forms.ToolStripMenuItem? _pauseMenu;
    private readonly Forms.ToolStripMenuItem? _resumeItem;
    private bool _disposed;

    public TrayIconService(
        Action onShow,
        Action onExit,
        string tooltip = "HN 打印工具",
        Action? onSettings = null,
        Action? onSettlement = null,
        Action<bool>? onWatchToggle = null,
        Func<bool>? isWatchEnabled = null,
        Action<string>? onPauseAction = null,
        Func<bool>? isOrderPaused = null)
    {
        ArgumentNullException.ThrowIfNull(onShow);
        ArgumentNullException.ThrowIfNull(onExit);
        _menuFont = CreateMenuFont();
        var renderer = new TrayMenuRenderer(() => TrayMenuPalette.ForTheme(ThemeManager.IsDark));
        _menu = new Forms.ContextMenuStrip
        {
            Renderer = renderer,
            Font = _menuFont,
            ShowImageMargin = true,
            ShowCheckMargin = false,
            Padding = new Forms.Padding(4),
            AutoSize = true,
        };
        _menu.HandleCreated += (_, _) => TrayMenuCorners.Apply(_menu);
        _menu.SizeChanged += (_, _) => TrayMenuCorners.Apply(_menu);
        var showItem = CreateMenuItem("显示应用");
        showItem.Click += (_, _) => onShow();
        _menu.Items.Add(showItem);

        var settingsItem = CreateMenuItem("设置");
        if (onSettings is not null) settingsItem.Click += (_, _) => onSettings();
        else settingsItem.Enabled = false;
        _menu.Items.Add(settingsItem);

        if (onPauseAction is not null)
        {
            _pauseMenu = CreateMenuItem("暂停接单（仅作转换）");
            var pauseManual = CreateMenuItem("暂停至手动恢复");
            pauseManual.Click += (_, _) => onPauseAction("manual");
            var pause30 = CreateMenuItem("暂停 30 分钟");
            pause30.Click += (_, _) => onPauseAction("30m");
            var pause60 = CreateMenuItem("暂停 1 小时");
            pause60.Click += (_, _) => onPauseAction("60m");
            _resumeItem = CreateMenuItem("恢复接单");
            _resumeItem.Click += (_, _) => onPauseAction("resume");
            var scheduleItem = CreateMenuItem("定时时间段设置…");
            scheduleItem.Click += (_, _) => onPauseAction("schedule");
            _pauseMenu.DropDownItems.AddRange(new Forms.ToolStripItem[]
            {
                pauseManual, pause30, pause60, new Forms.ToolStripSeparator(), _resumeItem, scheduleItem,
            });
            _pauseMenu.DropDown.Renderer = renderer;
            _pauseMenu.DropDown.Font = _menuFont;
            _pauseMenu.DropDown.Padding = new Forms.Padding(4);
            _pauseMenu.DropDown.HandleCreated += (_, _) => TrayMenuCorners.Apply(_pauseMenu.DropDown);
            _pauseMenu.DropDown.SizeChanged += (_, _) => TrayMenuCorners.Apply(_pauseMenu.DropDown);
            _menu.Items.Add(_pauseMenu);
        }

        _watchItem = CreateMenuItem("本地监视");
        _watchItem.Click += (_, _) =>
        {
            if (onWatchToggle is null) return;
            var next = !_watchItem.Checked;
            onWatchToggle(next);
            _watchItem.Checked = next;
            ShowBalloon("本地监视", next ? "已开启外部打印本地监视" : "已关闭外部打印本地监视");
        };
        _menu.Items.Add(_watchItem);

        var settlementItem = CreateMenuItem("收支清算");
        if (onSettlement is not null) settlementItem.Click += (_, _) => onSettlement();
        else settlementItem.Enabled = false;
        _menu.Items.Add(settlementItem);

        _menu.Opening += (_, _) =>
        {
            try
            {
                if (isWatchEnabled is not null) _watchItem.Checked = isWatchEnabled();
                if (_resumeItem is not null && isOrderPaused is not null) _resumeItem.Enabled = isOrderPaused();
            }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
            {
            }
        };

        _menu.Items.Add(new Forms.ToolStripSeparator());
        var exitItem = CreateMenuItem("退出");
        exitItem.Click += (_, _) => onExit();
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

    /// <summary>测试用：读取托盘右键菜单以核对文案、字体与自定义渲染器。</summary>
    internal Forms.ContextMenuStrip MenuForTest => _menu;

    private static Forms.ToolStripMenuItem CreateMenuItem(string text) => new(text)
    {
        Padding = new Forms.Padding(2, 5, 8, 5),
        ImageScaling = Forms.ToolStripItemImageScaling.None,
    };

    private static Drawing.Font CreateMenuFont()
    {
        try
        {
            return new Drawing.Font("Microsoft YaHei UI", 9.75f, Drawing.FontStyle.Regular, Drawing.GraphicsUnit.Point);
        }
        catch (ArgumentException)
        {
            var family = Drawing.SystemFonts.MenuFont?.FontFamily ?? Drawing.FontFamily.GenericSansSerif;
            return new Drawing.Font(family, 9.75f, Drawing.FontStyle.Regular, Drawing.GraphicsUnit.Point);
        }
    }

    public void Show() => _icon.Visible = true;

    public void Hide() => _icon.Visible = false;

    public void UpdateTooltip(string tooltip)
    {
        if (_disposed || string.IsNullOrWhiteSpace(tooltip)) return;
        try
        {
            _icon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
        }
    }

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
            _menuFont.Dispose();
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
