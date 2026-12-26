using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Hn.Desktop.Batch;
using Hn.Desktop.ViewModels;
using Hn.Printing;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>阶段 2/3 主窗口行为回归：自动转换回填页数、标签页隔离、块移动、5 分钟撤销/重做。</summary>
public class UiParityTests
{
    private static void PumpUntil(Task task)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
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
            var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir };
            try
            {
                // 1) 非 PDF（.txt）添加即自动转换 PDF 并回填页数/方向/费用列。
                var textFile = Path.Combine(dir, "TEST-notes.txt");
                File.WriteAllText(textFile, "第一页内容\n\f第二页内容\n");
                PumpUntil(window.AddPathsAsync(new[] { textFile }));
                var row = Assert.Single(window.Files);
                Assert.True(row.PageCount is > 0, $"纯文本添加后应自动转换并回填页数；实际 PageCount={row.PageCountText}，来源={row.PageCountSourceText}");
                Assert.Contains("¥", row.CostText);
                Assert.NotEqual("—", row.CostText);

                // 2) 计费式/单页硬闸门：与 Python print 计价同口径。
                row.SetPrices(0.2m, 0.3m);
                row.AgentDuplex = "on";
                row.AgentDuplexMode = "long-edge";
                row.PageRange = "";
                row.CopiesText = "2";
                row.PageCountText = "7"; // 手填覆盖 → 7 页
                Assert.Equal("(3张×0.30+1张×0.20)×2份=¥2.20", row.CostText);
                row.PageCountText = "1";
                Assert.Equal("单面", row.DuplexDisplay);
                Assert.Equal("(1张×0.20)×2份=¥0.40", row.CostText);

                // 3) 标签页隔离 + 块移动。
                var firstTab = window.Tabs[0];
                var second = window.CreateAndActivateTab();
                Assert.Equal(2, window.Tabs.Count);
                Assert.NotSame(firstTab, second);
                Assert.Empty(window.Files);
                var textFile2 = Path.Combine(dir, "TEST-notes2.txt");
                File.WriteAllText(textFile2, "another page");
                PumpUntil(window.AddPathsAsync(new[] { textFile2 }));
                Assert.Single(window.Files);
                // 第二个标签页再加一份文件，验证块移动与逆操作都只在当前标签页内生效。
                var thirdFile = Path.Combine(dir, "TEST-notes3.txt");
                File.WriteAllText(thirdFile, "third page");
                PumpUntil(window.AddPathsAsync(new[] { thirdFile }));
                Assert.Equal(2, window.Files.Count);
                var firstLabel = window.Files[0].Label;
                window.FileList.SelectedItems.Clear();
                window.FileList.SelectedItems.Add(window.Files[1]);
                Assert.True(window.MoveSelectedBlock(-1));
                Assert.Equal(Path.GetFileName(thirdFile), window.Files[0].Label);
                Assert.Equal(firstLabel, window.Files[1].Label);

                // 4) 撤销/重做：撤销"添加 third"移出该行；撤销两次后剩 1 行；重做恢复。
                window.UndoFileOperation();
                Assert.Equal(firstLabel, Assert.Single(window.Files).Label);
                window.UndoFileOperation();
                Assert.Empty(window.Files);
                window.RedoFileOperation();
                Assert.Equal(firstLabel, Assert.Single(window.Files).Label);
                window.RedoFileOperation();
                Assert.Equal(2, window.Files.Count);

                // 5) 删除后撤销恢复。
                window.RemoveFileAt(0);
                Assert.Equal("TEST-notes3.txt", Assert.Single(window.Files).Label);
                window.UndoFileOperation();
                Assert.Equal(2, window.Files.Count);

                // 6) 切换回第一个标签页，数据不受第二页影响。
                window.ActivateTab(firstTab);
                Assert.Equal("TEST-notes.txt", Assert.Single(window.Files).Label);

                // 7) 封面/单面页多段（非仅首份首页）：从双面任务拆出单面封面任务，其余页保持原模式与份数。
                var coverRow = new FileRow(Path.Combine(dir, "TEST-cover.pdf")) { PageCountText = "5", SimplexPages = "1,3-4" };
                Assert.True(coverRow.FirstPageSimplex is false);
                var duplexJob = new PrintSprintJob
                {
                    Id = "TESTJOB", StagedPath = coverRow.Path, DisplayName = coverRow.Label, Copies = 2,
                    Mode = PrintSequenceMode.ManualDuplex, Pages = new[] { 1, 2, 3, 4, 5 },
                };
                var parts = window.SplitJobForSimplexPages(coverRow, null, duplexJob);
                Assert.Equal(2, parts.Count);
                Assert.Equal(PrintSequenceMode.Simplex, parts[0].Mode);
                Assert.Equal(new[] { 1, 3, 4 }, parts[0].Pages);
                Assert.Equal(2, parts[0].Copies);
                Assert.Equal(PrintSequenceMode.ManualDuplex, parts[1].Mode);
                Assert.Equal(new[] { 2, 5 }, parts[1].Pages);
                coverRow.SimplexPages = "1-5";
                var allSimplex = Assert.Single(window.SplitJobForSimplexPages(coverRow, null, duplexJob));
                Assert.Equal(PrintSequenceMode.Simplex, allSimplex.Mode);

                // 8) 表格版式 JSON 解析并进入转换选项（仅 Excel 行；空对象/非法 JSON 按未设置）。
                var xlsxRow = new FileRow(Path.Combine(dir, "TEST-book.xlsx"))
                {
                    AgentXlsxOptionsJson = "{\"paper_size\":\"A3\",\"orientation\":\"landscape\",\"fit\":\"sheet\",\"print_range\":\"active\",\"center_h\":true,\"header\":\"&D\",\"footer\":\"第 &P 页\",\"sheet\":\"汇总\"}",
                };
                var xlsxLayout = MainWindow.ParseXlsxLayout(xlsxRow);
                Assert.NotNull(xlsxLayout);
                Assert.Equal("A3", xlsxLayout!.PaperSize);
                Assert.Equal("landscape", xlsxLayout.Orientation);
                Assert.Equal("sheet", xlsxLayout.Fit);
                Assert.True(xlsxLayout.CenterH);
                Assert.Equal("汇总", xlsxLayout.Sheet);
                Assert.Equal(xlsxLayout, window.BuildConversionOptions(xlsxRow, null).XlsxLayout);
                xlsxRow.AgentXlsxOptionsJson = "{}";
                Assert.Null(MainWindow.ParseXlsxLayout(xlsxRow));
                xlsxRow.AgentXlsxOptionsJson = "not-json";
                Assert.Null(MainWindow.ParseXlsxLayout(xlsxRow));
            }
            finally
            {
                window.DisposeForSelfTest();
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }
    }

    [Fact]
    public void Main_window_auto_conversion_tabs_undo_and_pricing_work()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-ui-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            Exception? inner = null;
            try { RunScenario(dir, ref inner); }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            failure = inner;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "UI parity STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }
}
