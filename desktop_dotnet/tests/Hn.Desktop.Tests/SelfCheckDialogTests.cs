using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Hn.Desktop.Interaction;
using Hn.Desktop.Themes;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>自检窗口（对齐 Python 自检信息框）：外部工具 / COM 引擎 / 云端 Word 引擎规则 / 系统打印机。</summary>
public sealed class SelfCheckDialogTests
{
    private static void RunSta(Action action, int timeoutSeconds = 60)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(timeoutSeconds)), "STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static void EnsureWpfResources(Application app)
    {
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
        ThemeManager.ApplyDark(app, false);
    }

    private static IReadOnlyList<SelfCheckSection> SyntheticSections() => SelfCheckProbe.Collect(
        findLibreOffice: () => @"C:\Tools\soffice.exe",
        findWkhtmltopdf: () => null,
        findHeadlessBrowser: () => @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
        findPandoc: () => null,
        isComRegistered: progId => progId == "Word.Application",
        listPrinters: () => new[] { "TEST-Printer-A", "TEST-Printer-B" });

    [Fact]
    public void Probe_reports_external_tools_com_engines_cloud_rules_and_printers()
    {
        var sections = SyntheticSections();
        Assert.Equal(new[] { "外部工具", "COM 引擎", "云端 Word 引擎", "系统打印机" }, sections.Select(s => s.Title).ToArray());

        var tools = sections[0].Items;
        Assert.Equal("LibreOffice", tools[0].Label);
        Assert.True(tools[0].Available);
        Assert.Equal(@"C:\Tools\soffice.exe", tools[0].Detail);
        Assert.False(tools[1].Available); // wkhtmltopdf 未找到
        Assert.True(tools[2].Available);  // 无头浏览器
        Assert.False(tools[3].Available); // pandoc 未找到

        var com = sections[1].Items;
        Assert.True(com.Single(i => i.Label == "Microsoft Word COM").Available);
        Assert.False(com.Single(i => i.Label == "WPS Office COM").Available);
        Assert.False(com.Single(i => i.Label == "Microsoft PowerPoint COM").Available);
        Assert.True(com.Single(i => i.Label == "LibreOffice 无头模式").Available);

        var rules = sections[2].Items;
        Assert.All(rules, item => Assert.Null(item.Available));
        Assert.Equal("顾客内容强制 LibreOffice", rules[0].Headline);
        Assert.Equal("允许 Word/WPS COM", rules[1].Headline);
        Assert.Contains("LibreOffice", rules[0].Detail);
        Assert.Contains("管理员", rules[1].Detail);

        var printers = sections[3].Items;
        Assert.True(Assert.Single(printers).Available);
        Assert.Equal("共 2 台", Assert.Single(printers).Detail);

        // 默认探测可直接运行且四段齐全（不启动 Office、不打印）。
        var real = SelfCheckProbe.Collect();
        Assert.Equal(4, real.Count);
        Assert.All(real, section => Assert.NotEmpty(section.Items));
    }

    [Fact]
    public void Dialog_builds_sections_rows_and_summary_without_maximize()
    {
        RunSta(() =>
        {
            var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            EnsureWpfResources(app);
            var sections = SyntheticSections();
            var dialog = new SelfCheckDialog(sections);
            try
            {
                Assert.Equal("自检", dialog.Title);
                Assert.Equal(ResizeMode.NoResize, dialog.ResizeMode);
                // 4 个分组标题 + 4+7+2+1 行内容
                Assert.Equal(4 + sections.Sum(s => s.Items.Count), dialog.RowsPanelForTest.Children.Count);
                Assert.Equal("检测结果：可用 5 项，不可用 7 项", dialog.SummaryForTest);
                dialog.Measure(new Size(760, 680));
                dialog.Arrange(new Rect(0, 0, 760, 680));
                dialog.UpdateLayout();
            }
            finally
            {
                dialog.Close();
            }
        });
    }
}
