using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using System.Text.Json.Nodes;
using Hn.Cloud;
using Hn.Desktop.Batch;
using Hn.Documents.Conversion;
using Hn.Persistence;
using Xunit;

namespace Hn.Desktop.Tests;

public class W7DesktopWiringTests
{
    private static CloudPrintTask Task(string json)
    {
        Assert.True(CloudPrintTaskParser.TryParse(System.Text.Json.Nodes.JsonNode.Parse(json), out var task));
        return task!;
    }

    private static void RunScenario(string dir, ref Exception? failure)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
        try
        {
            File.WriteAllText(Path.Combine(dir, "print_config.json"), """
                {"unknown_legacy_key":"TEST-KEEP","default_task_options":{"md_engine":"pandoc"}}
                """);
            var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir };
            try
            {
                var file = Path.Combine(dir, "TEST-md.md");
                File.WriteAllText(file, "# TEST markdown\n\n$x+1$");
                var row = new FileRow(file);
                var admin = Task("""{"task_id":7,"order_number":"HN-TEST","file_name":"TEST-md.md","uploader_is_admin":true,"options":{"md_engine":"browser"}}""");
                var normal = Task("""{"task_id":8,"uploader_is_admin":false,"options":{"md_engine":"wkhtmltopdf"}}""");
                var plain = Task("""{"task_id":9}""");

                var adminOptions = window.BuildConversionOptions(row, admin);
                Assert.True(adminOptions.AllowCloudCom);
                Assert.True(adminOptions.FromCloud);
                Assert.Equal("browser", adminOptions.MarkdownEngine);
                var normalOptions = window.BuildConversionOptions(row, normal);
                Assert.False(normalOptions.AllowCloudCom);
                Assert.True(normalOptions.FromCloud);
                Assert.Equal("wkhtmltopdf", normalOptions.MarkdownEngine);
                Assert.False(window.BuildConversionOptions(row, plain).AllowCloudCom);
                // 任务无 md_engine ⇒ 本机 default_task_options.md_engine（缺省 auto）
                Assert.Equal("pandoc", window.BuildConversionOptions(row, plain).MarkdownEngine);
                row.AgentMdEngine = "wkhtmltopdf";
                Assert.Equal("wkhtmltopdf", window.BuildConversionOptions(row, plain).MarkdownEngine);
                Assert.Equal("browser", window.BuildConversionOptions(row, admin).MarkdownEngine); // 云端任务显式值优先
                // fb8775e：主窗口复制价格/计费明细闸门（页数未确认拦截；确认后通过）
                window.Files.Add(row);
                Assert.Contains("TEST-md.md", window.PriceCopyBlockMessage("复制价格"));
                Assert.Contains("暂时不能复制价格", window.PriceCopyBlockMessage("复制价格"));
                Assert.Contains("暂时不能复制计费明细", window.PriceCopyBlockMessage("复制计费明细"));
                Assert.False(window.PriceCopyAllowed("复制价格"));
                row.PageCountText = "3";
                Assert.Equal("", window.PriceCopyBlockMessage("复制价格"));
                Assert.True(window.PriceCopyAllowed("复制价格", new[] { row }));
                // 85aeb6f：暂停接单计划（仅接单；转换 worker 独立；保存保留未知配置键）
                Assert.False(window.IsOrderTakingPaused(new DateTime(2026, 12, 19, 12, 0, 0)));
                window.SaveCloudOrderSchedule(new JsonObject
                {
                    ["enabled"] = true,
                    ["rules"] = new JsonArray(new JsonObject { ["id"] = "TEST-night", ["name"] = "TEST-夜间不接单", ["days"] = new JsonArray(1, 2, 3, 4, 5, 6, 7), ["start"] = "22:30", ["end"] = "08:00" }),
                });
                Assert.True(window.IsOrderTakingPaused(new DateTime(2026, 12, 19, 23, 0, 0)));
                Assert.False(window.IsOrderTakingPaused(new DateTime(2026, 12, 19, 12, 0, 0)));
                Assert.Contains("暂停接单", window.CloudOrderScheduleDescription(new DateTime(2026, 12, 19, 23, 0, 0)));
                Assert.True(CloudOrderScheduleStore.ConvertWorkerEnabled(PrintConfigStore.Read(Path.Combine(dir, "print_config.json"))));
                Assert.Equal("TEST-KEEP", PrintConfigStore.Read(Path.Combine(dir, "print_config.json")).Root["unknown_legacy_key"]!.GetValue<string>());
            }
            finally { window.DisposeForSelfTest(); }
        }
        catch (Exception exception) { failure = exception; }
    }

    [Fact]
    public void Main_window_passes_admin_cloud_source_to_COM_and_markdown_engine_to_conversion()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-w7-wire-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            Exception? inner = null;
            try { RunScenario(dir, ref inner); }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
            failure = inner;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "W7 wiring STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }
}
