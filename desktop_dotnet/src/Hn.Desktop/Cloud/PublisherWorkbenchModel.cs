using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Cloud;
using Hn.Core.Duplex;
using Hn.Core.Pages;
using Hn.Core.Presentation;
using Hn.Core.Pricing;
using Hn.Core.Printing;
using Hn.Persistence;
using Hn.Raster;

namespace Hn.Desktop.Cloud;

/// <summary>「云端下单工作台」的纯模型、错误文案与计价/校验/排版辅助（对齐 Python publisher_dialog.py）。</summary>
internal static class PublisherWorkbenchLogic
{
    public const int MaxFiles = 20;
    public const int AtMinLeadSeconds = 60;
    public const int AtMaxDays = 2;

    public const string OwnerHint = "接单计入营收对账；内部自打不计营收，纸张与耗材照常进台账。";
    public const string ReceiveKindHint = "标准接单：计入云端收益记录与收支对账（归属为本机绑定成员）。";
    public const string SelfKindHint = "内部自打：不计入营收，纸张与耗材照常进台账。";
    public const string ManualDuplexHint = "目标主机需人工翻纸：推入队列后由主机端确认第 2 趟。";
    public const string OfflineHint = "目标主机当前离线：任务会排队，待其上线后推送，不会自动改派到其他设备。";

    public static readonly string[] AtDayNames = { "今天", "明天", "后天" };
    private static readonly string[] WeekCn = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif", ".tif", ".tiff",
    };

    public static readonly IReadOnlyDictionary<string, string> ErrorText = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["OWNER_NOT_BOUND"] = "本机尚未绑定所有者：请在 收支清算 → 授权 页面绑定后再提交。",
        ["DEVICE_TOKEN_REQUIRED"] = "本机没有独立设备令牌：请先在 云端连接设置 重新签发本机 token。",
        ["TARGET_REQUIRED"] = "定时打印必须选择一台目标设备。",
        ["TARGET_NOT_CLAIMING"] = "目标设备未启用接单，不能作为下单目标。",
        ["TARGET_NO_SCHEDULE"] = "目标设备版本不支持定时打印，请升级目标设备或改选其他设备。",
        ["TARGET_PAUSED"] = "目标设备当前已暂停接单或处于故障态。",
        ["TARGET_NO_DUPLEX"] = "目标设备声明仅支持单面，本订单含双面文件，不能提交。",
        ["SCHEDULE_IN_PAST"] = "预约时间已过或太近：至少需要提前 1 分钟。",
        ["SCHEDULE_TOO_FAR"] = "预约时间最远只能选 7 天内。",
        ["SCHEDULE_INVALID"] = "预约时间格式不正确。",
        ["COUNTDOWN_RANGE"] = "倒计时需在 1 秒到 7 天之间。",
        ["FILE_NOT_OWNED"] = "文件归属校验失败：请重新选择并上传。",
        ["QUOTA_EXCEEDED"] = "本机上传配额已满：请先在服务器清理旧文件。",
        ["RATE_LIMITED"] = "操作过于频繁，请稍后再试。",
        ["NETWORK_TIMEOUT"] = "网络超时：请检查云端连接后重试。",
        ["NETWORK_ERROR"] = "网络错误：请检查云端连接后重试。",
    };

    public static readonly IReadOnlyDictionary<string, string> TrackStatusText = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["scheduled"] = "等待下发文件",
        ["downloading"] = "目标主机下载中",
        ["waiting"] = "等待定时开始",
        ["queued"] = "排队等待主机",
        ["accepted"] = "已进主机队列",
        ["printing"] = "正在打印",
        ["sent"] = "已完成",
        ["failed"] = "失败",
        ["timeout"] = "超时",
        ["canceled"] = "已取消",
        ["rejected"] = "已打回",
        ["abandoned"] = "已放弃",
    };

    public static readonly IReadOnlyDictionary<string, string> TrackModeText = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["now"] = "立即",
        ["at"] = "指定时间",
        ["countdown"] = "倒计时",
    };

    public static readonly IReadOnlyList<PublisherAdvOption> AdvOptions = new[]
    {
        new PublisherAdvOption(0, "默认", "", false),
        new PublisherAdvOption(1, "封面单面", "1", false),
        new PublisherAdvOption(2, "去末尾空白", "", true),
        new PublisherAdvOption(3, "封面单面+去空白", "1", true),
    };

    public static readonly IReadOnlyList<PublisherDuplexOption> DuplexOptions = new[]
    {
        new PublisherDuplexOption("on", "双面"),
        new PublisherDuplexOption("off", "单面"),
    };

    public static readonly IReadOnlyList<PublisherColorOption> ColorOptions = new[]
    {
        new PublisherColorOption(ColorModes.Grayscale, "灰度"),
        new PublisherColorOption(ColorModes.Bw, "纯黑白"),
        new PublisherColorOption(ColorModes.Color, "彩色"),
    };

    public static readonly IReadOnlyList<PublisherNupOption> NupOptions = new[]
    {
        new PublisherNupOption(1, "1页"),
        new PublisherNupOption(2, "2页"),
        new PublisherNupOption(4, "4页"),
        new PublisherNupOption(6, "6页"),
        new PublisherNupOption(8, "8页"),
        new PublisherNupOption(16, "16页"),
    };

    public static readonly IReadOnlyList<PublisherCollateOption> CollateOptions = new[]
    {
        new PublisherCollateOption(true, "对照"),
        new PublisherCollateOption(false, "非对照"),
    };

    /// <summary>表格内含 N-up 选项目完整中文说明（ToolTip/日志共用；下拉只显示紧凑标签）。</summary>
    public static string NupFullLabel(int pagesPerSheet) => NupLayout.NormalizePagesPerSheet(pagesPerSheet) switch
    {
        2 => "每版 2 页",
        4 => "每版 4 页",
        6 => "每版 6 页",
        8 => "每版 8 页",
        16 => "每版 16 页",
        _ => "每版 1 页（正常）",
    };

    /// <summary>表格内含对照选项的完整中文说明（ToolTip/明细共用；下拉只显示紧凑标签）。</summary>
    public static string CollateFullLabel(bool collate) =>
        collate ? "对照（1,2,3 1,2,3）" : "非对照（1,1,1 2,2,2）";

    public static string NormalizeColorMode(string? value) => ColorModes.Normalize(value);

    public static string ColorModeLabel(string? value) => ColorModes.Normalize(value) switch
    {
        ColorModes.Bw => "纯黑白",
        ColorModes.Color => "彩色",
        _ => "灰度",
    };

    public static string CollateLabel(bool collate) => collate ? "对照" : "非对照";

    /// <summary>
    /// 演示文稿版式中文摘要（只用于文件名 ToolTip 提示，不参与页面/计价/提交）：
    /// 空 / {} → 跟随默认（空串）；否则显示 幻灯片 / 讲义（每页 N 张）/ 备注页 / 大纲。
    /// </summary>
    public static string PptSummary(string? pptOptionsJson)
    {
        if (string.IsNullOrWhiteSpace(pptOptionsJson))
        {
            return string.Empty;
        }

        try
        {
            if (JsonNode.Parse(pptOptionsJson) is not JsonObject obj || obj.Count == 0)
            {
                return string.Empty;
            }

            var options = PptOptions.FromJson(obj);
            if (options is null)
            {
                return string.Empty;
            }

            return options.Layout switch
            {
                PptOptions.LayoutHandouts => $"讲义（每页 {options.SlidesPerPage} 张）",
                PptOptions.LayoutNotes => "备注页",
                PptOptions.LayoutOutline => "大纲",
                _ => "幻灯片",
            };
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 复制价格/计费明细的页数闸门（与 MainWindow.PriceCopyBlockMessage / PriceCopyGuard 同口径）：
    /// 没有文件或任一文件页数未确定（PageCount&lt;=0）都返回中文拦截原因；空串表示允许复制。
    /// </summary>
    public static string CopyBlockMessage(IReadOnlyList<PublisherFileIntent> files, string action)
    {
        if (files.Count == 0)
        {
            return $"还没有添加文件，暂不能{action}。";
        }

        var states = files.Select(f => new PriceCopyJobState(
            string.IsNullOrWhiteSpace(f.FileName) ? Path.GetFileName(f.Path) : f.FileName,
            f.PageCount > 0));
        return PriceCopyGuard.BlockMessage(states, action);
    }

    public static string MapError(string? code, string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(code) && ErrorText.TryGetValue(code, out var mapped))
        {
            return mapped;
        }

        return string.IsNullOrWhiteSpace(fallback) ? "未知错误" : fallback!;
    }

    public static string PathKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            return Path.GetFullPath(path.Trim()).ToLowerInvariant();
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim().ToLowerInvariant();
        }
    }

    public static DateTime AtDateTime(DateTime baseDt, int dayIndex, int hour, int minute)
    {
        var days = Math.Clamp(dayIndex, 0, AtMaxDays);
        var targetDate = baseDt.Date.AddDays(days);
        return new DateTime(
            targetDate.Year,
            targetDate.Month,
            targetDate.Day,
            Math.Clamp(hour, 0, 23),
            Math.Clamp(minute, 0, 59),
            0,
            DateTimeKind.Unspecified);
    }

    public static IReadOnlyList<string> DayOptionLabels(DateTime baseDt)
    {
        var list = new List<string>(AtDayNames.Length);
        for (var i = 0; i < AtDayNames.Length; i++)
        {
            var dow = (int)baseDt.Date.AddDays(i).DayOfWeek;
            list.Add($"{AtDayNames[i]}（{WeekCn[dow]}）");
        }
        return list;
    }

    public static string CountdownText(DateTime baseDt, int seconds)
    {
        var clamped = Math.Max(0, seconds);
        var when = baseDt.AddSeconds(clamped);
        var h = clamped / 3600;
        var m = (clamped % 3600) / 60;
        var s = clamped % 60;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"预计 {when:yyyy-MM-dd HH:mm:ss} 开始（服务器时间）· 剩余 {h:D2}:{m:D2}:{s:D2}");
    }

    public static bool TryParseTime(string? text, out int hour, out int minute)
    {
        hour = 0;
        minute = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Replace('：', ':').Split(':');
        if (parts.Length != 2) return false;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out hour)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out minute))
        {
            return false;
        }
        return hour is >= 0 and <= 23 && minute is >= 0 and <= 59;
    }

    /// <summary>智能默认目标优先级（与 Python 一致）：1) 上次记住的常用主机 → 2) 首台在线未暂停的非本机主机 → 3) 首台非本机主机 → 4) 首台设备。</summary>
    public static int PickDefaultTargetIndex(IReadOnlyList<PublisherDeviceInfo> devices, string selfClientId, string savedTargetId)
    {
        if (devices.Count == 0) return 0;
        if (!string.IsNullOrWhiteSpace(savedTargetId))
        {
            for (var i = 0; i < devices.Count; i++)
            {
                if (string.Equals(devices[i].ClientId, savedTargetId, StringComparison.Ordinal))
                {
                    return i + 1;
                }
            }
        }

        for (var i = 0; i < devices.Count; i++)
        {
            var d = devices[i];
            if (!string.Equals(d.ClientId, selfClientId, StringComparison.Ordinal) && d.Online && !d.OrderPaused)
            {
                return i + 1;
            }
        }

        for (var i = 0; i < devices.Count; i++)
        {
            if (!string.Equals(devices[i].ClientId, selfClientId, StringComparison.Ordinal))
            {
                return i + 1;
            }
        }

        return 1;
    }

    /// <summary>估算单文件有效页数、纸张张数与费用（复用 Hn.Core.Pages.PageRange + PrintPriceCalculator，硬规矩 1/7）。</summary>
    public static (int TotalPages, int TotalSheets, decimal Cost) EstimateFileCost(
        int pageCount,
        int copies,
        string? duplex,
        string? pageRange,
        string? simplexPages,
        decimal simplexPrice,
        decimal duplexPrice,
        string? colorMode = null,
        decimal? colorSimplexPrice = null,
        decimal? colorDuplexPrice = null,
        int pagesPerSheet = 1)
    {
        if (pageCount <= 0) return (0, 0, 0m);
        var effectivePages = PageRange.Count(pageRange, pageCount);
        var count = Math.Max(1, copies);
        if (effectivePages <= 0) return (0, 0, 0m);

        var color = ColorModes.Normalize(colorMode);
        var nup = NupLayout.NormalizePagesPerSheet(pagesPerSheet);
        var physicalPages = nup > 1 ? NupLayout.PageCount(effectivePages, nup) : effectivePages;
        if (physicalPages <= 0) return (0, 0, 0m);

        // 硬规矩 1：1 页 / N-up 后仅 1 版永远按单面计
        var effDuplex = physicalPages <= 1 ? "off" : (string.Equals(duplex, "on", StringComparison.OrdinalIgnoreCase) ? "on" : "off");
        int sheetsPerCopy;
        if (effDuplex == "off")
        {
            sheetsPerCopy = physicalPages;
        }
        else if (nup > 1)
        {
            sheetsPerCopy = (physicalPages + 1) / 2;
        }
        else
        {
            var selected = PageRange.SelectedPages(pageRange, pageCount);
            var simplex = PageRange.SimplexPageSet(pageRange, pageCount, simplexPages);
            var (pairs, remainder) = ManualDuplexPlanner.ChargeUnits(selected, simplex);
            sheetsPerCopy = pairs + remainder;
        }

        var (cost, _) = PrintPriceCalculator.CalcCost(
            pageCount,
            count,
            effDuplex,
            simplexPrice,
            duplexPrice,
            pageRange,
            simplexPages,
            color,
            colorSimplexPrice,
            colorDuplexPrice,
            nup);
        return (physicalPages * count, sheetsPerCopy * count, Math.Round(cost, 2, MidpointRounding.AwayFromZero));
    }

    /// <summary>统一计算工作台费用汇总、直接显示价格文案与可复制的详细价格明细。</summary>
    public static PublisherFeeEstimate EvaluateFee(
        IReadOnlyList<PublisherFileIntent> files,
        PublisherPricingConfig pricing,
        bool isStandardScenario,
        bool deliveryEnabled,
        string? deliveryLocation,
        string? urgency,
        bool coverPage)
    {
        var sp = pricing.SimplexPrice;
        var dp = pricing.DuplexPrice;
        var csp = pricing.ColorSimplexPrice;
        var cdp = pricing.ColorDuplexPrice;
        int totPages = 0, totSheets = 0, unknownCnt = 0;
        decimal baseCost = 0m;
        var detail = new System.Text.StringBuilder();
        detail.AppendLine("计费明细");
        detail.AppendLine("--------------");

        for (var i = 0; i < files.Count; i++)
        {
            var f = files[i];
            var copies = Math.Max(1, f.Copies);
            var rangeText = string.IsNullOrWhiteSpace(f.PageRange) ? "全部" : f.PageRange.Trim();
            var colorMode = ColorModes.Normalize(f.ColorMode);
            var colorLabel = ColorModeLabel(colorMode);
            var nup = NupLayout.NormalizePagesPerSheet(f.PagesPerSheet);
            var collateLabel = CollateLabel(f.Collate);
            if (f.PageCount <= 0)
            {
                unknownCnt++;
                var dupLabelUnknown = string.Equals(f.Duplex, "on", StringComparison.OrdinalIgnoreCase) ? "双面" : "单面";
                detail.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{i + 1}. {f.FileName}"));
                detail.AppendLine(string.Create(CultureInfo.InvariantCulture, $"   {copies}x {dupLabelUnknown} 范围:{rangeText}（待测页）"));
                detail.AppendLine(string.Create(CultureInfo.InvariantCulture, $"   颜色:{colorLabel} · 每版 {nup} 页 · {collateLabel}（页数尚未确定，暂不计费）"));
                continue;
            }

            var effectivePages = PageRange.Count(f.PageRange, f.PageCount);
            var physicalPages = nup > 1 ? NupLayout.PageCount(effectivePages, nup) : effectivePages;
            var effDuplex = physicalPages <= 1 ? "off" : (string.Equals(f.Duplex, "on", StringComparison.OrdinalIgnoreCase) ? "on" : "off");
            var (ep, sh, cost) = EstimateFileCost(f.PageCount, copies, effDuplex, f.PageRange, f.SimplexPages, sp, dp, colorMode, csp, cdp, nup);
            var (_, formula) = PrintPriceCalculator.CalcCost(
                f.PageCount,
                copies,
                effDuplex,
                sp,
                dp,
                f.PageRange,
                f.SimplexPages,
                colorMode,
                csp,
                cdp,
                nup);
            totPages += ep;
            totSheets += sh;
            baseCost += cost;

            var dupLabel = effDuplex == "on" ? "双面" : "单面";
            detail.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{i + 1}. {f.FileName}"));
            detail.AppendLine(string.Create(CultureInfo.InvariantCulture, $"   {copies}x {dupLabel} 范围:{rangeText}"));
            detail.AppendLine(string.Create(CultureInfo.InvariantCulture, $"   颜色:{colorLabel} · 每版 {nup} 页 · {collateLabel}"));
            if (!string.IsNullOrWhiteSpace(formula))
            {
                detail.AppendLine(string.Create(CultureInfo.InvariantCulture, $"   {formula} = ¥{cost:0.00}"));
            }
            else if (cost > 0m)
            {
                detail.AppendLine(string.Create(CultureInfo.InvariantCulture, $"   ¥{cost:0.00}"));
            }
        }

        baseCost = Math.Round(baseCost, 2, MidpointRounding.AwayFromZero);

        decimal deliveryExtra = 0m;
        decimal urgencyExtra = 0m;
        decimal coverExtra = 0m;
        double deliveryPct = 0.0;
        var loc = deliveryLocation ?? "";
        var urg = urgency ?? "";

        if (isStandardScenario)
        {
            if (deliveryEnabled && loc.Length > 0)
            {
                deliveryPct = pricing.GetDeliveryPercentage(loc);
                if (deliveryPct > 0)
                {
                    deliveryExtra = Math.Round(baseCost * (decimal)deliveryPct / 100m, 2, MidpointRounding.AwayFromZero);
                }
            }
            if (urg.Length > 0)
            {
                urgencyExtra = Math.Round((decimal)pricing.GetUrgencyPrice(urg), 2, MidpointRounding.AwayFromZero);
            }
            if (coverPage)
            {
                coverExtra = Math.Round(pricing.CoverPagePrice, 2, MidpointRounding.AwayFromZero);
            }
        }

        var extra = Math.Round(deliveryExtra + urgencyExtra + coverExtra, 2, MidpointRounding.AwayFromZero);
        var total = Math.Round(baseCost + extra, 2, MidpointRounding.AwayFromZero);

        if (urgencyExtra > 0m)
        {
            detail.AppendLine(string.Create(CultureInfo.InvariantCulture, $"加急（{urg}）：+¥{urgencyExtra:0.00}"));
        }
        if (coverExtra > 0m)
        {
            detail.AppendLine(string.Create(CultureInfo.InvariantCulture, $"首页封面：+¥{coverExtra:0.00}"));
        }
        if (deliveryExtra > 0m)
        {
            detail.AppendLine(string.Create(CultureInfo.InvariantCulture, $"派送（{loc} {deliveryPct:G}%）：+¥{deliveryExtra:0.00}"));
        }
        if (unknownCnt > 0)
        {
            detail.AppendLine(string.Create(CultureInfo.InvariantCulture, $"注：另有 {unknownCnt} 份待测页，暂未计入合计"));
        }

        detail.AppendLine("--------------");
        detail.Append(string.Create(CultureInfo.InvariantCulture, $"合计：¥{total:0.00}"));

        var summary = $"共 {totPages} 页 · {totSheets} 张纸";
        if (unknownCnt > 0) summary += $"（另有 {unknownCnt} 份待目标端测页）";
        if (extra > 0m) summary += string.Create(CultureInfo.InvariantCulture, $" · 含附加费 ¥{extra:0.00}");

        var priceText = string.Create(CultureInfo.InvariantCulture, $"¥{total:0.00}");
        return new PublisherFeeEstimate(
            total,
            baseCost,
            extra,
            totPages,
            totSheets,
            unknownCnt,
            summary,
            priceText,
            detail.ToString());
    }

    /// <summary>快速探测本地文件页数（图片=1，PDF 走 PdfInspectService，失败返回 0 不阻塞）。</summary>
    public static async Task<int> ProbeLocalPagesAsync(string path, PdfInspectService? inspector = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return 0;
        var ext = Path.GetExtension(path);
        if (ImageExts.Contains(ext)) return 1;
        if (string.Equals(ext, ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var svc = inspector ?? new PdfInspectService();
                var batch = await svc.InspectAsync(new[] { Path.GetFullPath(path) }, PdfInspectOptions.Default, ct).ConfigureAwait(false);
                if (batch.Items.Count > 0 && batch.Items[0].Pages is int p && p > 0)
                {
                    return p;
                }
            }
            catch (Exception)
            {
                return 0;
            }
        }
        return 0;
    }

    public static PublisherTrackedOrderRow FormatTrackedOrder(JsonObject order)
    {
        var orderId = PublisherSubmitWorker.ReadLong(order["order_id"], 0);
        if (orderId <= 0) orderId = PublisherSubmitWorker.ReadLong(order["id"], 0);
        var orderNumber = PublisherSubmitWorker.Text(order["order_number"]);
        if (orderNumber.Length == 0) orderNumber = "#" + orderId.ToString(CultureInfo.InvariantCulture);

        var isAdminPrint = PublisherSubmitWorker.ReadBool(order["is_admin_print"]);
        var kindText = isAdminPrint ? "内部自打" : "接单(营收)";

        var targetLabel = PublisherSubmitWorker.Text(order["target_label"]);
        var receivedLabel = PublisherSubmitWorker.Text(order["received_label"]);
        var targetClientId = PublisherSubmitWorker.Text(order["target_client_id"]);
        var targetText = targetLabel.Length > 0 ? targetLabel
            : receivedLabel.Length > 0 ? receivedLabel
            : targetClientId.Length > 0 ? targetClientId
            : "任意主机";

        var modeKey = PublisherSubmitWorker.Text(order["schedule_mode"]);
        if (modeKey.Length == 0) modeKey = "now";
        var autoPrint = PublisherSubmitWorker.ReadBool(order["auto_print"]);
        var scheduledAt = PublisherSubmitWorker.Text(order["scheduled_at"]);
        var way = TrackModeText.TryGetValue(modeKey, out var modeCn) ? modeCn : "立即";
        if (modeKey == "now")
        {
            way += autoPrint ? " · 自动出纸" : " · 主机人工控";
        }
        else if (scheduledAt.Length >= 16)
        {
            way += " " + scheduledAt.Substring(5, 11);
        }
        else if (scheduledAt.Length > 0)
        {
            way += " " + scheduledAt;
        }

        var status = PublisherSubmitWorker.Text(order["status"]);
        var reason = PublisherSubmitWorker.Text(order["status_reason"]);
        var statusText = TrackStatusText.TryGetValue(status, out var stCn) ? stCn : status;
        if (reason.Length > 0) statusText += $"（{reason}）";

        var price = PublisherSubmitWorker.ReadDouble(order["total_price"], 0.0);
        var priceText = string.Create(CultureInfo.InvariantCulture, $"¥{price:0.00}");

        var remark = PublisherSubmitWorker.Text(order["remark"]);
        if (remark.Length == 0) remark = "—";

        return new PublisherTrackedOrderRow(
            orderId,
            orderNumber,
            kindText,
            targetText,
            way,
            status,
            statusText,
            priceText,
            remark);
    }
}

public sealed record PublisherAdvOption(int Index, string Label, string SimplexPages, bool BlankTailExclude)
{
    public override string ToString() => Label;
}

public sealed record PublisherDuplexOption(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record PublisherColorOption(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record PublisherNupOption(int Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record PublisherCollateOption(bool Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record PublisherDeviceInfo(
    string ClientId,
    string Label,
    bool Online,
    bool OrderPaused,
    string Duplex,
    bool? AutoDuplex,
    int SchedProto,
    bool IsActive,
    string DisplayText)
{
    public override string ToString() => DisplayText;
    public static PublisherDeviceInfo FromJson(JsonObject d, string selfClientId)
    {
        var cid = PublisherSubmitWorker.Text(d["client_id"]);
        var label = PublisherSubmitWorker.Text(d["label"]);
        if (label.Length == 0) label = PublisherSubmitWorker.Text(d["device_name"]);
        if (label.Length == 0) label = PublisherSubmitWorker.Text(d["name"]);
        if (label.Length == 0) label = cid;

        var online = PublisherSubmitWorker.ReadBool(d["online"]);
        var paused = PublisherSubmitWorker.ReadBool(d["order_paused"]);
        var duplex = PublisherSubmitWorker.Text(d["duplex"]);
        bool? autoDuplex = null;
        if (d.ContainsKey("auto_duplex") && d["auto_duplex"] is not null)
        {
            autoDuplex = PublisherSubmitWorker.ReadBool(d["auto_duplex"]);
        }
        var schedProto = PublisherSubmitWorker.ReadInt(d["sched_proto"], 0);
        var isActive = d.ContainsKey("is_active")
            ? PublisherSubmitWorker.ReadBool(d["is_active"])
            : (!d.ContainsKey("claiming") || PublisherSubmitWorker.ReadBool(d["claiming"]));

        var flags = new List<string>();
        if (string.Equals(cid, selfClientId, StringComparison.Ordinal)) flags.Add("本机");
        flags.Add(online ? "在线" : "离线");
        if (paused) flags.Add("已暂停");
        if (string.Equals(duplex, "none", StringComparison.OrdinalIgnoreCase)) flags.Add("仅单面");
        else if (autoDuplex == false) flags.Add("手动双面");
        if (schedProto >= 1) flags.Add("定时");

        var display = $"{label}（{string.Join(" · ", flags)}）";
        return new PublisherDeviceInfo(cid, label, online, paused, duplex, autoDuplex, schedProto, isActive, display);
    }
}

public sealed record PublisherServiceOption(string Key, string Label)
{
    public override string ToString() => Label;
}

public sealed record PublisherFeeEstimate(
    decimal Total,
    decimal BaseCost,
    decimal ExtraCost,
    int TotalPages,
    int TotalSheets,
    int UnknownCount,
    string SummaryText,
    string PriceText,
    string DetailText);

public sealed class PublisherPricingConfig
{
    public decimal SimplexPrice { get; set; } = 0.30m;
    public decimal DuplexPrice { get; set; } = 0.40m;
    public decimal ColorSimplexPrice { get; set; } = 0.40m;
    public decimal ColorDuplexPrice { get; set; } = 0.60m;
    public decimal CoverPagePrice { get; set; } = 0.10m;
    public List<string> DeliveryLocations { get; } = new();
    public Dictionary<string, double> DeliveryPercentages { get; } = new(StringComparer.Ordinal);
    public List<string> UrgencyLevels { get; } = new() { "低", "中", "高" };
    public Dictionary<string, double> UrgencyPrices { get; } = new(StringComparer.Ordinal)
    {
        ["低"] = 0.0,
        ["中"] = 0.08,
        ["高"] = 0.15,
    };
    public string PickupAddress { get; set; } = "";

    public void ApplyJson(JsonObject? pr)
    {
        if (pr is null) return;
        var sp = PublisherSubmitWorker.ReadDouble(pr["simplex_price"], (double)SimplexPrice);
        if (sp > 0) SimplexPrice = (decimal)sp;
        var dp = PublisherSubmitWorker.ReadDouble(pr["duplex_price"], (double)DuplexPrice);
        if (dp > 0) DuplexPrice = (decimal)dp;
        var csp = PublisherSubmitWorker.ReadDouble(pr["color_simplex_price"], (double)ColorSimplexPrice);
        if (csp > 0) ColorSimplexPrice = (decimal)csp;
        var cdp = PublisherSubmitWorker.ReadDouble(pr["color_duplex_price"], (double)ColorDuplexPrice);
        if (cdp > 0) ColorDuplexPrice = (decimal)cdp;
        var cp = PublisherSubmitWorker.ReadDouble(pr["cover_page_price"], (double)CoverPagePrice);
        if (cp >= 0) CoverPagePrice = (decimal)cp;

        if (pr["delivery_locations"] is JsonArray locs)
        {
            DeliveryLocations.Clear();
            foreach (var item in locs)
            {
                var name = PublisherSubmitWorker.Text(item);
                if (name.Length > 0) DeliveryLocations.Add(name);
            }
        }

        if (pr["delivery_percentages"] is JsonObject pcts)
        {
            DeliveryPercentages.Clear();
            foreach (var kv in pcts)
            {
                DeliveryPercentages[kv.Key] = PublisherSubmitWorker.ReadDouble(kv.Value, 0.0);
            }
        }

        if (pr["urgency_levels"] is JsonArray levels && levels.Count > 0)
        {
            UrgencyLevels.Clear();
            foreach (var item in levels)
            {
                var lv = PublisherSubmitWorker.Text(item);
                if (lv.Length > 0) UrgencyLevels.Add(lv);
            }
        }

        if (pr["urgency_prices"] is JsonObject up)
        {
            UrgencyPrices.Clear();
            foreach (var kv in up)
            {
                UrgencyPrices[kv.Key] = PublisherSubmitWorker.ReadDouble(kv.Value, 0.0);
            }
        }

        var pickup = PublisherSubmitWorker.Text(pr["pickup_address"]);
        if (pickup.Length > 0) PickupAddress = pickup;
    }

    public double GetDeliveryPercentage(string location) =>
        !string.IsNullOrEmpty(location) && DeliveryPercentages.TryGetValue(location, out var pct) ? pct : 0.0;

    public double GetUrgencyPrice(string level) =>
        !string.IsNullOrEmpty(level) && UrgencyPrices.TryGetValue(level, out var price) ? price : 0.0;
}

public sealed class PublisherFileRow : INotifyPropertyChanged
{
    private readonly Action? _onChanged;
    private int _pageCount;
    private string _copiesText = "1";
    private string _duplex = "on";
    private string _pageRange = "";
    private int _advOptionIndex;
    private string _colorMode = ColorModes.Default;
    private int _pagesPerSheet = 1;
    private bool _collate = true;
    private string _pptOptionsJson = "{}";

    public PublisherFileRow(
        string path,
        string? fileName,
        int pageCount,
        int copies,
        string duplex,
        string pageRange,
        string simplexPages,
        bool blankTailExclude,
        string imageOrientation = "auto",
        string bundleId = "",
        string bundleLabel = "",
        Action? onChanged = null,
        string? colorMode = null,
        int pagesPerSheet = 1,
        bool collate = true,
        string? pptOptionsJson = null)
    {
        _onChanged = onChanged;
        Path = path ?? "";
        FileName = string.IsNullOrWhiteSpace(fileName) ? System.IO.Path.GetFileName(Path) : fileName!;
        _pageCount = Math.Max(0, pageCount);
        _copiesText = Math.Clamp(copies, 1, 999).ToString(CultureInfo.InvariantCulture);
        // 硬规矩 1：1 页文件强制单面
        _duplex = _pageCount == 1 ? "off" : (string.Equals(duplex, "off", StringComparison.OrdinalIgnoreCase) ? "off" : "on");
        _pageRange = (pageRange ?? "").Trim();
        var hasSp = !string.IsNullOrWhiteSpace(simplexPages);
        _advOptionIndex = hasSp && blankTailExclude ? 3 : (hasSp ? 1 : (blankTailExclude ? 2 : 0));
        _colorMode = ColorModes.Normalize(colorMode);
        _pagesPerSheet = NupLayout.Applies(Path) ? NupLayout.NormalizePagesPerSheet(pagesPerSheet) : 1;
        _collate = collate;
        _pptOptionsJson = string.IsNullOrWhiteSpace(pptOptionsJson) ? "{}" : pptOptionsJson!;
        ImageOrientation = string.IsNullOrWhiteSpace(imageOrientation) ? "auto" : imageOrientation;
        BundleId = bundleId ?? "";
        BundleLabel = bundleLabel ?? "";
    }

    public string Path { get; }
    public string FileName { get; }
    public string ImageOrientation { get; }
    public string BundleId { get; }
    public string BundleLabel { get; }

    /// <summary>演示文稿版式覆盖 JSON（稀疏六键；"{}" = 跟随全局默认；非演示文稿保持 "{}"）。</summary>
    public string PptOptionsJson
    {
        get => _pptOptionsJson;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "{}" : value;
            if (_pptOptionsJson == next) return;
            _pptOptionsJson = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PptSummary));
            OnPropertyChanged(nameof(FileNameTooltip));
        }
    }

    /// <summary>演示文稿版式摘要（仅 ToolTip；非演示文稿或跟随默认时为空串）。</summary>
    public string PptSummary => PptOptions.IsPresentation(Path)
        ? PublisherWorkbenchLogic.PptSummary(_pptOptionsJson)
        : string.Empty;

    /// <summary>文件名 ToolTip：完整路径（演示文稿有版式覆盖时附中文摘要）。</summary>
    public string FileNameTooltip
    {
        get
        {
            var summary = PptSummary;
            return summary.Length > 0 ? $"{Path}\n演示文稿版式：{summary}" : Path;
        }
    }

    public int PageCount
    {
        get => _pageCount;
        set
        {
            var next = Math.Max(0, value);
            if (_pageCount == next) return;
            _pageCount = next;
            if (_pageCount == 1 && _duplex != "off")
            {
                _duplex = "off";
                OnPropertyChanged(nameof(Duplex));
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(PageCountDisplay));
            NotifyPhysicalDependentProperties();
            _onChanged?.Invoke();
        }
    }

    public string PageCountDisplay => _pageCount > 0 ? _pageCount.ToString(CultureInfo.InvariantCulture) : "—";

    public int EffectivePages => _pageCount > 0 ? Hn.Core.Pages.PageRange.Count(_pageRange, _pageCount) : 0;

    /// <summary>有效页数按 N-up 折算后的物理版面数（0=页数未定，N-up=1 时等于有效页数）。</summary>
    public int PhysicalPages
    {
        get
        {
            var effective = EffectivePages;
            if (effective <= 0) return 0;
            var nup = NupLayout.Applies(Path) ? NupLayout.NormalizePagesPerSheet(_pagesPerSheet) : 1;
            return NupLayout.PageCount(effective, nup);
        }
    }

    public bool IsDuplexEditable => PhysicalPages != 1;

    public string DuplexTooltip => PhysicalPages == 1
        ? (_pageCount == 1 ? "1 页文件自动单面" : "每版拼版后仅 1 版，自动单面")
        : "选择单面或双面打印";

    public string CopiesText
    {
        get => _copiesText;
        set
        {
            var next = value ?? "";
            if (_copiesText == next) return;
            _copiesText = next;
            NormalizeCollate();
            OnPropertyChanged();
            OnPropertyChanged(nameof(Copies));
            OnPropertyChanged(nameof(IsCollateEditable));
            OnPropertyChanged(nameof(CollateTooltip));
            _onChanged?.Invoke();
        }
    }

    public int Copies => int.TryParse(_copiesText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
        ? Math.Clamp(parsed, 1, 999)
        : 1;

    public string Duplex
    {
        get => PhysicalPages == 1 ? "off" : _duplex;
        set
        {
            var next = PhysicalPages == 1 ? "off" : (string.Equals(value, "off", StringComparison.OrdinalIgnoreCase) ? "off" : "on");
            if (_duplex == next) return;
            _duplex = next;
            OnPropertyChanged();
            _onChanged?.Invoke();
        }
    }

    public string PageRange
    {
        get => _pageRange;
        set
        {
            var next = (value ?? "").Trim();
            if (_pageRange == next) return;
            _pageRange = next;
            OnPropertyChanged();
            NotifyPhysicalDependentProperties();
            _onChanged?.Invoke();
        }
    }

    public string ColorMode
    {
        get => _colorMode;
        set
        {
            var next = ColorModes.Normalize(value);
            if (_colorMode == next) return;
            _colorMode = next;
            OnPropertyChanged();
            _onChanged?.Invoke();
        }
    }

    public bool IsNupEditable => NupLayout.Applies(Path);

    public string NupTooltip => IsNupEditable
        ? $"每版打印页数：{PublisherWorkbenchLogic.NupFullLabel(PagesPerSheet)}（可选 1/2/4/6/8/16 页，仅 PDF / Word 系 / 纯文本可用）"
        : "该文件格式不支持每版多页（仅 PDF / Word 系 / 纯文本）；当前为每版 1 页（正常）";

    public int PagesPerSheet
    {
        get => NupLayout.Applies(Path) ? _pagesPerSheet : 1;
        set
        {
            var next = NupLayout.Applies(Path) ? NupLayout.NormalizePagesPerSheet(value) : 1;
            if (_pagesPerSheet == next) return;
            _pagesPerSheet = next;
            OnPropertyChanged();
            NotifyPhysicalDependentProperties();
            _onChanged?.Invoke();
        }
    }

    public bool IsCollateEditable => Copies > 1 && PhysicalPages > 1;

    public string CollateTooltip
    {
        get
        {
            if (Copies <= 1) return "仅多份（份数 > 1）时需要选择对照方式";
            if (PhysicalPages <= 1) return "仅 1 版文件无需选择对照方式";
            return $"对照（1,2,3 1,2,3）=逐份成套输出；非对照（1,1,1 2,2,2）=逐页连打";
        }
    }

    public bool Collate
    {
        get => _collate;
        set
        {
            var next = IsCollateEditable ? value : true;
            if (_collate == next) return;
            _collate = next;
            OnPropertyChanged();
            _onChanged?.Invoke();
        }
    }

    public bool IsAdvOptionEditable => PagesPerSheet <= 1;

    public string AdvOptionTooltip => IsAdvOptionEditable
        ? "封面单面 / 去末尾空白等附加选项"
        : "每版多页时不适用附加选项（封面单面 / 去末尾空白）";

    public int AdvOptionIndex
    {
        get => _advOptionIndex;
        set
        {
            var next = Math.Clamp(value, 0, PublisherWorkbenchLogic.AdvOptions.Count - 1);
            if (_advOptionIndex == next) return;
            _advOptionIndex = next;
            OnPropertyChanged();
            _onChanged?.Invoke();
        }
    }

    public string SimplexPages => PublisherWorkbenchLogic.AdvOptions[_advOptionIndex].SimplexPages;

    public bool BlankTailExclude => PublisherWorkbenchLogic.AdvOptions[_advOptionIndex].BlankTailExclude;

    public PublisherFileIntent ToIntent(int sortIndex) => new(
        Path,
        FileName,
        Copies,
        // 硬规矩 1：1 页 / N-up 后仅 1 版提交时生效双面恒为 off
        Duplex,
        PageRange,
        SimplexPages,
        BlankTailExclude,
        ImageOrientation,
        sortIndex,
        BundleId,
        BundleLabel,
        PageCount,
        ColorMode,
        Collate,
        PagesPerSheet,
        PptOptionsJson);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private void NotifyPhysicalDependentProperties()
    {
        NormalizeCollate();
        OnPropertyChanged(nameof(EffectivePages));
        OnPropertyChanged(nameof(PhysicalPages));
        OnPropertyChanged(nameof(Duplex));
        OnPropertyChanged(nameof(IsDuplexEditable));
        OnPropertyChanged(nameof(DuplexTooltip));
        OnPropertyChanged(nameof(IsCollateEditable));
        OnPropertyChanged(nameof(CollateTooltip));
        OnPropertyChanged(nameof(IsAdvOptionEditable));
        OnPropertyChanged(nameof(AdvOptionTooltip));
    }

    /// <summary>对照不可用（份数=1 或物理页=1）时回到默认“对照”，对齐 FileRow/主窗口口径。</summary>
    private void NormalizeCollate()
    {
        if (!IsCollateEditable && !_collate)
        {
            _collate = true;
            OnPropertyChanged(nameof(Collate));
        }
    }
}

public sealed record PublisherTrackedOrderRow(
    long OrderId,
    string OrderNumber,
    string KindText,
    string TargetText,
    string WayText,
    string Status,
    string StatusText,
    string PriceText,
    string RemarkText)
{
    public bool CanCancel => Status is "scheduled" or "downloading" or "waiting" or "queued" or "accepted" or "printing" or "timeout";
    public bool IsActive => PublisherPollService.ActiveStatuses.Contains(Status);
}
