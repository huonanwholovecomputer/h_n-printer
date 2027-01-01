using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Hn.Desktop.Batch;
using Hn.Desktop.Cloud;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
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

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) yield break;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in FindVisualChildren<T>(child)) yield return nested;
        }
    }

    private static void PumpIdle() =>
        Dispatcher.CurrentDispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle);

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

        var pricing = new PublisherPricingConfig();
        Assert.Equal(0.40m, pricing.ColorSimplexPrice);
        Assert.Equal(0.60m, pricing.ColorDuplexPrice);
        pricing.ApplyJson(new JsonObject
        {
            ["simplex_price"] = 0.30,
            ["duplex_price"] = 0.40,
            ["color_simplex_price"] = 0.50,
            ["color_duplex_price"] = 0.80,
        });
        Assert.Equal(0.50m, pricing.ColorSimplexPrice);
        Assert.Equal(0.80m, pricing.ColorDuplexPrice);
    }

    [Fact]
    public void Color_pricing_nup_physical_pages_and_detail_labels_are_consistent()
    {
        // 彩色双面：8 页 × 2 份 = 4 张/份 × 2 份 × 0.60 = 4.80
        var (epColor, shColor, costColor) = PublisherWorkbenchLogic.EstimateFileCost(
            8, 2, "on", "", "", 0.30m, 0.40m, "color", 0.40m, 0.60m, 1);
        Assert.Equal(16, epColor);
        Assert.Equal(8, shColor);
        Assert.Equal(4.80m, costColor);

        // 彩色单面：5 页 × 1 份 × 0.40 = 2.00
        var (_, _, costColorSimplex) = PublisherWorkbenchLogic.EstimateFileCost(
            5, 1, "off", "", "", 0.30m, 0.40m, "color", 0.40m, 0.60m, 1);
        Assert.Equal(2.00m, costColorSimplex);

        // 纯黑白仍按黑白单价：4 页双面 = 2 张 × 0.40 = 0.80
        var (_, _, costBw) = PublisherWorkbenchLogic.EstimateFileCost(
            4, 1, "on", "", "", 0.30m, 0.40m, "bw", 0.40m, 0.60m, 1);
        Assert.Equal(0.80m, costBw);

        // N-up 4：8 页单面 => 物理 2 版 = 2 张
        var (epNup, shNup, costNup) = PublisherWorkbenchLogic.EstimateFileCost(
            8, 1, "off", "", "", 0.30m, 0.40m, pagesPerSheet: 4);
        Assert.Equal(2, epNup);
        Assert.Equal(2, shNup);
        Assert.Equal(0.60m, costNup);

        // N-up 4 + 双面：10 页 => 物理 3 版 => 1 双面张 + 1 单面张 = 0.40 + 0.30 = 0.70
        var (epNupDup, shNupDup, costNupDup) = PublisherWorkbenchLogic.EstimateFileCost(
            10, 1, "on", "", "", 0.30m, 0.40m, pagesPerSheet: 4);
        Assert.Equal(3, epNupDup);
        Assert.Equal(2, shNupDup);
        Assert.Equal(0.70m, costNupDup);

        // 彩色 + N-up 4 + 双面 + 2 份：物理 2 版 => 1 张/份 × 2 份 × 0.60 = 1.20
        var (epCombo, shCombo, costCombo) = PublisherWorkbenchLogic.EstimateFileCost(
            8, 2, "on", "", "", 0.30m, 0.40m, "color", 0.40m, 0.60m, 4);
        Assert.Equal(4, epCombo);
        Assert.Equal(2, shCombo);
        Assert.Equal(1.20m, costCombo);

        var pricing = new PublisherPricingConfig
        {
            SimplexPrice = 0.30m,
            DuplexPrice = 0.40m,
            ColorSimplexPrice = 0.40m,
            ColorDuplexPrice = 0.60m,
        };
        var files = new[]
        {
            new Hn.Persistence.PublisherFileIntent(
                "TEST-combo.pdf", "TEST-combo.pdf", 2, "on", "", "", false, "auto", 0, "", "", 8,
                ColorMode: "color", Collate: false, PagesPerSheet: 4),
        };
        var est = PublisherWorkbenchLogic.EvaluateFee(files, pricing, false, false, "", "", false);
        Assert.Equal(1.20m, est.Total);
        Assert.Equal(4, est.TotalPages);
        Assert.Equal(2, est.TotalSheets);
        Assert.Equal(0, est.UnknownCount);
        Assert.Equal("共 4 页 · 2 张纸", est.SummaryText);
        Assert.Equal("¥1.20", est.PriceText);
        Assert.Contains("彩色", est.DetailText);
        Assert.Contains("每版 4 页", est.DetailText);
        Assert.Contains("非对照", est.DetailText);
        Assert.Contains("(1张×0.60)×2份 = ¥1.20", est.DetailText);

        // 默认灰度 / 1-up / 对照：价格与物理口径与旧口径一致
        var defaultEst = PublisherWorkbenchLogic.EvaluateFee(new[]
        {
            new Hn.Persistence.PublisherFileIntent(
                "TEST-default.pdf", "TEST-default.pdf", 2, "on", "", "", false, "auto", 0, "", "", 8),
        }, pricing, false, false, "", "", false);
        Assert.Equal(3.20m, defaultEst.Total);
        Assert.Equal(16, defaultEst.TotalPages);
        Assert.Equal(8, defaultEst.TotalSheets);
        Assert.Contains("(4张×0.40)×2份 = ¥3.20", defaultEst.DetailText);
        Assert.Contains("灰度", defaultEst.DetailText);
        Assert.Contains("每版 1 页", defaultEst.DetailText);
        Assert.Contains("对照", defaultEst.DetailText);

        // 未知页数：不计费但保留中文提示与设置说明
        var pending = PublisherWorkbenchLogic.EvaluateFee(new[]
        {
            new Hn.Persistence.PublisherFileIntent(
                "TEST-pending.pdf", "TEST-pending.pdf", 2, "on", "", "", false, "auto", 0, "", "", 0,
                ColorMode: "color", Collate: true, PagesPerSheet: 2),
        }, pricing, false, false, "", "", false);
        Assert.Equal(0m, pending.Total);
        Assert.Equal(0, pending.TotalPages);
        Assert.Equal(0, pending.TotalSheets);
        Assert.Equal(1, pending.UnknownCount);
        Assert.Contains("待测页", pending.DetailText);
        Assert.Contains("页数尚未确定，暂不计费", pending.DetailText);
        Assert.Contains("彩色", pending.DetailText);
        Assert.Contains("每版 2 页", pending.DetailText);
        Assert.Contains("另有 1 份待目标端测页", pending.SummaryText);
    }

    [Fact]
    public void File_row_nup_collate_adv_and_duplex_gates_and_intents()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-pub-row-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var pdf = Path.Combine(dir, "TEST-row.pdf");
            File.WriteAllBytes(pdf, "%PDF-1.4"u8.ToArray());
            var row = new PublisherFileRow(pdf, "TEST-row.pdf", 8, 2, "on", "", "", false);
            Assert.Equal("grayscale", row.ColorMode);
            Assert.Equal(1, row.PagesPerSheet);
            Assert.True(row.Collate);
            Assert.True(row.IsNupEditable);
            Assert.True(row.IsCollateEditable);
            Assert.True(row.IsAdvOptionEditable);
            Assert.True(row.IsDuplexEditable);
            Assert.Equal(8, row.PhysicalPages);

            row.AdvOptionIndex = 1; // 封面单面
            row.PagesPerSheet = 4;
            Assert.Equal(2, row.PhysicalPages);
            Assert.False(row.IsAdvOptionEditable);
            Assert.True(row.IsCollateEditable);
            Assert.Equal("on", row.Duplex);

            row.PagesPerSheet = 8; // N-up 后仅 1 版：双面/对照都不适用
            Assert.Equal(1, row.PhysicalPages);
            Assert.False(row.IsDuplexEditable);
            Assert.Equal("off", row.Duplex);
            Assert.False(row.IsCollateEditable);
            Assert.Contains("仅 1 版", row.CollateTooltip);

            row.CopiesText = "1";
            row.PagesPerSheet = 2; // 8 页 => 物理 4 版，但份数=1 仍禁用对照
            Assert.True(row.IsDuplexEditable);
            Assert.False(row.IsCollateEditable);
            Assert.Contains("份数", row.CollateTooltip);

            row.CopiesText = "3";
            Assert.True(row.IsCollateEditable);
            row.Collate = false;
            row.ColorMode = "color";
            var intent = row.ToIntent(0);
            Assert.Equal("color", intent.ColorMode);
            Assert.False(intent.Collate);
            Assert.Equal(2, intent.PagesPerSheet);
            Assert.Equal("on", intent.Duplex);
            Assert.Equal("1", intent.SimplexPages); // 灰掉的控件不回写配置

            // 图片不支持通用 N-up：保持 1
            var imageRow = new PublisherFileRow(
                Path.Combine(dir, "TEST-row.png"), "TEST-row.png", 3, 2, "on", "", "", false);
            Assert.False(imageRow.IsNupEditable);
            imageRow.PagesPerSheet = 4;
            Assert.Equal(1, imageRow.PagesPerSheet);
            Assert.True(imageRow.IsCollateEditable);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Window_copy_guard_tooltips_clicks_and_row_control_bindings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-pub-copy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var unknownFile = Path.Combine(dir, "TEST-unknown.txt");
            File.WriteAllText(unknownFile, "TEST");
            RunSta(() =>
            {
                var sourceRow = new FileRow(unknownFile);
                var dlg = new PublisherSubmitWindow(dir, new[] { sourceRow }, new BatchOptions(), initialPage: 0, suppressNetwork: true);
                try
                {
                    dlg.Show();
                    dlg.UpdateLayout();
                    PumpIdle();

                    // 无文件或页数未定：两个复制按钮禁用并带中文 ToolTip
                    Assert.False(dlg.CopyPriceButton.IsEnabled);
                    Assert.False(dlg.CopyDetailPriceButton.IsEnabled);
                    Assert.Contains("页数未确认", dlg.CopyPriceButton.ToolTip?.ToString() ?? "");
                    Assert.Contains("页数未确认", dlg.CopyDetailPriceButton.ToolTip?.ToString() ?? "");
                    Assert.Contains("不能复制价格", dlg.CopyPriceButton.ToolTip?.ToString() ?? "");
                    Assert.Contains("不能复制详细价格", dlg.CopyDetailPriceButton.ToolTip?.ToString() ?? "");

                    // 即使绕过禁用态直接触发点击，处理函数也必须再判、不得写“已复制”
                    dlg.CopyPriceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.NotEqual("已复制", dlg.CopyPriceButton.Content?.ToString());
                    Assert.Contains("页数未确认", dlg.NoteLabel.Text);
                    dlg.CopyDetailPriceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.NotEqual("已复制", dlg.CopyDetailPriceButton.Content?.ToString());

                    // 页数确定后按钮恢复可用
                    var model = dlg.FileRows[0];
                    model.PageCount = 8;
                    Assert.True(dlg.CopyPriceButton.IsEnabled);
                    Assert.True(dlg.CopyDetailPriceButton.IsEnabled);
                    Assert.DoesNotContain("页数未确认", dlg.CopyPriceButton.ToolTip?.ToString() ?? "");

                    // 服务端新彩色单价可通过 ApplyServerLoaded 加载，并用于实时估价
                    dlg.ApplyServerLoaded(
                        new JsonObject { ["server_time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), ["tz"] = "Asia/Shanghai" },
                        Array.Empty<JsonObject>(),
                        null,
                        new JsonObject
                        {
                            ["simplex_price"] = 0.30,
                            ["duplex_price"] = 0.40,
                            ["color_simplex_price"] = 0.50,
                            ["color_duplex_price"] = 0.80,
                        });
                    model.CopiesText = "2";
                    model.Duplex = "on";
                    model.ColorMode = "color";
                    Assert.Equal(6.40m, dlg.ComputeCurrentFee().Total); // 4 张 × 0.80 × 2 份
                    Assert.Contains("彩色", dlg.CurrentPriceDetailText());

                    // DataGrid 行内控件：N-up>1 禁用附加选项；份数/N-up 门控禁用对照
                    dlg.UpdateLayout();
                    var gridRow = (DataGridRow?)dlg.FilesGrid.ItemContainerGenerator.ContainerFromItem(model);
                    Assert.NotNull(gridRow);
                    var combos = FindVisualChildren<ComboBox>(gridRow).ToList();
                    var colorCombo = combos.Single(c => ReferenceEquals(c.ItemsSource, PublisherWorkbenchLogic.ColorOptions));
                    var nupCombo = combos.Single(c => ReferenceEquals(c.ItemsSource, PublisherWorkbenchLogic.NupOptions));
                    var collateCombo = combos.Single(c => ReferenceEquals(c.ItemsSource, PublisherWorkbenchLogic.CollateOptions));
                    var advCombo = combos.Single(c => ReferenceEquals(c.ItemsSource, PublisherWorkbenchLogic.AdvOptions));
                    Assert.Equal(new[] { "1页", "2页", "4页", "6页", "8页", "16页" },
                        PublisherWorkbenchLogic.NupOptions.Select(option => option.Label).ToArray());
                    Assert.Equal(new[] { "对照", "非对照" },
                        PublisherWorkbenchLogic.CollateOptions.Select(option => option.Label).ToArray());
                    Assert.Equal("每版 1 页（正常）", PublisherWorkbenchLogic.NupFullLabel(1));
                    Assert.Equal("对照（1,2,3 1,2,3）", PublisherWorkbenchLogic.CollateFullLabel(true));
                    Assert.Equal("非对照（1,1,1 2,2,2）", PublisherWorkbenchLogic.CollateFullLabel(false));
                    Assert.All(combos, combo =>
                    {
                        Assert.Equal(HorizontalAlignment.Stretch, combo.HorizontalAlignment);
                        Assert.Equal(new Thickness(6, 2, 6, 2), combo.Padding);
                        Assert.Equal(new Thickness(2, 0, 2, 0), combo.Margin);
                    });
                    var gridWidths = dlg.FilesGrid.Columns.ToDictionary(
                        column => column.Header?.ToString() ?? "",
                        column => column.Width.DisplayValue);
                    Assert.Equal(110, dlg.FilesGrid.Columns[0].MinWidth);
                    Assert.Equal(40, gridWidths["页数"]);
                    Assert.Equal(40, gridWidths["份数"]);
                    Assert.Equal(68, gridWidths["单/双面"]);
                    Assert.Equal(78, gridWidths["颜色"]);
                    Assert.Equal(70, gridWidths["每版页数"]);
                    Assert.Equal(76, gridWidths["多份对照"]);
                    Assert.Equal(68, gridWidths["页码范围"]);
                    Assert.Equal(72, gridWidths["版式选项"]);
                    Assert.True(advCombo.IsEnabled);
                    Assert.True(collateCombo.IsEnabled);

                    colorCombo.SelectedIndex = 2; // 彩色
                    PumpIdle();
                    Assert.Equal("color", model.ColorMode);
                    nupCombo.SelectedIndex = 2; // 每版 4 页（8 页 => 物理 2 版）
                    PumpIdle();
                    Assert.Equal(4, model.PagesPerSheet);
                    Assert.False(advCombo.IsEnabled);
                    Assert.True(collateCombo.IsEnabled);
                    Assert.True(model.IsAdvOptionEditable == false);
                    Assert.True(model.IsCollateEditable);

                    collateCombo.SelectedIndex = 1; // 非对照
                    PumpIdle();
                    Assert.False(model.Collate);
                    model.CopiesText = "1";
                    PumpIdle();
                    Assert.False(collateCombo.IsEnabled);

                    // 未知页数重新出现 → 立即再次禁用复制
                    model.PageCount = 0;
                    PumpIdle();
                    Assert.False(dlg.CopyPriceButton.IsEnabled);
                    Assert.False(dlg.CopyDetailPriceButton.IsEnabled);
                    Assert.Contains("页数未确认", dlg.CopyPriceButton.ToolTip?.ToString() ?? "");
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
    public void Ppt_options_flow_from_file_row_to_workbench_row_intent_and_submission_payload()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-m3-pub-ppt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var ppt = Path.Combine(dir, "TEST-deck.pptx");
            var pdf = Path.Combine(dir, "TEST-doc.pdf");
            File.WriteAllBytes(ppt, "PK"u8.ToArray());
            File.WriteAllBytes(pdf, "%PDF-1.4"u8.ToArray());
            const string pptJson = "{\"layout\":\"handouts\",\"slides_per_page\":6,\"handout_order\":\"vertical\",\"handout_orientation\":\"landscape\",\"frame_slides\":true,\"print_hidden\":false}";

            // 旧构造（不传 pptOptionsJson）：默认 "{}"，ToolTip 为完整路径
            var legacy = new PublisherFileRow(pdf, "TEST-doc.pdf", 8, 1, "on", "", "", false);
            Assert.Equal("{}", legacy.PptOptionsJson);
            Assert.Equal("{}", legacy.ToIntent(0).PptOptionsJson);
            Assert.Equal(pdf, legacy.FileNameTooltip);
            Assert.Equal("", legacy.PptSummary);

            // 摘要 helper：空/坏 JSON 空串；四版式中文摘要，讲义带每页张数
            Assert.Equal("", PublisherWorkbenchLogic.PptSummary(""));
            Assert.Equal("", PublisherWorkbenchLogic.PptSummary("{}"));
            Assert.Equal("", PublisherWorkbenchLogic.PptSummary("not json"));
            Assert.Equal("", PublisherWorkbenchLogic.PptSummary("[]"));
            Assert.Equal("幻灯片", PublisherWorkbenchLogic.PptSummary("{\"layout\":\"slides\"}"));
            Assert.Equal("讲义（每页 6 张）", PublisherWorkbenchLogic.PptSummary(pptJson));
            Assert.Equal("备注页", PublisherWorkbenchLogic.PptSummary("{\"layout\":\"notes\"}"));
            Assert.Equal("大纲", PublisherWorkbenchLogic.PptSummary("{\"layout\":\"outline\"}"));

            // 新构造参数落属性；空白回落 "{}"；演示文稿 ToolTip 保留路径 + 摘要
            var withPpt = new PublisherFileRow(ppt, "TEST-deck.pptx", 12, 2, "on", "", "", false, pptOptionsJson: pptJson);
            Assert.Equal(pptJson, withPpt.PptOptionsJson);
            Assert.Equal(pptJson, withPpt.ToIntent(0).PptOptionsJson);
            Assert.Contains(ppt, withPpt.FileNameTooltip);
            Assert.Contains("讲义（每页 6 张）", withPpt.FileNameTooltip);
            withPpt.PptOptionsJson = "   ";
            Assert.Equal("{}", withPpt.PptOptionsJson);
            Assert.Equal(ppt, withPpt.FileNameTooltip);
            withPpt.PptOptionsJson = pptJson;

            RunSta(() =>
            {
                var fileRow = new FileRow(ppt)
                {
                    PageCountText = "12",
                    CopiesText = "2",
                    AgentDuplex = "on",
                    ColorMode = "color",
                    PagesPerSheet = 4,
                    Collate = false,
                    AgentPptOptionsJson = pptJson,
                };
                var plainRow = new FileRow(pdf)
                {
                    PageCountText = "8",
                    CopiesText = "1",
                    AgentDuplex = "on",
                    ColorMode = "grayscale",
                    PagesPerSheet = 2,
                };
                Assert.Equal("{}", plainRow.AgentPptOptionsJson);

                var dlg = new PublisherSubmitWindow(dir, new[] { fileRow, plainRow }, new BatchOptions(), initialPage: 0, suppressNetwork: true);
                try
                {
                    Assert.Equal(2, dlg.FileRows.Count);
                    var pptModel = dlg.FileRows[0];
                    var pdfModel = dlg.FileRows[1];
                    // AddInitialRows 从 FileRow.AgentPptOptionsJson 带入
                    Assert.Equal(pptJson, pptModel.PptOptionsJson);
                    Assert.Equal("{}", pdfModel.PptOptionsJson);
                    // ToIntent 透传 PptOptionsJson，旧默认 "{}"
                    Assert.Equal(pptJson, pptModel.ToIntent(0).PptOptionsJson);
                    Assert.Equal("{}", pdfModel.ToIntent(1).PptOptionsJson);
                    Assert.Contains(ppt, pptModel.FileNameTooltip);
                    Assert.Contains("讲义（每页 6 张）", pptModel.FileNameTooltip);
                    Assert.Equal(pdf, pdfModel.FileNameTooltip);

                    var intents = dlg.CollectFiles();
                    Assert.Equal(2, intents.Count);
                    Assert.Equal(pptJson, intents[0].PptOptionsJson);
                    Assert.Equal("{}", intents[1].PptOptionsJson);
                    // M2 行设置（颜色 / N-up / 对照）仍原样透传
                    Assert.Equal("color", intents[0].ColorMode);
                    // PPT 不适用通用 N-up（版式由 ppt_options 控制），强制 1
                    Assert.Equal(1, intents[0].PagesPerSheet);
                    Assert.False(intents[0].Collate);
                    Assert.Equal("grayscale", intents[1].ColorMode);
                    Assert.Equal(2, intents[1].PagesPerSheet);

                    // 不新增表格列，M2 表头/列宽/下拉样式不变
                    dlg.Show();
                    dlg.UpdateLayout();
                    PumpIdle();
                    Assert.Equal(9, dlg.FilesGrid.Columns.Count);
                    Assert.Equal(
                        new[] { "文件名", "页数", "份数", "单/双面", "颜色", "每版页数", "多份对照", "页码范围", "版式选项" },
                        dlg.FilesGrid.Columns.Select(column => column.Header?.ToString() ?? "").ToArray());
                    var gridWidths = dlg.FilesGrid.Columns.ToDictionary(
                        column => column.Header?.ToString() ?? "",
                        column => column.Width.DisplayValue);
                    Assert.Equal(110, dlg.FilesGrid.Columns[0].MinWidth);
                    Assert.Equal(40, gridWidths["页数"]);
                    Assert.Equal(40, gridWidths["份数"]);
                    Assert.Equal(68, gridWidths["单/双面"]);
                    Assert.Equal(78, gridWidths["颜色"]);
                    Assert.Equal(70, gridWidths["每版页数"]);
                    Assert.Equal(76, gridWidths["多份对照"]);
                    Assert.Equal(68, gridWidths["页码范围"]);
                    Assert.Equal(72, gridWidths["版式选项"]);
                }
                finally
                {
                    dlg.Close();
                }
            });

            // 提交 outbox payload：PublisherStore.CreateSubmission 已写 ppt_options（Client/Workers 负责后续上传与序列化）
            var store = new PublisherStore(Path.Combine(dir, "publisher.db"));
            var intentsForStore = new[]
            {
                new PublisherFileRow(ppt, "TEST-deck.pptx", 12, 2, "on", "", "", false, pptOptionsJson: pptJson).ToIntent(0),
                new PublisherFileRow(pdf, "TEST-doc.pdf", 8, 1, "on", "", "", false).ToIntent(1),
            };
            var (sid, _) = store.CreateSubmission(intentsForStore, new PublisherSubmissionOptions(TargetClientId: "HOST-1"));
            var submission = store.GetSubmission(sid);
            Assert.NotNull(submission);
            var payload = JsonNode.Parse(submission!.PayloadJson)!.AsObject();
            var payloadFiles = payload["files"]!.AsArray();
            Assert.Equal(2, payloadFiles.Count);
            var pptOptions = payloadFiles[0]!["ppt_options"]!.AsObject();
            Assert.Equal("handouts", pptOptions["layout"]!.GetValue<string>());
            Assert.Equal(6, pptOptions["slides_per_page"]!.GetValue<int>());
            Assert.Equal("vertical", pptOptions["handout_order"]!.GetValue<string>());
            Assert.Equal("landscape", pptOptions["handout_orientation"]!.GetValue<string>());
            Assert.True(pptOptions["frame_slides"]!.GetValue<bool>());
            Assert.False(pptOptions["print_hidden"]!.GetValue<bool>());
            Assert.Empty(payloadFiles[1]!["ppt_options"]!.AsObject());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
