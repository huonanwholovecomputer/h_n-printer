using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using Hn.Core.Duplex;
using Hn.Desktop.Batch;
using Hn.Desktop.Engine;
using Hn.Desktop.Themes;
using Hn.Engine.Client;

namespace Hn.Desktop.SelfTest;

/// <summary>
/// <c>--selftest</c> 无头断言（exit code 判死）。每条都对应一个 UI 块，不接受「看起来对」：
///   1) 窗口可构造 + 主题 token 可取到且深浅切换生效；
///   2) 文件列表增/排序/删；
///   3) 选项 → plan.duplex args（copies/first/secondRotate，secondRotate 直接和 Core 比）；
///   4) 真引擎：5 页双面 ⇒ sheetCount=3、两趟各 3 槽且第 2 趟纸索引逆序、文本非空；
///   5) 四个错误码 → 非空中文人话且保留原始 code；
///   6) 封面拆单：31 页 + 首页单面 ⇒ fromPages 的 filePlans > 1、sheetCount 来自引擎；
///   7) 日志 50 条环形上限；
///   8) 引擎缺失（构造参数指向不存在路径）⇒ 中文错误、无计划结果、不挂死、日志有记录。
/// </summary>
internal static class SelfTestRunner
{
    private const int Total = 8;

    public static async Task<int> RunAsync()
    {
        var index = 0;
        MainWindow? window = null;
        MainWindow? brokenWindow = null;

        void Pass(string name)
        {
            index++;
            Console.WriteLine($"SELFTEST PASS {index}/{Total} {name}");
        }

        try
        {
            // ---------- 1. 窗口 + 主题 token ----------
            const string themeName = "主题Token与窗口构造";
            try
            {
                window = new MainWindow();
            }
            catch (Exception exception)
            {
                throw new SelfTestFailure(themeName, "窗口构造抛异常：" + exception.Message);
            }

            var lightBrush = window.FindResource("WindowBackgroundBrush") as SolidColorBrush;
            Assert(lightBrush is not null, themeName, "Tokens 资源取不到：WindowBackgroundBrush 不是 SolidColorBrush");
            var lightColor = lightBrush!.Color;

            ThemeManager.ApplyDark(Application.Current, true);
            var darkBrush = window.FindResource("WindowBackgroundBrush") as SolidColorBrush;
            Assert(
                darkBrush is not null && darkBrush.Color != lightColor,
                themeName,
                "深色 token 未生效（窗口取到的 Brush 颜色没有变化）");

            ThemeManager.ApplyDark(Application.Current, false);
            var restoredBrush = window.FindResource("WindowBackgroundBrush") as SolidColorBrush;
            Assert(
                restoredBrush is not null && restoredBrush.Color == lightColor,
                themeName,
                "切回浅色后 token 没有恢复");

            Assert(window.StatusText.Length > 0, themeName, "状态栏初始文案为空");
            Pass(themeName);

            // ---------- 2. 文件列表增/排序/删 ----------
            const string listName = "文件列表增删排序";
            window.Files.Clear();
            window.Files.Add(new FileRow(@"D:\selftest\a.pdf"));
            window.Files.Add(new FileRow(@"D:\selftest\b.pdf"));
            Assert(window.Files.Count == 2, listName, $"程序化添加后行数={window.Files.Count}，期望 2");
            Assert(
                window.Files[0].Label == "a.pdf" && window.Files[1].Label == "b.pdf",
                listName,
                "添加后顺序不是 a.pdf, b.pdf");

            Assert(
                window.MoveUp(1) && window.Files[0].Label == "b.pdf" && window.Files[1].Label == "a.pdf",
                listName,
                "上移失败/顺序不对");
            Assert(
                window.MoveDown(0) && window.Files[0].Label == "a.pdf" && window.Files[1].Label == "b.pdf",
                listName,
                "下移失败/顺序不对");

            window.RemoveFileAt(1);
            Assert(
                window.Files.Count == 1 && window.Files[0].Label == "a.pdf",
                listName,
                "删除 1 行后计数/剩余行不对");
            Pass(listName);

            // ---------- 3. 选项 → args ----------
            const string argsName = "选项组装plan.duplex参数";
            window.Files.Clear();
            var five = new FileRow(@"D:\selftest\five.pdf") { PageCountText = "5", PageRange = "1-5" };
            var three = new FileRow(@"D:\selftest\three.pdf") { PageCountText = "3", PageRange = string.Empty };
            window.Files.Add(five);
            window.Files.Add(three);

            window.Options.Copies = 2;
            window.Options.CopiesInputValid = true;
            window.Options.First = BatchOptions.FirstOdd;
            window.Options.Binding = BatchOptions.BindShortEdge;
            window.Options.BatchDuplex = true;

            var request = window.BuildPlanRequest();
            var expectedRotate = ManualDuplexPlanner.RotateSecondFor(
                window.Options.SecondRotate180,
                BatchOptions.BindShortEdge);
            Assert(request.Copies == 2, argsName, $"request.copies={request.Copies}，期望 2");
            Assert(request.First == "odd", argsName, $"request.first={request.First}，期望 odd");
            Assert(request.Files is { Count: 2 }, argsName, $"request.files 条数={request.Files?.Count}，期望 2");
            Assert(
                request.Files!.All(spec => spec.SecondRotate == expectedRotate),
                argsName,
                "每份文件的 secondRotate 与 Core ManualDuplexPlanner.RotateSecondFor 算出的不一致");
            Assert(request.Files!.All(spec => spec.Pages.Count > 0), argsName, "存在空 pages 的文件规格");
            Assert(
                request.SecondRotate180 == window.Options.SecondRotate180,
                argsName,
                "secondRotate180 没有按默认值传递");
            Pass(argsName);

            // ---------- 4. 真引擎：5 页双面 ----------
            const string engineName = "真引擎5页双面两趟预演";
            window.Files.Clear();
            window.Options.Copies = 1;
            window.Options.First = BatchOptions.FirstOdd;
            window.Options.Binding = BatchOptions.BindLongEdge;
            window.Options.BatchDuplex = true;
            window.Files.Add(new FileRow(@"D:\selftest\five.pdf") { PageCountText = "5" });

            await window.RunPreviewAsync().ConfigureAwait(true);
            Assert(window.LastErrorText is null, engineName, "预演报错：" + window.LastErrorText);
            var plan = window.LastPlanResult;
            Assert(plan is not null, engineName, "引擎没有返回 plan.duplex 结果");
            Assert(plan!.SheetCount == 3, engineName, $"sheetCount={plan.SheetCount}，5 页双面期望 3");
            Assert(
                plan.FirstPass.Count == 3 && plan.SecondPass.Count == 3,
                engineName,
                $"两趟槽位数={plan.FirstPass.Count}/{plan.SecondPass.Count}，期望 3/3");

            var firstSheets = plan.FirstPass.Select(slot => slot.Sheet).ToList();
            var secondSheets = plan.SecondPass.Select(slot => slot.Sheet).ToList();
            secondSheets.Reverse();
            Assert(
                firstSheets.SequenceEqual(secondSheets),
                engineName,
                "第 2 趟的纸索引不是第 1 趟的逆序（引擎返回值）");
            Assert(
                !string.IsNullOrWhiteSpace(window.FirstPassText) && window.FirstPassText.Contains("第 1 趟"),
                engineName,
                "第 1 趟预演文本为空");
            Assert(
                !string.IsNullOrWhiteSpace(window.SecondPassText) && window.SecondPassText.Contains("第 2 趟"),
                engineName,
                "第 2 趟预演文本为空");
            Pass(engineName);

            // ---------- 5. 错误码 → 中文人话 ----------
            const string errorName = "错误码中文人话";
            var codes = new[]
            {
                EngineErrorCode.EngineNotFound,
                EngineErrorCode.EngineDied,
                EngineErrorCode.Timeout,
                EngineErrorCode.BadRequest,
            };
            foreach (var code in codes)
            {
                var text = UiErrorText.Describe(new EngineException(
                    code,
                    "raw diagnostic message",
                    code == EngineErrorCode.EngineDied ? "Traceback (most recent call last): boom" : null,
                    code == EngineErrorCode.EngineDied ? 1 : null));
                Assert(text.Contains(code, StringComparison.Ordinal), errorName, $"{code} 的人话没有保留原始 code");
                Assert(text.Any(IsChinese), errorName, $"{code} 的人话没有中文");
                Assert(text.Length > 10, errorName, $"{code} 的人话过短");
            }

            Pass(errorName);

            // ---------- 6. 封面拆单：31 页 + 首页单面 ----------
            const string fromPagesName = "封面拆单31页fromPages";
            var pages31 = Enumerable.Range(1, 31).ToList();
            var fromPagesRequest = new PlanDuplexRequest
            {
                FromPages = new FromPagesSpec
                {
                    Label = "cover31.pdf",
                    Pages = pages31,
                    Duplex = true,
                    SimplexPages = new List<int> { 1 },
                    SecondRotate = window.Options.SecondRotate180,
                },
                Copies = 1,
                First = "odd",
                ReverseSecond = true,
                SecondRotate180 = true,
            };

            var fromPagesResult = await window.Gateway.PlanAsync(fromPagesRequest).ConfigureAwait(true);
            Assert(
                fromPagesResult.FilePlans is { Count: > 1 },
                fromPagesName,
                $"fromPages.filePlans 条数={fromPagesResult.FilePlans?.Count}，期望 >1（封面拆单）");
            Assert(
                fromPagesResult.SheetCount == fromPagesResult.Sheets.Count,
                fromPagesName,
                "引擎 sheetCount 与 sheets 条数不一致");
            var coreSheetCount = ManualDuplexPlanner.CountSheets(pages31, new[] { 1 });
            Assert(
                fromPagesResult.SheetCount == coreSheetCount,
                fromPagesName,
                $"引擎 sheetCount={fromPagesResult.SheetCount} 与 Core CountSheets={coreSheetCount} 不一致");
            var flattenedPages = fromPagesResult.FilePlans!.SelectMany(filePlan => filePlan.Pages).ToList();
            Assert(
                flattenedPages.SequenceEqual(pages31),
                fromPagesName,
                "filePlans 展开后的页码与原始 31 页不一致");

            // UI 路径必须真的走 fromPages 入口
            window.Files.Clear();
            window.Files.Add(new FileRow(@"D:\selftest\cover31.pdf") { PageCountText = "31", FirstPageSimplex = true });
            window.Options.Copies = 1;
            window.Options.First = BatchOptions.FirstOdd;
            window.Options.Binding = BatchOptions.BindLongEdge;
            window.Options.BatchDuplex = true;

            await window.RunPreviewAsync().ConfigureAwait(true);
            Assert(window.LastErrorText is null, fromPagesName, "UI 预演报错：" + window.LastErrorText);
            Assert(
                window.LastPreviewMode == "fromPages+files",
                fromPagesName,
                $"UI 没有走 fromPages 入口（mode={window.LastPreviewMode}）");
            Assert(
                window.LastFromPagesResult?.FilePlans is { Count: > 1 },
                fromPagesName,
                "UI 的 fromPages 结果没有 filePlans");
            Assert(
                window.LastPlanResult?.SheetCount == window.LastFromPagesResult?.SheetCount,
                fromPagesName,
                "合并预演的 sheetCount 与 fromPages 结果不一致（必须来自引擎）");
            Pass(fromPagesName);

            // ---------- 7. 日志 50 条上限 ----------
            const string logName = "日志环形上限50条";
            for (var i = 0; i < 60; i++)
            {
                window.PushLog("selftest-log-" + i);
            }

            Assert(window.Logs.Count == 50, logName, $"日志条数={window.Logs.Count}，期望 50");
            Assert(
                window.Logs[^1].EndsWith("selftest-log-59", StringComparison.Ordinal),
                logName,
                "最新日志不是最后一条");
            Pass(logName);

            // ---------- 8. 引擎缺失：人话错误、不崩、不挂死 ----------
            const string missingName = "引擎缺失模拟";
            brokenWindow = new MainWindow(EngineGateway.CreateForMissingEngineForTest());
            brokenWindow.Files.Add(new FileRow(@"D:\selftest\missing.pdf") { PageCountText = "5", PageRange = "1-5" });

            var stopwatch = Stopwatch.StartNew();
            await brokenWindow.RunPreviewAsync().ConfigureAwait(true);
            stopwatch.Stop();

            Assert(
                stopwatch.Elapsed < TimeSpan.FromSeconds(30),
                missingName,
                $"疑似挂死：耗时 {stopwatch.Elapsed.TotalSeconds:0.0} 秒");
            Assert(brokenWindow.LastErrorText is not null, missingName, "引擎缺失没有产生错误文本");
            Assert(
                brokenWindow.LastErrorText!.Contains(EngineErrorCode.EngineNotFound, StringComparison.Ordinal),
                missingName,
                "错误文本没有保留 ENGINE_NOT_FOUND");
            Assert(brokenWindow.LastErrorText.Any(IsChinese), missingName, "错误文本没有中文人话");
            Assert(brokenWindow.LastPlanResult is null, missingName, "引擎缺失却出现了计划结果");
            Assert(
                brokenWindow.Logs.Any(line => line.Contains(EngineErrorCode.EngineNotFound, StringComparison.Ordinal)),
                missingName,
                "日志没有记录 ENGINE_NOT_FOUND");
            Assert(!string.IsNullOrWhiteSpace(brokenWindow.StatusText), missingName, "状态栏没有提示");
            Pass(missingName);

            return 0;
        }
        catch (SelfTestFailure failure)
        {
            Console.WriteLine($"SELFTEST FAIL {index + 1}/{Total} {failure.Name}: {failure.Message}");
            return 1;
        }
        catch (Exception exception)
        {
            Console.WriteLine($"SELFTEST FAIL {index + 1}/{Total} 未预期异常: {exception}");
            return 1;
        }
        finally
        {
            window?.DisposeForSelfTest();
            brokenWindow?.DisposeForSelfTest();
            try
            {
                Console.Out.Flush();
            }
            catch (Exception)
            {
                // ignore
            }
        }
    }

    private static bool IsChinese(char value) => value is >= '\u4E00' and <= '\u9FFF';

    private static void Assert(bool condition, string name, string reason)
    {
        if (!condition)
        {
            throw new SelfTestFailure(name, reason);
        }
    }
}

internal sealed class SelfTestFailure : Exception
{
    public SelfTestFailure(string name, string message) : base(message)
    {
        Name = name;
    }

    public string Name { get; }
}
