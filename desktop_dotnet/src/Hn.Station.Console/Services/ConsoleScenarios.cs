using System.Globalization;
using System.Text.Json.Nodes;

namespace Hn.Station.Console;

/// <summary>六张 M5b 真渲染图使用的确定性样例（不访问真实后端/账本）。</summary>
public static class ConsoleScenarios
{
    private static readonly long BaseEpoch = new DateTimeOffset(new DateTime(2026, 12, 30, 20, 15, 22, DateTimeKind.Local)).ToUnixTimeSeconds();

    public static PreviewConsoleController Create(string scenario)
    {
        var name = (scenario ?? "").Trim().ToLowerInvariant();
        return name switch
        {
            "awaiting_flip" => AwaitingFlip(),
            "fault" => Fault(),
            _ => Normal(),
        };
    }

    private static PreviewConsoleController AwaitingFlip()
    {
        const string batchAwaiting = "9f3a2c1b8e7d4f60a1b2c3d4e5f60718";
        var snapshot = BaseSnapshot(active: new[]
        {
            Batch("9f3a2c1b8e7d4f60a1b2c3d4e5f60718", StationBatchStages.AwaitingFlip, "待人工翻纸", 3, 2, 0, 0),
        }, recent: new[]
        {
            Batch("9f3a2c1b8e7d4f60a1b2c3d4e5f60718", StationBatchStages.AwaitingFlip, "待人工翻纸", 3, 2, 0, 0),
            Batch("7c2e19a4d5b64f0e8a9b0c1d2e3f4a5b", StationBatchStages.Done, "已完成", 4, 2, 2, -63),
            Batch("4b1d8e2f9a6c4f7e8b0d1c3a5e7f9b2d", StationBatchStages.Done, "已完成", 2, 2, 2, -158),
            Batch("c63a9e1d2f4b4c8e9d0a1b2c3d4e5f60", StationBatchStages.Done, "已完成", 1, 1, 1, -315),
        }, todayDone: 3, todayFailed: 0, outboxPending: 1,
            outboxError: "等待网络重试（下一次退避 6 秒）",
            logLine: "2026-12-30 20:15:20 INFO hn_station.runner 第 1 趟完成，等待翻纸确认后打印第 2 趟");

        var cloud = new StationCloudState
        {
            Success = true,
            Status = "online",
            Online = true,
            Paused = false,
            TakeOrders = true,
            Claiming = true,
            QueueDepth = 3,
            MaxQueue = 20,
            LastSeen = "2026-12-30 20:15:20",
            Stage = "awaiting_flip",
            Capabilities = new JsonObject { ["duplex"] = "manual", ["auto_start"] = false, ["panel"] = false },
            AutoStart = false,
            StationName = "TEST 主机 A",
            OwnerName = "TEST-OWNER",
            Location = "一楼大厅",
            AwaitingFlip = new JsonObject
            {
                ["task_id"] = 1024,
                ["order_id"] = 2048,
                ["order_number"] = "HN20261230-0002",
                ["file_name"] = "TEST-实验报告.pdf",
                ["batch_id"] = batchAwaiting,
                ["stage"] = "awaiting_flip",
                ["status"] = "printing",
                ["sheets_expected"] = 2,
                ["sheets_counted"] = 2,
            },
            PendingCommands = Array.Empty<JsonObject>(),
            QueuePreview = new[]
            {
                QueueItem(1025, 2049, "HN20261230-0003", "TEST-课程作业.docx", 1, "off", true, false, true),
                QueueItem(1026, 2050, "HN20261230-0004", "TEST-证明材料.pdf", 2, "on", false, false, true),
                QueueItem(1027, 2051, "HN20261230-0005", "TEST-课堂笔记.pdf", 1, "off", true, true, false),
            },
        };
        var controller = new PreviewConsoleController(snapshot, cloud)
        {
            RecentLogs = SampleLogs(),
        };
        return controller;
    }

    private static PreviewConsoleController Normal()
    {
        var snapshot = BaseSnapshot(active: Array.Empty<StationBatchSnapshot>(), recent: new[]
        {
            Batch("7c2e19a4d5b64f0e8a9b0c1d2e3f4a5b", StationBatchStages.Done, "已完成", 4, 2, 2, -20),
            Batch("4b1d8e2f9a6c4f7e8b0d1c3a5e7f9b2d", StationBatchStages.Done, "已完成", 2, 2, 2, -75),
            Batch("c63a9e1d2f4b4c8e9d0a1b2c3d4e5f60", StationBatchStages.Aborted, "失败", 1, 1, 0, -130),
            Batch("3e5f7a9b1c2d4e6f8a0b1c3d5e7f9a1b", StationBatchStages.Done, "已完成", 3, 2, 2, -190),
        }, todayDone: 5, todayFailed: 1, outboxPending: 0,
            outboxError: "",
            logLine: "2026-12-30 20:15:20 INFO hn_station.runner 批次 7c2e19a4 已完成并补发回执");

        var cloud = new StationCloudState
        {
            Success = true,
            Status = "online",
            Online = true,
            Paused = false,
            TakeOrders = true,
            Claiming = true,
            QueueDepth = 2,
            MaxQueue = 20,
            LastSeen = "2026-12-30 20:15:20",
            Capabilities = new JsonObject { ["duplex"] = "auto", ["auto_start"] = true, ["panel"] = false },
            AutoStart = true,
            StationName = "TEST 主机 A",
            OwnerName = "TEST-OWNER",
            Location = "一楼大厅",
            PendingCommands = Array.Empty<JsonObject>(),
            QueuePreview = new[]
            {
                QueueItem(1028, 2052, "HN20261230-0006", "TEST-随堂练习.pdf", 1, "off", true, true, false),
                QueueItem(1029, 2053, "HN20261230-0007", "TEST-讲义合集.pdf", 1, "on", false, true, false),
            },
        };
        var controller = new PreviewConsoleController(snapshot, cloud)
        {
            RecentLogs = SampleLogs(),
        };
        return controller;
    }

    private static PreviewConsoleController Fault()
    {
        var snapshot = BaseSnapshot(active: Array.Empty<StationBatchSnapshot>(), recent: new[]
        {
            Batch("9f3a2c1b8e7d4f60a1b2c3d4e5f60718", StationBatchStages.Aborted, "失败", 3, 2, 0, -8),
            Batch("7c2e19a4d5b64f0e8a9b0c1d2e3f4a5b", StationBatchStages.Done, "已完成", 4, 2, 2, -68),
            Batch("4b1d8e2f9a6c4f7e8b0d1c3a5e7f9b2d", StationBatchStages.Done, "已完成", 2, 2, 2, -160),
        }, todayDone: 2, todayFailed: 1, outboxPending: 0,
            outboxError: "",
            logLine: "2026-12-30 20:15:14 ERROR hn_station.runner PARTIAL_PRINT 批次 9f3a2c1b：打印失败（可能已有部分页面出纸，必须人工核对，禁止自动重打）");
        snapshot.Fault = "PARTIAL_PRINT 批次 9f3a2c1b8e7d4f60a1b2c3d4e5f60718：打印失败（可能已有部分页面出纸，必须人工核对，禁止自动重打）";
        snapshot.FaultAge = 8.0;
        snapshot.AliveAge = 1.8;

        var cloud = new StationCloudState
        {
            Success = true,
            Status = "paused",
            Online = true,
            Paused = true,
            PauseReason = "站点进入 fault：PARTIAL_PRINT，等待人工核对打印机与出纸槽",
            TakeOrders = false,
            Claiming = true,
            QueueDepth = 0,
            MaxQueue = 20,
            LastSeen = "2026-12-30 20:15:18",
            Capabilities = new JsonObject { ["duplex"] = "manual", ["auto_start"] = false, ["panel"] = false },
            AutoStart = false,
            StationName = "TEST 主机 A",
            OwnerName = "TEST-OWNER",
            Location = "一楼大厅",
            PendingCommands = Array.Empty<JsonObject>(),
            QueuePreview = Array.Empty<JsonObject>(),
        };
        var controller = new PreviewConsoleController(snapshot, cloud)
        {
            RecentLogs = SampleLogs(),
        };
        return controller;
    }

    private static StationStatusSnapshot BaseSnapshot(
        IReadOnlyList<StationBatchSnapshot> active,
        IReadOnlyList<StationBatchSnapshot> recent,
        int todayDone,
        int todayFailed,
        int outboxPending,
        string outboxError,
        string logLine)
    {
        return new StationStatusSnapshot
        {
            ConfigOk = true,
            Error = "",
            GeneratedAt = BaseEpoch,
            StationId = "STATION-DEMO-01",
            DryRun = false,
            PrinterName = "TEST-Printer-A4",
            Paper = "A4",
            StationName = "TEST 主机 A",
            DataDir = "C:\\HN-Station\\data",
            Fault = "",
            FaultAge = null,
            Alive = true,
            AliveAge = 3.2,
            LastLogLine = logLine,
            LastLogAt = BaseEpoch - 2,
            LastLogAge = 2.0,
            LedgerOk = true,
            LedgerError = "",
            Recent = recent,
            Active = active,
            TodayDone = todayDone,
            TodayFailed = todayFailed,
            OutboxPending = outboxPending,
            OutboxLastError = outboxError,
            OutboxLastEvent = outboxPending > 0 ? "print_success" : "",
            System = new SystemResourceSnapshot
            {
                Ok = true,
                CpuPct = 12.0,
                MemPct = 57,
                UsedMb = 9120,
                TotalMb = 16000,
            },
        };
    }

    private static StationBatchSnapshot Batch(
        string id, string stage, string label, int pages, int expected, int counted, int offsetSeconds)
    {
        var updated = BaseEpoch + offsetSeconds;
        return new StationBatchSnapshot
        {
            BatchId = id,
            BatchShort = id[..8],
            Stage = stage,
            StageLabel = label,
            ExpectedSheets = expected,
            CountedSheets = counted,
            PageCount = pages,
            UpdatedAt = updated,
            Time = DateTimeOffset.FromUnixTimeSeconds(updated).ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        };
    }

    private static JsonObject QueueItem(
        long taskId, long orderId, string orderNumber, string fileName, int copies, string duplex,
        bool simplex, bool autoPrint, bool waitingStart)
    {
        return new JsonObject
        {
            ["task_id"] = taskId,
            ["order_id"] = orderId,
            ["order_number"] = orderNumber,
            ["file_name"] = fileName,
            ["copies"] = copies,
            ["duplex"] = duplex,
            ["simplex"] = simplex,
            ["auto_print"] = autoPrint,
            ["waiting_start"] = waitingStart,
            ["stage"] = "",
            ["status"] = "queued",
        };
    }

    public static IReadOnlyList<string> SampleLogs()
    {
        var baseTime = new DateTime(2026, 12, 30, 20, 5, 0, DateTimeKind.Local);
        var templates = new[]
        {
            "INFO hn_station.cli 站点进程启动：station_id=STATION-DEMO-01 dry_run=false",
            "INFO hn_station.config 配置加载成功：printer=TEST-Printer-A4 paper=A4 duplex_mode=manual",
            "INFO hn_station.control 站点档案与能力已同步到云端（duplex=manual, auto_start=false）",
            "INFO hn_station.control 已启用接单：工作台与移动端现在可选择本站",
            "INFO hn_station.runner 启动补发：outbox 0 条，无需补发",
            "INFO hn_station.runner 拉单成功：polled=1，开始处理任务 1021",
            "INFO hn_station.runner 任务 1021（订单 2045）下载校验通过：MD5 一致，大小 248,512 字节",
            "INFO hn_station.runner 任务 1021 转换完成：PDF 4 页，转换通道 LibreOffice",
            "INFO hn_station.runner 任务 1021 第 1 趟打印完成：自动双面，预计 2 张",
            "INFO hn_station.cloud print_success 直发成功：batch=7c2e19a4d5b64f0e8a9b0c1d2e3f4a5b",
            "INFO hn_station.runner 拉单成功：polled=1，开始处理任务 1022",
            "INFO hn_station.runner 任务 1022（订单 2046）下载校验通过：MD5 一致，大小 96,304 字节",
            "INFO hn_station.runner 任务 1022 转换完成：PDF 2 页，转换通道 LibreOffice",
            "INFO hn_station.runner 任务 1022 打印完成：单面，共 2 张",
            "INFO hn_station.cloud print_success 直发成功：batch=4b1d8e2f9a6c4f7e8b0d1c3a5e7f9b2d",
            "WARNING hn_station.cloud 事件回报超时，已写入 outbox：attempts=1，1 秒后重试",
            "INFO hn_station.runner 拉单成功：polled=1，开始处理任务 1023",
            "INFO hn_station.runner 任务 1023（订单 2047）下载校验通过：MD5 一致，大小 1,204,880 字节",
            "INFO hn_station.runner 任务 1023 转换完成：PDF 3 页，转换通道 Word COM（管理员上传）",
            "INFO hn_station.runner 任务 1023 进入手动双面：3 页，预计 2 张",
            "INFO hn_station.runner print_keepalive 发送成功：任务 1023 正在打印第 1 趟",
            "INFO hn_station.runner 手动双面第 1 趟完成：已打印 2 张，等待人工翻纸确认",
            "INFO hn_station.cloud pass1_done 直发成功：batch=9f3a2c1b8e7d4f60a1b2c3d4e5f60718",
            "INFO hn_station.runner 收到翻纸确认指令，开始第 2 趟打印",
            "INFO hn_station.runner print_keepalive 发送成功：任务 1023 正在打印第 2 趟",
            "INFO hn_station.runner 手动双面第 2 趟完成：共 2 张",
            "INFO hn_station.cloud pass2_start 直发成功：batch=9f3a2c1b8e7d4f60a1b2c3d4e5f60718",
            "INFO hn_station.runner 任务 1023 完成，print_success 已写入账本与 outbox",
            "WARNING hn_station.cloud outbox 队首失败：HTTP 503，next_attempt_at 已按 1/3/6 秒退避",
            "INFO hn_station.runner 拉单成功：polled=1，开始处理任务 1024",
            "INFO hn_station.runner 任务 1024（订单 2048）下载校验通过：MD5 一致，大小 342,016 字节",
            "INFO hn_station.runner 任务 1024 转换完成：PDF 3 页，转换通道 LibreOffice",
            "INFO hn_station.runner 任务 1024 进入手动双面：3 页，预计 2 张",
            "INFO hn_station.runner 手动双面第 1 趟完成：已打印 2 张，等待人工翻纸确认",
            "INFO hn_station.cloud pass1_done 直发成功：batch=9f3a2c1b8e7d4f60a1b2c3d4e5f60718",
            "WARNING hn_station.cloud outbox 队首失败：HTTP 503，保留原顺序等待下一轮补发",
            "INFO hn_station.runner 等待态 keepalive 已发送：任务 1024",
            "INFO hn_station.control 收到站点状态查询，返回当前状态 awaiting_flip",
            "INFO hn_station.runner 新一轮轮询开始：flush_outbox(force=false)",
            "WARNING hn_station.cloud outbox 队首仍在退避：还需等待 3 秒",
            "INFO hn_station.runner 待翻纸期间不拉取新单，保持打印槽独占",
            "ERROR hn_station.runner PARTIAL_PRINT 批次 9f3a2c1b：打印失败（可能已有部分页面出纸，必须人工核对，禁止自动重打）",
            "ERROR hn_station.runner 站点进入 fault：PARTIAL_PRINT，已停止领单并写入 FAULT",
        };
        var lines = new List<string>(templates.Length);
        for (var i = 0; i < templates.Length; i++)
        {
            var stamp = baseTime.AddSeconds(i * 14);
            lines.Add(stamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + templates[i]);
        }
        return lines;
    }
}
