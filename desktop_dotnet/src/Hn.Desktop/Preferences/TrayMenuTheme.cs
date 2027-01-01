using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Hn.Desktop.Preferences;

/// <summary>托盘右键菜单配色：浅/深色值取自 Themes/Tokens.xaml 与 Tokens.Dark.xaml 的菜单 token。</summary>
internal sealed class TrayMenuPalette
{
    public required Drawing.Color Background { get; init; }
    public required Drawing.Color Border { get; init; }
    public required Drawing.Color Foreground { get; init; }
    public required Drawing.Color DisabledForeground { get; init; }
    public required Drawing.Color HoverBackground { get; init; }
    public required Drawing.Color HoverForeground { get; init; }
    public required Drawing.Color Separator { get; init; }
    public required Drawing.Color Accent { get; init; }

    public static TrayMenuPalette ForTheme(bool dark) => dark ? Dark : Light;

    private static Drawing.Color Rgb(int r, int g, int b) => Drawing.Color.FromArgb(255, r, g, b);

    private static readonly TrayMenuPalette Light = new()
    {
        Background = Rgb(0xFF, 0xFF, 0xFF),
        Border = Rgb(0xE5, 0xE7, 0xEB),
        Foreground = Rgb(0x18, 0x18, 0x1B),
        DisabledForeground = Rgb(0x9C, 0xA3, 0xAF),
        HoverBackground = Rgb(0xEF, 0xF6, 0xFF),
        HoverForeground = Rgb(0x1D, 0x4E, 0xD8),
        Separator = Rgb(0xD1, 0xD5, 0xDB),
        Accent = Rgb(0x25, 0x63, 0xEB),
    };

    private static readonly TrayMenuPalette Dark = new()
    {
        Background = Rgb(0x1F, 0x1F, 0x1F),
        Border = Rgb(0x45, 0x45, 0x45),
        Foreground = Rgb(0xCC, 0xCC, 0xCC),
        DisabledForeground = Rgb(0x6E, 0x6E, 0x6E),
        HoverBackground = Rgb(0x00, 0x78, 0xD4),
        HoverForeground = Rgb(0xFF, 0xFF, 0xFF),
        Separator = Rgb(0x45, 0x45, 0x45),
        Accent = Rgb(0x4F, 0xC1, 0xFF),
    };
}

/// <summary>
/// 托盘 ContextMenuStrip 的自绘渲染器（对齐主界面 WPF 菜单观感）：
/// 纯色弹层底 + 1px 边框、4px 圆角悬停块、无系统蓝框勾选（改画主色对勾）、细线分隔与线性子菜单箭头。
/// 每次绘制读取当前调色板，主题切换后下次打开菜单即时生效。
/// </summary>
internal sealed class TrayMenuRenderer : Forms.ToolStripProfessionalRenderer
{
    private readonly Func<TrayMenuPalette> _palette;

    public TrayMenuRenderer(Func<TrayMenuPalette> palette)
    {
        _palette = palette ?? throw new ArgumentNullException(nameof(palette));
        RoundedEdges = false;
    }

    private TrayMenuPalette Palette => _palette();

    protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e)
    {
        e.Graphics.Clear(Palette.Background);
    }

    protected override void OnRenderImageMargin(Forms.ToolStripRenderEventArgs e)
    {
        using var brush = new Drawing.SolidBrush(Palette.Background);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
    {
        var bounds = e.ToolStrip.ClientRectangle;
        var rect = new Drawing.Rectangle(bounds.X, bounds.Y, Math.Max(1, bounds.Width - 1), Math.Max(1, bounds.Height - 1));
        using var pen = new Drawing.Pen(Palette.Border, 1f);
        e.Graphics.DrawRectangle(pen, rect);
    }

    protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
    {
        var item = e.Item;
        if (!item.Selected || !item.Enabled) return;
        var g = e.Graphics;
        var previousMode = g.SmoothingMode;
        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var rect = new Drawing.RectangleF(4f, 1.5f, Math.Max(1f, item.Width - 8f), Math.Max(1f, item.Height - 3f));
        using var path = RoundedRect(rect, 4f);
        using var brush = new Drawing.SolidBrush(Palette.HoverBackground);
        g.FillPath(brush, path);
        g.SmoothingMode = previousMode;
    }

    protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
    {
        var p = Palette;
        var color = !e.Item.Enabled ? p.DisabledForeground
            : e.Item.Selected ? p.HoverForeground
            : p.Foreground;
        // ToolStrip 的 ContentRectangle 含顶部内边距偏移，直接交给基类会显得偏上；
        // 这里按整行高度重新垂直居中绘制（e.Graphics 已是菜单项局部坐标）。
        var font = e.Item.Font ?? Drawing.SystemFonts.MenuFont;
        var textRect = new Drawing.Rectangle(
            e.TextRectangle.X,
            0,
            Math.Max(1, e.TextRectangle.Width),
            Math.Max(1, e.Item.Height));
        Forms.TextRenderer.DrawText(
            e.Graphics,
            e.Text ?? string.Empty,
            font,
            textRect,
            color,
            Forms.TextFormatFlags.VerticalCenter | Forms.TextFormatFlags.Left
            | Forms.TextFormatFlags.SingleLine | Forms.TextFormatFlags.NoPrefix);
    }

    protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
    {
        var y = e.Item.Height / 2f;
        using var pen = new Drawing.Pen(Palette.Separator, 1f);
        e.Graphics.DrawLine(pen, 10f, y, Math.Max(10, e.Item.Width - 10), y);
    }

    protected override void OnRenderItemCheck(Forms.ToolStripItemImageRenderEventArgs e)
    {
        var g = e.Graphics;
        var r = e.ImageRectangle;
        if (r.Width <= 0 || r.Height <= 0)
        {
            r = new Drawing.Rectangle(8, Math.Max(0, (e.Item.Height - 14) / 2), 14, 14);
        }

        var previousMode = g.SmoothingMode;
        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var w = Math.Max(11f, r.Width * 0.72f);
        var h = Math.Max(9f, r.Height * 0.6f);
        var cx = r.X + r.Width / 2f;
        var cy = e.Item.Height / 2f;
        var points = new[]
        {
            new Drawing.PointF(cx - w * 0.42f, cy + h * 0.02f),
            new Drawing.PointF(cx - w * 0.10f, cy + h * 0.32f),
            new Drawing.PointF(cx + w * 0.44f, cy - h * 0.36f),
        };
        using var pen = new Drawing.Pen(Palette.Accent, 1.8f)
        {
            StartCap = Drawing.Drawing2D.LineCap.Round,
            EndCap = Drawing.Drawing2D.LineCap.Round,
            LineJoin = Drawing.Drawing2D.LineJoin.Round,
        };
        g.DrawLines(pen, points);
        g.SmoothingMode = previousMode;
    }

    protected override void OnRenderArrow(Forms.ToolStripArrowRenderEventArgs e)
    {
        if (e.Direction != Forms.ArrowDirection.Right)
        {
            base.OnRenderArrow(e);
            return;
        }

        var p = Palette;
        var color = e.Item is null ? p.Foreground
            : !e.Item.Enabled ? p.DisabledForeground
            : e.Item.Selected ? p.HoverForeground
            : p.Foreground;
        var g = e.Graphics;
        var r = e.ArrowRectangle;
        var previousMode = g.SmoothingMode;
        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var cx = r.X + r.Width / 2f;
        var cy = e.Item?.Height / 2f ?? r.Y + r.Height / 2f;
        using var pen = new Drawing.Pen(color, 1.4f)
        {
            StartCap = Drawing.Drawing2D.LineCap.Round,
            EndCap = Drawing.Drawing2D.LineCap.Round,
            LineJoin = Drawing.Drawing2D.LineJoin.Round,
        };
        g.DrawLines(pen, new[]
        {
            new Drawing.PointF(cx - 1.8f, cy - 4f),
            new Drawing.PointF(cx + 2.2f, cy),
            new Drawing.PointF(cx - 1.8f, cy + 4f),
        });
        g.SmoothingMode = previousMode;
    }

    private static Drawing.Drawing2D.GraphicsPath RoundedRect(Drawing.RectangleF r, float radius)
    {
        var path = new Drawing.Drawing2D.GraphicsPath();
        var d = radius * 2f;
        path.AddArc(r.X, r.Y, d, d, 180f, 90f);
        path.AddArc(r.Right - d, r.Y, d, d, 270f, 90f);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
        path.AddArc(r.X, r.Bottom - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }
}

/// <summary>
/// 托盘弹出菜单的外框圆角：Windows 11 优先用 DWM 原生圆角（抗锯齿 + 系统阴影）；
/// 旧系统回退为 SetWindowRgn 圆角区域。主菜单与子菜单共用。
/// </summary>
internal static class TrayMenuCorners
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr hRgn, bool redraw);

    public static void Apply(Forms.ToolStripDropDown dropDown)
    {
        if (!dropDown.IsHandleCreated) return;
        try
        {
            var preference = DwmwcpRound;
            if (DwmSetWindowAttribute(dropDown.Handle, DwmwaWindowCornerPreference, ref preference, sizeof(int)) == 0)
            {
                return;
            }
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }

        var width = Math.Max(1, dropDown.Width);
        var height = Math.Max(1, dropDown.Height);
        var radius = Math.Max(4, (int)Math.Round(6.0 * Math.Max(96, dropDown.DeviceDpi) / 96.0));
        var region = CreateRoundRectRgn(0, 0, width + 1, height + 1, radius * 2, radius * 2);
        if (region != IntPtr.Zero)
        {
            SetWindowRgn(dropDown.Handle, region, true);
        }
    }
}
