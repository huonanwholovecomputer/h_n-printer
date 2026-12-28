using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Hn.Desktop.Batch;
using Hn.Desktop.Cloud;
using Hn.Desktop.ViewModels;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>云端下单工作台重设计回归（1:1 对齐 Python verify_publisher_workbench.py）：直发主机、标准云端单、内置追踪、单页硬闸门与手动双面放行规则。</summary>
public class PublisherWorkbenchTests
{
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "PublisherWorkbench STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    [Fact]
    public void Workbench_host_standard_and_tracker_parity()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-pub-wb-cs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var samplePdf = Path.Combine(dir, "TEST-demo.pdf");
            var sampleImg = Path.Combine(dir, "TEST-cover.png");
            File.WriteAllBytes(samplePdf, "%PDF-1.4\n% demo\n"u8.ToArray());
            File.WriteAllBytes(sampleImg, "PNG"u8.ToArray());

            RunSta(() =>
            {
                var row1 = new FileRow(samplePdf) { PageCountText = "8", CopiesText = "2", AgentDuplex = "on" };
                var row2 = new FileRow(sampleImg) { PageCountText = "1", CopiesText = "1", AgentDuplex = "on" };
                var dlg = new PublisherSubmitWindow(dir, new[] { row1, row2 }, new BatchOptions(), initialPage: 0, suppressNetwork: true);
                try
                {
                    dlg.ConfigureTestIdentity(cloudEnabled: true, clientId: "SELF-PC", token: "TEST-TOK-1", ownerName: "TEST-店长A");
                    dlg.SaveLastTargetId("");
                    dlg.ApplyServerLoaded(
                        new JsonObject { ["server_time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), ["tz"] = "Asia/Shanghai" },
                        new[]
                        {
                            new JsonObject { ["client_id"] = "SELF-PC", ["label"] = "我的主电脑", ["online"] = true, ["auto_duplex"] = true, ["sched_proto"] = 1 },
                            new JsonObject { ["client_id"] = "MINI-HOST", ["label"] = "小型 Windows 主机", ["online"] = true, ["auto_duplex"] = false, ["sched_proto"] = 1 },
                        },
                        new JsonObject { ["owner_name"] = "TEST-店长A" },
                        new JsonObject
                        {
                            ["simplex_price"] = 0.30,
                            ["duplex_price"] = 0.40,
                            ["cover_page_price"] = 0.10,
                            ["delivery_locations"] = new JsonArray("1号楼北楼", "图书馆"),
                            ["delivery_percentages"] = new JsonObject { ["1号楼北楼"] = 0.0, ["图书馆"] = 15.0 },
                            ["urgency_levels"] = new JsonArray("低", "中", "高"),
                            ["urgency_prices"] = new JsonObject { ["低"] = 0.0, ["中"] = 0.08, ["高"] = 0.15 },
                        });

                    // 1) 默认直发主机 + 不勾选自动出纸 + 主按钮文案
                    Assert.Equal("host", dlg.Scenario);
                    Assert.False(dlg.AutoPrintCheck.IsChecked == true);
                    Assert.Contains("推入目标主机队列", dlg.SubmitButton.Content?.ToString() ?? "");

                    // 2) 智能默认目标优先选中非本机在线主机 MINI-HOST
                    Assert.Equal("MINI-HOST", dlg.SelectedTargetClientId());

                    // 3) 1 页文件强制单面（硬规矩 1）
                    var files = dlg.CollectFiles();
                    Assert.Equal(2, files.Count);
                    Assert.Equal("on", files[0].Duplex);
                    Assert.Equal("off", files[1].Duplex);
                    Assert.False(dlg.FileRows[1].IsDuplexEditable);

                    // 4) 手动双面主机 + 推入主机队列（auto_print=0）放行双面文件
                    Assert.Empty(dlg.ValidateSubmission());

                    // 5) 手动双面主机 + 自动出纸（auto_print=1）拦截双面文件
                    dlg.AutoPrintCheck.IsChecked = true;
                    var errs = dlg.ValidateSubmission();
                    Assert.Contains(errs, e => e.Contains("仅支持单面"));
                    dlg.AutoPrintCheck.IsChecked = false;

                    // 6) 切到标准云端订单：展开附加服务卡，默认选中「接单（计入营收）」
                    dlg.ApplyScenario("standard");
                    Assert.Equal(Visibility.Visible, dlg.StandardOptionsCard.Visibility);
                    Assert.True(dlg.KindReceiveRadio.IsChecked == true);
                    Assert.Contains("提交标准云端订单", dlg.SubmitButton.Content?.ToString() ?? "");

                    dlg.DeliveryCheck.IsChecked = true;
                    dlg.DeliveryLocCombo.SelectedIndex = 1; // 图书馆 +15%
                    dlg.UrgencyCombo.SelectedIndex = 2;     // 高 +0.15
                    dlg.CoverPageCheck.IsChecked = true;    // 封面 +0.10
                    dlg.RemarkBox.Text = "TEST-放前台";

                    var opts = dlg.BuildSubmissionOptions();
                    Assert.False(opts.IsAdminPrint);
                    Assert.True(opts.DeliveryEnabled);
                    Assert.Equal("图书馆", opts.DeliveryLocation);
                    Assert.Equal(15.0, opts.DeliveryPercentage);
                    Assert.Equal("高", opts.Urgency);
                    Assert.Equal(0.15, opts.UrgencyPrice);
                    Assert.True(opts.CoverPage);
                    Assert.Equal(0.10, opts.CoverPagePrice);
                    Assert.Equal("TEST-放前台", opts.Remark);
                    // 直接显示价格（不带「内部参考 / 接单预估」前缀），并显示复制价格 / 复制详细价格按钮
                    Assert.StartsWith("¥", dlg.FeeTotalLabel.Text);
                    Assert.DoesNotContain("内部参考", dlg.FeeTotalLabel.Text);
                    Assert.DoesNotContain("接单预估", dlg.FeeTotalLabel.Text);
                    Assert.Equal(Visibility.Visible, dlg.CopyPriceButton.Visibility);
                    Assert.Equal(Visibility.Visible, dlg.CopyDetailPriceButton.Visibility);
                    Assert.True(dlg.CopyPriceButton.IsEnabled);
                    Assert.True(dlg.CopyDetailPriceButton.IsEnabled);
                    Assert.Equal(dlg.FeeTotalLabel.Text, dlg.CurrentPriceCopyText());
                    var detailText = dlg.CurrentPriceDetailText();
                    Assert.Contains("计费明细", detailText);
                    Assert.Contains("TEST-demo.pdf", detailText);
                    Assert.Contains("加急（高）：+¥0.15", detailText);
                    Assert.Contains("首页封面：+¥0.10", detailText);
                    Assert.Contains("派送（图书馆 15%）", detailText);
                    Assert.Contains($"合计：{dlg.FeeTotalLabel.Text}", detailText);

                    // 右侧时间输入宽度已加宽，避免文字裁切
                    Assert.True(dlg.AtTimeBox.Width >= 110);
                    Assert.True(dlg.CountdownDaysBox.Width >= 60);
                    Assert.True(dlg.CountdownHoursBox.Width >= 60);
                    Assert.True(dlg.CountdownMinsBox.Width >= 60);

                    // 单选圆点模板在独立 16x16 Grid 内居中
                    dlg.KindSelfRadio.ApplyTemplate();
                    var dot = dlg.KindSelfRadio.Template.FindName("dot", dlg.KindSelfRadio) as System.Windows.Shapes.Ellipse;
                    var ring = dlg.KindSelfRadio.Template.FindName("ring", dlg.KindSelfRadio) as System.Windows.Shapes.Ellipse;
                    Assert.NotNull(dot);
                    Assert.NotNull(ring);
                    Assert.Equal(HorizontalAlignment.Center, dot!.HorizontalAlignment);
                    Assert.Equal(VerticalAlignment.Center, dot.VerticalAlignment);
                    Assert.Equal(HorizontalAlignment.Center, ring!.HorizontalAlignment);
                    Assert.Equal(VerticalAlignment.Center, ring.VerticalAlignment);

                    // 7) 内置追踪页渲染 + 进行中徽标 + 筛选
                    dlg.ApplyTrackedOrders(new[]
                    {
                        new JsonObject
                        {
                            ["order_id"] = 99,
                            ["order_number"] = "HN-0099",
                            ["is_admin_print"] = false,
                            ["target_label"] = "小型 Windows 主机",
                            ["schedule_mode"] = "now",
                            ["auto_print"] = 0,
                            ["status"] = "accepted",
                            ["total_price"] = 3.50,
                            ["remark"] = "TEST-放前台",
                        },
                        new JsonObject
                        {
                            ["order_id"] = 98,
                            ["order_number"] = "HN-0098",
                            ["is_admin_print"] = true,
                            ["target_label"] = "小型 Windows 主机",
                            ["schedule_mode"] = "now",
                            ["auto_print"] = 1,
                            ["status"] = "sent",
                            ["total_price"] = 1.20,
                            ["remark"] = "",
                        },
                    });
                    Assert.Contains("(1)", dlg.NavTrackButton.Content?.ToString() ?? "");
                    var tracked = (dlg.TrackGrid.ItemsSource as IEnumerable<PublisherTrackedOrderRow>)!.ToList();
                    Assert.Equal(2, tracked.Count);
                    Assert.Equal("接单(营收)", tracked[0].KindText);
                    Assert.Contains("主机人工控", tracked[0].WayText);
                    Assert.Equal("¥3.50", tracked[0].PriceText);
                    Assert.True(tracked[0].CanCancel);
                    Assert.Equal("内部自打", tracked[1].KindText);
                    Assert.False(tracked[1].CanCancel);

                    // 筛选仅进行中
                    dlg.TrackFilterCombo.SelectedIndex = 1;
                    var activeOnly = (dlg.TrackGrid.ItemsSource as IEnumerable<PublisherTrackedOrderRow>)!.ToList();
                    Assert.Single(activeOnly);
                    Assert.Equal(99, activeOnly[0].OrderId);

                    // 8) 重复路径去重
                    var addedDup = dlg.AddPaths(new[] { samplePdf, dir, Path.Combine(dir, "missing.pdf") }, showNotice: false);
                    Assert.Equal(0, addedDup);
                }
                finally
                {
                    dlg.Close();
                }
            });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Pure_helpers_match_python_semantics()
    {
        var baseDt = new DateTime(2026, 12, 28, 11, 30, 15);
        var labels = PublisherWorkbenchLogic.DayOptionLabels(baseDt);
        Assert.Equal(3, labels.Count);
        Assert.StartsWith("今天（周一）", labels[0]);
        Assert.StartsWith("明天（周二）", labels[1]);
        Assert.StartsWith("后天（周三）", labels[2]);

        var dt = PublisherWorkbenchLogic.AtDateTime(baseDt, 1, 9, 5);
        Assert.Equal(new DateTime(2026, 12, 29, 9, 5, 0), dt);

        var cd = PublisherWorkbenchLogic.CountdownText(baseDt, 3665);
        Assert.Contains("剩余 01:01:05", cd);

        // 8 页双面 2 份 @0.40 = 4 张 * 0.40 * 2 = 3.20
        var (ep, sh, cost) = PublisherWorkbenchLogic.EstimateFileCost(8, 2, "on", "", "", 0.30m, 0.40m);
        Assert.Equal(16, ep);
        Assert.Equal(8, sh);
        Assert.Equal(3.20m, cost);

        // 封面单面：8 页 -> 1 单面 + 7 页(3 双面 + 1 单面) = 3 双 + 2 单 = 5 张 = 3*0.40 + 2*0.30 = 1.80
        var (_, shCover, costCover) = PublisherWorkbenchLogic.EstimateFileCost(8, 1, "on", "", "1", 0.30m, 0.40m);
        Assert.Equal(5, shCover);
        Assert.Equal(1.80m, costCover);

        // 单页硬闸门：1 页请求双面按单面计
        var (_, sh1, cost1) = PublisherWorkbenchLogic.EstimateFileCost(1, 3, "on", "", "", 0.30m, 0.40m);
        Assert.Equal(3, sh1);
        Assert.Equal(0.90m, cost1);
    }
}
