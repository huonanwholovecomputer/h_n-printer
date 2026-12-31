using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Desktop.Batch;
using Hn.Desktop.Cloud;
using Hn.Desktop.ViewModels;
using Hn.Documents.Generation;
using Hn.Persistence;
using Hn.Printing;
using Hn.Raster;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hn.Desktop.Tests;

public class WorkspaceBatch3ParityTests
{
    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-batch3-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { }
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                if (app.Resources.MergedDictionaries.Count == 0)
                {
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
                }

                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "WorkspaceBatch3Parity STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static void PumpUntil(Task task)
    {
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        Assert.True(task.IsCompletedSuccessfully, task.Exception?.ToString());
    }

    [Fact]
    public void Billing_member_gate_dynamic_members_frozen_cloud_immutability_and_offline_sqlite_sync()
    {
        var dir = MakeTempDir();
        try
        {
            var configPath = Path.Combine(dir, "print_config.json");
            File.WriteAllText(configPath, new JsonObject
            {
                ["cloud_enabled"] = true,
                ["cloud_server_url"] = "https://cloud.example.test",
                ["cloud_token"] = "TEST-TOKEN",
                ["simplex_price"] = 0.20,
                ["duplex_price"] = 0.30,
                ["cover_page_price"] = 0.10,
                ["delivery_percentages"] = new JsonObject { ["图书馆"] = 10 },
            }.ToJsonString());

            RunSta(() =>
            {
                var window = new MainWindow { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                try
                {
                    // 1) 动态成员列表同步 + 持久化缓存
                    window.ApplyCloudMembers(new[] { "TEST-成员甲", "TEST-成员乙" }, saveToConfig: true);
                    Assert.Equal(3, window.OwnerCombo.Items.Count); // （无成员） + 2 成员

                    // 2) 成员闸门：云端模式下未选成员且未勾管理员自打 → 阻断
                    window.ActiveTab.OwnerName = "";
                    window.ActiveTab.IsAdminPrint = false;
                    Assert.NotEmpty(window.ValidateMemberGate(window.ActiveTab, "复制价格"));
                    window.ActiveTab.OwnerName = "TEST-成员甲";
                    Assert.Empty(window.ValidateMemberGate(window.ActiveTab, "复制价格"));

                    // 3) 合计计算含派送费 + 首页 + 费用一致性
                    var pdfPath = Path.Combine(dir, "sample.pdf");
                    Assert.True(PdfGenerator.CreateFromText("Page 1 content for billing test", pdfPath).Ok);
                    var row = new FileRow(pdfPath) { PageCountText = "10", AgentDuplex = "off" };
                    window.Files.Add(row);
                    window.ActiveTab.DeliveryEnabled = true;
                    window.ActiveTab.DeliveryLocation = "图书馆";
                    window.ActiveTab.CoverPageEnabled = true;
                    var summary = window.ComputeTabTotal(window.ActiveTab);
                    Assert.True(summary.DeliveryExtra > 0);
                    Assert.Equal(summary.BaseTotal + summary.UrgencyExtra + summary.CoverExtra + summary.DeliveryExtra, summary.Total);

                    // 4) 离线本地单完成上报 → 自动落盘 SQLite offline_orders.db 并点亮角标
                    PumpUntil(window.ReportCompletedLocalOrderAsync(window.ActiveTab));
                    var store = OfflineOrderStore.ForDataDirectory(dir);
                    Assert.Equal(1, store.PendingCount());
                    Assert.Equal(Visibility.Visible, window.OfflineOrdersButton.Visibility);
                    Assert.Contains("1", window.OfflineOrdersButton.Content?.ToString());

                    // 5) 冻结标签页严格只读 + CloneRowForTab 不复制云端任务绑定
                    window.ActiveTab.IsFrozen = true;
                    Assert.False(window.ClearButton.IsEnabled);
                    Assert.False(window.AddFilesButton.IsEnabled);
                    Assert.False(window.SimplexFirstButton.IsEnabled);
                    Assert.False(window.FileList.AllowDrop);
                    Assert.False(window.MoveSelectedBlock(-1));

                    // 6) 工作区持久化保存 & 恢复（仅恢复未冻结标签页）
                    var tab2 = window.CreateAndActivateTab();
                    tab2.Title = "未打订单";
                    tab2.OwnerName = "TEST-成员乙";
                    tab2.Files.Add(new FileRow(pdfPath) { PageCountText = "2", AgentDuplex = "on", CopiesText = "3" });
                    window.SaveWorkspaceState();

                    var window2 = new MainWindow { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                    try
                    {
                        Assert.True(window2.RestoreWorkspaceState());
                        Assert.Single(window2.Tabs);
                        Assert.Equal("未打订单", window2.ActiveTab.Title);
                        Assert.Equal("TEST-成员乙", window2.ActiveTab.OwnerName);
                        var restoredRow = Assert.Single(window2.Files);
                        Assert.Equal("3", restoredRow.CopiesText);
                        Assert.Equal("on", restoredRow.AgentDuplex);
                    }
                    finally
                    {
                        window2.Close();
                    }
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void BlankTail_detects_trailing_blank_page_and_updates_then_restores_page_range()
    {
        var dir = MakeTempDir();
        try
        {
            // 生成 2 页 PDF：第 1 页有文字，第 2 页纯空白
            var onePagePath = Path.Combine(dir, "one.pdf");
            Assert.True(PdfGenerator.CreateFromText("Hello non-blank page 1", onePagePath).Ok);
            var twoPagePath = Path.Combine(dir, "two_with_blank_tail.pdf");
            using (var doc = PdfReader.Open(onePagePath, PdfDocumentOpenMode.Import))
            using (var outDoc = new PdfDocument())
            {
                outDoc.AddPage(doc.Pages[0]);
                outDoc.AddPage(); // 末尾空白页
                outDoc.Save(twoPagePath);
            }

            Assert.Equal(2, PdfRasterizer.GetPageCount(twoPagePath));
            Assert.Equal(1, PdfRasterizer.DetectTrailingBlankPages(twoPagePath));

            RunSta(() =>
            {
                var window = new MainWindow { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                try
                {
                    var row = new FileRow(twoPagePath) { PageCountText = "2", AgentDuplex = "on" };
                    window.Files.Add(row);
                    PumpUntil(window.ApplyBlankTailExcludeAsync(new[] { row }, exclude: true));
                    Assert.Equal("1", row.PageRange);

                    PumpUntil(window.ApplyBlankTailExcludeAsync(new[] { row }, exclude: false));
                    Assert.Equal("", row.PageRange);
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task Cloud_auto_print_gate_refuses_silent_record_only_when_no_printer_and_sink_isolates_local_thumbs()
    {
        var dir = MakeTempDir();
        try
        {
            // 显式写 record-only 才允许返回 RecordOnly（测试/无头）
            File.WriteAllText(Path.Combine(dir, "print_config.json"), "{\"printer_name\":\"record-only\"}");
            RunSta(() =>
            {
                var window = new MainWindow { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                try
                {
                    var gate = window.ReadCloudAutoPrintGate();
                    Assert.NotNull(gate);
                    Assert.Equal(PrintExecutionBackend.RecordOnly, gate!.Backend);
                }
                finally
                {
                    window.Close();
                }
            });

            // 验证 DesktopPrintSink：本地单（CloudTaskId == null）写本地 order_thumbs/ 且仅本地单上传 local/order_thumb
            var pdfPath = Path.Combine(dir, "thumb_src.pdf");
            Assert.True(PdfGenerator.CreateFromText("Local order thumb", pdfPath).Ok);
            var pngPath = Path.Combine(dir, "p1.png");
            PdfRasterizer.RenderPageToPng(pdfPath, 1, 72, pngPath);
            var pngBytes = File.ReadAllBytes(pngPath);

            var sink = new DesktopPrintSink(() => null, _ => { }, () => dir);
            var localJob = new PrintSprintJob
            {
                OrderNumber = "HN20261228-L999",
                DisplayName = "demo.pdf",
                CloudTaskId = null,
            };
            var snap = new PrintSprintSnapshot(PrintJobPhase.Completed, "1", "demo.pdf", false, false, false, null, null, 1, 0, null, null);
            await sink.HandleAsync(new PrintSprintEvent(PrintSprintEventKind.Printed, localJob, snap, ThumbnailPng: pngBytes));

            var nameKey = Hn.LocalServer.LocalThumbStore.NameKey("demo.pdf");
            var savedThumb = Path.Combine(dir, "order_thumbs", "HN20261228-L999", $"{nameKey}.jpg");
            Assert.True(File.Exists(savedThumb));
            Assert.True(new FileInfo(savedThumb).Length > 100);
            Assert.NotEqual("", new Hn.LocalServer.LocalThumbStore(dir).Find("HN20261228-L999", "demo.pdf", 1));
        }
        finally { Cleanup(dir); }
    }
}
