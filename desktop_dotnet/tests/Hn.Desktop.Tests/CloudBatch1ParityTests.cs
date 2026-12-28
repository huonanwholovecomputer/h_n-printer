using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Desktop.Cloud;
using Hn.Desktop.Settings;
using Hn.Persistence;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>第 1 批云端机制对齐回归：状态栏显隐/模式文案、定价即时刷新、硬规矩 20 能力回填、接单建独立标签页回填完整元数据、设置页安全恢复默认与清旧 device_token。</summary>
public class CloudBatch1ParityTests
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "CloudBatch1Parity STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static void PumpUntil(Task task)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    [Fact]
    public void Cloud_badge_pricing_capability_backfill_accept_new_tab_and_settings_parity()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-batch1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var cfgPath = Path.Combine(dir, "print_config.json");
            var doc = PrintConfigStore.Read(cfgPath);
            doc.Root["cloud_enabled"] = false;
            doc.Root["cloud_api_url"] = "https://cloud.example.test";
            doc.Root["cloud_token"] = "TEST-OLD-TOKEN";
            doc.Root["cloud_device_token"] = "TEST-OLD-DEV-TOKEN";
            doc.Root["cloud_take_orders"] = true;
            PrintConfigStore.Save(cfgPath, doc);

            var samplePdf = Path.Combine(dir, "TEST-cloud-order.txt");
            File.WriteAllText(samplePdf, "第1页\n\f第2页\n\f第3页\n");

            RunSta(() =>
            {
                var window = new MainWindow(loadPreferences: false)
                {
                    SprintDataDirectory = dir,
                    SuppressLoadedSideEffects = true,
                };
                try
                {
                    // 1) 未启用云端时状态栏云端徽标和按钮隐藏，菜单为「收支统计」
                    window.UpdateCloudBadge();
                    Assert.Equal(Visibility.Collapsed, window.CloudStatusText.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.ConnectCloudButton.Visibility);
                    Assert.Equal("收支统计(_S)", window.SettlementMenuItem.Header);

                    // 2) 启用云端后状态栏可见，未连时显示「未连接」+「连接云端」且收支清算禁灰
                    var doc2 = PrintConfigStore.Read(cfgPath);
                    doc2.Root["cloud_enabled"] = true;
                    PrintConfigStore.Save(cfgPath, doc2);
                    window.UpdateCloudBadge();
                    Assert.Equal(Visibility.Visible, window.CloudStatusText.Visibility);
                    Assert.Equal(Visibility.Visible, window.ConnectCloudButton.Visibility);
                    Assert.Equal("未连接", window.CloudStatusText.Text);
                    Assert.Equal("连接云端", window.ConnectCloudButton.Content);
                    Assert.Equal("收支清算(_S)", window.SettlementMenuItem.Header);
                    Assert.False(window.SettlementMenuItem.IsEnabled);

                    // 3) 云端定价即时刷新主窗单价文字
                    window.ApplyCloudPricingJson(new JsonObject
                    {
                        ["simplex_price"] = 0.35,
                        ["duplex_price"] = 0.50,
                        ["cover_page_price"] = 0.15,
                    });
                    Assert.Contains("0.35", window.PriceInfoText.Text);
                    Assert.Contains("0.50", window.PriceInfoText.Text);

                    // 4) 硬规矩 20：printer_state 只回填 source=manual，不回填 probe，且不覆盖本机更新的 manual 章
                    var profilesPath = PrinterProfileStore.ProfilesPathFor(Path.Combine(dir, "print_config.json"));
                    PrinterProfileStore.WriteFile(profilesPath, new Dictionary<string, PrinterProfile>
                    {
                        ["TEST-M232"] = new PrinterProfile
                        {
                            AutoDuplex = true,
                            ManualDuplex = false,
                            CapabilitySource = "manual",
                            VerifiedAt = "2026-12-28 12:00:00",
                            VerifiedBy = "TEST-LOCAL",
                        },
                    });
                    window.HandlePrinterStateFromCloud(new JsonObject
                    {
                        ["capabilities"] = new JsonObject
                        {
                            ["TEST-1020"] = new JsonObject
                            {
                                ["printer_name"] = "TEST-1020",
                                ["auto_duplex"] = false,
                                ["source"] = "manual",
                                ["verified_at"] = "2026-12-28 11:00:00",
                                ["by"] = "TEST-CLOUD",
                            },
                            ["TEST-PROBE-ONLY"] = new JsonObject
                            {
                                ["printer_name"] = "TEST-PROBE-ONLY",
                                ["auto_duplex"] = false,
                                ["source"] = "probe",
                            },
                            ["TEST-M232"] = new JsonObject
                            {
                                ["printer_name"] = "TEST-M232",
                                ["auto_duplex"] = false,
                                ["source"] = "manual",
                                ["verified_at"] = "2026-12-27 08:00:00", // 旧章，不得覆盖本机新章
                                ["by"] = "TEST-OLD",
                            },
                        },
                    });
                    var afterProfiles = PrinterProfileStore.ReadFile(profilesPath).Profiles;
                    Assert.True(afterProfiles.ContainsKey("TEST-1020"));
                    Assert.Equal(false, afterProfiles["TEST-1020"].AutoDuplex);
                    Assert.Equal("manual", afterProfiles["TEST-1020"].CapabilitySource);
                    Assert.False(afterProfiles.ContainsKey("TEST-PROBE-ONLY"));
                    Assert.Equal(true, afterProfiles["TEST-M232"].AutoDuplex);

                    // 5) 接单添加到新标签页：已有文件时必须建独立新标签页，并完整回填订单/文件元数据
                    var existing = Path.Combine(dir, "TEST-local-existing.txt");
                    File.WriteAllText(existing, "local");
                    PumpUntil(window.AddPathsAsync(new[] { existing }));
                    Assert.Single(window.Tabs);

                    var cloudTask = new CloudPrintTask(
                        TaskId: 401,
                        OrderId: 9001,
                        OrderNumber: "TEST-CLOUD-9001",
                        FileName: "TEST-cloud-order.txt",
                        FileId: "F-401",
                        Copies: 3,
                        Duplex: "on",
                        PageRange: "1-2",
                        DownloadUrl: "https://cloud.example.test/dl/F-401",
                        CreatedAt: "2026-12-28 12:00:00",
                        Source: "wechat",
                        SourceMd5: "",
                        ImageOrientation: "landscape",
                        SimplexPages: "1",
                        BlankTailExclude: true,
                        ServerTs: 0,
                        RetentionHours: 24,
                        AutoPrint: false,
                        ScheduleMode: "now",
                        ScheduledAt: "",
                        ScheduledTs: 0,
                        ScheduleFrozen: false,
                        Remark: "TEST-左上角装订",
                        OwnerName: "TEST-下单人",
                        IsAdminPrint: false,
                        UploaderIsAdmin: false,
                        BoundOwnerName: "TEST-绑定成员",
                        DeliveryLocation: "图书馆",
                        DeliveryEnabled: true,
                        Urgency: "高",
                        CoverPage: true,
                        CoverPagePrice: 0.10,
                        Raw: new JsonObject { ["page_count"] = 3 });
                    var orderRow = new CloudOrderRow(new[] { cloudTask });
                    Assert.Equal("TEST-绑定成员", orderRow.MemberText);
                    Assert.Equal("9", orderRow.TotalPagesText); // 3页 * 3份

                    var acceptTask = window.AcceptCloudOrderToNewTabAsync(orderRow, new[] { new DownloadedCloudTask(cloudTask, samplePdf) });
                    PumpUntil(acceptTask);
                    Assert.True(acceptTask.IsCompletedSuccessfully, acceptTask.Exception?.ToString());
#pragma warning disable xUnit1031
                    Assert.True(acceptTask.Result.Ok, acceptTask.Result.Error);
#pragma warning restore xUnit1031
                    Assert.Equal(2, window.Tabs.Count);
                    Assert.Equal("TEST-CLOUD-9001", window.ActiveTab.OrderNumber);
                    Assert.True(window.ActiveTab.DeliveryEnabled);
                    Assert.Equal("图书馆", window.ActiveTab.DeliveryLocation);
                    Assert.Equal("高", window.ActiveTab.Urgency);
                    Assert.True(window.ActiveTab.CoverPageEnabled);
                    Assert.Equal("TEST-左上角装订", window.ActiveTab.Remark);
                    Assert.Equal("TEST-绑定成员", window.ActiveTab.OwnerName);
                    var addedRow = Assert.Single(window.Files);
                    Assert.Equal("3", addedRow.CopiesText);
                    Assert.Equal("on", addedRow.AgentDuplex);
                    Assert.Equal("1-2", addedRow.PageRange);
                    Assert.Equal("1", addedRow.SimplexPages);
                    Assert.True(addedRow.BlankTailExclude);
                    Assert.Equal("landscape", addedRow.AgentImageOrientation);

                    // 6) SettingsWindow 云端页：改主令牌自动清除旧 cloud_device_token
                    var settings = new SettingsWindow(cfgPath, initialPage: 1);
                    try
                    {
                        settings.CloudTokenBox.Text = "TEST-NEW-MAIN-TOKEN";
                        var written = settings.SaveDirtySettings(new HashSet<string> { "cloud_token" });
                        Assert.Contains("cloud_token", written);
                        Assert.Contains("cloud_device_token", written);
                        var savedDoc = PrintConfigStore.Read(cfgPath);
                        Assert.Equal("TEST-NEW-MAIN-TOKEN", savedDoc.GetString("cloud_token"));
                        Assert.Equal("", savedDoc.GetString("cloud_device_token"));
                    }
                    finally
                    {
                        settings.Close();
                    }
                }
                finally
                {
                    window.DisposeForSelfTest();
                }
            });
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
