using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Hn.Core.Duplex;
using Hn.Desktop.Batch;
using Hn.Desktop.Diagnostics;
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
///   8) pdf.inspect 真页数 + 横向页提示；
///   9) pdf.inspect 失败可见（ENCRYPTED/CORRUPT）+ 手填覆盖；
///  10) pdf.inspect 缓存：同文件二次读命中、文件换内容后失效重解析（D2）；
///  11) dry-run：7 页双面两趟真渲成 PNG（7 个文件）+ manifest，旋转开关只影响第 2 趟产物字节；
///  12) 引擎缺失（构造参数指向不存在路径）⇒ 中文错误、无计划结果、不挂死、日志有记录；
///  13) 翻纸窗状态机（硬规矩 12）：按比例上锁、到点只放开、点击即冻结、跳过不判失败；
///  14) 翻纸窗控件语义：无默认按钮、订单号空行隐藏、关窗 = 跳过（等待态不算）、文案随状态走；
///  15) 攒批只读窗：空账本走真引擎 stack.inspect；映射不打印、状态人话、取走标记可见；
///  16) 攒批窗右栏：空配置走真引擎 queue.inspect；队列快照映射（批次/文件/页数/resume）；
///  17) 操作端（只读）：假 agent API 的连接状态、标签页/文件映射、断线人话；
///  18) 操作端写入口：未确认 / 本地校验不通过 ⇒ 0 个 HTTP 请求；
///  19) 操作端 files.update：op/params 正确、写后重新 tabs.get 读回并保持选中；
///  20) 操作端写失败（409 frozen/busy）：人话带错误码、表格回到原值（不留下已改的假象）；
///  21) 操作端 busy / 冻结：CanWrite=false、写按钮全部禁用并显示原因，空闲后恢复；
///  22) 操作端 files.remove / files.reorder：op/params 正确、顺序与行数重新读回。
/// </summary>
internal static class SelfTestRunner
{
    private const int Total = 22;

    public static async Task<int> RunAsync()
    {
        var index = 0;
        MainWindow? window = null;
        MainWindow? brokenWindow = null;
        PdfFixtures? fixtures = null;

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

            // ---------- 8. pdf.inspect 真页数 + 横向页 ----------
            const string inspectName = "pdf.inspect真页数横向页";
            fixtures = PdfFixtures.Create();
            window.Files.Clear();
            await window.AddPathsAsync(new[]
            {
                fixtures.OnePagePath,
                fixtures.SevenPagePath,
                fixtures.ThirtyOnePagePath,
            }).ConfigureAwait(true);

            Assert(window.Files.Count == 3, inspectName, $"添加 3 份 PDF 后行数={window.Files.Count}");
            var oneRow = window.Files.Single(row => row.Path == fixtures.OnePagePath);
            var sevenRow = window.Files.Single(row => row.Path == fixtures.SevenPagePath);
            var thirtyOneRow = window.Files.Single(row => row.Path == fixtures.ThirtyOnePagePath);
            Assert(oneRow.PagesFromInspect == 1, inspectName, $"1 页 PDF 引擎返回 pages={oneRow.PagesFromInspect}");
            Assert(sevenRow.PagesFromInspect == 7, inspectName, $"7 页 PDF 引擎返回 pages={sevenRow.PagesFromInspect}");
            Assert(thirtyOneRow.PagesFromInspect == 31, inspectName, $"31 页 PDF 引擎返回 pages={thirtyOneRow.PagesFromInspect}");
            Assert(
                oneRow.PageCount == 1 && sevenRow.PageCount == 7 && thirtyOneRow.PageCount == 31,
                inspectName,
                "引擎页数没有回填到「页数」列");
            Assert(
                !oneRow.PagesManualOverride && !sevenRow.PagesManualOverride && !thirtyOneRow.PagesManualOverride,
                inspectName,
                "引擎回填被错误标成手填");
            Assert(
                oneRow.PageCountText == "1" && thirtyOneRow.PageCountText == "31",
                inspectName,
                "页数列文本不是引擎页数");
            Assert(
                thirtyOneRow.PageCountSourceText.Contains("pdf.inspect", StringComparison.Ordinal),
                inspectName,
                "页数来源标注不是引擎 pdf.inspect");

            var directInspect = await window.Gateway.InspectPdfAsync(new[] { fixtures.ThirtyOnePagePath }).ConfigureAwait(true);
            var directThirtyOne = directInspect.Items.Single();
            Assert(
                directThirtyOne.Error is null && directThirtyOne.Pages == 31,
                inspectName,
                "引擎直查 31 页 PDF 失败：" + directThirtyOne.Error?.Message);
            Assert(
                thirtyOneRow.LandscapePages.SequenceEqual(directThirtyOne.LandscapePages),
                inspectName,
                "行内横向页号与引擎返回值不一致");
            Assert(
                directThirtyOne.LandscapePages.Count == 2,
                inspectName,
                $"引擎返回横向页数={directThirtyOne.LandscapePages.Count}，生成时是 2 页");
            Assert(
                thirtyOneRow.LandscapeHint.Contains("横向", StringComparison.Ordinal),
                inspectName,
                "横向页提示文案没有生成");
            foreach (var landscapePage in directThirtyOne.LandscapePages)
            {
                Assert(
                    thirtyOneRow.LandscapeHint.Contains(landscapePage.ToString(), StringComparison.Ordinal),
                    inspectName,
                    $"横向页 {landscapePage} 没有出现在提示里（只丢数字不算完成）");
            }

            Pass(inspectName);

            // ---------- 9. pdf.inspect 失败可见 + 手填覆盖 ----------
            const string inspectErrorName = "pdf.inspect错误可见与手填覆盖";
            await window.AddPathsAsync(new[] { fixtures.EncryptedPath, fixtures.CorruptPath }).ConfigureAwait(true);
            Assert(window.Files.Count == 5, inspectErrorName, $"追加 2 份坏样本后行数={window.Files.Count}");
            var encryptedRow = window.Files.Single(row => row.Path == fixtures.EncryptedPath);
            var corruptRow = window.Files.Single(row => row.Path == fixtures.CorruptPath);

            var directErrors = (await window.Gateway
                .InspectPdfAsync(new[] { fixtures.EncryptedPath, fixtures.CorruptPath })
                .ConfigureAwait(true)).Items;
            var directEncrypted = directErrors.Single(item =>
                string.Equals(item.Path, fixtures.EncryptedPath, StringComparison.OrdinalIgnoreCase));
            var directCorrupt = directErrors.Single(item =>
                string.Equals(item.Path, fixtures.CorruptPath, StringComparison.OrdinalIgnoreCase));

            Assert(
                encryptedRow.InspectErrorCode == directEncrypted.Error?.Code,
                inspectErrorName,
                $"加密行 code={encryptedRow.InspectErrorCode}，引擎={directEncrypted.Error?.Code}");
            Assert(
                corruptRow.InspectErrorCode == directCorrupt.Error?.Code,
                inspectErrorName,
                $"损坏行 code={corruptRow.InspectErrorCode}，引擎={directCorrupt.Error?.Code}");
            Assert(
                encryptedRow.InspectErrorCode == "ENCRYPTED" && corruptRow.InspectErrorCode == "CORRUPT",
                inspectErrorName,
                $"加密/损坏没有映射成 ENCRYPTED/CORRUPT（实得 {encryptedRow.InspectErrorCode}/{corruptRow.InspectErrorCode}）");
            Assert(
                encryptedRow.PageCount is null && corruptRow.PageCount is null,
                inspectErrorName,
                "失败行出现了页数（不许 0 或假数字）");
            Assert(
                encryptedRow.PageCountSourceText.Contains("读取失败", StringComparison.Ordinal)
                && corruptRow.PageCountSourceText.Contains("读取失败", StringComparison.Ordinal),
                inspectErrorName,
                "失败行的页数来源没有标「读取失败」");
            foreach (var row in new[] { encryptedRow, corruptRow })
            {
                var text = row.InspectErrorText;
                Assert(!string.IsNullOrWhiteSpace(text), inspectErrorName, "失败行没有行内错误文本");
                Assert(
                    text!.Contains(row.InspectErrorCode!, StringComparison.Ordinal),
                    inspectErrorName,
                    "行内错误没有保留原始 code");
                Assert(text.Any(IsChinese), inspectErrorName, "行内错误没有中文人话");
            }

            Assert(
                oneRow.PagesFromInspect == 1 && sevenRow.PagesFromInspect == 7 && thirtyOneRow.PagesFromInspect == 31,
                inspectErrorName,
                "坏样本影响了其它行的页数（item 级错误不应整批失败）");

            // 手填优先：用户改过的页数不能被后续 inspect 冲掉（引擎真值另存）
            sevenRow.PageCountText = "9";
            Assert(sevenRow.PagesManualOverride, inspectErrorName, "手填后 PagesManualOverride 没有置位");
            await window.InspectPdfPagesAsync(new[] { sevenRow }).ConfigureAwait(true);
            Assert(
                sevenRow.PageCountText == "9" && sevenRow.PageCount == 9,
                inspectErrorName,
                "手填页数被 inspect 覆盖了");
            Assert(sevenRow.PagesFromInspect == 7, inspectErrorName, "引擎实际返回值没有保留（应只影响显示）");
            Assert(
                sevenRow.PageCountSourceText.Contains("手填", StringComparison.Ordinal),
                inspectErrorName,
                "页数来源没标「手填（覆盖引擎）」");

            Pass(inspectErrorName);

            // ---------- 11. pdf.inspect 缓存：命中不重解析、文件变了必失效 ----------
            const string cacheName = "pdf.inspect缓存命中与失效";
            var cacheProbe = Path.Combine(fixtures.DirectoryPath, "cache copy.pdf");
            File.Copy(fixtures.OnePagePath, cacheProbe, overwrite: true);

            var hitsBefore = window.Gateway.InspectCacheHits;
            var firstRead = (await window.Gateway.InspectPdfAsync(new[] { cacheProbe }).ConfigureAwait(true)).Items[0];
            Assert(firstRead.Pages == 1, cacheName, $"首读页数={firstRead.Pages?.ToString() ?? "null"}（期望 1）");
            Assert(window.Gateway.InspectCacheHits == hitsBefore, cacheName, "首读不应命中缓存");

            var secondRead = (await window.Gateway.InspectPdfAsync(new[] { cacheProbe }).ConfigureAwait(true)).Items[0];
            Assert(secondRead.Pages == 1, cacheName, $"缓存读页数={secondRead.Pages?.ToString() ?? "null"}");
            Assert(
                window.Gateway.InspectCacheHits == hitsBefore + 1,
                cacheName,
                $"同文件第二次读没有命中缓存（命中数 {window.Gateway.InspectCacheHits}，期望 {hitsBefore + 1}）");

            // 换内容（1 页 → 7 页，长度与 mtime 都变）⇒ 键变了，必须重新解析而不是喂旧页数
            File.Copy(fixtures.SevenPagePath, cacheProbe, overwrite: true);
            var thirdRead = (await window.Gateway.InspectPdfAsync(new[] { cacheProbe }).ConfigureAwait(true)).Items[0];
            Assert(
                thirdRead.Pages == 7,
                cacheName,
                $"文件变了仍返回 {thirdRead.Pages?.ToString() ?? "null"} 页（缓存没失效）");
            Assert(
                window.Gateway.InspectCacheHits == hitsBefore + 1,
                cacheName,
                "文件变了的读取不应命中缓存");
            Assert(window.Gateway.InspectCacheCount > 0, cacheName, "缓存条目数为 0（从没写进去）");
            Pass(cacheName);

            // ---------- 12. dry-run：两趟真渲成 PNG + 清单（不打印） ----------
            const string dryRunName = "dry-run两趟产物与清单";
            var dryRootA = Path.Combine(fixtures.DirectoryPath, "dryrun-rotate-on");
            var dryRootB = Path.Combine(fixtures.DirectoryPath, "dryrun-rotate-off");
            var rotatedRun = await DryRunCommand.ExecuteAsync(
                window.Gateway,
                fixtures.SevenPagePath,
                dryRootA,
                "1-7",
                copies: 1,
                first: "odd",
                reverseSecond: true,
                secondRotate180: true,
                dpi: 72).ConfigureAwait(true);
            var uprightRun = await DryRunCommand.ExecuteAsync(
                window.Gateway,
                fixtures.SevenPagePath,
                dryRootB,
                "1-7",
                copies: 1,
                first: "odd",
                reverseSecond: true,
                secondRotate180: false,
                dpi: 72).ConfigureAwait(true);

            Assert(rotatedRun.SheetCount == 4, dryRunName, $"7 页双面张数={rotatedRun.SheetCount}（期望 4）");
            Assert(rotatedRun.Slots.Count == 8, dryRunName, $"槽位={rotatedRun.Slots.Count}（两趟各 4）");
            Assert(rotatedRun.RenderedFiles == 7, dryRunName, $"产物={rotatedRun.RenderedFiles}（期望 7：末尾空白面不出图）");
            Assert(!rotatedRun.PrintAttempted, dryRunName, "dry-run 标记了 PrintAttempted=true");
            Assert(
                File.Exists(Path.Combine(dryRootA, "manifest.json")),
                dryRunName,
                "manifest.json 没写出来");
            Assert(
                rotatedRun.Slots.Where(slot => slot.Pass == 2 && slot.File is not null).All(slot => slot.Rotated),
                dryRunName,
                "第 2 趟槽位没有全部带 rot");
            Assert(
                uprightRun.Slots.Where(slot => slot.Pass == 2 && slot.File is not null).All(slot => !slot.Rotated),
                dryRunName,
                "关闭 secondRotate180 后第 2 趟仍标 rot");

            foreach (var slot in rotatedRun.Slots.Where(slot => slot.File is not null))
            {
                var relative = slot.File!.Replace('/', Path.DirectorySeparatorChar);
                var bytesOn = File.ReadAllBytes(Path.Combine(dryRootA, relative));
                var bytesOff = File.ReadAllBytes(Path.Combine(dryRootB, relative));
                var same = bytesOn.AsSpan().SequenceEqual(bytesOff);
                var expectSame = slot.Pass == 1 || !slot.Rotated;
                Assert(
                    same == expectSame,
                    dryRunName,
                    $"pass={slot.Pass} sheet={slot.Sheet} page={slot.Page} rot={slot.Rotated} "
                    + $"字节{(same ? "相同" : "不同")}，期望{(expectSame ? "相同" : "不同")}");
            }

            Pass(dryRunName);

            // ---------- 13. 引擎缺失：人话错误、不崩、不挂死 ----------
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

            // ---------- 13. 翻纸窗状态机（硬规矩 12，假时钟） ----------
            const string flipName = "翻纸窗状态机放行比例";
            double fakeNow = 0.0;
            var simulator = new Hn.Desktop.Interaction.FlipSimulatorWindow(() => fakeNow, autoTick: false);

            // 40s × 60% + 5s = 29s 才允许按
            Assert(!simulator.ContinueEnabled, flipName, "批次一开始按钮就是亮的（没有按比例上锁）");
            Assert(
                simulator.CountdownText.Contains("放行比例 60%", StringComparison.Ordinal)
                && simulator.CountdownText.Contains("00:29", StringComparison.Ordinal),
                flipName,
                $"锁着时没有交代为什么/还要多久：{simulator.CountdownText}");

            fakeNow = 9.0;
            simulator.Refresh();
            Assert(!simulator.ContinueEnabled, flipName, "第 1 趟 9 秒时按钮已亮（现场误触就是这么来的）");
            Assert(!simulator.ClickContinue(), flipName, "锁着时点击被当成第 1 趟结束");
            Assert(
                simulator.Session.Mode == Hn.Core.Interaction.DuplexSessionMode.Pass1,
                flipName,
                $"锁着时点击改变了状态：{simulator.Session.Mode}");

            fakeNow = 28.9;
            simulator.Refresh();
            Assert(!simulator.ContinueEnabled, flipName, "差 0.1 秒就提前松手了");

            fakeNow = 29.0;
            simulator.Refresh();
            Assert(simulator.ContinueEnabled, flipName, "到放行点按钮没有解锁");
            Assert(
                simulator.Session.Mode == Hn.Core.Interaction.DuplexSessionMode.Pass1,
                flipName,
                "到点自己发了第 2 趟（只许放开按钮）");
            Assert(simulator.ClickContinue(), flipName, "放开后点击没有进入第 2 趟");
            Assert(
                simulator.Session.Mode == Hn.Core.Interaction.DuplexSessionMode.Pass2,
                flipName,
                $"点击后状态={simulator.Session.Mode}（期望 Pass2）");
            Assert(
                Math.Abs(simulator.Session.Pass1FinalSeconds - 29.0) < 1e-9,
                flipName,
                $"冻结值={simulator.Session.Pass1FinalSeconds}（期望点击那一刻 29.0）");

            var skipped = new Hn.Desktop.Interaction.FlipSimulatorWindow(() => fakeNow, autoTick: false);
            skipped.ClickSkip();
            Assert(
                skipped.Session.Mode == Hn.Core.Interaction.DuplexSessionMode.Skipped,
                flipName,
                $"跳过后状态={skipped.Session.Mode}");
            Assert(!skipped.ContinueEnabled, flipName, "跳过后按钮仍可点");
            Pass(flipName);

            // ---------- 14. 翻纸窗控件语义（焦点 / 订单号 / 关窗） ----------
            const string flipWindowName = "翻纸窗控件语义";
            double windowNow = 0.0;
            var flipWindow = new Hn.Desktop.Interaction.FlipSimulatorWindow(() => windowNow, autoTick: false);

            Assert(
                !flipWindow.ContinueButton.IsDefault && !flipWindow.SkipButton.IsDefault,
                flipWindowName,
                "按钮被设成了默认按钮：回车/空格会替操作员做决定（2026-11-16 现场）");
            Assert(flipWindow.StatusBlock.Focusable, flipWindowName, "状态文本不可聚焦，窗口焦点无处可放");

            flipWindow.SetOrderNumber("HN20261212-0002");
            Assert(
                flipWindow.OrderBlock.Visibility == Visibility.Visible
                && flipWindow.OrderBlock.Text.Contains("HN20261212-0002", StringComparison.Ordinal),
                flipWindowName,
                $"订单号没有显示：{flipWindow.OrderBlock.Text}");
            flipWindow.SetOrderNumber("   ");
            Assert(
                flipWindow.OrderBlock.Visibility == Visibility.Collapsed
                && flipWindow.OrderBlock.Text.Length == 0,
                flipWindowName,
                "空订单号仍留了「订单号：」空壳");

            Assert(
                flipWindow.StatusBlock.Text.Contains("正在送第 1 趟", StringComparison.Ordinal),
                flipWindowName,
                $"第 1 趟状态文案不对：{flipWindow.StatusBlock.Text}");
            Assert(
                flipWindow.SkipButton.Content?.ToString() == "⏭ 跳过本任务",
                flipWindowName,
                $"第 1 趟跳过按钮文案不对：{flipWindow.SkipButton.Content}");

            windowNow = 29.0;
            flipWindow.Refresh();
            Assert(flipWindow.ClickContinue(), flipWindowName, "放行后点击没有进入第 2 趟");
            Assert(
                flipWindow.StatusBlock.Text.Contains("正在打印第 2 趟", StringComparison.Ordinal),
                flipWindowName,
                $"第 2 趟状态文案不对：{flipWindow.StatusBlock.Text}");
            Assert(!flipWindow.SkipButton.IsEnabled, flipWindowName, "第 2 趟打印中「跳过」仍可点");

            var closing = new Hn.Desktop.Interaction.FlipSimulatorWindow(() => windowNow, autoTick: false);
            closing.CloseFromOperator();
            Assert(
                closing.Session.Mode == Hn.Core.Interaction.DuplexSessionMode.Skipped,
                flipWindowName,
                $"第 1 趟中关窗没有记跳过：{closing.Session.Mode}");

            var waitingClose = new Hn.Desktop.Interaction.FlipSimulatorWindow(() => windowNow, autoTick: false);
            waitingClose.Session.AnnounceWaiting(40.0, 0.6, 5.0);
            waitingClose.Refresh();
            waitingClose.CloseFromOperator();
            Assert(
                waitingClose.Session.Mode == Hn.Core.Interaction.DuplexSessionMode.Waiting,
                flipWindowName,
                $"等待态关窗被误判成跳过：{waitingClose.Session.Mode}");
            Pass(flipWindowName);

            // ---------- 15. 攒批只读窗（空账本走真引擎 + 映射） ----------
            const string stackName = "攒批只读窗空态与映射";
            var emptyRoot = Path.Combine(
                Path.GetTempPath(), "hn-selftest-stack-" + Guid.NewGuid().ToString("N"));
            var stackWindow = new Hn.Desktop.Interaction.StackWindow(window.Gateway);
            await stackWindow.RefreshAsync(emptyRoot).ConfigureAwait(true);
            Assert(!stackWindow.HasBatch, stackName, "不存在的批次根却 hasBatch=true");
            Assert(stackWindow.EntryCount == 0, stackName, $"空账本却有 {stackWindow.EntryCount} 单");
            Assert(
                stackWindow.SummaryText.Contains("没有待第 2 趟", StringComparison.Ordinal),
                stackName,
                $"空账本文案不对：{stackWindow.SummaryText}");

            var synthetic = Hn.Desktop.Interaction.InteractionSamples.Stack();

            stackWindow.ApplyResult(synthetic);
            Assert(stackWindow.EntryCount == 2, stackName, $"映射后单数={stackWindow.EntryCount}（期望 2）");
            Assert(
                stackWindow.SummaryText.Contains("批次 selftest", StringComparison.Ordinal)
                && stackWindow.SummaryText.Contains("在叠 3 张", StringComparison.Ordinal),
                stackName,
                $"汇总文案不对：{stackWindow.SummaryText}");
            Assert(
                stackWindow.Entries[0].StateText == "第 1 趟已完成",
                stackName,
                $"状态没有人话：{stackWindow.Entries[0].StateText}");
            stackWindow.SelectEntry(1);
            Assert(
                stackWindow.Plans.Count == 1
                && stackWindow.Plans[0].SecondText.Contains("已取走", StringComparison.Ordinal),
                stackName,
                $"取走标记没有显示：{(stackWindow.Plans.Count > 0 ? stackWindow.Plans[0].SecondText : "<无计划>")}");
            Pass(stackName);

            // ---------- 16. 攒批窗右栏：打印队列（空配置走真引擎 + 映射） ----------
            const string queueName = "攒批窗打印队列只读";
            var missingConfig = Path.Combine(
                Path.GetTempPath(), "hn-selftest-config-" + Guid.NewGuid().ToString("N") + ".json");
            await stackWindow.RefreshAsync(emptyRoot, missingConfig).ConfigureAwait(true);
            Assert(
                stackWindow.QueueResult is { Exists: false },
                queueName,
                "不存在的配置文件却返回 exists=true");
            Assert(
                stackWindow.QueueSummary.Contains("没有找到配置文件", StringComparison.Ordinal),
                queueName,
                $"缺配置文件文案不对：{stackWindow.QueueSummary}");

            var queueResult = Hn.Desktop.Interaction.InteractionSamples.Queue();
            stackWindow.ApplyQueueResult(queueResult);
            Assert(stackWindow.QueueCount == 2, queueName, $"队列行数={stackWindow.QueueCount}（期望 2）");
            Assert(
                stackWindow.QueueSummary.Contains("2 个批次", StringComparison.Ordinal)
                && stackWindow.QueueSummary.Contains("3 个文件", StringComparison.Ordinal),
                queueName,
                $"队列汇总不对：{stackWindow.QueueSummary}");
            Assert(
                stackWindow.QueueItems[0].StatusText.Contains("继续队列", StringComparison.Ordinal),
                queueName,
                $"resume 批次没有提示人工继续：{stackWindow.QueueItems[0].StatusText}");
            Assert(
                stackWindow.QueueItems[1].StatusText.Contains("前面打完自动接上", StringComparison.Ordinal),
                queueName,
                $"非 resume 批次文案不对：{stackWindow.QueueItems[1].StatusText}");
            Pass(queueName);

            // ---------- 17. 操作端（只读）：假 agent API ----------
            const string agentName = "操作端只读连接与标签页";
            using (var agentClient = new Hn.Agent.Client.AgentClient(
                       new Hn.Agent.Client.AgentClientOptions
                       {
                           BaseUrl = "http://127.0.0.1:10056",
                           Token = new string('a', 64),
                           RequestTimeout = TimeSpan.FromSeconds(5),
                       },
                       new AgentStubHandler()))
            {
                var agentWindow = new Hn.Desktop.Agent.AgentWindow(agentClient);
                await agentWindow.RefreshAsync().ConfigureAwait(true);
                Assert(agentWindow.Connected, agentName, $"假 agent API 没连上：{agentWindow.LastError}");
                Assert(agentWindow.Tabs.Count == 1, agentName, $"标签页数={agentWindow.Tabs.Count}（期望 1）");
                Assert(
                    agentWindow.HeaderText.Contains("已连接", StringComparison.Ordinal)
                    && agentWindow.HeaderText.Contains("空闲", StringComparison.Ordinal),
                    agentName,
                    $"连接头文案不对：{agentWindow.HeaderText}");

                await agentWindow.SelectTabAtAsync(0).ConfigureAwait(true);
                Assert(agentWindow.Jobs.Count == 2, agentName, $"文件数={agentWindow.Jobs.Count}（期望 2）");
                Assert(agentWindow.Jobs[1].Name == "b.pdf", agentName, "第 2 个文件名不对");
                Assert(
                    agentWindow.SelectedTab is { Tab: "a" },
                    agentName,
                    $"选中页不对：{agentWindow.SelectedTab?.Tab}");
            }

            using (var deadClient = new Hn.Agent.Client.AgentClient(
                       new Hn.Agent.Client.AgentClientOptions
                       {
                           BaseUrl = "http://127.0.0.1:10056",
                           Token = new string('a', 64),
                           RequestTimeout = TimeSpan.FromSeconds(2),
                       },
                       new AgentDeadHandler()))
            {
                var deadWindow = new Hn.Desktop.Agent.AgentWindow(deadClient);
                await deadWindow.RefreshAsync().ConfigureAwait(true);
                Assert(!deadWindow.Connected, agentName, "连接失败却显示已连接");
                Assert(
                    deadWindow.LastError is not null
                    && deadWindow.LastError.Contains(Hn.Agent.Client.AgentErrorCodes.NotRunning, StringComparison.Ordinal),
                    agentName,
                    $"断线错误码不对：{deadWindow.LastError}");
                Assert(
                    deadWindow.HeaderText.Contains("主程序未运行", StringComparison.Ordinal),
                    agentName,
                    $"断线文案不对：{deadWindow.HeaderText}");
            }

            Pass(agentName);

            // ---------- 18. 操作端写入口：未确认 / 本地校验不通过 ⇒ 0 请求 ----------
            const string agentGuardName = "操作端写入口未确认不发请求";
            var guardStub = new AgentStubHandler();
            using (var guardClient = NewAgentClient(guardStub))
            {
                var guardWindow = new Hn.Desktop.Agent.AgentWindow(guardClient);
                await guardWindow.RefreshAsync().ConfigureAwait(true);
                await guardWindow.SelectTabAtAsync(0).ConfigureAwait(true);
                Assert(
                    guardWindow.CanWrite,
                    agentGuardName,
                    "空闲且未冻结却 CanWrite=false：" + guardWindow.WriteHintText);
                guardStub.Requests.Clear();

                var appliedUnconfirmed = await guardWindow
                    .ApplyFileEditAsync(0, 3, "1-2", confirmed: false).ConfigureAwait(true);
                var removedUnconfirmed = await guardWindow
                    .RemoveFileAsync(0, confirmed: false).ConfigureAwait(true);
                var movedUnconfirmed = await guardWindow
                    .MoveFileAsync(0, 1, confirmed: false).ConfigureAwait(true);
                Assert(
                    !appliedUnconfirmed && !removedUnconfirmed && !movedUnconfirmed,
                    agentGuardName,
                    "confirmed=false 的写动作返回了 true");
                Assert(
                    guardStub.RequestCount == 0,
                    agentGuardName,
                    $"未确认仍给主程序发了 {guardStub.RequestCount} 个请求");

                var badCopies = await guardWindow
                    .ApplyFileEditAsync(0, 0, string.Empty, confirmed: true).ConfigureAwait(true);
                var badRange = await guardWindow
                    .ApplyFileEditAsync(0, 1, "1-3;5", confirmed: true).ConfigureAwait(true);
                Assert(
                    !badCopies && !badRange,
                    agentGuardName,
                    "份数/页码明显非法的输入却返回 true");
                Assert(
                    guardStub.RequestCount == 0,
                    agentGuardName,
                    $"本地校验不通过仍给主程序发了 {guardStub.RequestCount} 个请求");
                Assert(
                    guardWindow.LastWriteError is not null
                    && guardWindow.LastWriteError.Contains("invalid", StringComparison.Ordinal)
                    && guardWindow.LastWriteError.Any(IsChinese),
                    agentGuardName,
                    $"本地校验的错误文案不对：{guardWindow.LastWriteError}");
                Assert(guardWindow.WriteErrorVisible, agentGuardName, "本地校验失败没有显示错误条");
            }

            Pass(agentGuardName);

            // ---------- 19. 操作端 files.update：op/params、读回与保持选中 ----------
            const string agentEditName = "操作端修改份数页码写回";
            var editStub = new AgentStubHandler();
            using (var editClient = NewAgentClient(editStub))
            {
                var editWindow = new Hn.Desktop.Agent.AgentWindow(editClient);
                await editWindow.RefreshAsync().ConfigureAwait(true);
                await editWindow.SelectTabAtAsync(0).ConfigureAwait(true);
                editStub.Requests.Clear();

                var applied = await editWindow
                    .ApplyFileEditAsync(1, 3, "1-2", confirmed: true).ConfigureAwait(true);
                Assert(applied, agentEditName, "合法的 files.update 没有成功：" + editWindow.LastWriteError);
                Assert(
                    editWindow.LastWriteError is null,
                    agentEditName,
                    "写成功后 LastWriteError 不是空：" + editWindow.LastWriteError);

                var updateRequests = editStub.Requests
                    .Where(request => request.Op == "files.update")
                    .ToList();
                Assert(
                    updateRequests.Count == 1,
                    agentEditName,
                    $"files.update 请求数={updateRequests.Count}（期望 1）");
                var updateParams = updateRequests[0].Params;
                Assert(
                    updateParams.GetProperty("tab").GetString() == "a"
                    && updateParams.GetProperty("index").GetInt32() == 1
                    && updateParams.GetProperty("copies").GetInt32() == 3
                    && updateParams.GetProperty("page_range").GetString() == "1-2",
                    agentEditName,
                    "files.update 的 params 不对：" + updateParams.GetRawText());
                Assert(
                    editStub.Requests.Any(request => request.Op == "tabs.get"),
                    agentEditName,
                    "写成功后没有重新 tabs.get 读回");
                Assert(
                    editWindow.Jobs.Count == 2
                    && editWindow.Jobs[1].Name == "b.pdf"
                    && editWindow.Jobs[1].Copies == 3
                    && editWindow.Jobs[1].PageRange == "1-2",
                    agentEditName,
                    "表格没有读回新值：" + DescribeAgentJobs(editWindow));
                Assert(
                    editWindow.SelectedJob?.Name == "b.pdf",
                    agentEditName,
                    "写成功后没有保持选中同一份文件");
            }

            Pass(agentEditName);

            // ---------- 20. 写失败（409 frozen/busy）：人话带码 + 表格回滚 ----------
            const string agentRollbackName = "操作端写失败409回滚显示";
            var failStub = new AgentStubHandler();
            using (var failClient = NewAgentClient(failStub))
            {
                var failWindow = new Hn.Desktop.Agent.AgentWindow(failClient);
                await failWindow.RefreshAsync().ConfigureAwait(true);
                await failWindow.SelectTabAtAsync(0).ConfigureAwait(true);

                failStub.WriteFailureCode = "frozen";
                failStub.WriteFailureStatus = 409;
                failStub.Requests.Clear();
                var frozenApplied = await failWindow
                    .ApplyFileEditAsync(0, 5, "1-3", confirmed: true).ConfigureAwait(true);
                Assert(!frozenApplied, agentRollbackName, "主程序回 409 frozen 却返回 true");
                Assert(
                    failWindow.LastWriteError is not null
                    && failWindow.LastWriteError.Contains("frozen", StringComparison.Ordinal)
                    && failWindow.LastWriteError.Any(IsChinese),
                    agentRollbackName,
                    $"frozen 的错误不是带码人话：{failWindow.LastWriteError}");
                Assert(failWindow.WriteErrorVisible, agentRollbackName, "写失败没有显示错误条");
                Assert(
                    failStub.Requests.Any(request => request.Op == "tabs.get"),
                    agentRollbackName,
                    "写失败后没有重新 tabs.get 读回");
                Assert(
                    failWindow.Jobs[0].Copies == 1 && failWindow.Jobs[0].PageRange.Length == 0,
                    agentRollbackName,
                    "失败后表格没有回到原值：" + DescribeAgentJobs(failWindow));

                failStub.WriteFailureCode = "busy";
                failStub.Requests.Clear();
                var busyApplied = await failWindow
                    .ApplyFileEditAsync(0, 5, string.Empty, confirmed: true).ConfigureAwait(true);
                Assert(!busyApplied, agentRollbackName, "主程序回 409 busy 却返回 true");
                Assert(
                    failWindow.LastWriteError is not null
                    && failWindow.LastWriteError.Contains("busy", StringComparison.Ordinal)
                    && failWindow.LastWriteError.Any(IsChinese),
                    agentRollbackName,
                    $"busy 的错误不是带码人话：{failWindow.LastWriteError}");
            }

            Pass(agentRollbackName);

            // ---------- 21. busy / 冻结：CanWrite=false、写按钮全禁用 ----------
            const string agentBusyName = "操作端busy冻结禁用写按钮";
            var busyStub = new AgentStubHandler { Busy = true };
            using (var busyClient = NewAgentClient(busyStub))
            {
                var busyWindow = new Hn.Desktop.Agent.AgentWindow(busyClient);
                await busyWindow.RefreshAsync().ConfigureAwait(true);
                await busyWindow.SelectTabAtAsync(0).ConfigureAwait(true);
                Assert(!busyWindow.CanWrite, agentBusyName, "status.busy=true 时 CanWrite 仍为 true");
                Assert(!busyWindow.WriteButtonsEnabled, agentBusyName, "busy 时写按钮没有全部禁用");
                Assert(
                    busyWindow.WriteHintText.Contains("忙", StringComparison.Ordinal),
                    agentBusyName,
                    $"busy 时没有显示原因：{busyWindow.WriteHintText}");

                busyStub.Requests.Clear();
                var refused = await busyWindow
                    .ApplyFileEditAsync(0, 2, string.Empty, confirmed: true).ConfigureAwait(true);
                Assert(!refused, agentBusyName, "busy 时写动作返回了 true");
                Assert(
                    busyStub.RequestCount == 0,
                    agentBusyName,
                    $"busy 时仍给主程序发了 {busyStub.RequestCount} 个请求");

                busyStub.Busy = false;
                await busyWindow.RefreshAsync().ConfigureAwait(true);
                Assert(
                    busyWindow.CanWrite,
                    agentBusyName,
                    "主程序空闲且未冻结，CanWrite 没有恢复：" + busyWindow.WriteHintText);
                Assert(busyWindow.WriteButtonsEnabled, agentBusyName, "空闲后写按钮没有恢复");

                busyStub.FrozenTab = true;
                await busyWindow.RefreshAsync().ConfigureAwait(true);
                Assert(!busyWindow.CanWrite, agentBusyName, "标签页冻结时 CanWrite 仍为 true");
                Assert(!busyWindow.WriteButtonsEnabled, agentBusyName, "标签页冻结时写按钮没有全部禁用");
                Assert(
                    busyWindow.WriteHintText.Contains("冻结", StringComparison.Ordinal),
                    agentBusyName,
                    $"冻结时没有显示原因：{busyWindow.WriteHintText}");
            }

            Pass(agentBusyName);

            // ---------- 22. files.remove / files.reorder 的 op/params 与刷新 ----------
            const string agentOrderName = "操作端删除与排序参数";
            var orderStub = new AgentStubHandler();
            using (var orderClient = NewAgentClient(orderStub))
            {
                var orderWindow = new Hn.Desktop.Agent.AgentWindow(orderClient);
                await orderWindow.RefreshAsync().ConfigureAwait(true);
                await orderWindow.SelectTabAtAsync(0).ConfigureAwait(true);

                orderStub.Requests.Clear();
                var movedUp = await orderWindow
                    .MoveFileAsync(1, -1, confirmed: true).ConfigureAwait(true);
                Assert(movedUp, agentOrderName, "上移失败：" + orderWindow.LastWriteError);
                var reorderRequests = orderStub.Requests
                    .Where(request => request.Op == "files.reorder")
                    .ToList();
                Assert(
                    reorderRequests.Count == 1,
                    agentOrderName,
                    $"files.reorder 请求数={reorderRequests.Count}（期望 1）");
                var moveParams = reorderRequests[0].Params;
                Assert(
                    moveParams.GetProperty("tab").GetString() == "a"
                    && moveParams.GetProperty("index").GetInt32() == 1
                    && moveParams.GetProperty("delta").GetInt32() == -1
                    && !moveParams.TryGetProperty("position", out _),
                    agentOrderName,
                    "上移的 params 不对：" + moveParams.GetRawText());
                Assert(
                    orderWindow.Jobs.Select(job => job.Name).SequenceEqual(new[] { "b.pdf", "a.pdf" }),
                    agentOrderName,
                    "上移后没有读回新顺序：" + DescribeAgentJobs(orderWindow));

                orderStub.Requests.Clear();
                var movedTop = await orderWindow
                    .MoveFileAsync(1, Hn.Desktop.Agent.AgentWindow.MoveToTopDelta, confirmed: true)
                    .ConfigureAwait(true);
                Assert(movedTop, agentOrderName, "置顶失败：" + orderWindow.LastWriteError);
                var topRequest = orderStub.Requests.Single(request => request.Op == "files.reorder");
                Assert(
                    topRequest.Params.GetProperty("position").GetString() == "top"
                    && !topRequest.Params.TryGetProperty("delta", out _),
                    agentOrderName,
                    "置顶应该改发 position=top：" + topRequest.Params.GetRawText());
                Assert(
                    orderWindow.Jobs.Select(job => job.Name).SequenceEqual(new[] { "a.pdf", "b.pdf" }),
                    agentOrderName,
                    "置顶后没有读回新顺序：" + DescribeAgentJobs(orderWindow));

                orderStub.Requests.Clear();
                var removed = await orderWindow
                    .RemoveFileAsync(1, confirmed: true).ConfigureAwait(true);
                Assert(removed, agentOrderName, "删除失败：" + orderWindow.LastWriteError);
                var removeRequest = orderStub.Requests.Single(request => request.Op == "files.remove");
                Assert(
                    removeRequest.Params.GetProperty("tab").GetString() == "a"
                    && removeRequest.Params.GetProperty("index").GetInt32() == 1,
                    agentOrderName,
                    "删除的 params 不对：" + removeRequest.Params.GetRawText());
                Assert(
                    orderWindow.Jobs.Count == 1 && orderWindow.Jobs[0].Name == "a.pdf",
                    agentOrderName,
                    "删除后表格没有读回：" + DescribeAgentJobs(orderWindow));
            }

            Pass(agentOrderName);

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
            fixtures?.Dispose();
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

    private static Hn.Agent.Client.AgentClient NewAgentClient(HttpMessageHandler handler) =>
        new(
            new Hn.Agent.Client.AgentClientOptions
            {
                BaseUrl = "http://127.0.0.1:10056",
                Token = new string('a', 64),
                RequestTimeout = TimeSpan.FromSeconds(5),
            },
            handler);

    private static string DescribeAgentJobs(Hn.Desktop.Agent.AgentWindow window) =>
        string.Join(
            "; ",
            window.Jobs.Select(job => $"{job.Index}:{job.Name}/x{job.Copies}/[{job.PageRange}]"));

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

/// <summary>假 agent API 记录的一次请求（op + params），供自检断言 op 名与参数。</summary>
internal sealed record AgentStubRequest(string Op, JsonElement Params);

/// <summary>
/// 自检用假 agent API（不连真实主程序、不出纸）。
///
/// 除了只读的 status / tabs.list / tabs.get，这里维护一个很小的内存模型：
/// files.update / files.remove / files.reorder **真改**假数据，随后的 tabs.get 读回改后的值
/// （断言「写后重新读回」）；<see cref="WriteFailureCode"/> 让写动作回 409（frozen/busy），
/// <see cref="Busy"/> / <see cref="FrozenTab"/> 控制 status / 标签页的禁用条件。
/// </summary>
internal sealed class AgentStubHandler : HttpMessageHandler
{
    private sealed class StubJob
    {
        public StubJob(int index, string name, string path, int pageCount, string duplex, double cost)
        {
            Index = index;
            Name = name;
            Path = path;
            PageCount = pageCount;
            Duplex = duplex;
            Cost = cost;
        }

        public int Index { get; set; }

        public string Name { get; }

        public string Path { get; }

        public int PageCount { get; }

        public string Duplex { get; }

        public double Cost { get; }

        public int Copies { get; set; } = 1;

        public string PageRange { get; set; } = string.Empty;
    }

    private readonly List<StubJob> _jobs = new()
    {
        new StubJob(0, "a.pdf", @"C:\a.pdf", 5, "on", 0.8),
        new StubJob(1, "b.pdf", @"C:\b.pdf", 2, "off", 0.3),
    };

    public List<AgentStubRequest> Requests { get; } = new();

    public int RequestCount => Requests.Count;

    /// <summary>status.busy（写按钮应全部禁用）。</summary>
    public bool Busy { get; set; }

    /// <summary>tabs.get / tabs.list 的 frozen（写按钮应全部禁用）。</summary>
    public bool FrozenTab { get; set; }

    /// <summary>非空时 files.* 一律回 <see cref="WriteFailureStatus"/> + 该错误码。</summary>
    public string? WriteFailureCode { get; set; }

    public int WriteFailureStatus { get; set; } = 409;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? string.Empty
            : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var op = root.GetProperty("op").GetString() ?? string.Empty;
        var parameters = root.TryGetProperty("params", out var paramsElement)
                         && paramsElement.ValueKind == JsonValueKind.Object
            ? paramsElement.Clone()
            : default;
        Requests.Add(new AgentStubRequest(op, parameters));

        if (WriteFailureCode is { } failureCode
            && op is "files.update" or "files.remove" or "files.reorder")
        {
            var message = failureCode == "frozen"
                ? "标签页 a 已冻结（打印过的订单快照，不能改）"
                : "标签页 a 的文件正在打印，不能改";
            return Task.FromResult(Json(
                (HttpStatusCode)WriteFailureStatus,
                Serialize(new Dictionary<string, object?>
                {
                    ["ok"] = false,
                    ["error"] = new Dictionary<string, object?>
                    {
                        ["code"] = failureCode,
                        ["message"] = message,
                    },
                })));
        }

        var json = op switch
        {
            "status" => SerializeStatus(),
            "tabs.list" => SerializeTabList(),
            "tabs.get" => SerializeTabDetail(),
            "files.update" => HandleUpdate(parameters),
            "files.remove" => HandleRemove(parameters),
            "files.reorder" => HandleReorder(parameters),
            _ => Serialize(new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = new Dictionary<string, object?> { ["code"] = "unknown_op", ["message"] = "未实现" },
            }),
        };

        return Task.FromResult(Json(HttpStatusCode.OK, json));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static string Serialize(object value) => JsonSerializer.Serialize(value);

    private static string Envelope(object result) => Serialize(new Dictionary<string, object?>
    {
        ["ok"] = true,
        ["result"] = result,
    });

    private Dictionary<string, object?> TabBrief() => new()
    {
        ["tab"] = "a",
        ["files"] = _jobs.Count,
        ["pages"] = _jobs.Sum(job => job.PageCount * job.Copies),
        ["cost"] = Math.Round(_jobs.Sum(job => job.Cost * job.Copies), 2),
        ["pages_unknown"] = false,
        ["frozen"] = FrozenTab,
        ["printing"] = false,
        ["owner_name"] = "张三",
        ["is_admin_print"] = false,
        ["delivery_enabled"] = false,
        ["delivery_location"] = string.Empty,
        ["urgency"] = "低",
        ["cover_page"] = false,
        ["remark"] = string.Empty,
    };

    private static Dictionary<string, object?> JobBrief(StubJob job) => new()
    {
        ["index"] = job.Index,
        ["name"] = job.Name,
        ["path"] = job.Path,
        ["copies"] = job.Copies,
        ["duplex"] = job.Duplex,
        ["page_range"] = job.PageRange,
        ["page_count"] = job.PageCount,
        ["pages_selected"] = job.PageCount,
        ["simplex_enabled"] = false,
        ["simplex_pages"] = string.Empty,
        ["remark"] = string.Empty,
        ["engine"] = "pdf",
        ["dpi"] = 0,
        ["image_orientation"] = "auto",
        ["cost"] = Math.Round(job.Cost * job.Copies, 2),
        ["order_id"] = null,
    };

    private string SerializeStatus() => Envelope(new Dictionary<string, object?>
    {
        ["app"] = "h_n-printer",
        ["version"] = "4.9.0",
        ["pid"] = 42,
        ["tab_count"] = 1,
        ["current_tab"] = "a",
        ["printing_tab"] = string.Empty,
        ["busy"] = Busy,
        ["stack_mode"] = false,
        ["printer_name"] = "HP 1020",
        ["members"] = 1,
        ["cloud_enabled"] = false,
        ["cloud_connected"] = false,
        ["pending_calls"] = 0,
        ["notes"] = Array.Empty<string>(),
    });

    private string SerializeTabList() => Envelope(new Dictionary<string, object?>
    {
        ["current_tab"] = "a",
        ["tabs"] = new List<object?> { TabBrief() },
    });

    private string SerializeTabDetail()
    {
        var detail = TabBrief();
        detail["jobs"] = _jobs.Select(JobBrief).ToList();
        return Envelope(detail);
    }

    private string HandleUpdate(JsonElement parameters)
    {
        var index = parameters.GetProperty("index").GetInt32();
        var job = _jobs.Single(item => item.Index == index);
        if (parameters.TryGetProperty("copies", out var copies))
        {
            job.Copies = copies.GetInt32();
        }

        if (parameters.TryGetProperty("page_range", out var pageRange))
        {
            job.PageRange = pageRange.GetString() ?? string.Empty;
        }

        return Envelope(JobBrief(job));
    }

    private string HandleRemove(JsonElement parameters)
    {
        var index = parameters.GetProperty("index").GetInt32();
        var job = _jobs.Single(item => item.Index == index);
        _jobs.Remove(job);
        Reindex();
        return Envelope(new Dictionary<string, object?>
        {
            ["tab"] = "a",
            ["removed"] = job.Name,
            ["files"] = _jobs.Count,
        });
    }

    private string HandleReorder(JsonElement parameters)
    {
        var index = parameters.GetProperty("index").GetInt32();
        var job = _jobs.Single(item => item.Index == index);
        int target;
        if (parameters.TryGetProperty("position", out var position)
            && position.ValueKind == JsonValueKind.String)
        {
            target = string.Equals(position.GetString(), "top", StringComparison.OrdinalIgnoreCase)
                ? 0
                : _jobs.Count - 1;
        }
        else
        {
            target = Math.Clamp(index + parameters.GetProperty("delta").GetInt32(), 0, _jobs.Count - 1);
        }

        _jobs.RemoveAt(index);
        _jobs.Insert(target, job);
        Reindex();
        return Envelope(new Dictionary<string, object?>
        {
            ["tab"] = "a",
            ["changed"] = index != target,
            ["moved"] = 1,
            ["start"] = target,
            ["files"] = _jobs.Select(item => new Dictionary<string, object?>
            {
                ["index"] = item.Index,
                ["name"] = item.Name,
                ["bundle_id"] = string.Empty,
            }).ToList(),
        });
    }

    private void Reindex()
    {
        for (var i = 0; i < _jobs.Count; i++)
        {
            _jobs[i].Index = i;
        }
    }
}

/// <summary>自检用：模拟主程序没开（连接被拒）。</summary>
internal sealed class AgentDeadHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken) =>
        Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused"));
}
