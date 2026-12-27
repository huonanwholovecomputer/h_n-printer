using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Hn.Desktop;

/// <summary>日志行按级别着色：成功绿 / 警告橙 / 失败/异常/错误红 / 其余次要灰。</summary>
public sealed class LogBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var text = value as string ?? "";
        var key = "SubtleForegroundBrush";
        if (text.Contains("成功") || text.Contains("已连接") || text.Contains("已启用") || text.Contains("已复制") || text.Contains("已启动") || text.Contains('✅'))
        {
            key = "SuccessBrush";
        }
        else if (text.Contains("失败") || text.Contains("异常") || text.Contains("错误") || text.Contains('❌'))
        {
            key = "DangerBrush";
        }
        else if (text.Contains("警告") || text.Contains("缺少") || text.Contains("拦截") || text.Contains("未连接") || text.Contains("已关闭") || text.Contains('⚠'))
        {
            key = "WarningBrush";
        }

        return Application.Current?.TryFindResource(key) as Brush
            ?? new SolidColorBrush(Color.FromRgb(0x6C, 0x6F, 0x85));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
