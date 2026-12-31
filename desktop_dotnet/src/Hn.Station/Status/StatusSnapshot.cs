using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Hn.Station;

/// <summary>打印机队列探测结果（兼容名）。<see cref="Exists"/>：true/false/null(未设置)。</summary>
public record PrinterQueueStatus(bool? Exists, string Message);

/// <summary>打印机队列探测结果；<see cref="Exists"/>：true/false/null(未设置)。</summary>
public sealed record StationPrinterQueueStatus(bool? Exists, string Message) : PrinterQueueStatus(Exists, Message);

/// <summary>主状态卡片文案（level = ok/info/warn/error）。</summary>
public sealed record StatusDescription(string Level, string Title, string Detail);

/// <summary>账本中的单个批次快照（recent / active 元素）。</summary>
public sealed class StationBatchSnapshot
{
    public string BatchId { get; set; } = "";
    public string BatchShort { get; set; } = "";
    public string Stage { get; set; } = "";
    public string StageLabel { get; set; } = "";
    /// <summary>补救跳过（账本 stage=aborted 且 note 含 [REMEDY_SKIP]）；不改变 JSON 字段集合。</summary>
    public bool IsRemedySkip { get; set; }
    public int ExpectedSheets { get; set; }
    public int CountedSheets { get; set; }
    public int PageCount { get; set; }
    public double UpdatedAt { get; set; }
    public string Time { get; set; } = "";

    public JsonObject ToJsonObject() => new()
    {
        ["batch_id"] = BatchId ?? "",
        ["batch_short"] = BatchShort ?? "",
        ["stage"] = Stage ?? "",
        ["stage_label"] = StageLabel ?? "",
        ["expected_sheets"] = ExpectedSheets,
        ["counted_sheets"] = CountedSheets,
        ["page_count"] = PageCount,
        ["updated_at"] = UpdatedAt,
        ["time"] = Time ?? "",
    };
}

/// <summary>本机 CPU / 内存采样（Windows；失败安全降级）。</summary>
public sealed class SystemResourceSnapshot
{
    public bool Ok { get; set; }
    public double? CpuPct { get; set; }
    public int? MemPct { get; set; }
    public long UsedMb { get; set; }
    public long TotalMb { get; set; }

    public JsonObject ToJsonObject() => new()
    {
        ["ok"] = Ok,
        ["cpu_pct"] = CpuPct.HasValue ? JsonValue.Create(CpuPct.Value) : null,
        ["mem_pct"] = MemPct.HasValue ? JsonValue.Create(MemPct.Value) : null,
        ["used_mb"] = UsedMb,
        ["total_mb"] = TotalMb,
    };
}

/// <summary>
/// 主机状态屏的一次只读本机快照（不访问网络、不改站点任何文件）。
/// 与 Python status_snapshot.build_status_snapshot 的返回结构一一对应。
/// </summary>
public sealed class StationStatusSnapshot
{
    public bool ConfigOk { get; set; }
    public string Error { get; set; } = "";
    public double GeneratedAt { get; set; }
    public string StationId { get; set; } = "";
    public bool DryRun { get; set; } = true;
    public string PrinterName { get; set; } = "";
    public string Paper { get; set; } = "";
    public string StationName { get; set; } = "";
    public string DataDir { get; set; } = "";
    public string Fault { get; set; } = "";
    public double? FaultAge { get; set; }
    public bool Alive { get; set; }
    public double? AliveAge { get; set; }
    public string LastLogLine { get; set; } = "";
    public double? LastLogAt { get; set; }
    public double? LastLogAge { get; set; }
    public bool LedgerOk { get; set; }
    public string LedgerError { get; set; } = "";
    public IReadOnlyList<StationBatchSnapshot> Recent { get; set; } = Array.Empty<StationBatchSnapshot>();
    public IReadOnlyList<StationBatchSnapshot> Active { get; set; } = Array.Empty<StationBatchSnapshot>();
    public int TodayDone { get; set; }
    public int TodayFailed { get; set; }
    public int OutboxPending { get; set; }
    public string OutboxLastError { get; set; } = "";
    public string OutboxLastEvent { get; set; } = "";
    public SystemResourceSnapshot? System { get; set; }

    public JsonObject ToJsonObject()
    {
        var recent = new JsonArray();
        foreach (var item in Recent ?? Array.Empty<StationBatchSnapshot>())
        {
            recent.Add(item.ToJsonObject());
        }
        var active = new JsonArray();
        foreach (var item in Active ?? Array.Empty<StationBatchSnapshot>())
        {
            active.Add(item.ToJsonObject());
        }
        var obj = new JsonObject
        {
            ["config_ok"] = ConfigOk,
            ["error"] = Error ?? "",
            ["generated_at"] = GeneratedAt,
            ["station_id"] = StationId ?? "",
            ["dry_run"] = DryRun,
            ["printer_name"] = PrinterName ?? "",
            ["paper"] = Paper ?? "",
            ["station_name"] = StationName ?? "",
            ["data_dir"] = DataDir ?? "",
            ["fault"] = Fault ?? "",
            ["fault_age"] = FaultAge.HasValue ? JsonValue.Create(FaultAge.Value) : null,
            ["alive"] = Alive,
            ["alive_age"] = AliveAge.HasValue ? JsonValue.Create(AliveAge.Value) : null,
            ["last_log_line"] = LastLogLine ?? "",
            ["last_log_at"] = LastLogAt.HasValue ? JsonValue.Create(LastLogAt.Value) : null,
            ["last_log_age"] = LastLogAge.HasValue ? JsonValue.Create(LastLogAge.Value) : null,
            ["ledger_ok"] = LedgerOk,
            ["ledger_error"] = LedgerError ?? "",
            ["recent"] = recent,
            ["active"] = active,
            ["today_done"] = TodayDone,
            ["today_failed"] = TodayFailed,
            ["outbox_pending"] = OutboxPending,
            ["outbox_last_error"] = OutboxLastError ?? "",
            ["outbox_last_event"] = OutboxLastEvent ?? "",
        };
        if (System is not null)
        {
            obj["system"] = System.ToJsonObject();
        }
        return obj;
    }
}

/// <summary>
/// 云端 <c>GET /api/station/state</c> 的只读强类型快照。
/// 失败时 <see cref="Success"/>=false 且只带 <see cref="Error"/>；不抛异常。
/// </summary>
public sealed class StationCloudState
{
    public bool Success { get; set; }
    public string Error { get; set; } = "";
    public string Status { get; set; } = "";
    public bool Online { get; set; }
    public bool Paused { get; set; }
    public string PauseReason { get; set; } = "";
    public bool TakeOrders { get; set; }
    public bool? Claiming { get; set; }
    public int QueueDepth { get; set; }
    public int MaxQueue { get; set; }
    public string LastSeen { get; set; } = "";
    public JsonNode? Current { get; set; }
    public string Stage { get; set; } = "";
    public JsonObject Capabilities { get; set; } = new();
    public bool AutoStart { get; set; } = true;
    public string StationName { get; set; } = "";
    public string OwnerName { get; set; } = "";
    public string Location { get; set; } = "";
    public JsonObject? AwaitingFlip { get; set; }
    public IReadOnlyList<JsonObject> PendingCommands { get; set; } = Array.Empty<JsonObject>();
    public IReadOnlyList<JsonObject> QueuePreview { get; set; } = Array.Empty<JsonObject>();

    public static StationCloudState Failure(string error) => new()
    {
        Success = false,
        Error = error ?? "",
    };

    public JsonObject ToJsonObject()
    {
        if (!Success)
        {
            return new JsonObject
            {
                ["success"] = false,
                ["error"] = Error ?? "",
            };
        }

        var pending = new JsonArray();
        foreach (var item in PendingCommands ?? Array.Empty<JsonObject>())
        {
            pending.Add(item?.DeepClone());
        }
        var preview = new JsonArray();
        foreach (var item in QueuePreview ?? Array.Empty<JsonObject>())
        {
            preview.Add(item?.DeepClone());
        }
        return new JsonObject
        {
            ["success"] = true,
            ["status"] = Status ?? "",
            ["online"] = Online,
            ["paused"] = Paused,
            ["pause_reason"] = PauseReason ?? "",
            ["take_orders"] = TakeOrders,
            ["claiming"] = Claiming.HasValue ? JsonValue.Create(Claiming.Value) : null,
            ["queue_depth"] = QueueDepth,
            ["max_queue"] = MaxQueue,
            ["last_seen"] = LastSeen ?? "",
            ["current"] = Current?.DeepClone(),
            ["stage"] = Stage ?? "",
            ["capabilities"] = (Capabilities ?? new JsonObject()).DeepClone(),
            ["auto_start"] = AutoStart,
            ["station_name"] = StationName ?? "",
            ["owner_name"] = OwnerName ?? "",
            ["location"] = Location ?? "",
            ["awaiting_flip"] = AwaitingFlip?.DeepClone(),
            ["pending_commands"] = pending,
            ["queue_preview"] = preview,
        };
    }
}

/// <summary>
/// 主机状态屏的只读数据层（对标 Python <c>station/status_snapshot.py</c>）。
/// 只读配置 / 账本 / FAULT / station.alive / 日志尾部；采样本机资源时只读系统计数器。
/// </summary>
public static class StationStatus
{
    /// <summary>站点 agent 每 ~5s 跑一轮；打印中由保活线程每 ~45s 续一次 alive。</summary>
    public const double AliveStaleSeconds = 75.0;

    private const int LogTailBytes = 24000;
    private const int RecentLimit = 12;

    private static readonly IReadOnlyDictionary<string, string> StageLabels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["planned"] = "待打印",
        ["printing_pass1"] = "打印第1趟",
        ["awaiting_flip"] = "待人工翻纸",
        ["printing_pass2"] = "打印第2趟",
        ["done"] = "已完成",
        ["aborted"] = "失败",
    };

    private static readonly Regex StampRegex = new(
        @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly object SystemSampleGate = new();
    private static (ulong Idle, ulong Kernel, ulong User)? _lastSysTimes;

    // ------------------------------------------------------------------ 状态快照

    /// <summary>采集一次本机状态（纯本地、只读，不访问网络）。</summary>
    public static StationStatusSnapshot BuildStatusSnapshot(string? configPath = null, double? now = null)
    {
        var nowValue = now ?? ToEpochSeconds(DateTime.UtcNow);
        var snap = new StationStatusSnapshot
        {
            ConfigOk = false,
            Error = "",
            GeneratedAt = nowValue,
            DryRun = true,
            Recent = Array.Empty<StationBatchSnapshot>(),
            Active = Array.Empty<StationBatchSnapshot>(),
        };

        StationConfig cfg;
        try
        {
            cfg = StationConfig.Load(configPath);
        }
        catch (Exception ex)
        {
            // UI 需要把配置错误显示出来（异常类型名 + 文案）
            snap.Error = ex.GetType().Name + ": " + ex.Message;
            return snap;
        }

        var dataDir = cfg.DataDirPath;
        snap.ConfigOk = true;
        snap.StationId = cfg.StationId ?? "";
        snap.StationName = cfg.StationName ?? "";
        snap.DryRun = cfg.DryRun;
        snap.PrinterName = cfg.PrinterName ?? "";
        snap.Paper = cfg.Paper ?? "";
        snap.DataDir = dataDir;

        var alivePath = Path.Combine(dataDir, "station.alive");
        try
        {
            if (File.Exists(alivePath))
            {
                var mtime = ToEpochSeconds(File.GetLastWriteTimeUtc(alivePath));
                var age = Math.Max(0.0, nowValue - mtime);
                snap.AliveAge = age;
                snap.Alive = age <= AliveStaleSeconds;
            }
            else
            {
                snap.Alive = false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            snap.Alive = false;
        }

        var faultPath = Path.Combine(dataDir, "FAULT");
        try
        {
            if (File.Exists(faultPath))
            {
                snap.Fault = Take(File.ReadAllText(faultPath, Encoding.UTF8).Trim(), 400);
                var mtime = ToEpochSeconds(File.GetLastWriteTimeUtc(faultPath));
                snap.FaultAge = Math.Max(0.0, nowValue - mtime);
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // 与 Python 一致：不存在即忽略
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            snap.Fault = "无法读取 FAULT：" + ex.Message;
        }

        var log = ReadLogTail(Path.Combine(dataDir, "logs", "station.log"));
        snap.LastLogLine = log.LastLine;
        snap.LastLogAt = log.LastAt;
        snap.LastLogAge = log.LastAt.HasValue && log.LastAt.Value != 0
            ? Math.Max(0.0, nowValue - log.LastAt.Value)
            : null;

        ReadLedgerInto(snap, cfg.LedgerPath, nowValue);
        snap.System = SampleSystemResources();
        return snap;
    }

    private static (string LastLine, double? LastAt) ReadLogTail(string path)
    {
        byte[] raw;
        long size;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            size = stream.Length;
            var start = Math.Max(0L, size - LogTailBytes);
            stream.Seek(start, SeekOrigin.Begin);
            var remaining = size - start;
            raw = new byte[remaining];
            var read = 0;
            while (read < raw.Length)
            {
                var n = stream.Read(raw, read, raw.Length - read);
                if (n <= 0)
                {
                    break;
                }
                read += n;
            }
            if (read < raw.Length)
            {
                Array.Resize(ref raw, read);
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ("", null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return ("", null);
        }

        var text = Encoding.UTF8.GetString(raw);
        var lines = new List<string>();
        foreach (var line in StationControl.SplitLines(text))
        {
            var clean = line.TrimEnd('\r');
            if (!string.IsNullOrWhiteSpace(clean))
            {
                lines.Add(clean);
            }
        }
        // 从尾部 24KB 的中点开始可能是半行；第一条如果不是以日期开头就丢掉。
        if (raw.Length > 0 && size > LogTailBytes && lines.Count > 0 && !StampRegex.IsMatch(lines[0]))
        {
            lines.RemoveAt(0);
        }
        if (lines.Count == 0)
        {
            return ("", null);
        }
        var last = lines[^1];
        var lastLine = Take(last, 260);
        double? lastAt = null;
        var match = StampRegex.Match(last);
        if (match.Success &&
            DateTime.TryParseExact(match.Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            try
            {
                lastAt = new DateTimeOffset(local).ToUnixTimeSeconds();
            }
            catch (ArgumentException)
            {
                lastAt = null;
            }
        }
        return (lastLine, lastAt);
    }

    private static void ReadLedgerInto(StationStatusSnapshot snap, string ledgerPath, double now)
    {
        snap.LedgerOk = false;
        snap.LedgerError = "";
        snap.Recent = Array.Empty<StationBatchSnapshot>();
        snap.Active = Array.Empty<StationBatchSnapshot>();
        snap.TodayDone = 0;
        snap.TodayFailed = 0;
        snap.OutboxPending = 0;
        snap.OutboxLastError = "";
        snap.OutboxLastEvent = "";
        if (!File.Exists(ledgerPath))
        {
            return;
        }

        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = ledgerPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString();

            using var conn = new SqliteConnection(connectionString);
            conn.Open();
            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout=1500";
                pragma.ExecuteNonQuery();
            }

            var recent = new List<StationBatchSnapshot>();
            var active = new List<StationBatchSnapshot>();
            using (var rowsCmd = conn.CreateCommand())
            {
                rowsCmd.CommandText =
                    "SELECT batch_id, stage, expected_sheets, counted_sheets, page_count," +
                    " created_at, updated_at, COALESCE(note,'') FROM batches ORDER BY updated_at DESC LIMIT 12";
                using var reader = rowsCmd.ExecuteReader();
                while (reader.Read())
                {
                    var batchId = SqliteString(reader, 0);
                    var stage = SqliteString(reader, 1);
                    var updatedAt = SqliteDouble(reader, 6);
                    var note = SqliteString(reader, 7);
                    var remedySkip = stage == "aborted" && note.Contains("[REMEDY_SKIP]", StringComparison.Ordinal);
                    var item = new StationBatchSnapshot
                    {
                        BatchId = batchId,
                        BatchShort = Take(batchId, 8),
                        Stage = stage,
                        StageLabel = remedySkip
                            ? "已跳过（补救）"
                            : (StageLabels.TryGetValue(stage, out var label) ? label : (stage.Length == 0 ? "未知" : stage)),
                        IsRemedySkip = remedySkip,
                        ExpectedSheets = SqliteInt(reader, 2),
                        CountedSheets = SqliteInt(reader, 3),
                        PageCount = SqliteInt(reader, 4),
                        UpdatedAt = updatedAt,
                        Time = FormatShortTime(updatedAt),
                    };
                    recent.Add(item);
                    if (stage is not ("done" or "aborted"))
                    {
                        active.Add(item);
                    }
                }
            }
            snap.Recent = recent;
            snap.Active = active;

            var localNow = DateTimeOffset.FromUnixTimeSeconds((long)now).ToLocalTime().DateTime;
            var midnight = new DateTime(localNow.Year, localNow.Month, localNow.Day, 0, 0, 0, DateTimeKind.Local);
            var startOfDay = (double)new DateTimeOffset(midnight).ToUnixTimeSeconds();

            snap.TodayDone = LedgerCount(conn,
                "SELECT COUNT(*) FROM batches WHERE stage = 'done' AND updated_at >= $start", startOfDay);
            snap.TodayFailed = LedgerCount(conn,
                "SELECT COUNT(*) FROM batches WHERE stage = 'aborted' AND updated_at >= $start" +
                " AND instr(COALESCE(note,''),'[REMEDY_SKIP]')=0", startOfDay);
            snap.OutboxPending = LedgerCount(conn, "SELECT COUNT(*) FROM outbox WHERE sent_at = 0", null);

            using (var errCmd = conn.CreateCommand())
            {
                errCmd.CommandText =
                    "SELECT event_type, last_error FROM outbox WHERE sent_at = 0 AND last_error != ''" +
                    " ORDER BY seq DESC LIMIT 1";
                using var errReader = errCmd.ExecuteReader();
                if (errReader.Read())
                {
                    snap.OutboxLastEvent = SqliteString(errReader, 0);
                    snap.OutboxLastError = Take(SqliteString(errReader, 1), 200);
                }
            }
            snap.LedgerOk = true;
        }
        catch (SqliteException ex)
        {
            snap.LedgerError = Take(ex.Message, 200);
            snap.LedgerOk = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            snap.LedgerError = Take(ex.Message, 200);
            snap.LedgerOk = false;
        }
    }

    private static int LedgerCount(SqliteConnection conn, string sql, double? start)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        if (start.HasValue)
        {
            cmd.Parameters.AddWithValue("$start", start.Value);
        }
        var value = cmd.ExecuteScalar();
        if (value is null || value == DBNull.Value)
        {
            return 0;
        }
        try
        {
            return Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    private static string SqliteString(SqliteDataReader reader, int index)
    {
        if (reader.IsDBNull(index))
        {
            return "";
        }
        return Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture) ?? "";
    }

    private static int SqliteInt(SqliteDataReader reader, int index)
    {
        if (reader.IsDBNull(index))
        {
            return 0;
        }
        try
        {
            return Convert.ToInt32(reader.GetValue(index), CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    private static double SqliteDouble(SqliteDataReader reader, int index)
    {
        if (reader.IsDBNull(index))
        {
            return 0;
        }
        try
        {
            return Convert.ToDouble(reader.GetValue(index), CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    // ------------------------------------------------------------------ 本机资源采样

    /// <summary>零依赖采集本机 CPU 利用率与物理内存占用（Windows；失败安全降级）。</summary>
    public static SystemResourceSnapshot SampleSystemResources()
    {
        var snapshot = new SystemResourceSnapshot();
        if (!OperatingSystem.IsWindows())
        {
            return snapshot;
        }
        lock (SystemSampleGate)
        {
            try
            {
                var ms = new MemoryStatusEx
                {
                    dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>(),
                };
                if (GlobalMemoryStatusEx(ref ms))
                {
                    var totalMb = (long)(ms.ullTotalPhys / 1048576UL);
                    var usedMb = (long)((ms.ullTotalPhys - ms.ullAvailPhys) / 1048576UL);
                    snapshot.MemPct = (int)ms.dwMemoryLoad;
                    snapshot.UsedMb = Math.Max(0L, usedMb);
                    snapshot.TotalMb = Math.Max(0L, totalMb);
                    snapshot.Ok = true;
                }

                if (GetSystemTimes(out var idle, out var kernel, out var user))
                {
                    var cur = (Idle: ToU64(idle), Kernel: ToU64(kernel), User: ToU64(user));
                    var prev = _lastSysTimes;
                    _lastSysTimes = cur;
                    if (prev.HasValue)
                    {
                        var dIdle = (long)(cur.Idle - prev.Value.Idle);
                        var dTotal = (long)(cur.Kernel - prev.Value.Kernel) + (long)(cur.User - prev.Value.User);
                        if (dTotal > 0)
                        {
                            var pct = (1.0 - (double)dIdle / (double)dTotal) * 100.0;
                            snapshot.CpuPct = Math.Round(Math.Clamp(pct, 0.0, 100.0), 1);
                        }
                    }
                }
            }
            catch
            {
                // 资源采集绝不能拖垮状态屏
            }
        }
        return snapshot;
    }

    private static ulong ToU64(FileTime ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    // ------------------------------------------------------------------ 打印队列探测

    /// <summary>只打开/关闭队列句柄，不发打印作业。</summary>
    public static StationPrinterQueueStatus CheckPrinterQueue(string printerName)
    {
        var name = (printerName ?? "").Trim();
        if (name.Length == 0)
        {
            return new StationPrinterQueueStatus(null, "未设置打印机");
        }
        if (!OperatingSystem.IsWindows())
        {
            return new StationPrinterQueueStatus(false, "找不到打印队列（当前平台不支持 Windows 打印队列）");
        }
        try
        {
            if (!OpenPrinterW(name, out var handle, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            try
            {
                ClosePrinter(handle);
            }
            catch
            {
                // 关闭失败不影响探测结果
            }
            return new StationPrinterQueueStatus(true, "打印队列正常");
        }
        catch (Exception ex)
        {
            return new StationPrinterQueueStatus(false, "找不到打印队列（" + Take(ex.Message, 100) + "）");
        }
    }

    // ------------------------------------------------------------------ 主状态文案

    /// <summary>把快照折算成主状态卡片上的 level/title/detail（纯函数，便于测试）。</summary>
    public static StatusDescription DescribeStatus(
        StationStatusSnapshot snap,
        StationCloudState? cloud = null,
        PrinterQueueStatus? printer = null)
    {
        if (!snap.ConfigOk)
        {
            var detail = string.IsNullOrEmpty(snap.Error)
                ? "station_config.json 不存在或格式错误"
                : snap.Error;
            return new StatusDescription("error", "无法读取站点配置", detail);
        }
        if (!snap.Alive)
        {
            var detail = snap.AliveAge.HasValue
                ? "最近一次心跳：" + AgeText(snap.AliveAge.Value) + "。站点任务可能未运行，或正在网络退避重试。"
                : "还没有 station.alive 心跳文件。";
            if (!string.IsNullOrEmpty(snap.Fault))
            {
                detail += " 当前还留有 FAULT：" + Take(snap.Fault, 160);
            }
            return new StatusDescription("error", "站点任务未在运行", detail);
        }
        if (!string.IsNullOrEmpty(snap.Fault))
        {
            return new StatusDescription(
                "error",
                "站点已停止领单 · 需要人工处理",
                "FAULT：" + Take(snap.Fault, 300) + "。处理打印机/出纸槽后，管理员清除 FAULT 并重启任务。");
        }

        var active = snap.Active ?? Array.Empty<StationBatchSnapshot>();
        if (active.Count > 0)
        {
            var current = active[0];
            var stage = current.Stage ?? "";
            var title = stage switch
            {
                "awaiting_flip" => "待人工翻纸 · 等待第 2 趟确认",
                "printing_pass2" => "正在打印第 2 趟",
                "printing_pass1" => "正在打印",
                _ => "正在准备打印任务",
            };
            var detail = "批次 " + (current.BatchShort ?? "")
                + " · 共 " + current.PageCount
                + " 页 · 预计 " + current.ExpectedSheets
                + " 张（已计 " + current.CountedSheets + " 张）";
            if (snap.DryRun)
            {
                detail += " · 当前为演练模式，不出纸";
            }
            return new StatusDescription(stage == "awaiting_flip" ? "warn" : "info", title, detail);
        }

        var cloudOk = cloud is not null && cloud.Success;
        if (snap.DryRun)
        {
            var detail = "演练模式（dry_run=true）不会真实出纸。";
            if (cloudOk && !cloud!.Paused && !cloud.TakeOrders)
            {
                detail += " 云端尚未允许本站接单。";
            }
            return new StatusDescription("warn", "演练模式 · 运行正常", detail);
        }
        if (cloudOk && cloud!.Paused)
        {
            var reason = string.IsNullOrEmpty(cloud.PauseReason) ? "云端状态为 paused" : cloud.PauseReason;
            return new StatusDescription("warn", "站点已暂停接单", Take(reason, 240));
        }
        if (cloudOk && !cloud!.Online)
        {
            return new StatusDescription(
                "warn",
                "云端看不到站点在线",
                "最近云端心跳已超时；等待下一轮 print/pull 心跳。");
        }
        if (cloudOk && !cloud!.TakeOrders)
        {
            return new StatusDescription(
                "warn",
                "在线 · 尚未启用接单",
                "云端尚未允许本站接单（take_orders=false），不会收到订单。");
        }
        if (printer is not null && printer.Exists == false && !snap.DryRun)
        {
            var detail = !string.IsNullOrEmpty(printer.Message)
                ? printer.Message
                : (snap.PrinterName ?? "");
            return new StatusDescription("error", "找不到打印队列", detail);
        }
        return new StatusDescription(
            "ok",
            "正常待机",
            cloudOk ? "等待云端订单…" : "云端状态暂时读取不到，站点仍在本地运行。");
    }

    private static string AgeText(double? seconds)
    {
        if (!seconds.HasValue)
        {
            return "—";
        }
        var value = seconds.Value;
        if (value < 0)
        {
            value = 0;
        }
        if (value < 120)
        {
            return ((int)value).ToString(CultureInfo.InvariantCulture) + " 秒前";
        }
        if (value < 7200)
        {
            return ((int)(value / 60)).ToString(CultureInfo.InvariantCulture) + " 分钟前";
        }
        return ((int)(value / 3600)).ToString(CultureInfo.InvariantCulture) + " 小时前";
    }

    // ------------------------------------------------------------------ 工具

    private static double ToEpochSeconds(DateTime utc)
    {
        var normalized = utc.Kind == DateTimeKind.Utc ? utc : utc.ToUniversalTime();
        return (normalized - DateTime.UnixEpoch).TotalSeconds;
    }

    private static string FormatShortTime(double ts)
    {
        if (!(ts > 0))
        {
            return "—";
        }
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds((long)ts)
                .ToLocalTime()
                .ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
        {
            return "—";
        }
    }

    private static string Take(string? value, int max)
    {
        var text = value ?? "";
        return text.Length <= max ? text : text[..max];
    }

    // ------------------------------------------------------------------ Win32 P/Invoke

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinterW(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr hPrinter);
}
