using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Text.Json.Nodes;
using Hn.Cloud;
using Hn.Desktop.Batch;
using Hn.Desktop.Interaction;
using Hn.Desktop.Themes;
using Hn.PrintWatch;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// 阶段 4 对话框无头渲染：<c>--render-dialog &lt;tabs|pause&gt; [--out &lt;png&gt;] [--dark]</c>。
/// 用临时数据目录构造主窗口与对话框，移屏 Show 跑过真实布局后渲染整窗；不触碰真实配置/云端/打印机。
/// </summary>
internal static class Phase4DialogsDiagnosticsCommand
{
    public static int RunRender(string kind, string outputPath, bool dark, bool minSize = false)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var tempDir = Path.Combine(Path.GetTempPath(), "hn-dialog-render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            if (dark) ThemeManager.ApplyDark(Application.Current, true);
            var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = tempDir };
            try
            {
                window.SuppressLoadedSideEffects = true;
                Window dialog;
                if (string.Equals(kind, "pause", StringComparison.OrdinalIgnoreCase))
                {
                    window.SaveCloudOrderSchedule(new JsonObject
                    {
                        ["enabled"] = true,
                        ["pause_policy"] = "queue_on_server",
                        ["manual_override"] = new JsonObject { ["mode"] = "none", ["until"] = "", ["reason"] = "" },
                        ["rules"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["id"] = "rule-test-night", ["name"] = "TEST-夜间不接单", ["enabled"] = true,
                                ["days"] = new JsonArray(1, 2, 3, 4, 5), ["start"] = "22:00", ["end"] = "08:00",
                            },
                            new JsonObject
                            {
                                ["id"] = "rule-test-lunch", ["name"] = "TEST-午休暂停", ["enabled"] = false,
                                ["days"] = new JsonArray(6, 7), ["start"] = "12:00", ["end"] = "13:30",
                            },
                        },
                    });
                    dialog = new PauseScheduleDialog(window);
                }
                else if (string.Equals(kind, "offline", StringComparison.OrdinalIgnoreCase))
                {
                    var outbox = new CloudStatusOutbox(CloudStatusOutbox.PathForDataDirectory(tempDir));
                    outbox.Enqueue(1001, "accepted", 101, new JsonObject { ["page_count"] = 3, ["copies"] = 2 });
                    outbox.Enqueue(1002, "failed", 102, new JsonObject { ["page_count"] = 7, ["copies"] = 1, ["duplex"] = "on", ["error"] = "TEST-卡纸" });
                    outbox.Enqueue(1002, "accepted", 102, new JsonObject { ["owner_name"] = "TEST-成员" });
                    dialog = new OfflineOrdersDialog(window);
                }
                else if (string.Equals(kind, "external", StringComparison.OrdinalIgnoreCase))
                {
                    var store = new ExternalPrintStore(Path.Combine(tempDir, "external_prints.json"));
                    store.Add(new ExternalPrintRecord
                    {
                        JobId = 101, Printer = "TEST-LaserJet 1020", Document = "TEST-外部打印.docx",
                        Pages = 0, Duplex = ExternalPrintConstants.DuplexOff, Copies = 1,
                        Submitted = DateTimeOffset.Now.ToUnixTimeSeconds(),
                    });
                    store.Add(new ExternalPrintRecord
                    {
                        JobId = 102, Printer = "TEST-M232", Document = "TEST-实验报告.pdf",
                        Pages = 7, PagesSource = ExternalPrintConstants.SourceConfirmed, Duplex = ExternalPrintConstants.DuplexOn, Copies = 2,
                        Status = "confirmed", Submitted = DateTimeOffset.Now.ToUnixTimeSeconds() - 1800,
                    });
                    dialog = new ExternalPrintDialog(window);
                }
                else if (string.Equals(kind, "fonthelp", StringComparison.OrdinalIgnoreCase))
                {
                    var row = new FileRow(Path.Combine(tempDir, "TEST-缺字文档.pdf"));
                    row.SetMissingFonts(new[] { "TEST-思源宋体 CN", "TEST-方正小标宋简体", "TEST-NotoSerifCJK-Regular" });
                    dialog = new FontHelpDialog(row);
                }
                else if (string.Equals(kind, "shortcuts", StringComparison.OrdinalIgnoreCase))
                {
                    dialog = new ShortcutsDialog();
                }
                else if (string.Equals(kind, "downloadcode", StringComparison.OrdinalIgnoreCase))
                {
                    dialog = new DownloadCodeDialog(previewResult: new Hn.Cloud.CloudDownloadCodeResult(
                        true, "TEST-CODE-8X2K", "periodic", "2027-01-25 23:59:59", true, "https://github.com/TEST/repo/releases", ""));
                }
                else if (string.Equals(kind, "remedy", StringComparison.OrdinalIgnoreCase))
                {
                    var ledger = Hn.Persistence.DuplexRemedyLedger.ForConfigDirectory(tempDir);
                    ledger.Add(new Hn.Persistence.DuplexRemedyRecord
                    {
                        Id = "TEST-REMEDY-0001",
                        CreatedAt = Hn.Persistence.DuplexRemedyLedger.FormatTimestamp(DateTime.Now.AddMinutes(-12)),
                        State = Hn.Persistence.DuplexRemedyLedger.StatePending,
                        Stage = Hn.Persistence.DuplexRemedyLedger.StagePass1Done,
                        Printer = "TEST-LaserJet 1020",
                        Reason = "第1趟已出纸，第2趟前操作员跳过（TEST）",
                        SheetCount = 3,
                        TotalSides = 6,
                        FilePlans = new List<Hn.Persistence.DuplexRemedyFilePlan>
                        {
                            new() { Label = "TEST-论文定稿.pdf", Pages = new List<int> { 1, 2, 3, 4, 5, 6 }, Duplex = true },
                        },
                        Items = new List<Hn.Persistence.DuplexRemedyItem>
                        {
                            new() { OrderNumber = "TEST-20261226-001", DisplayName = "TEST-论文定稿.pdf", Copies = 2, FilePath = "TEST-论文定稿.pdf" },
                        },
                    });
                    ledger.Add(new Hn.Persistence.DuplexRemedyRecord
                    {
                        Id = "TEST-REMEDY-0002",
                        CreatedAt = Hn.Persistence.DuplexRemedyLedger.FormatTimestamp(DateTime.Now.AddMinutes(-48)),
                        State = Hn.Persistence.DuplexRemedyLedger.StatePending,
                        Stage = Hn.Persistence.DuplexRemedyLedger.StagePass2Partial,
                        Printer = "TEST-M232",
                        Reason = "第2趟中途打印机缺纸（TEST）",
                        LastError = "缺纸",
                        SheetCount = 2,
                        TotalSides = 4,
                        Items = new List<Hn.Persistence.DuplexRemedyItem>
                        {
                            new() { OrderNumber = "TEST-20261226-002", DisplayName = "TEST-实验报告.docx", Copies = 1, FilePath = "TEST-实验报告.docx" },
                        },
                    });
                    dialog = new DuplexRemedyDialog(window);
                }
                else if (string.Equals(kind, "prevorder", StringComparison.OrdinalIgnoreCase))
                {
                    dialog = new PrevOrderDialog("TEST-20261226-001", "TEST-论文定稿.pdf", 45);
                }
                else if (string.Equals(kind, "calibration", StringComparison.OrdinalIgnoreCase))
                {
                    dialog = new PrinterCalibrationWizardDialog(Path.Combine(tempDir, "print_config.json"));
                }
                else if (string.Equals(kind, "pagepicker", StringComparison.OrdinalIgnoreCase))
                {
                    dialog = new PagePickerDialog(12, "1,3-5,8", "选择页码范围");
                }
                else if (string.Equals(kind, "message-about", StringComparison.OrdinalIgnoreCase))
                {
                    dialog = new AppMessageDialog(
                        "HN 打印工具（C# 桌面端）\n\n"
                        + "支持文件添加/页数读取、页序规划（plan.duplex）、受控打印与云端任务。\n"
                        + "主题选择与窗口位置会保存到本地用户数据目录。\n"
                        + "界面布局对齐 Python 版本地打印工具。",
                        "关于",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information,
                        MessageBoxResult.None);
                }
                else if (string.Equals(kind, "message-confirm", StringComparison.OrdinalIgnoreCase))
                {
                    dialog = new AppMessageDialog(
                        "确定要放弃当前整叠纸吗？\n\n放弃将清空纸叠清单、释放出纸槽锁，并对未完成对账的云端任务上报打印失败。此操作不可撤销。",
                        "确认放弃整叠",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning,
                        MessageBoxResult.No);
                }
                else if (string.Equals(kind, "about", StringComparison.OrdinalIgnoreCase))
                {
                    dialog = new AboutDialog();
                }
                else if (string.Equals(kind, "publisher", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(kind, "publisher-std", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(kind, "publisher-track", StringComparison.OrdinalIgnoreCase))
                {
                    var sampleA = Path.Combine(tempDir, "TEST-数据结构讲义.pdf");
                    var sampleB = Path.Combine(tempDir, "TEST-单页封面.png");
                    File.WriteAllText(sampleA, "%PDF-1.4\n");
                    File.WriteAllText(sampleB, "PNG");
                    var rowA = new FileRow(sampleA) { PageCountText = "8", CopiesText = "2", AgentDuplex = "on" };
                    var rowB = new FileRow(sampleB) { PageCountText = "1", CopiesText = "1", AgentDuplex = "on" };
                    var wb = new Hn.Desktop.Cloud.PublisherSubmitWindow(
                        tempDir,
                        new[] { rowA, rowB },
                        new BatchOptions(),
                        initialPage: string.Equals(kind, "publisher-track", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
                        suppressNetwork: true);
                    wb.ConfigureTestIdentity(true, "SELF-PC", "TEST-TOK", "TEST-店长");
                    wb.ApplyServerLoaded(
                        new JsonObject { ["server_time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), ["tz"] = "UTC+08:00" },
                        new[]
                        {
                            new JsonObject { ["client_id"] = "SELF-PC", ["label"] = "我的主电脑", ["online"] = true, ["auto_duplex"] = true, ["sched_proto"] = 1 },
                            new JsonObject { ["client_id"] = "MINI-HOST", ["label"] = "小型 Windows 主机", ["online"] = true, ["auto_duplex"] = false, ["sched_proto"] = 1 },
                        },
                        new JsonObject { ["owner_name"] = "TEST-店长" },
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
                    wb.ApplyTrackedOrders(new[]
                    {
                        new JsonObject
                        {
                            ["order_id"] = 99,
                            ["order_number"] = "TEST-0099",
                            ["is_admin_print"] = false,
                            ["target_label"] = "小型 Windows 主机",
                            ["schedule_mode"] = "now",
                            ["auto_print"] = 0,
                            ["status"] = "accepted",
                            ["total_price"] = 3.50,
                            ["remark"] = "TEST-放前台",
                        },
                    });
                    if (string.Equals(kind, "publisher-std", StringComparison.OrdinalIgnoreCase))
                    {
                        wb.ApplyScenario("standard");
                    }
                    dialog = wb;
                }
                else
                {
                    var a = Path.Combine(tempDir, "TEST-演示文档.pdf");
                    var b = Path.Combine(tempDir, "TEST-课堂讲义.pdf");
                    File.WriteAllText(a, "TEST");
                    File.WriteAllText(b, "TEST");
                    window.AddPaths(new[] { a, b });
                    window.CreateAndActivateTab();
                    window.ActiveTab.Title = "TEST-演示标签页";
                    window.AddPaths(new[] { Path.Combine(tempDir, "TEST-另一单.pdf") });
                    window.CreateAndActivateTab();
                    dialog = new TabManagerDialog(window);
                }

                if (minSize)
                {
                    if (dialog.MinWidth > 0) dialog.Width = dialog.MinWidth;
                    if (dialog.MinHeight > 0) dialog.Height = dialog.MinHeight;
                }

                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Left = -20000;
                dialog.Top = -20000;
                dialog.ShowInTaskbar = false;
                dialog.Show();
                dialog.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                System.Threading.Thread.Sleep(120);
                dialog.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                dialog.UpdateLayout();
                var width = (int)Math.Round(dialog.ActualWidth);
                var height = (int)Math.Round(dialog.ActualHeight);
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                var background = new DrawingVisual();
                using (var dc = background.RenderOpen())
                {
                    dc.DrawRectangle(dialog.Background, null, new Rect(0, 0, width, height));
                }

                bitmap.Render(background);
                bitmap.Render(dialog);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    encoder.Save(stream);
                }

                dialog.Close();
                Console.WriteLine($"DIALOG RENDER OK {fullPath} {width}x{height} dark={dark}");
                return 0;
            }
            finally
            {
                window.DisposeForSelfTest();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

}
